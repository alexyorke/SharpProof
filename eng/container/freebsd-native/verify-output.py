"""Fail closed when a FreeBSD source build differs from the enrolled native payload."""
import hashlib
import json
import pathlib
import shutil
import sys

catalog = json.loads(pathlib.Path(sys.argv[1]).read_text())["z3"]
output = pathlib.Path(sys.argv[2])
published = pathlib.Path(sys.argv[3])
provenance = catalog["freebsdCrossBuild"]
for rid, catalog_key, machine, sysroot_key in (
    ("freebsd-x64", "freebsdX64", "0x003e", "amd64SysrootSha256"),
    ("freebsd-arm64", "freebsdArm64", "0x00b7", "arm64SysrootSha256"),
):
    expected = catalog[catalog_key]
    payload = output / rid
    binary = (payload / "libz3.so").read_bytes()
    receipt = json.loads((payload / "payload-receipt.json").read_text())
    digest = hashlib.sha256(binary).hexdigest()
    if len(binary) != expected["libraryBytes"] or digest != expected["librarySha256"]:
        raise SystemExit(f"{rid}: source build differs from pinned bytes/SHA256: {len(binary)} / {digest}")
    for key in ("sourceArchiveSha256", "sourceCommit", "compilerArchiveSha256", "sourceDateEpoch"):
        if receipt[key] != provenance[key]:
            raise SystemExit(f"{rid}: receipt provenance mismatch: {key}")
    if receipt["sysrootArchiveSha256"] != provenance[sysroot_key]:
        raise SystemExit(f"{rid}: receipt sysroot provenance mismatch")
    if (
        receipt["rid"],
        receipt["elfMachine"],
        receipt["libraryBytes"],
        receipt["librarySha256"],
        receipt["sourceModified"],
    ) != (rid, machine, len(binary), digest, False):
        raise SystemExit(f"{rid}: invalid FreeBSD native payload receipt")
    target = published / rid
    target.mkdir(parents=True, exist_ok=True)
    for name in ("libz3.so", "payload-receipt.json"):
        shutil.copyfile(payload / name, target / name)
    print(f"{rid}: verified pinned FreeBSD source build {digest}")
shutil.copytree(output / "licenses", published / "licenses", dirs_exist_ok=True)
