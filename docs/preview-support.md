# Preview support boundary

This document describes the implemented verifier host/filesystem boundary and the scope of current qualification checks. Packaged platform support and completed exact-artifact qualification are separate facts. Language limits are described in [coverage and limits](coverage-and-limits.md).

## Compatibility matrix

| Workflow | Supported environment | Boundary/evidence |
| --- | --- | --- |
| Attributes API | `net35`, `net40`, `net45`, `netstandard2.0` (`IsTrimmable=True`), and `net8.0` (`IsTrimmable`, `IsAotCompatible`) application targets (`.NET Framework 3.5–4.8.1`, `.NET Standard 2.0/2.1`, `.NET Core 2.0+`, `.NET 5–10+`) | Application target is separate from compiler SDK; zero external runtime dependencies |
| Older application targets | SDK-style Framework 4.6.1/4.6.2/4.7.2/4.8/4.8.1, Standard 2.0, Core 2.0/3.1, .NET 5-10 | Actual default proof/refutation tests on a modern build host; see [legacy compatibility and qualification limits](legacy-compatibility.md) |
| Explicit advisory-only analyzer consumers | Windows, macOS and Linux, x64 or ARM64; SDK 8.0.400+ / Roslyn 4.11+ | Portable diagnostics without running the SMT worker |
| Full verification | Canonical Linux amd64 container | Pinned .NET 10 SDK/runtime, payload, Docker resource isolation |
| Full verification | Native Windows x64/ARM64/x86, fixed local NTFS or `ReFS` (Dev Drive); SDK 8.0.400+ (or .NET 6/7 via `tools/net6`) | Multi-targeted worker/tasks (`tools/net6`, `tools/net8`, `tools/net10`); architecture-matched solver (`win-x64`, `win-arm64`, `win-x86`) with static C++ runtime (UCRT + KERNEL32 only) |
| Full verification | Native macOS ARM64/x64; SDK 8.0.400+ | Multi-targeted worker/tasks (`tools/net6` / `tools/net8` / `tools/net10`); architecture-matched packaged solver |
| Full verification | Native Linux x64/ARM64 (glibc and Alpine/musl); SDK 8.0.400+ | Multi-targeted worker/tasks (`tools/net6` / `tools/net8` / `tools/net10`); glibc payloads require glibc 2.17+ (`manylinux2014`) on both x64 and ARM64; Alpine/musl payloads link LLVM C++ runtime statically and need only host `libc.so` |
| Full verification | Native FreeBSD 14+ x64/ARM64; SDK 8.0.400+ | Multi-targeted worker/tasks (`tools/net6` / `tools/net8` / `tools/net10`); cross-built `freebsd-x64`/`freebsd-arm64` Z3 4.12.2 depending only on FreeBSD base libraries |
| Visual Studio / classic MSBuild host | Windows x64/ARM64/x86 (including 32-bit `MSBuild.exe` on 64-bit Windows) full-framework MSBuild 17.11+ (VS 2022 17.11+ / VS 2026) and Mono MSBuild 17.11+, for both SDK-style and classic non-SDK `.csproj` / `packages.config` | MSBuild 17.11–17.x, non-SDK `.csproj`, and Mono delegate tasks via `tools/net472/SharpProof.BuildTasks.dll` out-of-process bridge (resolving 64-bit `dotnet.exe` under WOW64, with automatic zero-dependency bundled worker fallback via `SHARPPROOF_BUNDLED_WORKER_PATH` or `tools/standalone/<rid>/`); SDK-style MSBuild 18+ uses `TaskHostFactory` |
| Pre-VS 2019 / older Roslyn / locked-down build servers | Visual Studio 2015–2019, MSBuild 14–15, .NET 6/7 SDK, Mono `mcs`, locked-down compilers | Out-of-process modern Roslyn 4.14 collector (`dotnet sharpproof collect` / `SharpProofOutOfProcessCollector=true`) or zero-invasion CLI (`dotnet sharpproof verify --project <csproj>`) |
| Mixed-language & cross-target consumers | VB.NET (`.vbproj`), mobile (`net8.0-android`/`ios`), WebAssembly (`browser-wasm`) | VB.NET can consume `SharpProof.Attributes` independently or enable contract verification with `SharpProof`. The package fixture checks a .NET 8 consumer on the Linux build host. Cross-target RIDs select the build host's native Z3 solver without leaking native assets into app output |
| Localization & globalization | All 13 standard .NET SDK / Visual Studio locales (`cs`, `de`, `es`, `fr`, `it`, `ja`, `ko`, `pl`, `pt-BR`, `ru`, `tr`, `zh-Hans`, `zh-Hant`) + neutral `en` | Localized satellite resources for analyzer, collector, build tasks, code fixes, editor suggestions, and CLI; culture- and Unicode-path-invariant analysis (`tr-TR`, `de-DE`, `ar-SA`, `th-TH`) |
| Older Visual Studio command-line build host | MSBuild 17.14 with SDK 9.0.300 and Roslyn 4.14 | Explicit advisory-only eligibility; no current native CI matrix for this host; default strict verification is unsupported |
| Repository build/test/pack/acceptance | Canonical Linux amd64 container only | Includes repository PowerShell commands |
| IDE typing/navigation | Portable diagnostics and design-time configuration | No separate IDE/version qualification promise; design-time builds do not run proofs |
| Full verification on unlisted OS/architecture combinations or older full-framework MSBuild hosts | Unsupported | No universal OS/architecture guarantee; a successful portable build does not extend qualification |

