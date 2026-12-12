#!/usr/bin/env python3
"""Contract checks for the deployment gate without touching a cluster or provider."""
import copy
from contextlib import redirect_stdout
import importlib.util
import io
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET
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
            "images": {name: f"ghcr.io/example/rag-agent-backend-{name}@sha256:" + "b" * 64 for name in release.NAMES}}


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


class KubernetesContracts(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.source_root = Path(__file__).resolve().parent.parent
        cls.environments = {}
        for environment in ("staging", "production"):
            rendered = subprocess.run(["kubectl", "kustomize", str(cls.source_root / "deploy/kubernetes/overlays" / environment)],
                                      check=True, capture_output=True, text=True)
            cls.environments[environment] = [item for item in yaml.safe_load_all(rendered.stdout) if item]

    @staticmethod
    def configured(resources):
        networks = {f"192.0.2.{number}/32": f"10.20.30.{number}/32" for number in (10, 20, 30, 40)}
        def resolve(value):
            if isinstance(value, dict):
                return {key: resolve(item) for key, item in value.items()}
            if isinstance(value, list):
                return [resolve(item) for item in value]
            if isinstance(value, str):
                if value in networks:
                    return networks[value]
                return value.replace(".example.invalid", ".example.test").replace("REPLACE_WITH_PUBLIC_BACKEND_CA_PEM", "reviewed-public-ca-fixture")
            return value
        return resolve(resources)

    def validate(self, resources, environment):
        with redirect_stdout(io.StringIO()):
            validate_kubernetes.validate_resources(resources, environment)

    def test_reference_overlays_pass_structure_but_cannot_be_deployed(self):
        for environment, resources in self.environments.items():
            with self.subTest(environment=environment):
                self.validate(resources, environment)
                with self.assertRaises(ValueError):
                    render_release.check_placeholders(resources)

    def test_chat_bridge_has_readonly_runtime_and_corpus_with_model_secret_references(self):
        for environment, resources in self.environments.items():
            with self.subTest(environment=environment):
                apps = {item["metadata"]["name"]: item for item in resources if item["kind"] == "Deployment"}
                pod = apps["chat-service"]["spec"]["template"]["spec"]
                container = pod["containers"][0]
                settings = {item["name"]: item for item in container["env"]}
                self.assertEqual("Python", settings["Chat__Rag__Mode"]["value"])
                self.assertEqual("/opt/rag", settings["Chat__Rag__Python__RagRoot"]["value"])
                self.assertEqual("/opt/rag-runtime/bin/python", settings["Chat__Rag__Python__PythonExecutable"]["value"])
                self.assertNotIn("Chat__Rag__BaseUrl", settings)
                for name in ("OPENAI_API_KEY", "OPENAI_API_BASE"):
                    self.assertNotIn("value", settings[name])
                    self.assertEqual({"name": "cra-rag-runtime", "key": name}, settings[name]["valueFrom"]["secretKeyRef"])
                mounts = {item["name"]: item for item in container["volumeMounts"]}
                volumes = {item["name"]: item for item in pod["volumes"]}
                for name, target in (("rag-project", "/opt/rag"), ("rag-runtime", "/opt/rag-runtime")):
                    self.assertEqual(target, mounts[name]["mountPath"])
                    self.assertIs(True, mounts[name]["readOnly"])
                    self.assertEqual({"claimName": "cra-" + name, "readOnly": True}, volumes[name]["persistentVolumeClaim"])
                file_settings = {item["name"]: item for item in apps["file-service"]["spec"]["template"]["spec"]["containers"][0]["env"]}
                self.assertEqual("false", file_settings["File__Rag__Enabled"]["value"])
                for name in ("auth-service", "file-service", "gateway"):
                    other = apps[name]["spec"]["template"]["spec"]["containers"][0]
                    self.assertFalse(any(item.get("valueFrom", {}).get("secretKeyRef", {}).get("name") == "cra-rag-runtime" for item in other.get("env", [])))

    def test_compose_uses_readonly_python_mounts_without_external_rag_destination(self):
        source_root = Path(__file__).resolve().parent.parent
        services = yaml.safe_load((source_root / "docker/compose.yml").read_text())["services"]
        chat = services["chat-service"]
        self.assertEqual("Python", chat["environment"]["Chat__Rag__Mode"])
        self.assertEqual("/opt/rag", chat["environment"]["Chat__Rag__Python__RagRoot"])
        self.assertEqual("/opt/rag-runtime/bin/python", chat["environment"]["Chat__Rag__Python__PythonExecutable"])
        self.assertNotIn("Chat__Rag__BaseUrl", chat["environment"])
        mounts = {item["target"]: item for item in chat["volumes"]}
        for target, setting in (("/opt/rag", "RAG_PROJECT_DIRECTORY"), ("/opt/rag-runtime", "RAG_RUNTIME_DIRECTORY")):
            self.assertEqual("bind", mounts[target]["type"])
            self.assertIn("${" + setting + ":-", mounts[target]["source"])
            self.assertIs(True, mounts[target]["read_only"])
            self.assertIs(False, mounts[target]["bind"]["create_host_path"])
        self.assertEqual("false", services["file-service"]["environment"]["File__Rag__Enabled"])
        self.assertFalse(any("rag" in key.lower() for key in services["gateway"]["environment"]))
        gateway = json.loads((source_root / "CRA.ApiGateway/appsettings.json").read_text())["ReverseProxy"]
        self.assertEqual({"auth", "chat", "files"}, set(gateway["Clusters"]))
        self.assertFalse(any(route["Match"]["Path"].startswith("/api/rag") for route in gateway["Routes"].values()))

    def test_backend_bridge_is_a_chat_publish_input_without_packaging_the_rag_checkout(self):
        source_root = Path(__file__).resolve().parent.parent
        project = ET.parse(source_root / "CRA.ChatService/Api/CRA.ChatService.Api.csproj").getroot()
        content = [item for item in project.iter("Content") if item.get("Include", "").replace("\\", "/").endswith("CRA.RagService/Bridge/rag_bridge.py")]
        self.assertEqual(1, len(content))
        self.assertEqual("RagBridge/rag_bridge.py", content[0].get("Link").replace("\\", "/"))
        self.assertEqual("PreserveNewest", content[0].get("CopyToOutputDirectory"))
        self.assertEqual("PreserveNewest", content[0].get("CopyToPublishDirectory"))
        ignore_lines = (source_root / "docker/Dockerfile.dockerignore").read_text().splitlines()
        self.assertIn("!src/CRA.RagService/Bridge/rag_bridge.py", ignore_lines)
        self.assertNotIn("!src/CRA.RagService/**", ignore_lines)
        self.assertNotIn("!src/CRA.RagService/Bridge/**", ignore_lines)

    def test_configured_overlays_and_promoted_digests_pass_both_gates(self):
        for environment, resources in self.environments.items():
            with self.subTest(environment=environment), tempfile.TemporaryDirectory() as directory:
                configured = self.configured(resources)
                self.validate(configured, environment)
                render_release.check_placeholders(configured)
                root = Path(directory)
                (root / "manifest.yaml").write_text(yaml.safe_dump_all(configured))
                (root / "release.json").write_text(json.dumps(release_value()))
                render_release.render(root / "manifest.yaml", self.source_root / "deploy/kubernetes/jobs",
                                      root / "release.json", "cra-" + environment, root / "output")
                promoted = list(yaml.safe_load_all((root / "output/all.yaml").read_text()))
                self.validate(promoted, environment)
                render_release.check_placeholders(promoted)
                images = {item["metadata"]["name"]: item["spec"]["template"]["spec"]["containers"][0]["image"]
                          for item in promoted if item["kind"] == "Deployment"}
                self.assertEqual({name: release_value()["images"][component] for name, component in render_release.APP_COMPONENTS.items()}, images)

    def test_network_validation_preserves_default_deny_and_required_egress(self):
        for scenario in ("default_allow", "missing_rag_egress", "unrestricted_network", "unrestricted_ports", "wrong_workload"):
            resources = self.configured(self.environments["staging"])
            policies = {item["metadata"]["name"]: item["spec"] for item in resources if item["kind"] == "NetworkPolicy"}
            rule = next(rule for rule in policies["chat-traffic"]["egress"] if any(peer.get("ipBlock", {}).get("cidr") == "10.20.30.40/32" for peer in rule.get("to", [])))
            if scenario == "default_allow":
                policies["default-deny"]["egress"] = [{}]
            elif scenario == "missing_rag_egress":
                policies["chat-traffic"]["egress"].remove(rule)
            elif scenario == "unrestricted_network":
                rule["to"] = [{"ipBlock": {"cidr": "0.0.0.0/0"}}]
            elif scenario == "unrestricted_ports":
                del rule["ports"]
            else:
                policies["chat-traffic"]["podSelector"]["matchLabels"]["app.kubernetes.io/name"] = "file-service"
            with self.subTest(scenario=scenario), self.assertRaises(AssertionError):
                self.validate(resources, "staging")

    def test_private_file_edge_remains_scoped_and_tls_protected(self):
        for scenario in ("wildcard_host", "route_host_mismatch", "plaintext", "public_path", "wrong_backend"):
            resources = self.configured(self.environments["staging"])
            edge = next(item for item in resources if item["kind"] == "Gateway" and item["metadata"]["name"] == "cra-rag-private-edge")
            route = next(item for item in resources if item["kind"] == "HTTPRoute" and item["metadata"]["name"] == "cra-rag-file-internal")
            if scenario == "wildcard_host":
                edge["spec"]["listeners"][0]["hostname"] = "*.example.test"
            elif scenario == "route_host_mismatch":
                route["spec"]["hostnames"] = ["other.example.test"]
            elif scenario == "plaintext":
                edge["spec"]["listeners"][0]["protocol"] = "HTTP"
            elif scenario == "public_path":
                route["spec"]["rules"][0]["matches"].append({"path": {"type": "PathPrefix", "value": "/api"}})
            else:
                route["spec"]["rules"][0]["backendRefs"] = [{"name": "gateway", "port": 8443}]
            with self.subTest(scenario=scenario), self.assertRaises(AssertionError):
                self.validate(resources, "staging")

    def test_only_coherent_release_images_or_complete_references_are_allowed(self):
        for scenario in ("mutable", "mixed_repository", "mixed_reference", "wrong_component"):
            resources = copy.deepcopy(self.environments["staging"])
            apps = {item["metadata"]["name"]: item for item in resources if item["kind"] == "Deployment"}
            for name, app in apps.items():
                app["spec"]["template"]["spec"]["containers"][0]["image"] = release_value()["images"][render_release.APP_COMPONENTS[name]]
            container = apps["auth-service"]["spec"]["template"]["spec"]["containers"][0]
            if scenario == "mutable":
                container["image"] = "ghcr.io/example/backend-auth:latest"
            elif scenario == "mixed_repository":
                container["image"] = "ghcr.io/other/backend-auth@sha256:" + "b" * 64
            elif scenario == "mixed_reference":
                container["image"] = "cra/auth:unpublished"
            else:
                container["image"] = release_value()["images"]["file"]
            with self.subTest(scenario=scenario), self.assertRaises(ValueError):
                self.validate(resources, "staging")


if __name__ == "__main__":
    unittest.main()
