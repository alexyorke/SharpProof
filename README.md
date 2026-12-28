# SharpProof

[![CI](https://github.com/alexyorke/SharpProof/actions/workflows/ci.yml/badge.svg?branch=master)](https://github.com/alexyorke/SharpProof/actions/workflows/ci.yml)

SharpProof checks C# contracts at build time. An SMT solver proves them, or shows you inputs that break them.

This method looks fine:

```csharp
using SharpProof.Attributes;

public static class Search
{
    public static int Midpoint(int low, int high)
    {
        Contract.Requires(0 <= low && low <= high);
        Contract.Ensures(Contract.Result<int>() >= low && Contract.Result<int>() <= high);
        return (low + high) / 2;
    }
}
```

`dotnet build` fails, with the inputs that overflow `low + high` (help link and claim ID trimmed):

```text
Search.cs(8,9): error SP0051: Refuted postcondition of Search.Midpoint. Counterexample: low = 180530723, high = 2034323932.
```

Change the body to `low + (high - low) / 2` and the build succeeds, with the claim reported as `Proven`.

**[See the showcase](docs/showcase.md):** 23 claims about loops, purity, allocations, call preconditions and a checkout total that can go negative.

**Status:** early preview. Version `1.0.0-preview.2` is not on nuget.org yet, so [pack this checkout](#try-it-today) to try it. `Unknown` is a normal answer outside the supported C# subset; see [coverage and limits](docs/coverage-and-limits.md).

SharpProof is developed against a [pinned corpus of 500 Linux-buildable C# repositories](tests/oss-corpus/README.md); see the latest [audit status](docs/audit-status.md).

## Is it for you?

It fits if you want to:

- prove that specific methods keep their arithmetic, range and null contracts;
- stop a build when a method stops being pure, starts allocating or lets a new exception escape;
- adopt proofs one project at a time, starting with diagnostics only.

It does not:

- prove arbitrary C#: loops, calls, exceptions and heap operations have modeled cases and conservative limits;
- prove that a method terminates;
- check contracts at run time, so keep your normal input validation.

## Try it today

You need Git and Docker with Linux containers (plus Windows PowerShell 5.1+/PowerShell 7 on Windows, or Bash on Linux/macOS). From a clean checkout on Windows:

```text
.\ci.ps1 pack -Configuration Release
```

Or on Linux/macOS (and Git Bash):

```text
./ci.sh image
./ci.sh tooling pack -Configuration Release
```

You can also run the container directly with `docker compose build tooling` followed by `pwsh -File eng/scripts/Invoke-SharpProof.ps1 pack -Configuration Release`. Add `artifacts/container-packages` to your project's NuGet sources, then follow the [quick start](#quick-start). [Getting started](docs/getting-started.md) has the details.

## What it checks

- **Postconditions:** `Contract.Ensures`, and return attributes such as `NonNull`, `Positive` and `InRange`.
- **Call preconditions:** every modeled call must satisfy the callee's `Contract.Requires` and parameter attributes, including preconditions exported across project references in the same build.
- **Automatic BCL guard recognition:** core .NET guard helpers (`ArgumentNullException.ThrowIfNull`, `ArgumentOutOfRangeException.ThrowIf*`, `ArgumentException.ThrowIfNullOrEmpty` / `ThrowIfNullOrWhiteSpace`, and `ObjectDisposedException.ThrowIf`) are modeled automatically with exact normal-path invariants and faithful throw-path effects and exception types.
- **Purity and effects:** a method declared pure, or with a stated set of effects, does nothing else.
- **Allocations:** a method declared allocation-free does not allocate.
- **Exceptions:** a method throws only what its contract allows.
- **Capabilities:** code uses only the capabilities it declares, such as file or network access.
- **Resource bounds:** declared upper bounds on loop iterations and array allocation.
- **Expanded C# lowering:** exact and sound opaque lowering across modern C# constructs, including method-group delegates, lambdas and anonymous functions, benign and source type initializers, own-type and explicit static-constructor (`cctor`) static fields, source property accessors, source struct instance calls, `StringBuilder` interpolation handlers, implicit indexers, struct unboxing, array-to-span conversions, LINQ query expressions (`TranslatedQuery`), switch patterns, string casts, interpolated strings, call-argument reference arrays, and sound opaque fallback for complex source object construction.

Each claim ends as `Proven`, `Refuted` (with a replayable violation and C#-literal counterexample formatting) or `Unknown` (with a reason). Code SharpProof cannot prove is reported as incomplete, never as proven. See the [public API](docs/public-api.md) for the contract surface, [coverage and limits](docs/coverage-and-limits.md) for the modeled C# subset, and [verification evidence](docs/verification-results.md) for how to read a run.

## Developer experience and production readiness

- **IDE code fixes, refactorings, and readable counterexamples:** `SharpProof.CodeFixes` propagates callee parameter preconditions (`[NonNull]`, `[Positive]`, `[InRange]`) to the caller on `SP0027`/`SP0051`, mirrors runtime `ThrowIf*` and `if (...) throw` guards into `Contract.Requires(...)`, moves misplaced clauses to the prologue, fixes `Contract.Result<T>()` types, and scaffolds contract prologues and `[ContractFor]` companions. Refuted counterexamples format strings, characters, and special floating-point values as readable C# literals.
- **SARIF 2.1.0 export, baseline ratchet, and zero-invasion CLI:** `SharpProof.Tool` runs zero-invasion verification (`dotnet sharpproof verify --project ...`), exports SARIF 2.1.0 (`--sarif`) for GitHub Code Scanning and Azure DevOps, ratchets brownfield `Unknown` obligations (`--write-baseline` / `--baseline`, `dotnet sharpproof baseline`), compares runs, and exports refuted postconditions as NUnit, xUnit, or MSTest regression tests.
- **13 standard .NET SDK / Visual Studio locales and globalization invariance:** analyzer diagnostics, MSBuild messages, code fixes, and CLI help ship localized resources for `cs`, `de`, `es`, `fr`, `it`, `ja`, `ko`, `pl`, `pt-BR`, `ru`, `tr`, `zh-Hans`, and `zh-Hant` alongside neutral English (`en`), with culture- and Unicode-path-invariant analysis (tested under `tr-TR`, `de-DE`, `ar-SA`, and `th-TH`).
- **Trim/NativeAOT attributes and compressed multi-RID packaging:** `SharpProof.Attributes` targets `net35`, `net40`, `net45`, `netstandard2.0`, and trim/NativeAOT-compatible `net8.0` (`IsTrimmable`, `IsAotCompatible`) with zero dependencies. `SharpProof.Verifier` packages Brotli-compressed Z3 4.12.2 payloads across all 11 RIDs with on-demand, SHA-256-verified decompression and enterprise allowlist staging (`SHARPPROOF_NATIVE_CACHE_DIR` / `<SharpProofNativeCacheDir>`).

## Requirements

- **Build machine:** .NET SDK 8.0.400 or newer (including .NET 8 LTS, .NET 9, and .NET 10+) for Core MSBuild full verification, or Visual Studio 2022 17.11+ / Visual Studio 2026 (`MSBuild.exe` 17.11+) / Mono MSBuild 17.11+. The application itself can target an older framework (`.NET Framework 3.5+`, `.NET Standard 2.0+`, `.NET Core 2.0+`, `.NET 5+`).
- **Operating system (11 packaged RIDs):** Windows (x64, ARM64, x86), macOS (ARM64, x64), Linux (`glibc` 2.17+ and Alpine/`musl`, x64 and ARM64), and FreeBSD 14+ (x64, ARM64).
- **Windows paths and enterprise hosts:** the project must be on a fixed local NTFS or `ReFS` (Windows Dev Drive) volume. Under `AppLocker`, `WDAC`, or `noexec` `/tmp`, point `SHARPPROOF_NATIVE_CACHE_DIR` or `<SharpProofNativeCacheDir>` at an allowlisted local directory.

The [support matrix](docs/preview-support.md) has the details. To try the repository with zero local setup, open [.devcontainer/devcontainer.json](.devcontainer/devcontainer.json) in VS Code Dev Containers or GitHub Codespaces.

## Quick start

```xml
<ItemGroup>
  <PackageReference Include="SharpProof" Version="1.0.0-preview.2" />
</ItemGroup>
```

That one reference is the whole setup for applications: it restores the contract API, the analyzers, the verifier and the pinned solver. For reusable NuGet libraries that should expose only the zero-dependency contract attributes to downstream consumers, reference `SharpProof.Attributes` normally and `SharpProof.Verifier` with `PrivateAssets="all"`; see [library authors](docs/getting-started.md#library-authors-keep-verifier-assets-private).

Verification is strict by default. The build fails when a selected claim is refuted, when it cannot be proven, or when it depends on a declared assumption. The one exception is a call-precondition check that only runs out of time: it is reported as an unchecked call and does not fail the build. To adopt gradually, start with analyzer diagnostics only and no proofs:

```xml
<PropertyGroup>
  <SharpProofProfile>advisory</SharpProofProfile>
  <SharpProofVerify>false</SharpProofVerify>
</PropertyGroup>
```

`dotnet new sharpproof` generates a starter project with either setup, and `dotnet sharpproof verify --project MyLibrary.csproj --sarif sharpproof.sarif --baseline sharpproof-baseline.json` runs zero-invasion verification with SARIF 2.1.0 export and a brownfield baseline ratchet; see the [developer tools guide](docs/developer-experience.md#install-and-start) and [incremental adoption](docs/adoption.md#sarif-210-export-and-baseline-ratchet).

## A minimal contract

```csharp
using SharpProof.Attributes;

public static class Calculator
{
    public static long Increment(long value)
    {
        Contract.Requires(value >= 0 && value < long.MaxValue);
        Contract.Ensures(Contract.Result<long>() == Contract.Old(value) + 1);
        return checked(value + 1);
    }
}
```

Contract clauses belong in a contiguous method prologue. They express static conditions and are normally removed by the C# compiler. Do not define `SHARPPROOF_CONTRACTS`: SharpProof has no runtime contract-checking mode.

Standard .NET BCL guard calls (`ArgumentNullException.ThrowIfNull`, `ArgumentOutOfRangeException.ThrowIf*`, `ArgumentException.ThrowIfNullOrEmpty` / `ThrowIfNullOrWhiteSpace`, and `ObjectDisposedException.ThrowIf`) are recognized automatically inside C# bodies so postconditions can rely on the established invariants without duplicating them.

Start with [your first proof](docs/getting-started.md#your-first-proof). For an existing repository, follow [incremental adoption](docs/adoption.md).

## Using verified libraries from VB.NET

In mixed C# and VB.NET solutions, a VB.NET project can safely consume SharpProof-verified C# libraries (such as `Calculator.Increment` and `Search.Midpoint` above) and reference `SharpProof.Attributes` (`net35`–`netstandard2.0`, `net8.0`) without build-target conflicts or native solver binaries leaking into runtime output:

```vbnet
Imports System
Imports SharpProof.Attributes

Public Module OrderSlots
    Public Function NextSlot(current As Long) As Long
        ' Keep normal runtime checks at VB.NET entry points:
        ' SharpProof analyzes C# bodies, not VB.NET callers.
        ArgumentOutOfRangeException.ThrowIfNegative(current)
        ArgumentOutOfRangeException.ThrowIfEqual(current, Long.MaxValue)

        ' Calls the SharpProof-verified C# library safely.
        Return Calculator.Increment(current)
    End Function

    <EnforcePure>
    Public Function SafeMidpoint(low As Integer, high As Integer) As Integer
        If low < 0 OrElse low > high Then
            Throw New ArgumentOutOfRangeException(NameOf(low))
        End If

        Return Search.Midpoint(low, high)
    End Function
End Module
```

> **Language boundary:** SharpProof's Roslyn analyzers (`LanguageNames.CSharp`) and SMT verifier analyze **C# (`.csproj`) projects only**. VB.NET (`.vbproj`) projects can safely reference `SharpProof.Attributes` (or `SharpProof` directly) and consume verified C# libraries without breaking builds, while runtime input validation remains your responsibility at VB.NET boundaries. See [VB.NET consumers and mixed solutions](docs/getting-started.md#vbnet-consumers-and-mixed-solutions) and [legacy compatibility](docs/legacy-compatibility.md#vbnet-and-mixed-language-solutions).

## Understanding results

- Read claim outcomes, reasons, assumptions, and vacuity in worker records. Diagnostic silence alone does not prove anything.
- Compare portable diagnostics with [diagnostic examples](docs/diagnostic-examples.md). Analyzer and worker results have different scopes.
- Inspect [typed Unknown reasons](docs/unknown-reasons.md) before adjusting a budget or changing a contract.
- Review trusted boundaries and API specifications as assumptions. Suppression affects reporting, not evidence.
- Loops, calls, exceptions, and heap operations have modeled cases and conservative limits; language admission does not guarantee a proof.

## Documentation

The [documentation index](docs/README.md) links every guide, including [comparison with other tools](docs/comparison.md), [stability policy](docs/stability-policy.md), [configuration](docs/configuration.md), [developer tools](docs/developer-experience.md), [packages](docs/getting-started.md#packages) and [older frameworks, Windows and Visual Studio](docs/legacy-compatibility.md).

To work on SharpProof itself, read [contributing](CONTRIBUTING.md) and [development workflows](docs/development-workflows.md). Participation is covered by the [code of conduct](CODE_OF_CONDUCT.md). Report vulnerabilities through the [security policy](SECURITY.md).
