#!/usr/bin/env python3
"""Structural deployment gate for the rendered staging and production Kustomizations."""
import json
from pathlib import Path
import sys
import yaml

EXPECTED = {"auth-service", "chat-service", "file-service", "gateway"}
PLACEHOLDER_NETWORKS = {"192.0.2.10/32", "192.0.2.20/32", "192.0.2.30/32", "192.0.2.40/32"}


def validate_external_rag_boundary(resources):
    workload_kinds = {"Deployment", "StatefulSet", "DaemonSet", "ReplicaSet", "Job", "Pod"}
    for item in resources:
        name = item["metadata"]["name"].lower()
        if item["kind"] in workload_kinds:
            assert "rag" not in name, f"External Python RAG workload {name} must remain outside this repository."
            spec = item.get("spec", {})
            pod_spec = spec.get("template", {}).get("spec", {}) if item["kind"] != "Pod" else spec
            for container in pod_spec.get("containers", []):
                assert "rag" not in container["name"].lower() and "rag" not in container["image"].lower(), "Do not publish or deploy a Python RAG workload here."
                container_resources = container.get("resources", {})
                for requests_or_limits in (container_resources.get("requests", {}), container_resources.get("limits", {})):
                    assert not any("gpu" in name.lower() for name in requests_or_limits), "RAG GPU/model infrastructure is owned by the external Python service."
        if item["kind"] == "Service":
            assert "rag" not in name, "Do not invent a backend RAG service; the external Python service owns that API."


def validate_resources(resources, path):
    validate_external_rag_boundary(resources)
    apps = {item["metadata"]["name"]: item for item in resources if item["kind"] == "Deployment"}
    assert set(apps) == EXPECTED, f"Expected only four backend deployments in {path}."
    for name, deployment in apps.items():
        spec = deployment["spec"]
        pod = spec["template"]["spec"]
        assert pod.get("automountServiceAccountToken") is False, f"{name} should not mount a Kubernetes API token."
        assert pod["securityContext"].get("runAsNonRoot") is True, f"{name} should be non-root."
        containers = pod["containers"]
        assert len(containers) == 1, f"Review the expected single-container topology for {name}."
        container = containers[0]
        assert container["securityContext"].get("readOnlyRootFilesystem") is True
        assert container["securityContext"].get("allowPrivilegeEscalation") is False
        assert container["securityContext"].get("capabilities", {}).get("drop") == ["ALL"]
        assert container["resources"].get("requests") and container["resources"].get("limits")
        assert any(probe.get("httpGet", {}).get("path") == "/live" for key in ("livenessProbe",) for probe in [container[key]])
        assert any(probe.get("httpGet", {}).get("path") == "/ready" for key in ("readinessProbe",) for probe in [container[key]])
        assert any(reference.get("configMapRef", {}).get("name", "").startswith("cra-runtime") for reference in pod["containers"][0]["envFrom"]), f"{name} must import production Kestrel/trust settings from cra-runtime."
    chat = apps["chat-service"]["spec"]
    assert chat["replicas"] == 1 and chat["strategy"]["type"] == "Recreate", "Chat requires single-instance, no-overlap rollouts."
    hpas = {item["metadata"]["name"]: item for item in resources if item["kind"] == "HorizontalPodAutoscaler"}
    assert set(hpas) == EXPECTED - {"chat-service"}, "Scale only Gateway/Auth/File until Chat has a tested backplane."
    for name, hpa in hpas.items():
        assert hpa["spec"]["minReplicas"] >= 1 and hpa["spec"]["maxReplicas"] >= hpa["spec"]["minReplicas"]
        assert hpa["spec"]["scaleTargetRef"]["name"] == name
    policies = [item for item in resources if item["kind"] == "NetworkPolicy"]
    assert any("default-deny" in item["metadata"]["name"] for item in policies)
    found_networks = set()
    def walk(item):
        if isinstance(item, dict):
            if isinstance(item.get("cidr"), str): found_networks.add(item["cidr"])
            for value in item.values(): walk(value)
        elif isinstance(item, list):
            for value in item: walk(value)
    walk(policies)
    assert PLACEHOLDER_NETWORKS <= found_networks, f"Expected per-service store/RAG TEST-NET egress placeholders; found {found_networks}."
    assert {item["spec"]["template"]["spec"]["containers"][0]["image"].split(":", 1)[0] for item in apps.values()} == {"cra/auth", "cra/chat", "cra/file", "cra/gateway"}
    routes = {item["metadata"]["name"]: item for item in resources if item["kind"] == "HTTPRoute"}
    public_route = routes["cra-public-api"]
    public_route_json = json.dumps(public_route)
    assert "/api" in public_route_json and "/hubs/chat" in public_route_json
    assert "/ready" not in public_route_json and "/live" not in public_route_json
    private_route = routes["cra-rag-file-internal"]
    private_route_json = json.dumps(private_route)
    assert "cra-rag-private-edge" in private_route_json
    assert "/api/files/internal" in private_route_json
    assert "file-service" in private_route_json
    assert "/api/files/internal" not in public_route_json
    private_edge = next(item for item in resources if item["kind"] == "Gateway" and item["metadata"]["name"] == "cra-rag-private-edge")
    assert private_edge["spec"]["listeners"][0]["hostname"] == "files.internal.example.invalid"
    assert not any("Deployment" == item["kind"] and "migration" in item["metadata"].get("labels", {}).get("app.kubernetes.io/component", "") for item in resources)
    print(f"{Path(path).name}: four protected runtimes, single Chat instance, bounded HPAs and private health routes validated.")


def validate(path):
    resources = [item for item in yaml.safe_load_all(Path(path).read_text()) if item]
    validate_resources(resources, path)


if __name__ == "__main__":
    try:
        for path in sys.argv[1:]: validate(path)
    except (AssertionError, KeyError, OSError, yaml.YAMLError) as error:
        print(str(error), file=sys.stderr)
        sys.exit(1)
