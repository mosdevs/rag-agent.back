#!/usr/bin/env python3
"""Contract checks for the deployment gate without touching a cluster or provider."""
import importlib.util
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import yaml
import release
import smoke

spec = importlib.util.spec_from_file_location("render_release", Path(__file__).with_name("render-release.py"))
render_release = importlib.util.module_from_spec(spec)
spec.loader.exec_module(render_release)
validator_spec = importlib.util.spec_from_file_location("validate_kubernetes", Path(__file__).with_name("validate-kubernetes.py"))
validate_kubernetes = importlib.util.module_from_spec(validator_spec)
validator_spec.loader.exec_module(validate_kubernetes)


def release_value():
    return {"schemaVersion": 1, "revision": "a" * 40,
            "images": {name: f"ghcr.io/example/backend-{name}@sha256:" + "b" * 64 for name in release.NAMES}}


class ReleaseContracts(unittest.TestCase):
    def test_complete_immutable_release(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "release.json"
            path.write_text(json.dumps(release_value()))
            self.assertEqual(release_value(), release.load(path))

    def test_reject_mutable_or_mixed_repository_images(self):
        for reference in ("ghcr.io/example/backend-auth:latest", "ghcr.io/other/backend-auth@sha256:" + "b" * 64):
            with self.subTest(reference=reference):
                value = release_value()
                value["images"]["auth"] = reference
                with self.assertRaises(ValueError):
                    release.validate(value)

    def test_missing_migration_image_fails(self):
        value = release_value()
        del value["images"]["file-migrations"]
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "release.json"
            path.write_text(json.dumps(value))
            with self.assertRaises(ValueError):
                release.load(path)

    def test_render_replaces_every_runtime_and_migration_digest(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            documents = [{"apiVersion": "v1", "kind": "Namespace", "metadata": {"name": "cra-staging"}}]
            for name in render_release.APP_COMPONENTS:
                documents.append({"apiVersion": "apps/v1", "kind": "Deployment", "metadata": {"name": name},
                                  "spec": {"template": {"metadata": {}, "spec": {"containers": [{"name": name, "image": "cra/reference"}]}}}})
            (root / "rendered.yaml").write_text(yaml.safe_dump_all(documents))
            (root / "release.json").write_text(json.dumps(release_value()))
            for name in ("auth", "chat", "file"):
                job = {"kind": "Job", "metadata": {"name": "cra-" + name + "-migrate"}, "spec": {"template": {"metadata": {}, "spec": {"containers": [{"name": "migrate", "image": "reference"}]}}}}
                (root / (name + "-migrate.yaml")).write_text(yaml.safe_dump(job))
            render_release.render(root / "rendered.yaml", root, root / "release.json", "cra-staging", root / "output")
            workloads = list(yaml.safe_load_all((root / "output/workloads.yaml").read_text()))
            self.assertEqual(4, len(workloads))
            for item in workloads:
                name = render_release.APP_COMPONENTS[item["metadata"]["name"]]
                self.assertEqual(release_value()["images"][name], item["spec"]["template"]["spec"]["containers"][0]["image"])
            for name in ("auth", "chat", "file"):
                job = yaml.safe_load((root / ("output/" + name + "-migrate.yaml")).read_text())
                self.assertEqual("cra-staging", job["metadata"]["namespace"])
                self.assertEqual(release_value()["images"][name + "-migrations"], job["spec"]["template"]["spec"]["containers"][0]["image"])

    def test_reject_unreviewed_edge_and_network_placeholders(self):
        for value in ({"spec": {"egress": [{"to": [{"ipBlock": {"cidr": "192.0.2.10/32"}}]}]}},
                      {"data": {"ca.crt": "REPLACE_WITH_BACKEND_CA"}},
                      {"hostnames": ["api.example.invalid"]}):
            with self.subTest(value=value), self.assertRaises(ValueError):
                render_release.check_placeholders(value)
        render_release.check_placeholders({"ipBlock": {"cidr": "10.30.0.0/24"}})

    def test_external_python_private_file_route_is_allowed_without_rag_workload(self):
        resources = [
            {"kind": "Gateway", "metadata": {"name": "cra-rag-private-edge"}},
            {"kind": "HTTPRoute", "metadata": {"name": "cra-rag-file-internal"}},
        ]
        validate_kubernetes.validate_external_rag_boundary(resources)
        resources.append({"kind": "Deployment", "metadata": {"name": "python-rag"},
                          "spec": {"template": {"spec": {"containers": [{"name": "rag", "image": "rag-engine"}]}}}})
        with self.assertRaises(AssertionError):
            validate_kubernetes.validate_external_rag_boundary(resources)

    def test_smoke_checks_authentication_private_route_and_websocket_negotiation(self):
        class Response:
            def __init__(self, code, body=b""):
                self.status, self.body = code, body
            def __enter__(self): return self
            def __exit__(self, *args): pass
            def read(self, maximum): return self.body[:maximum]
        class Opener:
            def __init__(self): self.seen = []
            def open(self, req, timeout):
                self.seen.append((req.full_url, req.get_method(), req.has_header("Authorization")))
                if "/internal/" in req.full_url: return Response(404)
                if not req.has_header("Authorization"): return Response(401)
                if "/profile" in req.full_url: return Response(200, b'{"id":"approved-account"}')
                if "/negotiate" in req.full_url: return Response(200, b'{"connectionToken":"private", "availableTransports":[{"transport":"WebSockets"}]}')
                return Response(200, b'{"items":[]}')
        opener = Opener()
        with patch.object(smoke, "build_opener", return_value=opener):
            smoke.smoke("https://api.example.test", "approved.jwt.credential")
        self.assertEqual(8, len(opener.seen))
        self.assertTrue(all(method == "GET" or "/negotiate" in url or "/internal/" in url for url, method, _ in opener.seen))

    def test_smoke_rejects_insecure_placeholder_and_credential_origins_before_network(self):
        for origin in ("http://api.example.test", "https://api.example.invalid", "https://secret@api.example.test", "https://api.example.test/path"):
            with self.subTest(origin=origin), patch.object(smoke, "build_opener") as create:
                with self.assertRaises(ValueError):
                    smoke.smoke(origin, "approved.jwt.credential")
                create.assert_not_called()


if __name__ == "__main__":
    unittest.main()
