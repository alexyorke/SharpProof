# SharpProof

Add one package to an SDK-style C# project and build to run contract/effect analysis and native verification:

```text
dotnet add package SharpProof --version 1.0.0-preview.2
dotnet build -c Release
```

No SharpProof activation properties or separate Attributes/Verifier references are required. The exact-version graph is `SharpProof -> SharpProof.Verifier -> SharpProof.Attributes`.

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

The default is strict verification with `require-proven` and assumption policy `error`. Standard .NET BCL guard helpers (`ArgumentNullException.ThrowIfNull`, `ArgumentOutOfRangeException.ThrowIf*`, `ArgumentException.ThrowIfNullOrEmpty` / `ThrowIfNullOrWhiteSpace`, and `ObjectDisposedException.ThrowIf`) are modeled automatically for normal-path invariants and throw-path effects. Inspect selected claims, incomplete callable coverage, assumptions, and vacuity; diagnostic silence or a build with no selected claims is not a proof. Contracts are static declarations and do not replace runtime validation. Do not define `SHARPPROOF_CONTRACTS`.

Full verification requires a compatible .NET SDK 8.0.400+ or Visual Studio 2022 17.11+/2026 build host (and analyzes C# projects; VB.NET projects can safely consume verified C# libraries and `SharpProof.Attributes` without build-target conflicts). Compressed (Brotli-11) native Z3 5.4.2 payloads cover all 11 RIDs—Windows (x64, ARM64, x86), macOS (ARM64, x64), Linux (`glibc` 2.26+ on x64, 2.17+ on ARM64, and Alpine/`musl`, x64 and ARM64), and FreeBSD 14+ (x64, ARM64)—and decompress on demand into a SHA-256-verified cache (configurable via `SHARPPROOF_NATIVE_CACHE_DIR` or `<SharpProofNativeCacheDir>` for `AppLocker`, `WDAC`, or `noexec` `/tmp`). Windows builds support fixed local NTFS and `ReFS` (Dev Drive) volumes; Windows and `musl` Linux payloads link their C++ runtime statically. Diagnostics, code fixes, and build messages ship in all 13 standard .NET SDK / Visual Studio locales alongside neutral English. See the [support matrix](https://github.com/alexyorke/SharpProof/blob/master/docs/preview-support.md), including Visual Studio build-host and legacy-target qualification boundaries.

For applications, keep this reference without `PrivateAssets="all"` when your project needs its transitive contract dependency. For reusable NuGet libraries that should expose only the zero-dependency, trim/NativeAOT-compatible `SharpProof.Attributes` package (`net35`, `net40`, `net45`, `netstandard2.0`, `net8.0`) to downstream consumers, reference `SharpProof.Attributes` directly and `SharpProof.Verifier` with `PrivateAssets="all"`. Explicit advisory/off profiles are advanced opt-outs.

Tooling carries embedded portable symbols and source documents; matching extracted symbols support debugging and coverage without rebuilding a different binary. Attributes is fully strong-named for Framework compatibility using a deliberately public stable identity key, not a publisher-authentication credential. See [NuGet debugging](https://github.com/alexyorke/SharpProof/blob/master/docs/nuget-debugging.md) and [identity policy](https://github.com/alexyorke/SharpProof/blob/master/eng/signing/README.md).

The optional [SharpProof.Tool](https://github.com/alexyorke/SharpProof/blob/master/src/SharpProof.Tool/README.md) adds zero-invasion CLI verification (`dotnet sharpproof verify`), SARIF 2.1.0 export, brownfield baseline ratchets (`dotnet sharpproof baseline`), SDK/project setup checks, stored-result explanation, run comparison, and NUnit/xUnit/MSTest regression export through a local tool manifest; normal application adoption does not require it. The public release workflow generates SPDX SBOMs and provides build-provenance attestations for the packages, symbol packages and SBOM files. It does not produce a signed offline source/artifact manifest. Check the actual release evidence using the [verification instructions](https://github.com/alexyorke/SharpProof/blob/master/eng/release/README.md); source settings do not establish a published or attested release.

Start with [getting started](https://github.com/alexyorke/SharpProof/blob/master/docs/getting-started.md), then [read verification evidence](https://github.com/alexyorke/SharpProof/blob/master/docs/verification-results.md). Use [Unknown reasons](https://github.com/alexyorke/SharpProof/blob/master/docs/unknown-reasons.md) and [safe support bundles](https://github.com/alexyorke/SharpProof/blob/master/docs/support.md) for troubleshooting. This package is the metadata-only entrypoint; implementation assets belong to Verifier and the application API belongs to Attributes. Preview limitations and [MIT licensing](https://github.com/alexyorke/SharpProof/blob/master/LICENSE) apply.
