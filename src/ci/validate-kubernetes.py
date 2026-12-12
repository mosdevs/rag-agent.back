#!/usr/bin/env python3
"""Structural deployment gate for the rendered staging and production Kustomizations."""
import ipaddress
import json
from pathlib import Path
import re
import sys
import yaml
from release import validate as validate_release

EXPECTED = {"auth-service", "chat-service", "file-service", "gateway"}
COMPONENTS = {"auth-service": "auth", "chat-service": "chat", "file-service": "file", "gateway": "gateway"}
EXTERNAL_PORTS = {"gateway-ingress": {443}, "auth-traffic": {5432, 5672},
                  "chat-traffic": {443, 5432, 5672, 27017},
                  "file-traffic": {443, 5432, 5672, 27017}, "migration-egress": {5432}}


def validate_network_policies(resources):
    policies = {item["metadata"]["name"]: item["spec"] for item in resources if item["kind"] == "NetworkPolicy"}
    deny = policies["default-deny"]
    assert deny.get("podSelector") == {} and set(deny.get("policyTypes", [])) == {"Ingress", "Egress"}
    assert not deny.get("ingress") and not deny.get("egress"), "Default deny must not allow ingress or egress."
    for name, required_ports in EXTERNAL_PORTS.items():
        policy = policies[name]
        expected_selector = {"app.kubernetes.io/component": "migration"} if name == "migration-egress" else {
            "app.kubernetes.io/name": "gateway" if name == "gateway-ingress" else name.removesuffix("-traffic") + "-service"}
        assert policy["podSelector"].get("matchLabels") == expected_selector, f"{name} must target its own workload."
        assert "Egress" in policy.get("policyTypes", []), f"{name} requires explicit egress policy."
        allowed_ports = set()
        for rule in policy.get("egress", []):
            peers = rule.get("to", [])
            ports = rule.get("ports", [])
            assert peers and ports, f"{name} egress must restrict destinations and ports."
            for peer in peers:
                if "ipBlock" in peer:
                    network = ipaddress.ip_network(peer["ipBlock"]["cidr"])
                    assert network.prefixlen > 0, f"{name} must not allow unrestricted IP egress."
                else:
                    assert peer.get("podSelector") or peer.get("namespaceSelector"), f"{name} requires a bounded egress peer."
            allowed_ports.update(port.get("port") for port in ports if port.get("protocol", "TCP") == "TCP")
        assert required_ports <= allowed_ports, f"{name} is missing required store/RAG egress ports."


def validate_runtime_images(apps):
    images = {COMPONENTS[name]: app["spec"]["template"]["spec"]["containers"][0]["image"] for name, app in apps.items()}
    if all(reference == f"cra/{name}:unpublished" for name, reference in images.items()):
        return
    validate_release({"schemaVersion": 1, "revision": "0" * 40, "images": images})


def validate_external_rag_boundary(resources):
    workload_kinds = {"Deployment", "StatefulSet", "DaemonSet", "ReplicaSet", "Job", "Pod"}
    for item in resources:
        name = item["metadata"]["name"].lower()
        if item["kind"] in workload_kinds:
            assert "rag" not in name, f"External Python RAG workload {name} must remain outside this repository."
            spec = item.get("spec", {})
            pod_spec = spec.get("template", {}).get("spec", {}) if item["kind"] != "Pod" else spec
            for container in pod_spec.get("containers", []):
                assert "rag" not in container["name"].lower(), "Do not publish or deploy a Python RAG workload here."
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
    validate_network_policies(resources)
    validate_runtime_images(apps)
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
    listeners = private_edge["spec"]["listeners"]
    assert len(listeners) == 1, "Private File edge requires one restricted TLS listener."
    listener = listeners[0]
    hostname = listener.get("hostname", "")
    assert isinstance(hostname, str) and len(hostname) <= 253 and all(
        re.fullmatch(r"[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?", label) for label in hostname.split(".")), "Private File edge requires an exact DNS hostname."
    assert listener["protocol"] == "HTTPS" and listener["port"] == 443
    assert listener["tls"]["mode"] == "Terminate" and listener["tls"].get("certificateRefs")
    assert private_route["spec"]["hostnames"] == [hostname], "Private route and TLS listener hostnames must match."
    assert hostname not in public_route["spec"].get("hostnames", []), "Private File hostname must differ from the public API."
    assert private_route["spec"]["parentRefs"] == [{"name": "cra-rag-private-edge", "sectionName": listener["name"]}]
    rules = private_route["spec"]["rules"]
    assert len(rules) == 1 and rules[0]["matches"] == [{"path": {"type": "PathPrefix", "value": "/api/files/internal"}}]
    assert rules[0]["backendRefs"] == [{"name": "file-service", "port": 8443}], "Private File route must target File HTTPS only."
    assert not any("Deployment" == item["kind"] and "migration" in item["metadata"].get("labels", {}).get("app.kubernetes.io/component", "") for item in resources)
    print(f"{Path(path).name}: four protected runtimes, single Chat instance, bounded HPAs and private health routes validated.")


def validate(path):
    resources = [item for item in yaml.safe_load_all(Path(path).read_text()) if item]
    validate_resources(resources, path)


if __name__ == "__main__":
    try:
        for path in sys.argv[1:]: validate(path)
    except (AssertionError, KeyError, ValueError, OSError, yaml.YAMLError) as error:
        print(str(error), file=sys.stderr)
        sys.exit(1)
