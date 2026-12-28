# Adopt SharpProof in an existing repository

Start with one small SDK-style C# library on a [qualified host](preview-support.md). Keep the existing target framework and warning policy. Add one `SharpProof` package reference as in [getting started](getting-started.md#first-use-in-three-steps); no SharpProof properties or separate package references are needed. Strict verification is the default. For applications, keep the standard reference without `PrivateAssets="all"` so the transitive application contract dependency propagates. For reusable NuGet libraries that should expose only `SharpProof.Attributes` downstream, reference `SharpProof.Attributes` normally and `SharpProof.Verifier` with `PrivateAssets="all"`. Mixed solutions with VB.NET (`.vbproj`) consumers build cleanly without extra settings; see [VB.NET and mixed-language solutions](legacy-compatibility.md#vbnet-and-mixed-language-solutions).

## Review the first project's results

Build the pilot project and inspect every selected obligation, including callable coverage, assumptions and vacuity. Unknown or incomplete selected verification fails the default strict gate; diagnose it rather than suppressing evidence. A clean build with no selected claims does not mean the library has been proven. Add only contracts justified by the application's real domain.

## Optional advisory rollout

If a large existing codebase needs a deliberate discovery phase, override `SharpProofProfile=advisory` and `SharpProofVerify=true` on the standard package to retain worker execution with advisory policy. This is an optional policy choice, not a prerequisite for installing SharpProof. To use compiler diagnostics without native verification, use the [portable-only alternative](getting-started.md#portable-only-alternative). Record the diagnostics produced by a clean build, including their locations and reasons. Review existing runtime checks: contracts do not replace input validation at runtime.

Apply configuration per compilation. A shared `Directory.Build.props` can opt a set of projects in, but do not accidentally analyze generated test assets or every project in a large solution before measuring feedback. [Configuration](configuration.md) explains supported global settings and severity overrides.

Fix actual invalid calls and malformed declarations first. Use the [diagnostic examples](diagnostic-examples.md) to distinguish conservative incomplete analysis from a replayed violation. If adopting gradually, track existing diagnostic debt with owners and review dates in your team's normal tracker. Suppression changes reporting; it cannot establish a proof or baseline Unknown into success.

## Select and review proof obligations

The standard package already runs the worker. If you deliberately chose advisory discovery, keep worker execution enabled and review selected claims, incomplete callable coverage, assumptions, trusted boundaries, vacuity, and reasons in every completed run. A Refuted result remains an error even under advisory policy; infrastructure failures remain failures.

Adding `Requires` to a method also creates obligations for its callers. Each body that calls it directly must establish the clause, including bodies with no contract of their own, and a method that forwards its input needs the same `Requires` or a guard. At calls into another assembly the callee's closed parameter attributes and companions in the calling project are checked. A verified project reference in the same build also exports its `Contract.Requires`, but a package's are not checked, so keep runtime validation at public API boundaries. See [call preconditions](verification-results.md#call-preconditions).

Start with small pure functions and simple postconditions. Existing BCL guard calls (`ArgumentNullException.ThrowIfNull`, `ArgumentOutOfRangeException.ThrowIf*`, `ArgumentException.ThrowIfNullOrEmpty`/`ThrowIfNullOrWhiteSpace`, `ObjectDisposedException.ThrowIf`) are recognized automatically for normal-path invariants and throw-path effects. When you also want callers checked statically, use the IDE code actions **Mirror runtime guard as Contract.Requires** and **Propagate callee precondition as Contract.Requires** (`SP0027`/`SP0051`). Add only preconditions that represent the application's real domain. Understand an Unknown before raising resource limits; unsupported semantics cannot be fixed with time. See [Unknown reasons](unknown-reasons.md) and [verification evidence](verification-results.md).

## Establish the CI gate

Keep the standard package's strict defaults in CI. If you opted into advisory discovery, remove those overrides once the selected pilot's obligations are understood; review the effective policy rather than leaving a hidden advisory override in a shared props file. Keep local and CI selection settings aligned. Save request/result/manifest together with source revision, package versions, SDK version, and optional SARIF. Evidence may contain source and paths; apply access control and retention appropriate to your repository.

Give each target framework and concurrent build an appropriate output set. Do not reuse stale reports as current evidence. Verify one deliberately incorrect contract fails the gate in a temporary branch, then restore the correct contract. Repeat that negative control when changing integration or policy.

Measure the same project's clean, no-op, and edited builds before and after adoption, including outcomes and selected coverage. Expand one project at a time. Strict policy should expose newly incomplete obligations rather than hiding them behind diagnostic baselines.

## Consumer CI recipe

Pin your compiler SDK, restore the single standard package reference with the repository's normal lock-file policy, then build the project in Release on a qualified host. Its exact-version dependencies restore automatically. Treat build failure as failure; archive evidence through your CI's restricted artifact mechanism. The SharpProof source repository's Compose tasks qualify SharpProof itself; an external application should use its own consumer build rather than assuming a source-repository sample task builds that application.

## SARIF 2.1.0 export and baseline ratchet

For brownfield repositories with existing `Unknown` obligations, `SharpProof.Tool` provides both SARIF 2.1.0 export (for GitHub Code Scanning and Azure DevOps) and a baseline ratchet workflow:

1. **Capture an initial baseline** once all `Refuted` contracts are fixed (refuted claims can never be recorded in a baseline):

   ```text
   dotnet sharpproof verify --project src/MyLibrary/MyLibrary.csproj --write-baseline sharpproof-baseline.json --sarif artifacts/sharpproof.sarif
   ```

   You can also snapshot or evaluate an already-built `result.json` without rebuilding:

   ```text
   dotnet sharpproof baseline --result obj/Release/net8.0/SharpProof/result.json --write sharpproof-baseline.json --sarif artifacts/sharpproof.sarif
   dotnet sharpproof baseline --result obj/Release/net8.0/SharpProof/result.json --check sharpproof-baseline.json
   ```

   To export SARIF 2.1.0 directly from any stored `result.json`, run `dotnet sharpproof explain --result obj/Release/net8.0/SharpProof/result.json --sarif artifacts/sharpproof.sarif`.

2. **Enforce the ratchet in pull requests:**

   ```text
   dotnet sharpproof verify --project src/MyLibrary/MyLibrary.csproj --baseline sharpproof-baseline.json --sarif artifacts/sharpproof.sarif
   ```

   The ratchet passes when every `Unknown` claim is already recorded in `sharpproof-baseline.json` and zero claims are `Refuted`. It exits with code `1` on any `Refuted` claim, any newly introduced `Unknown` claim, or any previously `Proven` claim that regresses to `Unknown`. Any legacy baseline entries that are now `Proven` are reported as `RESOLVED BASELINE` so you can tighten the baseline over time.

3. **GitHub Actions pull-request workflow (with SARIF upload):**

   ```yaml
   name: SharpProof Verification
   on:
     pull_request:
     push:
       branches: [main]

   permissions:
     contents: read
     security-events: write

   jobs:
     verify:
       runs-on: ubuntu-latest
       steps:
         - uses: actions/checkout@v4
         - uses: actions/setup-dotnet@v4
           with:
             dotnet-version: 10.0.x
         - run: dotnet tool restore
         - name: Verify contracts and enforce baseline ratchet
           run: >-
             dotnet sharpproof verify
             --project src/MyLibrary/MyLibrary.csproj
             --configuration Release
             --baseline sharpproof-baseline.json
             --sarif artifacts/sharpproof.sarif
         - name: Upload SARIF to GitHub Code Scanning
           if: always() && hashFiles('artifacts/sharpproof.sarif') != ''
           uses: github/codeql-action/upload-sarif@v3
           with:
             sarif_file: artifacts/sharpproof.sarif
   ```

For upgrades, preserve a known-good source revision and evidence, then follow [the upgrade checklist](upgrading.md). For a failure you cannot explain, use [support](support.md).
