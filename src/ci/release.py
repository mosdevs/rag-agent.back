#!/usr/bin/env python3
"""Build a digest-only release contract; never accept mutable tags for rollout."""
import argparse
import json
from pathlib import Path
import re
import sys

NAMES = {"auth", "chat", "file", "gateway", "auth-migrations", "chat-migrations", "file-migrations"}
SHA = re.compile(r"[0-9a-f]{40}")
IMAGE = re.compile(r"ghcr\.io/[a-z0-9][a-z0-9._/-]*@sha256:[0-9a-f]{64}")


def validate(value):
    if not isinstance(value, dict) or set(value) != {"schemaVersion", "revision", "images"}:
        raise ValueError("Release must contain schemaVersion, revision and images only.")
    if value["schemaVersion"] != 1 or not isinstance(value["revision"], str) or not SHA.fullmatch(value["revision"]):
        raise ValueError("Unsupported release schema or invalid commit revision.")
    images = value["images"]
    if not isinstance(images, dict) or not images or not set(images).issubset(NAMES):
        raise ValueError("Unexpected release image names.")
    for name, reference in images.items():
        if not isinstance(reference, str) or not IMAGE.fullmatch(reference) or not reference.split("@", 1)[0].endswith("-" + name):
            raise ValueError("Every image must have the expected GHCR name and an immutable SHA256 digest.")
    prefixes = {ref.split("@", 1)[0][:-len(name) - 1] for name, ref in images.items()}
    if len(prefixes) != 1:
        raise ValueError("All images must belong to the same release repository.")
    return value


def load(path, complete=True):
    value = validate(json.loads(Path(path).read_text(encoding="utf-8")))
    if complete and set(value["images"]) != NAMES:
        raise ValueError("A release requires all four runtimes and three migration images.")
    return value


def write(path, value):
    Path(path).write_text(json.dumps(validate(value), indent=2, sort_keys=True) + "\n", encoding="utf-8")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    part = commands.add_parser("part")
    part.add_argument("name", choices=sorted(NAMES))
    part.add_argument("image")
    part.add_argument("revision")
    part.add_argument("output")
    assemble = commands.add_parser("assemble")
    assemble.add_argument("directory")
    assemble.add_argument("revision")
    assemble.add_argument("output")
    check = commands.add_parser("validate")
    check.add_argument("release")
    args = parser.parse_args()
    if args.command == "part":
        write(args.output, {"schemaVersion": 1, "revision": args.revision, "images": {args.name: args.image}})
    elif args.command == "assemble":
        release = {"schemaVersion": 1, "revision": args.revision, "images": {}}
        for path in sorted(Path(args.directory).glob("digest-*.json")):
            part_value = load(path, complete=False)
            if part_value["revision"] != args.revision or len(part_value["images"]) != 1:
                raise ValueError("Digest parts must contain exactly one image from the release revision.")
            if set(part_value["images"]) & set(release["images"]):
                raise ValueError("Duplicate image digest part.")
            release["images"].update(part_value["images"])
        if set(release["images"]) != NAMES:
            raise ValueError("Release digest parts are incomplete.")
        write(args.output, release)
    else:
        load(args.release)
        print("Validated seven immutable release images.")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError, json.JSONDecodeError) as error:
        print(str(error), file=sys.stderr)
        sys.exit(1)
