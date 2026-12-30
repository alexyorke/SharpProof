#!/usr/bin/env bash
# Cross-builds the pinned Windows, Alpine/musl and FreeBSD Z3 libraries, checks
# them against toolchain.json, and publishes them under /payloads.
# Run as root in the .NET SDK noble image, with the repository at /workspace.
set -euo pipefail

readonly pins=/workspace/src/SharpProof.Host/toolchain.json
readonly scripts=/workspace/eng/container

apt-get update
apt-get install -y --no-install-recommends binutils ca-certificates cmake curl jq ninja-build python3 xz-utils

pin() { jq -er "$1" "$pins"; }
mkdir -p /archives
fetch() { curl -fsSL --retry 3 "$(pin "$1")" -o "/archives/$2"; }
fetch .z3.windowsCrossBuild.sourceUrl z3-4.12.2.tar.gz
fetch .z3.windowsCrossBuild.compilerUrl llvm-mingw-20261006-ucrt-ubuntu-22.04-x86_64.tar.xz
fetch .z3.muslCrossBuild.compilerUrl zig-linux-x86_64-0.13.0.tar.xz
fetch .z3.freebsdCrossBuild.amd64SysrootUrl freebsd-14.4-amd64-base.txz
fetch .z3.freebsdCrossBuild.arm64SysrootUrl freebsd-14.4-arm64-base.txz

for platform in ${TARGET_PLATFORMS:-windows musl freebsd}; do
  root="/opt/sharpproof-$platform-cross"
  cp -r "$scripts/$platform-native" "$root"
  if [[ "$platform" = windows ]]; then
    cp -r /workspace/src/SharpProof.Host/licenses "$root/licenses"
  fi
  rm -rf /output
  mkdir -p /output "/payloads/$platform-native"
  echo "$(date '+%F %T') | building $platform"
  bash "$root/build.sh"
  python3 "$root/verify-output.py" "$pins" /output "/payloads/$platform-native"
  echo "$(date '+%F %T') | finished $platform"
done
