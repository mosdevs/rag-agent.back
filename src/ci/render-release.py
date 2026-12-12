#!/usr/bin/env python3
"""Replace reviewed reference images and split migration prerequisites from workloads."""
import argparse
import json
import ipaddress
from pathlib import Path
import sys
import yaml
from release import load

APP_COMPONENTS = {"auth-service": "auth", "chat-service": "chat", "file-service": "file", "gateway": "gateway"}
DOCUMENTATION_NETWORKS = tuple(ipaddress.ip_network(value) for value in ("192.0.2.0/24", "198.51.100.0/24", "203.0.113.0/24", "2001:db8::/32"))


def check_placeholders(value):
    if isinstance(value, dict):
        for key, item in value.items():
            if key == "cidr" and isinstance(item, str):
                network = ipaddress.ip_network(item)
                if any(network.version == example.version and network.overlaps(example) for example in DOCUMENTATION_NETWORKS):
                    raise ValueError("Replace documentation-only NetworkPolicy addresses before deployment.")
            check_placeholders(item)
    elif isinstance(value, list):
        for item in value:
            check_placeholders(item)
    elif isinstance(value, str) and (".invalid" in value or "REPLACE_" in value):
        raise ValueError("Reviewed environment configuration still contains deployment placeholders.")


PREREQUISITES = {"Namespace", "ServiceAccount", "NetworkPolicy", "ExternalSecret", "SecretStore", "ResourceQuota", "LimitRange"}


def render(manifest, jobs_directory, release_path, namespace, output):
    release = load(release_path)
    documents = [d for d in yaml.safe_load_all(Path(manifest).read_text()) if d]
    output = Path(output)
    output.mkdir(exist_ok=True)
    deployments = set()
    for document in documents:
        if document["metadata"].get("namespace", namespace) != namespace:
            raise ValueError("Rendered resource belongs to another namespace.")
        if document["kind"] == "Namespace" and document["metadata"]["name"] != namespace:
            raise ValueError("Rendered Namespace differs from the selected environment.")
        if document["kind"] == "Deployment":
            name = document["metadata"]["name"]
            if name not in APP_COMPONENTS:
                raise ValueError("An unexpected backend deployment was rendered.")
            deployments.add(name)
            component = APP_COMPONENTS[name]
            containers = document["spec"]["template"]["spec"]["containers"]
            if len(containers) != 1:
                raise ValueError("Review unexpected sidecars before releasing.")
            containers[0]["image"] = release["images"][component]
            annotations = document["spec"]["template"]["metadata"].setdefault("annotations", {})
            annotations["cra.rivasapps.ir/revision"] = release["revision"]
    if deployments != set(APP_COMPONENTS):
        raise ValueError("The release must contain exactly the four backend deployments.")
    check_placeholders(documents)
    serialized = yaml.safe_dump_all(documents, sort_keys=False)
    for name, selected in (("prerequisites", True), ("workloads", False)):
        values = [d for d in documents if (d["kind"] in PREREQUISITES) == selected]
        (output / (name + ".yaml")).write_text(yaml.safe_dump_all(values, sort_keys=False))
    (output / "all.yaml").write_text(serialized)
    for component in ("auth", "chat", "file"):
        job = yaml.safe_load((Path(jobs_directory) / (component + "-migrate.yaml")).read_text())
        if job.get("kind") != "Job":
            raise ValueError("Expected a migration Job.")
        job["metadata"]["namespace"] = namespace
        job["spec"]["template"]["spec"]["containers"][0]["image"] = release["images"][component + "-migrations"]
        job["spec"]["template"]["metadata"].setdefault("annotations", {})["cra.rivasapps.ir/revision"] = release["revision"]
        check_placeholders(job)
        serialized_job = yaml.safe_dump(job, sort_keys=False)
        (output / (component + "-migrate.yaml")).write_text(serialized_job)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("manifest", "jobs_directory", "release", "namespace", "output"):
        parser.add_argument(name)
    args = parser.parse_args()
    try:
        render(args.manifest, args.jobs_directory, args.release, args.namespace, args.output)
    except (ValueError, KeyError, OSError, yaml.YAMLError, json.JSONDecodeError) as error:
        print(str(error), file=sys.stderr)
        sys.exit(1)
