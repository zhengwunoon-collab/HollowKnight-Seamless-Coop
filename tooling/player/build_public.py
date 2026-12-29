"""Compile the public beta's Windows tools from a clean checkout. Never deploy."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil

import package


def main():
    args = argparse.ArgumentParser(description=__doc__)
    for name in ("setup", "sdk", "references", "output"):
        args.add_argument(name, type=Path)
    options = args.parse_args()
    package.SDK = options.sdk.resolve()
    package.REFS = options.references.resolve()
    package.OUT = options.output.resolve()
    package.FILES = package.OUT
    source = options.setup.resolve()
    manifest = (package.HERE / "rc36-plan.json").read_bytes()
    plan = json.loads(manifest)
    for name, digest in plan["files"].items():
        item = (source / name).resolve()
        if not item.is_relative_to(source) or hashlib.sha256(item.read_bytes()).hexdigest() != digest:
            raise ValueError("Unexpected payload file: " + name)
    package.OUT.mkdir(parents=True, exist_ok=False)
    shutil.copyfile(source / "Runtime/Mono.Cecil.dll", package.OUT / "Mono.Cecil.dll")
    target = package.OUT / "plan.json"
    target.write_bytes(manifest)
    package.compile_setup(False)
    try:
        target.write_bytes(json.dumps(dict(plan, manual=True), sort_keys=True).encode("ascii"))
        package.compile_setup(False, manual=True)
    finally:
        target.write_bytes(manifest)


if __name__ == "__main__":
    main()
