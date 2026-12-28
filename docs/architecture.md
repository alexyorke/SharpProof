# Architecture

SharpProof has a portable compiler analysis surface and a native build-verification surface. Both use compiler-bound contract identities; only the worker loads native Z3.

## Components and ownership

| Component | Responsibility |
| --- | --- |
| `SharpProof.Attributes` | Public contract types, intrinsics, flags, trust/reporting controls |
| `SharpProof.Specs` | Reviewed API catalog and resolved specification evidence |
| `SharpProof.Frontend` | Roslyn expression/program lowering to typed IR |
| `SharpProof.Ir` | Owned types, values, instructions, blocks, source provenance, evaluation |
| `SharpProof.Dataflow` | Abstract domains and forward dataflow used by the analyzer's advisory interpreter and by effect summaries |
| `SharpProof.Compiler.Semantics` | Shared compilation-bound configuration validation, callable discovery, effect declarations, and Total body lowering |
| `SharpProof.Analyzer` | Portable diagnostics, activation, advisory analysis |
| `SharpProof.CodeFixes` / `SharpProof.EditorSuggestions` | Optional editor code fixes and companion scaffolding suggestions |
| `SharpProof.CompilerCollector` | Final-compilation manifest discovery and closed artifact production |
| `SharpProof.CompilerArtifact` | Versioned compiler evidence, codecs, validation |
| `SharpProof.Worker.Protocol` | Request/response models, budgets, manifests, tuple/accountability checks |
| `SharpProof.Smt` | Native solver abstraction, typed encoding and result evidence |
| `SharpProof.Worker` | Artifact preparation, native claims, VC checks, replay, response cache |
| `SharpProof.Host` | Container/native loading and host infrastructure |
| `SharpProof.BuildTasks` | MSBuild integration and verifier orchestration |
| `SharpProof.Package` | Metadata-only standard package facade with exact verifier dependency |
| `SharpProof.Verifier` | Analyzer/collector, MSBuild integration, managed worker and native solver package assets |
| `SharpProof.Tool` | Optional separately packaged doctor and stored-evidence explanation commands |
| `SharpProof.Templates` | `dotnet new sharpproof` and `sharpproof-workspace` project templates |

The solution lists production and test projects in [SharpProof.slnx](../SharpProof.slnx). Package identity and implementation assembly visibility do not make these internal components supported consumer APIs.

The analyzer and compiler collector both depend on `SharpProof.Compiler.Semantics`. The collector does not load analyzer policy or advisory execution. Semantic claim declarations contain no diagnostic descriptors; the analyzer projects them into diagnostics and the collector projects them into artifact evidence.

The worker consumes compiler-neutral artifact and verification libraries. It does not reference or compile source owned by the compiler-facing projects. Shared guards, hashing helpers, and framework polyfills live under `src/Shared`; linked IR identifier aliases remain owned by `SharpProof.Ir`. Compiled assembly tests check the collector runtime closure.

## Compiler boundary

The collector operates on the compiler's final compilation, including generator output. Selection creates callable and claim identities before verification. The artifact includes compiler-bound contract evidence, typed programs, source positions, resolved calls/specifications, and runtime type evidence needed by verification and replay.

The worker consumes this closed artifact rather than reparsing a guessed source project with a potentially different compilation. It validates schema, content hash, manifest alignment, and evidence before constructing obligations. Unknown bodies stay visible in callable coverage and claim results.

The build integration also checks that the artifact belongs to the current compiler capture. The collector publishes a completion token after writing the artifact, while MSBuild validates the matching invocation before verification. A stable capture-request path avoids adding a new incremental compiler input for every build. Request, compiler manifest, and response publication then bind the same invocation; reusing an unrelated result file cannot satisfy that check. See [collector publication](../src/SharpProof.CompilerCollector/FinalCompilationCollector.cs), [verifier targets](../src/SharpProof.Verifier/build/SharpProof.Verifier.targets), and [capture/cache regression tests](../src/SharpProof.Worker.Tests/ActualCompilerCaptureCacheTests.cs).

