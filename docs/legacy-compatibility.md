# Older Windows, Visual Studio, and application frameworks

The verifier's build host, the application's target framework, the IDE's compiler,
and the application's deployment OS are separate compatibility boundaries.
Installing one NuGet package cannot supply an unsupported CLR or change the compiler
embedded in an old Visual Studio installation.

## What the package tests establish

The single-reference default-verification tests build SDK-style libraries against
these targets using the canonical .NET 10 SDK and the actual packaged verifier:

| Application targets | Qualification |
| --- | --- |
| .NET Framework 4.6.1, 4.6.2, 4.7.2, 4.8, 4.8.1 | Compile and complete a nonvacuous proof |
| .NET Standard 2.0 | Compile and complete a nonvacuous proof |
| .NET Core 2.0, 3.1 | Compile and complete a nonvacuous proof |
| .NET 5, 6, 7, 8, 9, 10 | Compile and complete a nonvacuous proof |

Each consumer authors exactly one `SharpProof` reference and no SharpProof
properties. SDK-added implicit framework references are allowed. Separate negative
cases require a false contract to produce a Refuted result and fail the build for
Framework 4.6.1/4.7.2/4.8.1, Standard 2.0, Core 2.0, and .NET 10. This checks that an
older target does not accidentally skip verification. The legacy Verifier entrypoint
retains its existing controls.

The current [release workflow](../.github/workflows/release.yml) runs one native
smoke consumer on `windows-latest` and one on `macos-latest`. Each targets net10.0
and checks a Proven postcondition and its Refuted broken counterpart against the
exact packed packages. It does not execute a net48 downstream application or run
MSBuild.exe. The older-target tests above run under Core MSBuild in the canonical
Linux container and establish compilation and verifier behavior, not deployment
on an original Framework runtime or old Windows OS.

These are integration tests using a small supported contract. They do not expand
[language/API coverage](coverage-and-limits.md) or establish that arbitrary project
types, runtime APIs, deployment systems, or application dependencies are supported.

## Build-machine and deployment Windows versions

