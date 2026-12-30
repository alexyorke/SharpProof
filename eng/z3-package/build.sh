#!/usr/bin/env bash
# Builds one Z3 library from the source pinned in package.json.
# Usage: build.sh <runtime identifier>; run as root in the .NET SDK noble image,
# with the repository at /workspace. Writes the library and licenses to /output.
set -euo pipefail

readonly rid="$1"
readonly here=/workspace/eng/z3-package
readonly llvm=https://github.com/mstorsjo/llvm-mingw/releases/download/20261006/llvm-mingw-20261006-ucrt-ubuntu-22.04-x86_64.tar.xz
readonly freebsd=https://download.freebsd.org/releases

apt-get -qq update
apt-get -qq install -y --no-install-recommends binutils ca-certificates cmake curl file jq ninja-build python3 xz-utils > /dev/null

Z3_VERSION="$(jq -er .version "$here/package.json")"
Z3_URL="$(jq -er .sources.code.url "$here/package.json")"
Z3_SHA256="$(jq -er .sources.code.sha256 "$here/package.json")"
Z3_COMMIT="$(jq -er .sources.code.commit "$here/package.json")"
export Z3_VERSION Z3_URL Z3_SHA256 Z3_COMMIT

mkdir -p /archives /output
fetch() { curl -fsSL --retry 3 "$1" -o "/archives/$2"; }
fetch "$Z3_URL" z3.tar.gz

case "$rid" in
  linux-*)
    exec bash "$here/linux.sh" "$rid"
    ;;
  win-*)
    platform=windows
    ;;
  freebsd-*)
    platform=freebsd
    fetch "$freebsd/amd64/14.4-RELEASE/base.txz" freebsd-14.4-amd64-base.txz
    fetch "$freebsd/arm64/14.4-RELEASE/base.txz" freebsd-14.4-arm64-base.txz
    ;;
esac
fetch "$llvm" "${llvm##*/}"
root="/opt/sharpproof-$platform-cross"
cp -r "$here/$platform" "$root"
if [[ "$platform" = windows ]]; then cp -r /workspace/src/SharpProof.Host/licenses "$root/licenses"; fi
TARGET_RIDS="$rid" bash "$root/build.sh"
