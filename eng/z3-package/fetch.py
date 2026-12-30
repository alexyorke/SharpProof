#!/usr/bin/env python3
"""Downloads the pinned SharpProof.Z3 package into the folder NuGet reads.

Run it before restoring. It does nothing when the right package is already there.
"""
import hashlib
import json
import pathlib
import sys
import urllib.request

here = pathlib.Path(__file__).resolve().parent
pin = json.loads((here / "package.json").read_text(encoding="utf-8"))
target = here / "feed" / f"SharpProof.Z3.{pin['version']}.nupkg"


def checksum(path):
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        while block := stream.read(1 << 20):
            digest.update(block)
    return digest.hexdigest()


if target.is_file() and checksum(target) == pin["sha256"]:
    print(f"{target.name} is already here")
    sys.exit()

target.parent.mkdir(exist_ok=True)
partial = target.with_suffix(".partial")
print(f"Downloading {pin['url']}", flush=True)
with urllib.request.urlopen(pin["url"], timeout=60) as response, partial.open("wb") as output:
    total = int(response.headers.get("Content-Length") or 0)
    done = reported = 0
    while block := response.read(1 << 20):
        output.write(block)
        done += len(block)
        if done - reported >= 20 << 20 or done == total:
            reported = done
            print(f"  {done >> 20} of {total >> 20} MB", flush=True)
actual = checksum(partial)
if actual != pin["sha256"]:
    partial.unlink()
    sys.exit(f"{target.name} has checksum {actual}, but package.json says {pin['sha256']}")
partial.replace(target)
print(f"Saved {target}")
