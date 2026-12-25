# Alpine / musl Linux Z3 native build

The canonical Dockerfile builds `linux-musl-x64` and `linux-musl-arm64` shared
libraries (`libz3.so`) from unmodified Z3 4.12.2 source using pinned Zig 0.13.0
(Clang/LLVM 18.1.6). Both archives are verified by SHA-256 before extraction.

LLVM `libc++`, `libc++abi`, `libunwind`, and `compiler-rt` builtins are linked
statically, leaving only `libc.so` (the host Alpine/musl C library) in
`DT_NEEDED`. No external `libstdc++` or `libgcc_s` package is required on
Alpine Linux hosts.

`-include malloc.h -DHAS_MALLOC_USABLE_SIZE` enables Z3's `malloc_usable_size`
path on musl without patching Z3 source, matching glibc/macOS/FreeBSD/Windows
16-byte allocation alignment.