The explicit advisory eligibility floor remains SDK 9.0.300 / Roslyn 4.14. The canonical compatibility fixture uses serviced SDK 9.0.321 from the same 9.0.3xx feature band; that fixture pin does not raise the consumer minimum. The repository SDK is the one pinned in [global.json](../global.json). Secondary .NET 8 fixtures use 8.0.34 servicing packs/runtime.

Compiler-host minimums are checked separately from the current repository SDK in [global.json](../global.json). Installing a newer SDK does not retarget an application's framework. IDE support also depends on its embedded Roslyn host; installing a command-line SDK alone does not establish that host's compatibility.

[Legacy compatibility](legacy-compatibility.md) separates application targets and deployment operating systems from build hosts. SDK-style targets from Framework 4.6.1 through modern .NET have package proof/refutation checks on a modern host. The canonical package tests cross-compile the older targets; they do not establish downstream execution on the original CLR or old Windows VMs. The full-framework MSBuild bridge has package-registration and host-selection tests, but the current release workflow does not run MSBuild.exe or an MSBuild 17.14 advisory-only matrix. Review successful completed exact-artifact CI runs for the source SHA and host version; job definitions alone are not outcomes. Full-framework ARM64 task hosting is implemented, but there are no separate Visual Studio or native ARM64 qualification jobs in the current release workflow. Interactive IDE behavior, classic non-SDK projects, `packages.config`, and Visual Studio 2019 or older remain unqualified.

The standard `SharpProof` reference automatically enables strict full verification on a supported host; no activation properties or separate API/analyzer references are required. `SharpProof.Verifier` remains a compatibility entrypoint. Package defaults cannot install a compatible compiler/IDE host, supply an unsupported OS ABI, or remove local filesystem requirements. An unavailable verifier must report a failure rather than silently treating portable diagnostics as full proof.

## Supported

- Docker Engine or Docker Desktop with Compose v2, running the pinned Linux amd64 container.
- Core MSBuild and `dotnet build` inside that canonical container.
- Native Linux x64 or ARM64 Core MSBuild and `dotnet build` on a glibc 2.17+ (`manylinux2014`) or Alpine/`musl` distribution with SDK 8.0.400+ and the native runtime dependencies below.
- Native FreeBSD 14+ x64 or ARM64 Core MSBuild and `dotnet build` with SDK 8.0.400+, using the cross-built `freebsd-x64` / `freebsd-arm64` Z3 4.12.2 payload.
- Native Windows x64, ARM64, or x86 Core MSBuild and `dotnet build` with SDK 8.0.400 or later, consuming the architecture-matched packaged verifier on fixed local NTFS or `ReFS` (Windows Dev Drive) volumes. See [native Windows verification](windows-native-verifier.md).
- Native Core MSBuild and `dotnet build` on macOS ARM64 or x64 with SDK 8.0.400+, using the architecture-matched pinned Z3 payload in the verifier package.
- Packaged portable analyzer and bounded out-of-process verifier, cache, and optional SARIF.
- Local publication paths, including spaces, percent characters, Unicode, and long paths.
- Cooperative concurrent builds with disjoint or exactly equal publication sets. Partial overlap is rejected.
- Independent clones and Compose projects without cross-host sharing of build outputs or qualification evidence.

The [release workflow](../.github/workflows/release.yml) runs exact-package proof/refutation smoke tests on `windows-latest` and `macos-latest`, using each runner's architecture and Core MSBuild. Linux amd64 package checks run in the canonical container. There are no separate native Linux ARM64, Windows ARM64, Intel/ARM macOS pair, full-framework MSBuild.exe, or downstream CLR 4 execution jobs. Payload, ABI/import, and simulated host tests do not establish those missing native execution results. Review the actual source SHA, runner architecture, and completed job evidence when qualifying a release.

