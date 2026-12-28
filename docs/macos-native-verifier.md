# Native macOS verifier qualification

Add one `SharpProof` package reference and build with .NET SDK 8.0.400+ (including .NET 8 LTS, .NET 9, and .NET 10+) on a supported macOS ARM64/x64 host. Strict full verification is automatic; no SharpProof activation properties or separate API/analyzer references are needed. Keep the standard reference without `PrivateAssets="all"` so application contracts propagate (or use the library-author split for reusable NuGet libraries).

The verifier package includes Brotli-11 compressed Z3 4.12.2 libraries (`libz3.dylib.br`) for `osx-arm64` and `osx-x64`. The managed worker ships under `tools/net6`, `tools/net8`, and `tools/net10` (with shared `Microsoft.Z3.dll` under `tools/shared/worker`); MSBuild selects the worker and native library for the host SDK and process architecture. On first use, the host decompresses the payload into a SHA-256-verified cache (configurable via `SHARPPROOF_NATIVE_CACHE_DIR` or `<SharpProofNativeCacheDir>`) and validates both the managed assembly and native library hashes before creating a Z3 context. Ambient Z3 installations are not used.

Check both a known Proven postcondition and a Refuted counterpart on each target architecture.

Native macOS runs use worker query, method, and project budgets plus launcher wall-clock termination. Docker's outer CPU and memory isolation applies only to the Linux container path. See [preview support](preview-support.md) for the current host and filesystem boundary.
