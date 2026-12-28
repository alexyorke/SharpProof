# Documentation

These guides describe the current checkout. Source, protocol validators, and executable tests are the implementation authority. No guide promises support for all C# constructs.

For a first consumer, start with [getting started](getting-started.md) and the [tutorials](tutorials/README.md). To enable a CI proof gate, use [configuration](configuration.md), then [read its evidence](verification-results.md). To investigate support for a particular construct, use the [language reference](language-reference.md). To change SharpProof itself, follow the [development workflows](development-workflows.md).

## Use SharpProof

| Guide | Contents |
| --- | --- |
| [Showcase](showcase.md) | One file with 23 claims, one of them wrong, and the build output |
| [Comparison](comparison.md) | SharpProof compared with `NRT`, Roslyn analyzers, `Dafny`, Code Contracts, and fuzzing |
| [Getting started](getting-started.md) | Package references, library-author split, first contract, profiles, and verifier policies |
| [Stability policy](stability-policy.md) | `SPxxxx` diagnostic stability, `SharpProof.Attributes` compatibility, and schema versioning |
| [Project templates](developer-experience.md#install-and-start) | `dotnet new sharpproof` and `sharpproof-workspace`, verified or portable |
| [Developer tools](developer-experience.md) | Optional packaged templates, zero-invasion `verify`, SARIF 2.1.0 and baseline ratchet, project setup checks, evidence comparison, NUnit/xUnit/MSTest regression export, and IDE code fixes/refactorings |
| [Incremental adoption](adoption.md) | Existing repositories, library-author split, staged feedback, SARIF 2.1.0 export, baseline ratchet, CI proof gates, and performance comparison |
| [Upgrades](upgrading.md) | Compatibility surfaces, migration checks and rollback |
| [Build errors](build-errors.md) | `SPB` setup errors from the MSBuild targets and verifier exit codes |
| [Support](support.md) | Minimal reproductions, private reporting and redaction |
| [Optional diagnostic tool](../src/SharpProof.Tool/README.md) | Local-manifest installation, SDK discovery, project setup checks, and stored-evidence commands |
| [NuGet debugging](nuget-debugging.md) | Embedded tool symbols, same-build extraction, Source Link and package debugging |
| [Editor workflows](editor-workflows.md) | Portable feedback, safe code fixes, container tasks and managed debugging |
| [Progressive tutorials](tutorials/README.md) | Eight runnable lessons with captured diagnostics and proof results |
| [Configuration](configuration.md) | Consumer MSBuild properties, selection, IDE behavior, budgets, cache, and report paths |
| [Verification evidence](verification-results.md) | Find reports, join claims to selection, interpret proofs, replay, assumptions, vacuity, and cache records |
| [Public API](public-api.md) | Contract clauses, closed attributes, effect declarations, trust controls |
| [Language reference](language-reference.md) | Construct-by-construct model, support boundaries, and regression evidence |
| [Diagnostic examples](diagnostic-examples.md) | Portable analyzer diagnostics and worker reporting |
| [Static resource bounds](resource-bounds.md) | Opt-in proven loop counts, cumulative array allocations, and explicit Unknown results |
| [Coverage and limits](coverage-and-limits.md) | Modeled operations, conservative boundaries, regression coverage |
| [Unknown reasons](unknown-reasons.md) | Typed abstentions and infrastructure failures |
| [Analysis limits](analysis-limits.md) | Current defaults and bounded execution |
| [Preview support](preview-support.md) | Container, filesystem, and threat-model boundary |
| [Legacy compatibility](legacy-compatibility.md) | Older application frameworks, Windows full-framework MSBuild, Visual Studio qualification limits, and VB.NET mixed-language solutions |
| [Samples](../src/samples/README.md) | Executable package-consumer examples |

## Understand the implementation

| Reference | Contents |
| --- | --- |
| [Semantics](../SEMANTICS.md) | Meaning of outcomes, contracts, effects, assumptions, and replay |
| [Architecture](architecture.md) | Compiler, IR, solver, worker, and build boundaries |
| [Analyzer audit](analyzer-audit.md) | OSS corpus audit: where the analyzer abstains, what it costs, and the prioritized gap backlog |
| [Audit status](audit-status.md) | The current OSS audit completion and what remains, generated from the latest audit; the loop for improving it |
| [SMT lifecycle](smt-lifecycle.md) | Native solver ownership, budgets, cancellation, replay |
| [Default API catalog](api-spec-catalog.md) | Hand-maintained projection of the checked-in catalog |
| [Release constants](release-constants.md) | Version ownership and compatibility changes |
| [Native SMT packaging](native-smt-packaging.md) | Brotli-compressed 11-RID Z3 payloads, on-demand SHA-256 cache, enterprise staging, and package graph |
| [Native Windows verifier](windows-native-verifier.md) | Run Windows x64/ARM64 proofs, static runtime payloads, supported paths, and CI |
| [Native macOS verifier](macos-native-verifier.md) | Run macOS ARM64/x64 proofs, packaged Z3 payloads, and qualification |
| [Task runtime premises](resource-task-runtime-premises.md) | Declared runtime assumptions behind conditional task allocation bounds |

## Develop and qualify

- [Development workflows](development-workflows.md): choose targeted, PR, coverage, corpus, packaging, and qualification workflows.
- [Container development](container-development.md): all commands and workspace modes.
- [Repository layout](repository-layout.md): directory roles, Arcade conventions, and output paths.
- [Design notes](design/configuration-ownership.md): configuration ownership and the historical [emitted fault sites design](design/resource-emitted-fault-sites.md).
- [Contributing](../CONTRIBUTING.md) and [agent notes](../AGENTS.md): development rules.
- [Corpus gate](../tests/SharpProof.Gates/README.md) and [source provenance](../tests/SharpProof.Gates/Corpus/README.md): canonical snapshots and support ratchets.
- [Golden tests](../tests/golden/README.md): stage fixtures and explicit expectation updates.
- [Release process](../eng/release/README.md): tag checks, consumer matrix, and publication.
- [Security policy](../SECURITY.md): private reporting and scope.

The analyzer's [unshipped](../src/SharpProof.Analyzer/AnalyzerReleases.Unshipped.md) and [shipped](../src/SharpProof.Analyzer/AnalyzerReleases.Shipped.md) rule tables are tooling metadata. They are not publication evidence.

## Documentation validation

`src/SharpProof.Analyzer.Tests/DocumentationSnippetTests.cs` compiles every C# fence in the root README, this directory recursively, and the samples README. `src/SharpProof.Attributes.Tests/PublicApiDocumentationTests.cs` validates the packaged XML documentation member set. `tooling docs` checks tracked local Markdown targets and heading anchors; `pr-gates` includes this check. External links and authored behavioral claims still need review against their supporting sources.