The Linux glibc x64 and ARM64 solver payloads both come from official `manylinux2014` wheels (requiring glibc 2.17+ and C++ runtime symbols through `GLIBCXX_3.4.19`). The Alpine/`musl` x64 and ARM64 solver payloads are cross-built from unmodified Z3 4.12.2 source with static LLVM C++ runtime libraries and depend only on host `musl` `libc.so`. Windows x64, ARM64, and x86 solver payloads link their C++ runtime statically (UCRT + KERNEL32 only) and require no separate Visual C++ redistributable installation; compatible Windows and .NET host prerequisites still apply. FreeBSD 14+ x64 and ARM64 payloads depend only on FreeBSD base libraries, and macOS uses its architecture-matched packaged library. All 11 RID payloads ship Brotli-11 compressed (`.br`) inside `SharpProof.Verifier` and decompress on demand into a SHA-256-verified local cache before loading.

## Trusted host assumptions

The canonical image, build process, source workspace, package cache, and local filesystem namespace are trusted while a build runs. The verification cache belongs to that namespace: cache entries are not authenticated, so anyone who can write to a `SharpProofVerifyCacheDirectory` can supply results, including `Proven` ones. Share a cache directory only among users you would trust to edit the build itself.

Publication validates path ownership and identity, symlink/alias restrictions, regular files, and local filesystem capabilities. It locks the canonical request/result/manifest/optional SARIF set and uses atomic publication. Recognized network filesystems and unsupported locking/rename behavior are rejected.

Docker supplies CPU and memory isolation for Linux container verification. Native Linux and macOS verification use worker protocol budgets and launcher wall-clock enforcement; they do not have Docker's outer CPU and memory isolation. The trusted native caller must provision adequate resources or provide external isolation.

Native Windows uses the same solver and wall-clock budgets and process-tree termination, but has no Docker CPU/memory boundary or built-in OS memory quota. Its trusted caller must provision resources or provide external isolation. Windows publication rejects reparse points, UNC/device paths, alternate streams, short-name aliases, and ambiguous paths; case aliases share identity and locks.

Hostile concurrent host mutation after validation is outside this preview threat model: for example, swapping a bind mount or directory during publication. This is not a sandbox for arbitrary malicious host processes.

Attributes is fully strong-named with a deliberately public, stable open-source identity key for Framework compatibility. This is not publisher authentication or proof authority; exact assembly/payload admission and pinned inputs remain required. Public-release build-provenance attestations have separate subject/workflow/source checks in the [release process](../eng/release/README.md); the current workflow does not emit an SPDX SBOM attestation. Packages are not author-signed merely because the assembly has a strong name or the workflow uses OIDC; NuGet repository signatures and original GitHub release-asset digests are separate verification domains.

## Enterprise environments

Enterprise build hosts with strict execution policies (`AppLocker`, `WDAC`, macOS Gatekeeper, or `noexec` `/tmp`) or air-gapped networks can configure SharpProof without weakening integrity checks:

- **Allowlisted native staging:** Set `SHARPPROOF_NATIVE_CACHE_DIR` in the environment or `<SharpProofNativeCacheDir>` in MSBuild to an approved, fully qualified local directory. Both on-demand Brotli-11 decompression and native solver snapshot staging use that directory instead of the default user/temp cache, while retaining exact byte-length and SHA-256 verification before loading.
- **Verification result cache:** Point `<SharpProofVerifyCacheDirectory>` to a trusted local or per-agent directory for offline builds.
- **Offline and air-gapped feeds:** Mirror `SharpProof`, `SharpProof.Verifier`, and `SharpProof.Attributes` (plus `SharpProof.Tool` if used) to an internal NuGet feed. No solver binaries are downloaded at build time; every native payload is bundled and SHA-256 pinned inside `SharpProof.Verifier`.
- **Signing and provenance:** Verify published NuGet signatures and release-asset digests/attestations per [release verification](../eng/release/README.md) before importing packages into an internal feed.

## Unsupported hosts and workflows

- Native Windows/Linux/macOS repository build/test/pack workflows outside the canonical container.
- Default verification in full-framework MSBuild older than 17.11, or a separate interactive IDE integration guarantee. MSBuild 18+ uses the .NET task-host path described above and requires its own exact-artifact qualification.
- Local verifier execution on Windows XP / Server 2003 (no UCRT); classic non-SDK projects, `packages.config`, and Visual Studio 2019 or older remain outside the release CI qualification matrix. Modern-host builds targeting an older framework do not establish old-OS deployment execution.
- Native OS/architecture combinations beyond Windows (x64/ARM64/x86), macOS (ARM64/x64), Linux (`glibc` and Alpine/`musl` x64/ARM64), and FreeBSD 14+ (x64/ARM64).
- UNC, NFS, CIFS/SMB, SSHFS, mapped-network, or cross-host publication.
- Hostile concurrent mutation of the trusted host filesystem.

Do not interpret a successful portable analyzer run as full verifier qualification. Check the actual worker run, claim records, and package-consumer evidence.
