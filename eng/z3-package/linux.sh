#!/usr/bin/env bash
# Builds libz3.so for ARM64 Linux or Alpine with Zig. Called by build.sh.
set -euo pipefail

flags="-include vector"
case "$1" in
  linux-arm64) target=aarch64-linux-gnu.2.17 processor=aarch64 ;;
  linux-musl-x64) target=x86_64-linux-musl processor=x86_64 ;;
  linux-musl-arm64) target=aarch64-linux-musl processor=aarch64 ;;
  *) echo "Unsupported: $1" >&2; exit 2 ;;
esac
if [[ "$target" = *musl ]]; then flags+=" -include malloc.h -DHAS_MALLOC_USABLE_SIZE"; fi

curl -fsSL --retry 3 https://ziglang.org/download/0.13.0/zig-linux-x86_64-0.13.0.tar.xz -o /archives/zig.tar.xz
sha256sum --check --strict << EOF
d45312e61ebcc48032b77bc4cf7fd6915c11fa16e4aad116b66c9468211230ea  /archives/zig.tar.xz
$Z3_SHA256  /archives/z3.tar.gz
EOF
mkdir -p /b/zig /b/src /b/w /b/build
tar -xJf /archives/zig.tar.xz -C /b/zig --strip-components=1
tar -xzf /archives/z3.tar.gz -C /b/src --strip-components=1
for tool in cc c++ ar ranlib; do
  options=
  case "$tool" in cc | c++) options="-target $target" ;; esac
  printf '#!/bin/sh\nexec /b/zig/zig %s %s "$@"\n' "$tool" "$options" > "/b/w/$tool"
  chmod +x "/b/w/$tool"
done

export SOURCE_DATE_EPOCH=1683907200 TZ=UTC LC_ALL=C
cmake -S /b/src -B /b/build -G Ninja \
  -DCMAKE_BUILD_TYPE=Release \
  -DCMAKE_SYSTEM_NAME=Linux \
  -DCMAKE_SYSTEM_PROCESSOR="$processor" \
  -DCMAKE_C_COMPILER=/b/w/cc \
  -DCMAKE_CXX_COMPILER=/b/w/c++ \
  -DCMAKE_AR=/b/w/ar \
  -DCMAKE_RANLIB=/b/w/ranlib \
  -DCMAKE_TRY_COMPILE_TARGET_TYPE=STATIC_LIBRARY \
  "-DCMAKE_CXX_FLAGS=$flags -fno-sanitize=undefined -g0 -ffile-prefix-map=/b/src=/usr/src/z3 -ffile-prefix-map=/b/build=/usr/src/z3/build" \
  "-DCMAKE_SHARED_LINKER_FLAGS=-Wl,--build-id=none -Wl,--strip-all" \
  -DZ3_BUILD_LIBZ3_SHARED=ON \
  -DZ3_BUILD_EXECUTABLE=OFF \
  -DZ3_BUILD_TEST_EXECUTABLES=OFF \
  -DZ3_ENABLE_EXAMPLE_TARGETS=OFF \
  -DZ3_USE_LIB_GMP=OFF \
  -DZ3_LINK_TIME_OPTIMIZATION=OFF \
  -DZ3_INCLUDE_GIT_HASH=OFF \
  -DZ3_INCLUDE_GIT_DESCRIBE=OFF \
  -DWARNINGS_AS_ERRORS=OFF
cmake --build /b/build --target libz3
mkdir -p "/output/$1" /output/licenses
cp -L /b/build/libz3.so "/output/$1/"
cp /b/src/LICENSE.txt /output/licenses/Z3-LICENSE.txt

needed="$(readelf -d "/output/$1/libz3.so" | sed -n 's/.*(NEEDED).*\[\(.*\)\]/\1/p')"
echo "Needs:" $needed
if [[ "$target" = *musl && "$needed" != libc.so ]]; then echo "Unexpected dependency" >&2; exit 1; fi
if grep -qE 'stdc\+\+|gcc_s|c\+\+' <<< "$needed"; then echo "Needs a C++ runtime" >&2; exit 1; fi
sha256sum "/output/$1/libz3.so"
