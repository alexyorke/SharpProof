# Getting started

Run `dotnet add package SharpProof --version 1.0.0-preview.2` in an SDK-style C# project, then build. The package brings the contract API and analyzer transitively and enables strict verification automatically; no SharpProof properties or separate Attributes/analyzer references are required. `SharpProof.Verifier` remains a compatibility entrypoint.

The
[workspace template](developer-experience.md#install-and-start) supplies the matching
tool manifest and feed configuration.

Full verification under Core MSBuild requires .NET SDK 8.0.400+ (Roslyn 4.11+, selecting `tools/net8` on .NET 8 LTS / .NET 9 SDK and `tools/net10` on .NET 10+ SDK) and a host/filesystem in the [support matrix](preview-support.md). Visual Studio 2026 / MSBuild 18+ task-host verification requires .NET SDK 10.0.100+. Application target frameworks are separate from the compiler/worker host. Repository build/test/pack commands always run in the canonical Linux amd64 container.

Targeting an older application framework does not require running the verifier on an old OS or SDK. [Legacy compatibility](legacy-compatibility.md) covers SDK-style Framework 4.6.1+, Standard/Core and modern .NET targets, the Windows MSBuild 18+ task-host path, and the limits of Visual Studio and old-Windows qualification.

## Packages

| Package | Purpose |
| --- | --- |
| `SharpProof.Attributes` | Application contract API and IntelliSense XML; targets net35, net40, net45, netstandard2.0, and trim/AOT-compatible net8.0 |
| `SharpProof` | Standard complete entrypoint: automatically restores the API, analyzer, build tasks, worker and pinned native solver |
| `SharpProof.Verifier` | Compatibility entrypoint and implementation payload for analysis and verification |

For setup diagnostics, run `dotnet sharpproof doctor --project path/to/Consumer.csproj --format json` with the optional [SharpProof.Tool](../src/SharpProof.Tool/README.md); it evaluates a trusted project without restore/build and identifies missing assets or configuration. A doctor pass does not execute a proof.

## First use in three steps

1. Get the packages. Until `1.0.0-preview.2` is on nuget.org, see [obtaining packages](#obtain-this-checkouts-packages).
2. Add this single reference to your project, or use the [`sharpproof` project template](developer-experience.md#install-and-start):

   ```xml
   <ItemGroup>
     <PackageReference Include="SharpProof" Version="1.0.0-preview.2" />
   </ItemGroup>
   ```

3. Save this complete compilation unit as `Counter.cs`, then run `dotnet build -c Release` in your consumer directory:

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

The default is full verification with `strict`, `require-proven`, and assumption policy `error`. The build automatically selects the packaged worker and architecture-matched solver. For applications, keep the single standard reference without `PrivateAssets="all"` so the contract API's dependency propagates cleanly.

## Automatic BCL guard recognition

SharpProof models core .NET runtime guard helpers directly inside C# bodies:

- `ArgumentNullException.ThrowIfNull` (reference arguments)
- `ArgumentOutOfRangeException.ThrowIfZero`, `ThrowIfNegative`, `ThrowIfNegativeOrZero`, `ThrowIfLessThan`, `ThrowIfLessThanOrEqual`, `ThrowIfGreaterThan`, `ThrowIfGreaterThanOrEqual`, `ThrowIfEqual`, and `ThrowIfNotEqual`
- `ArgumentException.ThrowIfNullOrEmpty` and `ThrowIfNullOrWhiteSpace`
- `ObjectDisposedException.ThrowIf`

When a guard executes, SharpProof establishes its normal-path invariant automatically and models its exact exception type and allocation behavior on the throw path:

```csharp
using System;
using SharpProof.Attributes;

public static class GuardedMath
{
    public static int NonEmptyLength(string? text)
    {
        Contract.Ensures(Contract.Result<int>() > 0);
        ArgumentException.ThrowIfNullOrEmpty(text);
        return text.Length;
    }

    [DoesNotThrow, ZeroAllocations]
    public static int CheckedNonNegative(int value)
    {
        Contract.Requires(value >= 0);
        Contract.Ensures(Contract.Result<int>() >= 0);
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        return value;
    }
}
```

In `NonEmptyLength`, the postcondition proves directly from `ThrowIfNullOrEmpty` without duplicating `Contract.Requires`. In `CheckedNonNegative`, the entry precondition makes the throw path unreachable so `[DoesNotThrow]` and `[ZeroAllocations]` both prove. To also enforce a guard at static C# call sites, use the IDE refactoring **Mirror runtime guard as Contract.Requires** (`SharpProof.CodeFixes`), which adds `Contract.Requires(...)` while keeping the runtime guard.

## Library authors: keep verifier assets private

If you publish a reusable NuGet library and want downstream consumers to receive only the lightweight, zero-dependency `SharpProof.Attributes` package (without downloading `SharpProof.Verifier` or native solver payloads), reference the two packages directly with `PrivateAssets="all"` on the verifier:

```xml
<ItemGroup>
  <PackageReference Include="SharpProof.Attributes" Version="1.0.0-preview.2" />
  <PackageReference Include="SharpProof.Verifier" Version="1.0.0-preview.2" PrivateAssets="all" />
</ItemGroup>
```

Your library still runs full strict verification on build, while `dotnet pack` emits a package whose only SharpProof dependency is `SharpProof.Attributes`.

## VB.NET consumers and mixed solutions

SharpProof's Roslyn analyzers (`[DiagnosticAnalyzer(LanguageNames.CSharp)]`) and SMT verifier analyze **C# (`.csproj`) projects only**. In a mixed C# + VB.NET solution, VB.NET (`.vbproj`) projects can safely reference a SharpProof-verified C# library (or reference `SharpProof.Attributes` / `SharpProof` directly) without build-target errors or native solver binaries leaking into runtime output:

```vbnet
Imports System
Imports SharpProof.Attributes

Public Module BillingClient
    Public Function AdvanceCounter(current As Integer) As Integer
        ' Keep normal runtime checks at VB.NET boundaries:
        ' SharpProof verifies C# bodies, not VB.NET callers.
        ArgumentOutOfRangeException.ThrowIfNegative(current)
        ArgumentOutOfRangeException.ThrowIfEqual(current, Integer.MaxValue)

        ' Calls the SharpProof-verified C# library safely.
        Return Counter.Next(current)
    End Function
End Module
```

If you publish a verified C# library for VB.NET or F# consumers, use the [library-author split](#library-authors-keep-verifier-assets-private) above so downstream projects take only the zero-dependency `SharpProof.Attributes` package (`net35`, `net40`, `net45`, `netstandard2.0`, `net8.0`). See [VB.NET and mixed-language solutions](legacy-compatibility.md#vbnet-and-mixed-language-solutions) for details.

## Zero-install Dev Container

To evaluate or contribute without installing local toolchains, open this repository in VS Code Dev Containers or GitHub Codespaces using [.devcontainer/devcontainer.json](../.devcontainer/devcontainer.json), which launches the pinned Linux amd64 toolchain image automatically.

## Your first proof

Inspect the build summary and its published evidence paths. Require a completed run, the expected selected claim, `Proven`, no incomplete callable coverage, and reviewed assumptions/vacuity. A successful build with no selected claims does not establish a proof. [Reading results](verification-results.md) explains these checks.

Change the postcondition's `+ 1` to `+ 2` and rebuild: the incorrect claim must fail strict verification. Restore the correct claim and rebuild. Contracts describe static obligations; they do not insert runtime guards. Keep normal input validation where unverified callers can supply invalid values. Do not define `SHARPPROOF_CONTRACTS`.

`Requires` states the entry domain and caller obligation: a caller that violates it, or that strict verification cannot show satisfies it for a reason other than running out of time, fails the build. See [call preconditions](verification-results.md#call-preconditions). `Ensures` describes normal return; it does not prove termination. Put clauses in a contiguous method prologue. `Old` refers to entry state and `Result` to the normal return value.

## Obtain this checkout's packages

From a clean committed SharpProof checkout with Docker Compose v2 and Linux containers, run on Windows (PowerShell 5.1+ or PowerShell 7+):

```text
.\ci.ps1 pack -Configuration Release
```

Or on Linux/macOS (and Git Bash):

```text
./ci.sh image
./ci.sh tooling pack -Configuration Release
```

You can also invoke the underlying commands directly:

```text
docker compose build tooling
pwsh -File eng/scripts/Invoke-SharpProof.ps1 pack -Configuration Release
```

The host wrapper supplies read-only external Git metadata mounts for worktrees. Packed artifacts are exported under `artifacts/container-packages`. Configure your consumer's NuGet sources to include that local feed using a path visible inside its build environment. The standard SharpProof reference restores the exact-version `SharpProof -> SharpProof.Verifier -> SharpProof.Attributes` dependency graph automatically. [eng/Versions.props](../eng/Versions.props) owns the package version.

`pack` requires clean exact-commit source. For development validation with uncommitted changes, use `docker compose run --rm tooling samples -Configuration Release`; its harness builds an isolated feed and validates actual consumer diagnostics and proof records.

## Existing projects and advanced controls

Start with one project, review its selected obligations and results, then expand using [incremental adoption](adoption.md). The standard reference needs no activation properties. Settings in [configuration](configuration.md) are optional overrides for selection, diagnostics, policies, budgets, caching, and report paths. An unsupported host or unavailable worker is an actionable failure, not silent proof success.

Default evidence is published under `obj/<Configuration>/<TargetFramework>/SharpProof` as request, result and compiler manifest files. Finite repository task workspaces are disposable; use a persistent container workspace or retained artifacts when investigating intermediate evidence. Optional SARIF requires an explicit output setting.

## Portable-only alternative

For deliberate analysis without native proofs, opt out explicitly on the same single package:

```xml
<ItemGroup>
  <PackageReference Include="SharpProof" Version="1.0.0-preview.2" />
</ItemGroup>
<PropertyGroup>
  <SharpProofProfile>advisory</SharpProofProfile>
  <SharpProofVerify>false</SharpProofVerify>
</PropertyGroup>
```

This explicit portable-only configuration requires SDK 8.0.400+/Roslyn 4.11+ and does not run native proofs. The default configuration runs full verification under .NET SDK 8.0.400+ or Visual Studio 2022 17.11+/2026. `SharpProofProfile=off` disables analysis as well. The portable template (`dotnet new sharpproof --verification portable`) and [diagnostic tutorial](tutorials/02-diagnostics.md) demonstrate the advisory alternative, including the SP0027 precondition warning. Editor design-time feedback remains portable; normal builds run the verifier by default.

## Next steps

Use [Unknown reasons](unknown-reasons.md) to understand unsupported semantics or exhausted budgets before changing limits. `Assume` and trusted boundaries are assumptions, not fixes for a failing claim. Follow the [tutorial series](tutorials/README.md) for supported examples and [upgrades](upgrading.md) when changing versions.

The optional [developer tools](developer-experience.md) add packaged project templates, zero-invasion CLI verification (`dotnet sharpproof verify`), SARIF 2.1.0 export, brownfield baseline ratchets (`dotnet sharpproof baseline`), configuration checks, evidence comparison, NUnit/xUnit/MSTest regression export, and IDE code fixes and refactorings (localized across all 13 standard .NET SDK / Visual Studio locales alongside neutral English). The standard single-reference setup above remains sufficient for build verification.
