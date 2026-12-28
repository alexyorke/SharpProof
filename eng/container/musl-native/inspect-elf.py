"""Validate the pinned musl cross-build's ELF headers, DT_NEEDED closure, and Z3 exports."""
import hashlib
import json
import os
import pathlib
import re
import struct
import sys

output = pathlib.Path(sys.argv[1])
rid, expected_machine, source_sha, source_commit, compiler_sha = sys.argv[2:]
binary = (output / "libz3.so").read_bytes()
if binary[:4] != b"\x7fELF" or binary[4] != 2 or binary[5] != 1:
    raise SystemExit("Not a 64-bit little-endian ELF image")
elf_type, machine = struct.unpack_from("<HH", binary, 16)
if elf_type != 3 or machine != int(expected_machine, 0):
    raise SystemExit(f"Unexpected ELF type/machine: {elf_type}/{machine:#x}")

needed = []
for line in (output / "readelf-dynamic.txt").read_text().splitlines():
    match = re.search(r"\(NEEDED\)\s+Shared library:\s+\[([^\]]+)\]", line)
    if match:
        needed.append(match.group(1))

if needed != ["libc.so"]:
    raise SystemExit(f"Unexpected musl DT_NEEDED dependencies: {needed}")

exports = set()
for line in (output / "readelf-exports.txt").read_text().splitlines():
    parts = line.split()
    if len(parts) >= 8 and parts[6] != "UND" and parts[4] in ("GLOBAL", "WEAK"):
        symbol = parts[7].split("@", 1)[0]
        if symbol.startswith("Z3_"):
            exports.add(symbol)

required = {
    "Z3_get_version",
    "Z3_mk_context_rc",
    "Z3_mk_solver",
    "Z3_solver_check",
    "Z3_solver_get_model",
    "Z3_del_context",
}
if not required.issubset(exports) or len(exports) < 100:
    raise SystemExit("Missing required Z3 C API exports in musl libz3.so")

receipt = {
    "schemaVersion": 1,
    "rid": rid,
    "z3Version": "4.12.2.0",
    "sourceUrl": "https://github.com/Z3Prover/z3/archive/z3-4.12.2.tar.gz",
    "sourceCommit": source_commit,
    "sourceArchiveSha256": source_sha,
    "sourceModified": False,
    "compilerUrl": "https://ziglang.org/download/0.13.0/zig-linux-x86_64-0.13.0.tar.xz",
    "compilerArchiveSha256": compiler_sha,
    "compilerVersion": (output / "compiler-version.txt").read_text().strip(),
    "sourceDateEpoch": int(os.environ["SOURCE_DATE_EPOCH"]),
    "linkedRuntimeProvenance": {
        "zigVersion": "0.13.0",
        "llvmVersion": "18.1.6",
        "components": ["libc++", "libc++abi", "libunwind", "compiler-rt builtins"],
        "license": "Apache-2.0 WITH LLVM-exception (LLVM runtime) and MIT (Zig)",
        "licenseFiles": {
            str(path.relative_to(output.parent)): hashlib.sha256(path.read_bytes()).hexdigest()
            for path in sorted((output.parent / "licenses").rglob("*")) if path.is_file()
        },
    },
    "bootstrapPackages": (output / "bootstrap-packages.txt").read_text().splitlines(),
    "cmakeArguments": (output / "cmake-arguments.nul").read_bytes().decode().rstrip("\0").split("\0"),
    "libraryBytes": len(binary),
    "librarySha256": hashlib.sha256(binary).hexdigest(),
    "elfMachine": f"0x{machine:04x}",
    "needed": needed,
    "z3Exports": sorted(exports),
}
(output / "payload-receipt.json").write_text(json.dumps(receipt, indent=2) + "\n")
print(json.dumps({key: receipt[key] for key in ("rid", "libraryBytes", "librarySha256", "elfMachine", "needed")}))
