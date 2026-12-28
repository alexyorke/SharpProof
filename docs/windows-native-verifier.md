# Native Windows verifier

The packaged verifier supports native Windows x64, ARM64, and x86 with Core MSBuild and
.NET SDK 8.0.400 or later (including .NET 8 LTS, .NET 9, and .NET 10+). The architecture-matched
Z3 payload links the C++ runtime statically; consumers do not install a separate
Visual C++ redistributable.
The canonical Linux amd64 container remains supported.
Repository builds, tests, and packaging still use that container; native Windows
projects consume its exact NuGet artifacts.

## Run a proof on Windows

Add the single standard reference to the consuming SDK project. Full strict verification is automatic; no SharpProof activation properties or separate API/analyzer references are required:

```xml
<ItemGroup>
  <PackageReference Include="SharpProof" Version="1.0.0-preview.2" />
</ItemGroup>
```

Keep the standard reference without `PrivateAssets="all"` so transitive application contract dependencies propagate. The required SDK/runtime above remains a host prerequisite; adding a NuGet reference does not install it. Use matching native OS and .NET process architectures; emulation does not replace native ARM64 qualification.

Run `dotnet build` from a native Windows x64, ARM64, or x86 .NET installation. No container
marker, separately installed Z3, PATH changes, or native-root environment override
is required. The worker uses the common packaged managed Z3 binding (`tools/shared/worker`)
and the Brotli-11 compressed Windows DLL in `tools/native/win-x64/libz3.dll.br`,
`tools/native/win-arm64/libz3.dll.br`, or `tools/native/win-x86/libz3.dll.br`,
decompressing it on demand into a SHA-256-verified local cache (configurable via
`<SharpProofNativeCacheDir>` or `SHARPPROOF_NATIVE_CACHE_DIR`). Its length and SHA-256
are checked against the embedded toolchain before loading. Missing or modified DLLs fail.
The pinned Windows payloads are compiled from source with static C++ runtime
linkage. Architecture/import audits check that they do not require the separate
MSVC runtime DLLs. Remaining Windows system dependencies resolve beside the pinned
DLL and in System32.

Earlier Windows payloads used the upstream x64 DLL with dynamic Visual C++ runtime
dependencies. The current x64/ARM64 payloads remove that installation step. This
build/import change is distinct from native ABI qualification: the exact packed
artifacts must still run the native proof and payload-integrity checks on both
architectures before a release is qualified.

The default structured evidence is under
`obj/<configuration>/<target-framework>/SharpProof/result.json`; it includes
claim outcomes, proof cores or counterexample models, and input/request hashes.
`require-proven` rejects refuted and incomplete declared claims. Timed-out
call-precondition claims are a warning and count as unchecked calls; see
[call-precondition policy](verification-results.md#call-preconditions).

## Qualified boundary and CI

Use ordinary paths on fixed local NTFS or `ReFS` (Windows Dev Drive) volumes. Spaces and Unicode are covered
by the native consumer. Case aliases share publication identity and lock names.
Reparse points (including junctions), UNC/device paths, alternate data streams,
short-name aliases, and ambiguous trailing dots/spaces are rejected. Do not use mapped
drives or shared/network package caches and output directories. For `AppLocker` or `WDAC`
environments, set `<SharpProofNativeCacheDir>` or `SHARPPROOF_NATIVE_CACHE_DIR` to an
allowlisted local directory.

The source, package cache, SDK installation, and filesystem namespace are trusted
throughout the build. The DLL stays open without write/delete sharing while it
is verified and loaded. Hostile concurrent host mutation is outside this boundary.

Windows uses the existing solver query/method limits, project wall deadline,
cancellation, and process-tree termination. Native runs do not have Docker's
CPU/memory isolation or an OS memory quota. The caller must provision sufficient
resources or supply an external execution boundary for untrusted workloads.

[The release workflow](../.github/workflows/release.yml) runs
[the native smoke script](../eng/scripts/Test-SharpProofNativeSmoke.ps1) on
`windows-latest` against the exact packed packages. It requires one Proven
postcondition and a Refuted broken counterpart under Core MSBuild. It does not
provide a separate ARM64, full-framework MSBuild.exe, payload-corruption or
downstream CLR 4 execution matrix. Qualify those scenarios separately before
claiming their exact-artifact results.
Native Windows repository build/test/pack remains unsupported outside the canonical
Linux container.
