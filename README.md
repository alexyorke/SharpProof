# SharpProof

SharpProof is a build-time static contract, effect, and resource-bound verifier for C# powered by Roslyn and Z3.

## Quick Start

Install the single `SharpProof` NuGet package in an SDK-style C# project and build:

```bash
dotnet add package SharpProof
dotnet build -c Release
```

No activation properties or separate package references are required. Installing `SharpProof` restores the exact-version graph `SharpProof -> SharpProof.Verifier -> SharpProof.Attributes`.

```csharp
using SharpProof.Attributes;

public static class Counter
{
    public static int Next(int value)
    {
        Contract.Requires(value >= 0 && value < int.MaxValue);
        Contract.Ensures(Contract.Result<int>() == Contract.Old(value) + 1);
        return checked(value + 1);
    }
}
```

For reusable NuGet libraries that should expose only the zero-dependency contract attributes to downstream consumers, reference `SharpProof.Attributes` normally and `SharpProof.Verifier` with `PrivateAssets="all"`.

## Key Capabilities

- **Contracts, attributes, and effects**: Compiler-bound `Contract.Requires`, `Contract.Ensures`, `Contract.Assume`, `Contract.Result<T>`, `Contract.Old<T>`, and `Contract.ValueAtReturn<T>`, plus closed parameter/return attributes (`NonNull`, `Positive`, `InRange`), effect declarations, and `ResourceUpperBound` bounds.
- **Automatic BCL guard modeling**: Standard .NET guard helpers (`ArgumentNullException.ThrowIfNull`, `ArgumentOutOfRangeException.ThrowIf*`, `ArgumentException.ThrowIfNullOrEmpty`, `ArgumentException.ThrowIfNullOrWhiteSpace`, and `ObjectDisposedException.ThrowIf`) are modeled automatically.
- **Deterministic compute budgets**: Verification uses Z3 resource-limit (`rlimit`) compute budgets by default rather than wall-clock timeouts so verification results stay consistent across machine speeds.
- **Multi-OS, multi-architecture, and multi-TFM support**:
  - `SharpProof.Attributes` targets `net35`, `net40`, `net45`, `netstandard2.0`, and trim/NativeAOT-compatible `net8.0` with zero runtime dependencies and strong-naming for .NET Framework compatibility.
  - `SharpProof.Verifier` bundles Brotli-compressed native Z3 5.4.2 payloads for 11 RIDs: Windows (`win-x64`, `win-arm64`, `win-x86`), macOS (`osx-arm64`, `osx-x64`), Linux (`linux-x64`, `linux-arm64`, `linux-musl-x64`, `linux-musl-arm64`), and FreeBSD (`freebsd-x64`, `freebsd-arm64`), decompressed on demand into a SHA-256-verified cache (configurable via `SHARPPROOF_NATIVE_CACHE_DIR` or `<SharpProofNativeCacheDir>`).
  - Tooling assemblies embed portable PDBs and source files with SourceLink `.snupkg` symbol packages produced by the release workflow.
- **Optional CLI**: `SharpProof.Tool` provides standalone verification (`dotnet sharpproof verify`), SARIF 2.1.0 output, baseline ratchets, run comparison, regression test export, and stored-result explanation.

## Building and Testing

### Local (.NET 10 SDK)

```bash
dotnet build SharpProof.slnx -c Release
dotnet test src/SharpProof.Attributes.Tests -c Release --no-build
```

### Containerized (Docker)

The repository includes a self-contained [`Dockerfile`](Dockerfile) (with .NET 8, 9, and 10 SDKs, PowerShell 7, and pinned Linux `libz3.so` / `Microsoft.Z3.dll`) used by CI so builds and test runs can execute in isolation without conflicting with one another. CI builds the Dockerfile's `ci` target, which keeps the .NET 8/9 runtimes and reference packs but not their SDKs (SDK 10 builds every target), making the cached image roughly a third smaller to restore and load per lane:

```bash
docker build -t sharpproof-ci .
docker run --rm -v "$(pwd):/workspace" sharpproof-ci bash -euo pipefail -c '
  dotnet build SharpProof.slnx -c Release
  dotnet test src/SharpProof.Smt.Tests -c Release --no-build
'
```

## Repository Layout

- `src/` — Shipping packages, analyzers, MSBuild tasks, worker, host, SMT backend, CLI tool, and their NUnit test projects.
- `tests/` — Shared test infrastructure (`tests/Shared/`), golden suites, corpus/gate tooling (`SharpProof.Gates`), and differential fuzzing (`SharpProof.Fuzz`).
- `eng/` — Z3 package sources and build scripts (`eng/z3-package/`), platform test scripts (`eng/platform-tests/`) and NuGet payload compression/optimization scripts (`eng/scripts/`).
- `.github/workflows/ci.yml` — 12-lane containerized CI (`core-tests`, `core-rest-tests`, `worker-tests`, `worker-tests-b`, `worker-tests-c`, `worker-tests-d`, `gates-tests`, `fuzz-and-gates-tests`, `package-tests-msbuild`, `package-tests-layout`, `package-tests-other`, `package-tests-other-b`).
- `.github/workflows/release.yml` — 11-RID Z3 cross-compilation, full multi-architecture NuGet + `.snupkg` packing, and package integration verification.
- `.github/workflows/nightly-platforms.yml` — Every night, and on demand: proves a contract with the packed packages and runs the test projects on ARM64 Linux, Alpine, Windows, and macOS. Tests that cannot pass on a platform are listed in `eng/platform-tests/known-failures.txt`.

## License

MIT — see [`LICENSE`](LICENSE) for details.