The public contract assembly is checked by exact supported identity and payload evidence. Attributes is fully strong-named with a deliberately public, stable open-source identity key; that provides Framework reference compatibility, not publisher authentication. Lookalikes do not create assumptions.

## Native verification

Typed Total IR is the worker's current program representation. Passive VC construction derives guarded scalar SSA and heap constraints from owned instructions. Normal returns, exception paths, effect sites, call preconditions, and checkpoints are explicit.

Loops use checked invariants in the proof encoding and separate bounded witness search. Heap stores retain order and reach; opaque writes forget information conservatively. Unknown calls carry unknown results and may-effects. No general C# support follows from merely accepting a declaration.

The native effect pipeline handles all worker effect contract kinds through `NativeEffectClaims`, `NativeExceptionEffectVerifier`, and `NativeEffectSiteVerifier`. Proof and witness evidence must survive projection and protocol validation. See [semantics](../SEMANTICS.md).

## Solver and replay boundary

Z3 establishes unsatisfiability or supplies a candidate model under bounded resources. Satisfiable is not synonymous with Refuted. Replay checks the candidate against the original typed program and entry domain. Approximation values and impossible sealed-type heap aliases cannot stand in for concrete executions.

Solver contexts belong to bounded verification work. Native payload loading, cancellation, and resource accounting are described in [SMT lifecycle](smt-lifecycle.md). Native code stays out of the portable analyzer process.

## Run and protocol boundary

A request binds the compiler artifact, budgets, cache options, policy, and manifest identity. A response distinguishes run status, callable coverage, and claim outcomes. Validation checks complete accountability, locations, assumptions, effect certainty, witness/vacuity consistency, and enum domains.

[Release constants](release-constants.md) lists the current worker protocol, manifest, cache, and compiler artifact versions and their owning files. Changes to compatibility require coordinated updates, not prose-only version bumps.

The launcher bounds wall time and termination grace and validates worker output. MSBuild projects worker results according to policy; infrastructure failure remains a failure. Publication paths and artifacts are protected by the [filesystem support boundary](preview-support.md).

[Reading verification evidence](verification-results.md) describes the published request/manifest/result set, independent callable and claim records, assumption provenance, effect witnesses, cache status, and optional SARIF projection. [Configuration](configuration.md) lists the consumer properties controlling this pipeline.

## Cache

`src/SharpProof.Worker/VerificationCache.cs` stores eligible complete responses by content-addressed input identity. Keys bind artifact bytes, worker binary, API specifications, protocol, and budgets. Reads revalidate schema and manifest. Atomic writes and bounded eviction manage storage; cache failures become misses.

A cache hit does not introduce a new proof rule. Transient timeouts, cancellation, unavailable backends, infrastructure failures, and malformed results are not durable semantic evidence.

## Build and package boundary

The standard consumer authors one `SharpProof` reference. Its exact dependency graph is `SharpProof -> SharpProof.Verifier -> SharpProof.Attributes`: the facade has no assembly, Attributes supplies the transitive application API, and Verifier owns the analyzer/collector, MSBuild tasks, managed worker and pinned Z3 assets. Strict full verification activates automatically with SDK 10 on supported Windows, macOS and glibc Linux x64/ARM64 hosts; Verifier remains a compatibility entrypoint. Explicit advisory/off profiles retain their documented host and activation boundaries. See the [support matrix](preview-support.md).

`SharpProof.Tool` provides setup checks and explains stored worker evidence.

Profiles select activation; worker policy decides what results the build accepts. Consumer examples live under [samples](../src/samples/README.md). Pinned inputs live in [eng/container/toolchain.json](../eng/container/toolchain.json).

## Tests

[Golden fixtures](../tests/golden/README.md) record expected stage output. [Corpus tests](../tests/SharpProof.Gates/README.md) compare classifications, outcomes and diagnostics. See [build and test instructions](development-workflows.md).
