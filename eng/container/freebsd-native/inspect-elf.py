"""Validate the pinned FreeBSD cross-build's ELF headers, DT_NEEDED closure, and Z3 exports."""
import hashlib
import json
import os
import pathlib
import re
import struct
import sys

output = pathlib.Path(sys.argv[1])
rid, expected_machine, source_sha, source_commit, compiler_sha, sysroot_sha = sys.argv[2:]
binary = (output / "libz3.so").read_bytes()
if binary[:4] != b"\x7fELF" or binary[4] != 2 or binary[5] != 1:
    raise SystemExit("Not a 64-bit little-endian ELF image")
osabi = binary[7]
if osabi != 9:
    raise SystemExit(f"Unexpected ELF OS/ABI (expected FreeBSD=9): {osabi}")
elf_type, machine = struct.unpack_from("<HH", binary, 16)
if elf_type != 3 or machine != int(expected_machine, 0):
    raise SystemExit(f"Unexpected ELF type/machine: {elf_type}/{machine:#x}")

allowed_base_libs = {
    "libc.so.7",
    "libm.so.5",
    "libthr.so.3",
    "libc++.so.1",
    "libcxxrt.so.1",
    "libgcc_s.so.1",
}
needed = []
for line in (output / "readelf-dynamic.txt").read_text().splitlines():
    match = re.search(r"\(NEEDED\)\s+Shared library:\s+\[([^\]]+)\]", line)
    if match:
        needed.append(match.group(1))

unexpected = [lib for lib in needed if lib not in allowed_base_libs]
if not needed or "libc.so.7" not in needed or unexpected:
    raise SystemExit(f"Unexpected FreeBSD DT_NEEDED dependencies: {needed}")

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
    raise SystemExit("Missing required Z3 C API exports in FreeBSD libz3.so")

receipt = {
    "schemaVersion": 1,
    "rid": rid,
    "z3Version": "4.12.2.0",
    "sourceUrl": "https://github.com/Z3Prover/z3/archive/z3-4.12.2.tar.gz",
    "sourceCommit": source_commit,
    "sourceArchiveSha256": source_sha,
    "sourceModified": False,
    "compilerUrl": "https://github.com/mstorsjo/llvm-mingw/releases/download/20261006/llvm-mingw-20261006-ucrt-ubuntu-22.04-x86_64.tar.xz",
    "compilerArchiveSha256": compiler_sha,
    "compilerVersion": (output / "compiler-version.txt").read_text().strip(),
    "sysrootArchiveSha256": sysroot_sha,
    "freebsdRelease": "14.4-RELEASE",
    "sourceDateEpoch": int(os.environ["SOURCE_DATE_EPOCH"]),
    "linkedRuntimeProvenance": {
        "llvmVersion": "23.1.3",
        "freebsdRelease": "14.4-RELEASE",
        "components": ["FreeBSD base libc/libm/libthr/libc++/libcxxrt/libgcc_s"],
        "license": "BSD-2-Clause (FreeBSD base) and Apache-2.0 WITH LLVM-exception (LLVM)",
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
