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

SharpProof is developed against a pinned corpus of 100 popular C# repositories; see the [audit status](docs/audit-status.md).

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

You need Git, PowerShell 7 and Docker with Linux containers. From a clean checkout:

```text
docker compose build tooling
pwsh -File eng/scripts/Invoke-SharpProof.ps1 pack -Configuration Release
```

Add `artifacts/container-packages` to your project's NuGet sources, then follow the [quick start](#quick-start). [Getting started](docs/getting-started.md) has the details.

## What it checks

- **Postconditions:** `Contract.Ensures`, and return attributes such as `NonNull`, `Positive` and `InRange`.
- **Call preconditions:** every call must satisfy the callee's `Contract.Requires` and parameter attributes.
- **Purity and effects:** a method declared pure, or with a stated set of effects, does nothing else.
- **Allocations:** a method declared allocation-free does not allocate.
- **Exceptions:** a method throws only what its contract allows.
- **Capabilities:** code uses only the capabilities it declares, such as file or network access.
- **Resource bounds:** declared upper bounds on loop iterations and array allocation.

Each claim ends as `Proven`, `Refuted` (with a replayable violation) or `Unknown` (with a reason). Code SharpProof cannot prove is reported as incomplete, never as proven. See the [public API](docs/public-api.md) for the contract surface and [verification evidence](docs/verification-results.md) for how to read a run.

## Requirements

- **Build machine:** .NET SDK 8.0.400 or newer (including .NET 8 LTS, .NET 9, and .NET 10+) for Core MSBuild full verification, or Visual Studio 2022 17.11+ / Visual Studio 2026 (`MSBuild.exe` 17.11+). The application itself can target an older framework (`.NET Framework 3.5+`, `.NET Standard 2.0+`, `.NET Core 2.0+`, `.NET 5+`).
- **Operating system:** Windows, macOS, Linux (`glibc` 2.17+ and Alpine/`musl`), or FreeBSD 14+, on x64 or ARM64 (plus Windows x86).
- **Windows paths:** the project must be on a fixed local NTFS or `ReFS` (Windows Dev Drive) volume.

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

`dotnet new sharpproof` generates a starter project with either setup; see the [developer tools guide](docs/developer-experience.md#install-and-start).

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

Start with [your first proof](docs/getting-started.md#your-first-proof). For an existing repository, follow [incremental adoption](docs/adoption.md).

## Understanding results

- Read claim outcomes, reasons, assumptions, and vacuity in worker records. Diagnostic silence alone does not prove anything.
- Compare portable diagnostics with [diagnostic examples](docs/diagnostic-examples.md). Analyzer and worker results have different scopes.
- Inspect [typed Unknown reasons](docs/unknown-reasons.md) before adjusting a budget or changing a contract.
- Review trusted boundaries and API specifications as assumptions. Suppression affects reporting, not evidence.
- Loops, calls, exceptions, and heap operations have modeled cases and conservative limits; language admission does not guarantee a proof.

## Documentation

The [documentation index](docs/README.md) links every guide, including [comparison with other tools](docs/comparison.md), [stability policy](docs/stability-policy.md), [configuration](docs/configuration.md), [developer tools](docs/developer-experience.md), [packages](docs/getting-started.md#packages) and [older frameworks, Windows and Visual Studio](docs/legacy-compatibility.md).

To work on SharpProof itself, read [contributing](CONTRIBUTING.md) and [development workflows](docs/development-workflows.md). Participation is covered by the [code of conduct](CODE_OF_CONDUCT.md). Report vulnerabilities through the [security policy](SECURITY.md).
