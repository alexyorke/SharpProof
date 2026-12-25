# FreeBSD Native Z3 Cross-Build

Reproducibly cross-builds unmodified Z3 `4.12.2` (`libz3.so`) for `freebsd-x64` and `freebsd-arm64` from the canonical Linux `amd64` container using pinned LLVM (`llvm-mingw-20261006`, Clang 23.1.3 + `ld.lld`) and official pinned FreeBSD `14.4-RELEASE` `base.txz` sysroots.

## Runtime Dependencies

The resulting `libz3.so` binaries target `ELFOSABI_FREEBSD` (`9`) and depend only on FreeBSD base system libraries (`libc.so.7`, `libm.so.5`, `libthr.so.3`, `libc++.so.1`, `libcxxrt.so.1`, `libgcc_s.so.1`), requiring no third-party ports or packages on the host.
