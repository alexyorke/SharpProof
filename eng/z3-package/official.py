#!/usr/bin/env python3
"""Adds Z3's own Linux x64 and macOS libraries and its managed assembly. Usage: official.py <output folder>"""
import hashlib
import io
import json
import pathlib
import sys
import urllib.request
import zipfile

sources = json.loads(pathlib.Path(__file__).with_name("package.json").read_text(encoding="utf-8"))["sources"]
output = pathlib.Path(sys.argv[1])
FILES = {
    "linuxX64": {"z3/lib/libz3.so": "linux-x64/libz3.so"},
    "managedAndMacOS": {
        "lib/netstandard2.0/Microsoft.Z3.dll": "Microsoft.Z3.dll",
        "runtimes/osx-x64/native/libz3.dylib": "osx-x64/libz3.dylib",
        "runtimes/osx-arm64/native/libz3.dylib": "osx-arm64/libz3.dylib",
    },
}
for name, members in FILES.items():
    with urllib.request.urlopen(sources[name]["url"], timeout=120) as response:
        data = response.read()
    if hashlib.sha256(data).hexdigest() != sources[name]["sha256"]:
        sys.exit(f"{sources[name]['url']} does not match its checksum in package.json")
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        for member, target in members.items():
            path = output / target
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(archive.read(member))
            print(f"{target} | {path.stat().st_size:,} bytes")
