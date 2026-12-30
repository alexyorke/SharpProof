#!/usr/bin/env python3
"""Packs SharpProof.Z3: one managed assembly and a native Z3 library per platform.

Usage: pack.py <version> <input folder> <output folder>
The input folder holds Microsoft.Z3.dll, <runtime identifier>/libz3.* and licenses/.
The same input always gives the same bytes, so the package can be pinned by checksum.
"""
import hashlib
import pathlib
import struct
import sys
import zipfile

LIBRARIES = {
    "linux-x64": ("libz3.so", "elf", 0x3E),
    "linux-arm64": ("libz3.so", "elf", 0xB7),
    "linux-musl-x64": ("libz3.so", "elf", 0x3E),
    "linux-musl-arm64": ("libz3.so", "elf", 0xB7),
    "freebsd-x64": ("libz3.so", "elf", 0x3E),
    "freebsd-arm64": ("libz3.so", "elf", 0xB7),
    "win-x64": ("libz3.dll", "pe", 0x8664),
    "win-arm64": ("libz3.dll", "pe", 0xAA64),
    "win-x86": ("libz3.dll", "pe", 0x14C),
    "osx-x64": ("libz3.dylib", "macho", 0x01000007),
    "osx-arm64": ("libz3.dylib", "macho", 0x0100000C),
}
NUSPEC = """<?xml version="1.0" encoding="utf-8"?>
<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
  <metadata>
    <id>SharpProof.Z3</id>
    <version>{version}</version>
    <authors>SharpProof</authors>
    <description>Z3 {version} for building and testing SharpProof. Not published to nuget.org.</description>
    <license type="expression">MIT</license>
    <readme>README.md</readme>
    <dependencies>
      <group targetFramework=".NETStandard2.0" />
    </dependencies>
  </metadata>
</package>
"""


def machine(data, kind):
    if kind == "elf" and data[:4] == b"\x7fELF":
        return struct.unpack_from("<H", data, 18)[0]
    if kind == "pe" and data[:2] == b"MZ":
        header = struct.unpack_from("<I", data, 60)[0]
        if data[header : header + 4] == b"PE\0\0":
            return struct.unpack_from("<H", data, header + 4)[0]
    if kind == "macho" and data[:4] == b"\xcf\xfa\xed\xfe":
        return struct.unpack_from("<I", data, 4)[0]
    return None


def main():
    version, source, output = sys.argv[1], pathlib.Path(sys.argv[2]), pathlib.Path(sys.argv[3])
    files = {"lib/netstandard2.0/Microsoft.Z3.dll": (source / "Microsoft.Z3.dll").read_bytes()}
    for rid, (name, kind, expected) in LIBRARIES.items():
        path = source / rid / name
        if not path.is_file():
            sys.exit(f"{rid}: {name} is missing")
        data = path.read_bytes()
        if machine(data, kind) != expected:
            sys.exit(f"{rid}: {name} was built for another platform")
        files[f"runtimes/{rid}/native/{name}"] = data
    licenses = sorted(path for path in (source / "licenses").rglob("*") if path.is_file())
    if not licenses:
        sys.exit("The licenses are missing")
    for path in licenses:
        files[f"licenses/{path.relative_to(source / 'licenses').as_posix()}"] = path.read_bytes()

    rows = "".join(
        f"| `{name}` | {len(data):,} | `{hashlib.sha256(data).hexdigest()}` |\n"
        for name, data in files.items()
        if not name.startswith("licenses/")
    )
    files["README.md"] = (
        f"# SharpProof.Z3 {version}\n\nZ3 {version} for building and testing SharpProof.\n\n"
        f"| File | Bytes | SHA-256 |\n| --- | ---: | --- |\n{rows}"
    ).encode()
    extensions = sorted({pathlib.PurePosixPath(name).suffix[1:] for name in files} - {""} | {"nuspec", "rels"})
    overrides = "".join(
        f'<Override PartName="/{name}" ContentType="application/octet" />'
        for name in files
        if not pathlib.PurePosixPath(name).suffix
    )
    package = {
        "_rels/.rels": b'<?xml version="1.0" encoding="utf-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
        b'<Relationship Type="http://schemas.microsoft.com/packaging/2010/07/manifest" Target="/SharpProof.Z3.nuspec" Id="R1" /></Relationships>',
        "SharpProof.Z3.nuspec": NUSPEC.format(version=version).encode(),
        "[Content_Types].xml": (
            '<?xml version="1.0" encoding="utf-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
            + "".join(
                f'<Default Extension="{extension}" ContentType="'
                + ("application/vnd.openxmlformats-package.relationships+xml" if extension == "rels" else "application/octet")
                + '" />'
                for extension in extensions
            )
            + overrides
            + "</Types>"
        ).encode(),
        **files,
    }
    output.mkdir(parents=True, exist_ok=True)
    target = output / f"SharpProof.Z3.{version}.nupkg"
    with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
        for name, data in package.items():
            entry = zipfile.ZipInfo(name, (1980, 1, 1, 0, 0, 0))
            entry.compress_type = zipfile.ZIP_DEFLATED
            entry.external_attr = 0o644 << 16
            archive.writestr(entry, data)
    print(f"{target} | {target.stat().st_size:,} bytes | sha256 {hashlib.sha256(target.read_bytes()).hexdigest()}")


main()
