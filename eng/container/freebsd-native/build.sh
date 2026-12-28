#!/usr/bin/env bash
set -euo pipefail
trap 'printf "Cross-build failed at line %s: %s (status %s)\n" "$LINENO" "$BASH_COMMAND" "$?" >&2' ERR

readonly root=/opt/sharpproof-freebsd-cross
readonly compiler="$root/compiler"
readonly source="$root/src/z3"
readonly compiler_archive=llvm-mingw-20261006-ucrt-ubuntu-22.04-x86_64.tar.xz
readonly compiler_sha=5f9c6ed95b2d4bdb2869a488c5fd5857fbdabcf288a0aa3eb1da43f6a08d8ab4
readonly source_archive=z3-4.12.2.tar.gz
readonly source_sha=9f58f3710bd2094085951a75791550f547903d75fe7e2fcb373c5f03fc761b8f
readonly source_commit=e417f7d78509b2d0c9ebc911fee7632e6ef546b6
readonly freebsd_amd64_archive=freebsd-14.4-amd64-base.txz
readonly freebsd_amd64_sha=769f60a6eea2938ad6b7943cfbcc17dfaf7d1f7ba59a32b869a00349302df853
readonly freebsd_arm64_archive=freebsd-14.4-arm64-base.txz
readonly freebsd_arm64_sha=c456bf75ee3d0b4da0b0b527402b0a9e61497f02756b2cc5801b51e80b3f90c4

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
for tool in clang clang++ ld.lld llvm-ar llvm-ranlib; do
  if [[ ! -x "$compiler/bin/$tool" ]]; then
    echo "Required tool missing from verified compiler archive: $compiler/bin/$tool" >&2
    exit 1
  fi
done
cp "$compiler/LICENSE.TXT" /output/licenses/LLVM-LICENSE.TXT
cp "$source/LICENSE.txt" /output/licenses/Z3-LICENSE.txt

export SOURCE_DATE_EPOCH=1683907200
export TZ=UTC
export LC_ALL=C

for rid in ${TARGET_RIDS:-freebsd-x64 freebsd-arm64}; do
  case "$rid" in
    freebsd-x64)
      target=x86_64-unknown-freebsd14.4
      processor=x86_64
      machine=0x003e
      sysroot_archive="$freebsd_amd64_archive"
      sysroot_sha="$freebsd_amd64_sha"
      ;;
    freebsd-arm64)
      target=aarch64-unknown-freebsd14.4
      processor=aarch64
      machine=0x00b7
      sysroot_archive="$freebsd_arm64_archive"
      sysroot_sha="$freebsd_arm64_sha"
      ;;
    *)
      echo "Unsupported FreeBSD RID: $rid" >&2
      exit 2
      ;;
  esac
  printf '%s  %s\n' "$sysroot_sha" "/archives/$sysroot_archive" | sha256sum --check --strict
  sysroot="$root/sysroot/$rid"
  wrappers="$root/wrappers/$rid"
  build="$root/build/$rid"
  output="/output/$rid"
  test ! -e "$sysroot"
  test ! -e "$build"
  test ! -e "$output"
  mkdir -p "$sysroot" "$wrappers" "$build" "$output"
  tar -xJf "/archives/$sysroot_archive" -C "$sysroot" ./usr/include ./usr/lib ./lib ./COPYRIGHT 2> /dev/null || true
  cp "$sysroot/COPYRIGHT" "/output/licenses/FREEBSD-$rid-COPYRIGHT.txt"

  printf '#!/bin/sh\nexec %s/bin/clang --target=%s --sysroot=%s -fuse-ld=lld "$@"\n' "$compiler" "$target" "$sysroot" > "$wrappers/cc"
  printf '#!/bin/sh\nexec %s/bin/clang++ --target=%s --sysroot=%s -fuse-ld=lld -stdlib=libc++ "$@"\n' "$compiler" "$target" "$sysroot" > "$wrappers/cxx"
  chmod +x "$wrappers/cc" "$wrappers/cxx"

  "$compiler/bin/clang++" --version > "$output/compiler-version.txt"
  common_flags="-fdelayed-template-parsing -include vector -g0 -ffile-prefix-map=$source=/usr/src/z3 -ffile-prefix-map=$build=/usr/src/z3/build -fdebug-prefix-map=$source=/usr/src/z3 -fdebug-prefix-map=$build=/usr/src/z3/build"
  cmake_args=(
    -S "$source" -B "$build" -G Ninja
    -DCMAKE_BUILD_TYPE=Release
    -DCMAKE_SYSTEM_NAME=FreeBSD
    "-DCMAKE_SYSTEM_PROCESSOR=$processor"
    "-DCMAKE_C_COMPILER=$wrappers/cc"
    "-DCMAKE_CXX_COMPILER=$wrappers/cxx"
    "-DCMAKE_AR=$compiler/bin/llvm-ar"
    "-DCMAKE_RANLIB=$compiler/bin/llvm-ranlib"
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
    "$source_sha" "$source_commit" "$compiler_sha" "$sysroot_sha"
  echo "Validated $rid payload and receipt: $output"
done