The verifier requires a supported .NET SDK 8.0.400 or newer (selecting `tools/net8` on
.NET 8 LTS / .NET 9 and `tools/net10` on .NET 10+, with `tools/net6` available for
.NET 6/7 runtimes), either Core MSBuild or the Windows full-framework MSBuild 17.11+
/ MSBuild 18+ integration described below, a native x64, ARM64, or x86 execution
environment, and the filesystem prerequisites in the
[host support matrix](preview-support.md). Microsoft lists the supported Windows
editions and versions in its [.NET installation table](https://learn.microsoft.com/en-us/dotnet/core/install/windows).
This includes qualifying Windows 10 releases; it is not a claim about every Windows
10 edition or a qualification run on every release.

| Windows version | Running the verifier locally | Deploying an application built elsewhere |
| --- | --- | --- |
| Windows 10 / 11 / Server 2016+ (x64, ARM64, x86) | Native `dotnet build` or Visual Studio 2022 17.11+ / 2026 (`win-x64`, `win-arm64`, `win-x86` Z3 payloads with static C++ runtime) | Depends on the application's own target and dependencies |
| Windows 7 SP1 / 8.1 / Server 2012 R2 (with KB2999226 UCRT) | Supported via `tools/net6` worker/tasks payload on .NET 6 runtime and UCRT-only `win-x64`/`win-x86` Z3 payloads | `SharpProof.Attributes` ships `net35`, `net40`, `net45`, `netstandard2.0`, and `net8.0` with zero runtime dependencies |
| Windows XP SP3 / Server 2003 | Cross-build on a modern host or CI container; local verifier requires UCRT | `SharpProof.Attributes` targets `net35`/`net40` with zero runtime dependencies |

Microsoft's [historical Framework table](https://learn.microsoft.com/en-us/dotnet/framework/install/on-windows-and-server#windows-81-8-7-vista-xp)
lists Framework 4.8 for Windows 7/8.1, 4.6.1 for Windows 8, and 4.0.3 for XP SP3.
`SharpProof.Attributes` ships `net35`, `net40`, `net45`, `netstandard2.0`, and
trim/NativeAOT-compatible `net8.0` (`IsTrimmable`, `IsAotCompatible`) assemblies with
zero external runtime dependencies. For `netstandard2.0`, NuGet compatibility starts
at Framework 4.6.1, and Microsoft recommends Framework 4.7.2 or later; see the
[Standard compatibility table](https://learn.microsoft.com/en-us/dotnet/standard/net-standard).
Building against 4.6.1 is tested here; successful execution on an original 4.6.1
installation still needs its own qualification.

## Visual Studio and project formats

Command-line verification uses `dotnet build` from a supported SDK, or supported
Windows MSBuild.exe (or Mono MSBuild 17.11+) with the out-of-process task bridge or
.NET task-host bridge. A project's older application target does not require an older
SDK. Visual Studio builds and editor diagnostics also depend on the Visual Studio
MSBuild and embedded Roslyn versions. The portable analyzer needs Roslyn 4.11 or
newer (.NET SDK 8.0.400+); the verifier ships multi-targeted `tools/net6`,
`tools/net8`, and `tools/net10` tasks plus a `tools/net472` out-of-process bridge.
See Microsoft's
[SDK/MSBuild/Visual Studio versioning policy](https://learn.microsoft.com/en-us/dotnet/core/porting/versioning-sdk-msbuild-vs).

| IDE / project | Current boundary |
| --- | --- |
| Modern SDK-style C# project, built with `dotnet build` | Target matrix above; one main-package reference |
| Visual Studio 2026 / Windows x64 MSBuild 18+ | Implemented .NET 10 out-of-process `TaskHostFactory` path for SDK-style projects; actual MSBuild.exe qualification remains separate from current CI |
| Visual Studio 2022 17.11+ / Full MSBuild 17.11–17.x / Mono MSBuild 17.11+ | Implemented `tools/net472` out-of-process task bridge (resolving 64-bit `dotnet` under WOW64, with bundled worker fallback); actual MSBuild.exe / Mono qualification remains separate from current CI |
| Visual Studio 2019 and older | Use the out-of-process Roslyn 4.14 collector (`SharpProofOutOfProcessCollector=true`) or zero-invasion `dotnet sharpproof verify`; in-process IDE analyzer host is unqualified |
| Classic non-SDK project or `packages.config` | Delegated through the `tools/net472` bridge on MSBuild 17.11+; not covered by the single-reference SDK-style CI smoke matrix |

Full-framework Windows MSBuild 18+ launches the verifier tasks through
`UsingTask` declarations with `Runtime="NET"` and `TaskHostFactory`, while the
`dotnet` CLI retains its Core MSBuild execution path. The package requires a
compatible .NET 10 SDK/runtime on that machine and rejects older full-framework
MSBuild for default strict verification. The SDK MSBuild apphost and loaded runtime
must belong to the same .NET installation; custom split SDK/runtime layouts are
rejected. This uses Microsoft's out-of-process
[.NET task host for VS 2026](https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-10/sdk#use-net-msbuild-tasks-with-net-framework-msbuild).

The package layout and host-selection tests exercise the task registrations,
version gates and .NET-installation identity checks. They do not run a real
Visual Studio MSBuild.exe host. The current release workflow has no MSBuild 17.14
advisory-only job, no MSBuild 18+ full-verifier job, and no full-framework ARM64
qualification job. Its native Windows smoke uses `dotnet build` on the hosted
runner's architecture.

To qualify those full-framework routes, run actual MSBuild.exe against the exact
packages: require the single-reference proof and broken-contract failure, pack a
library, execute its downstream net48 application on the intended CLR, and test
clean, incremental and cancellation behavior. Retain the SDK/MSBuild.exe version,
source SHA, architecture and complete result evidence. Native Core MSBuild results
cannot stand in for those full-framework host results.

Design-time builds do not run proofs. Command-line host qualification does not
establish interactive Visual Studio diagnostic discovery, code-fix menus, or typing latency.
Installing a newer command-line SDK does not replace an IDE's embedded compiler or
establish that its analyzer/code-fix loader works. Those interactive workflows have
not been manually qualified by this matrix.

## JetBrains Rider, VS Code, zero-invasion CLI, and pre-VS 2019 hosts

- **JetBrains Rider**: Install `SharpProof` as a normal `<PackageReference>`. Rider's bundled Roslyn analyzer host loads `SharpProof.Analyzer` and `SharpProof.CodeFixes` automatically for live diagnostics and quick fixes, and runs full verification on build.
- **VS Code (C# Dev Kit / OmniSharp)**: With C# Dev Kit (.NET SDK 8.0.400+), live diagnostics and code fixes work out of the box. Under legacy OmniSharp, live analyzers load if OmniSharp's Roslyn version is 4.11+; full proofs always run on `dotnet build`.
- **Zero-invasion legacy CLI verification**: Run `dotnet sharpproof verify --project Legacy.csproj` to verify a project without modifying its `.csproj` or `Directory.Build.props` (temporary props injection is cleaned up automatically).
- **Pre-VS 2019, .NET 6/7 SDK, Mono `mcs`, and locked-down build servers**: Set `-p:SharpProofOutOfProcessCollector=true` (or invoke `dotnet sharpproof collect @collect.rsp`) to run the out-of-process modern Roslyn 4.14 collector while keeping full Z3 4.12.2 proofs.
- **Zero-dependency bundled worker fallback**: Build a compressed single-file self-contained worker with `eng/scripts/Publish-BundledWorker.ps1 -RuntimeIdentifier <rid>` and place it under `tools/standalone/<rid>/` (or set `SHARPPROOF_BUNDLED_WORKER_PATH`). Classic Full/Mono MSBuild automatically falls back to it when no host `dotnet` runtime is installed.

## VB.NET and mixed-language solutions

SharpProof's Roslyn analyzers (`[DiagnosticAnalyzer(LanguageNames.CSharp)]`) and SMT
verifier analyze **C# (`.csproj`) projects only**. The verifier MSBuild targets guard
activation with `('$(Language)' == '' OR '$(Language)' == 'C#')`, and the analyzer
advisory boundary returns `NotApplicable` for Visual Basic compilations (verified by
`AnalyzerCoreAdvisoryLanguageBoundaryTests` and
`CrossPlatformConsumerCompatibilityTests`).

This gives mixed C# + VB.NET solutions a clean interop story:

- **Consuming verified C# libraries from VB.NET:** Put formal contracts and proofs in
  your C# library project (using `SharpProof.Attributes` normally and
  `SharpProof.Verifier` with `PrivateAssets="all"` when packing for downstream
  consumers). VB.NET projects reference that C# library normally without downloading
  or copying native Z3 payloads into runtime output.
- **Referencing `SharpProof.Attributes` or `SharpProof` from `.vbproj`:** A VB.NET
  project targeting `.NET Framework 3.5–4.8.1`, `.NET Standard 2.0`, or `.NET 8+` can
  reference `SharpProof.Attributes` (or even inherit `SharpProof` from a shared
  `Directory.Build.props`) and compile cleanly without build-target conflicts.
- **Keep runtime validation in VB.NET callers:** Because SharpProof does not verify
  VB.NET method bodies or VB.NET call sites, enforce input checks at runtime in VB.NET
  before calling verified C# methods.

```xml
<!-- Verified C# library (CoreMath.csproj) -->
<ItemGroup>
  <PackageReference Include="SharpProof.Attributes" Version="1.0.0-preview.2" />
  <PackageReference Include="SharpProof.Verifier" Version="1.0.0-preview.2" PrivateAssets="all" />
</ItemGroup>
```

```vbnet
' VB.NET consumer (App.vbproj referencing CoreMath.csproj)
Imports System
Imports SharpProof.Attributes

Public Module LedgerClient
    Public Function NextEntry(current As Long) As Long
        ArgumentOutOfRangeException.ThrowIfNegative(current)
        ArgumentOutOfRangeException.ThrowIfEqual(current, Long.MaxValue)
        Return Calculator.Increment(current)
    End Function

    <EnforcePure>
    Public Function SafeIndex(low As Integer, high As Integer) As Integer
        If low < 0 OrElse low > high Then
            Throw New ArgumentOutOfRangeException(NameOf(low))
        End If
        Return Search.Midpoint(low, high)
    End Function
End Module
```

## Work required to extend the boundary

1. Complete the exact-artifact MSBuild.exe qualification above and qualify additional
   build-host versions explicitly before extending support. Cover cancellation,
   incremental builds, errors, and publication integrity in the relevant workflows;
   a passing proof alone does not establish every MSBuild integration behavior.
2. For older editors, provide a compatible analyzer/generator build or a separate
   compiler service. Test diagnostic discovery and code fixes inside those IDEs;
   command-line tests cannot establish that behavior.
3. For XP-era application targets, add an API assembly for the older framework,
   compatible NuGet asset/dependency groups, reference packs, and runtime tests.
   That would support targeting old applications from modern hosts; running the
   verifier on XP additionally requires porting its runtime and native dependencies.
4. For old Windows deployment guarantees, use versioned Windows VMs with the exact
   CLR/update/architecture combinations. Run a downstream application, validate its
   complete dependency closure, and retain OS/runtime provenance. A current Windows
   runner, Linux cross-compilation, or a mocked OS version is insufficient.

Unsupported hosts must fail visibly. Compatibility work must preserve strict proof,
replay, completeness, integrity, and negative controls; falling back to an
unverified build does not satisfy the default one-package contract.
