#!/usr/bin/env bash
set -euo pipefail
trap 'printf "Cross-build failed at line %s: %s (status %s)\n" "$LINENO" "$BASH_COMMAND" "$?" >&2' ERR

readonly root=/opt/sharpproof-musl-cross
readonly compiler="$root/compiler"
readonly source="$root/src/z3"
readonly compiler_archive=zig-linux-x86_64-0.13.0.tar.xz
readonly compiler_sha=d45312e61ebcc48032b77bc4cf7fd6915c11fa16e4aad116b66c9468211230ea
readonly source_archive=z3-4.12.2.tar.gz
readonly source_sha=9f58f3710bd2094085951a75791550f547903d75fe7e2fcb373c5f03fc761b8f
readonly source_commit=e417f7d78509b2d0c9ebc911fee7632e6ef546b6

test "$(uname -m)" = x86_64
test -d /archives
test -d /output
test ! -e "$compiler"
test ! -e "$source"
printf '%s  %s\n' "$compiler_sha" "/archives/$compiler_archive" | sha256sum --check --strict
printf '%s  %s\n' "$source_sha" "/archives/$source_archive" | sha256sum --check --strict
mkdir -p "$compiler" "$source" /output/licenses
tar -xJf "/archives/$compiler_archive" -C "$compiler" --strip-components=1
tar -xzf "/archives/$source_archive" -C "$source" --strip-components=1
if [[ ! -x "$compiler/zig" ]]; then
  echo "Required tool missing from verified compiler archive: $compiler/zig" >&2
  exit 1
fi
cp "$compiler/LICENSE" /output/licenses/ZIG-LICENSE.TXT
cp "$compiler/lib/libcxx/LICENSE.TXT" /output/licenses/libcxx-LICENSE.TXT
cp "$compiler/lib/libcxxabi/LICENSE.TXT" /output/licenses/libcxxabi-LICENSE.TXT
cp "$compiler/lib/libunwind/LICENSE.TXT" /output/licenses/libunwind-LICENSE.TXT
cp "$source/LICENSE.txt" /output/licenses/Z3-LICENSE.txt

export PATH="$compiler:$PATH"
export ZIG_GLOBAL_CACHE_DIR="$root/zig-cache"
export ZIG_LOCAL_CACHE_DIR="$root/zig-local-cache"
export SOURCE_DATE_EPOCH=1683907200
export TZ=UTC
export LC_ALL=C

for rid in ${TARGET_RIDS:-linux-musl-x64 linux-musl-arm64}; do
  case "$rid" in
    linux-musl-x64)
      target=x86_64-linux-musl
      processor=x86_64
      machine=0x003e
      ;;
    linux-musl-arm64)
      target=aarch64-linux-musl
      processor=aarch64
      machine=0x00b7
      ;;
    *)
      echo "Unsupported musl RID: $rid" >&2
      exit 2
      ;;
  esac
  wrappers="$root/wrappers/$rid"
  build="$root/build/$rid"
  output="/output/$rid"
  test ! -e "$build"
  test ! -e "$output"
  mkdir -p "$wrappers" "$build" "$output"
  printf '#!/bin/sh\nexec %s/zig cc -target %s "$@"\n' "$compiler" "$target" > "$wrappers/cc"
  printf '#!/bin/sh\nexec %s/zig c++ -target %s "$@"\n' "$compiler" "$target" > "$wrappers/cxx"
  printf '#!/bin/sh\nexec %s/zig ar "$@"\n' "$compiler" > "$wrappers/ar"
  printf '#!/bin/sh\nexec %s/zig ranlib "$@"\n' "$compiler" > "$wrappers/ranlib"
  chmod +x "$wrappers/cc" "$wrappers/cxx" "$wrappers/ar" "$wrappers/ranlib"

  "$compiler/zig" version > "$output/compiler-version.txt"
  # Z3 4.12.2 enables HAS_MALLOC_USABLE_SIZE on glibc/macOS/FreeBSD/Windows,
  # but skips musl even though musl provides malloc_usable_size in <malloc.h>.
  # Enabling it keeps 16-byte malloc alignment with zero patches to Z3 source.
  common_flags="-fdelayed-template-parsing -include vector -include malloc.h -DHAS_MALLOC_USABLE_SIZE -fno-sanitize=undefined -g0 -ffile-prefix-map=$source=/usr/src/z3 -ffile-prefix-map=$build=/usr/src/z3/build -fdebug-prefix-map=$source=/usr/src/z3 -fdebug-prefix-map=$build=/usr/src/z3/build"
  cmake_args=(
    -S "$source" -B "$build" -G Ninja
    -DCMAKE_BUILD_TYPE=Release
    -DCMAKE_SYSTEM_NAME=Linux
    "-DCMAKE_SYSTEM_PROCESSOR=$processor"
    "-DCMAKE_C_COMPILER=$wrappers/cc"
    "-DCMAKE_CXX_COMPILER=$wrappers/cxx"
    "-DCMAKE_AR=$wrappers/ar"
    "-DCMAKE_RANLIB=$wrappers/ranlib"
    -DCMAKE_TRY_COMPILE_TARGET_TYPE=STATIC_LIBRARY
    "-DCMAKE_CXX_FLAGS=$common_flags"
    '-DCMAKE_SHARED_LINKER_FLAGS=-Wl,--build-id=none -Wl,--strip-all'
    -DPYTHON_EXECUTABLE=/usr/bin/python3
    -DZ3_BUILD_LIBZ3_SHARED=ON
    -DZ3_BUILD_EXECUTABLE=OFF
    -DZ3_BUILD_TEST_EXECUTABLES=OFF
    -DZ3_ENABLE_EXAMPLE_TARGETS=OFF
    -DZ3_BUILD_DOTNET_BINDINGS=OFF
    -DZ3_BUILD_PYTHON_BINDINGS=OFF
    -DZ3_BUILD_JAVA_BINDINGS=OFF
    -DZ3_USE_LIB_GMP=OFF
    -DZ3_LINK_TIME_OPTIMIZATION=OFF
    -DZ3_INCLUDE_GIT_HASH=OFF
    -DZ3_INCLUDE_GIT_DESCRIBE=OFF
    -DWARNINGS_AS_ERRORS=OFF
  )
  printf '%s\0' "${cmake_args[@]}" > "$output/cmake-arguments.nul"
  cmake --version > "$output/cmake-version.txt"
  ninja --version > "$output/ninja-version.txt"
  python3 --version > "$output/python-version.txt"
  dpkg-query -W cmake ninja-build python3 xz-utils curl binutils > "$output/bootstrap-packages.txt"
  cmake "${cmake_args[@]}" > "$output/configure.log" 2>&1
  cmake --build "$build" --target libz3 --parallel "${BUILD_PARALLELISM:-4}" > "$output/build.log" 2>&1
  if [[ ! -f "$build/libz3.so" ]]; then
    echo "Expected Z3 shared library missing: $build/libz3.so" >&2
    exit 1
  fi
  cp "$build/libz3.so" "$output/libz3.so"
  readelf -d "$output/libz3.so" > "$output/readelf-dynamic.txt"
  readelf --dyn-syms --wide "$output/libz3.so" > "$output/readelf-exports.txt"
  python3 "$root/inspect-elf.py" "$output" "$rid" "$machine" \
    "$source_sha" "$source_commit" "$compiler_sha"
  echo "Validated $rid payload and receipt: $output"
done
