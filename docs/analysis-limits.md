# Analysis limits

Shipping worker budgets, fixed construction bounds, and repository acceptance floors serve different purposes. Raising a timeout cannot make unsupported semantics sound; lowering an acceptance floor cannot establish coverage.

## Package and worker defaults

The standard single `SharpProof` reference enables full verification automatically with profile `strict`, features `all`, policy `require-proven`, and assumption policy `error`; no activation properties are needed. `SharpProof.Verifier` remains a compatibility entrypoint with the same defaults. Portable-only operation requires an explicit advisory profile, which defaults verification to false; the default installation requires SDK 10. Profiles remain `advisory`, `strict`, or `off`; features remain `effects`, `contracts`, or `all`. An explicit advisory rollout can enable verification deliberately. Strict requires verification; unsupported selected claims remain Unknown/incomplete rather than becoming successful proofs.

Worker defaults are owned by [ProtocolModel.cs](../src/SharpProof.Worker.Protocol/ProtocolModel.cs) and mirrored in [SharpProof.Verifier.defaults.props](../src/SharpProof.Verifier/build/SharpProof.Verifier.defaults.props).

See [configuration](configuration.md) for activation, policy, cache-directory and report-path controls, plus a complete consumer example.

| Property | Default | Unit/purpose |
| --- | ---: | --- |
| `SharpProofVerifyQueryRlimit` | 3000000 | Z3 resource units per query |
| `SharpProofVerifyMethodRlimit` | 20000000 | Accumulated method resource units |
| `SharpProofVerifyMethodWallTimeMilliseconds` | 10000 | Milliseconds per method |
| `SharpProofVerifyProjectWallTimeMilliseconds` | 300000 | Milliseconds per project and target framework; each target framework runs its own worker |
| `SharpProofVerifyMaxParallelism` | 4 | Maximum concurrent method lanes |
| `SharpProofVerifyMaximumExpressionDepth` | 64 | Maximum expression depth |
| `SharpProofVerifyTerminationGraceMilliseconds` | 1000 | Launcher termination grace in milliseconds |
| `SharpProofVerifyCacheEnabled` | true | Enable the response cache |
| `SharpProofVerifyCacheMaximumBytes` | 536870912 | Bytes; 512 MiB aggregate active cache limit |

Resource units are solver accounting, not elapsed milliseconds. Container CPU/memory quotas are separate outer limits.

The worker reports the resource units and time each callable actually used in
`summary.costs`. `tooling perf-baseline`, part of the nightly profile, verifies the
pinned corpus on a single solver lane and compares total solver work with the
reviewed reference in [perf-baseline.json](../eng/acceptance/perf-baseline.json).
For a fixed solver build and input that total is deterministic, so it is the
comparable figure; wall time depends on the runner and is reported only for context.
The comparison is advisory until the reference sets `enforced`; then an increase above
`maximumIncreasePercent` fails nightly. Update the reference deliberately, like the
corpus ratchets, when a change is expected to alter solver work.

`tooling perf-self`, also nightly, measures the same costs on SharpProof's own `src/`
projects with the default budgets above and the cache off. It writes per-project
totals and the ten costliest callables to `artifacts/perf/self-summary.md`, which CI
adds to the step summary. It has no reference and never fails on outcomes, timeouts or
cost: the input changes with every commit, so read it as a trend and as a pointer to
the callables worth simplifying.

The nightly fuzz runner rebuild uses the 600-second solution-build allowance in
[contract.json](../eng/acceptance/contract.json), rather than the worker's
300000-millisecond (300-second) per-project default above. Retained runner invocations
still use 300 seconds and rotating runs keep their separate 1200-second allowance;
the rebuild fix does not change worker proof budgets, seeds, or case counts.

`SharpProofSpecificationPacks` defaults to unset. A nonempty value selects embedded reviewed packs by semicolon-delimited ID. The current catalog contains `dotnet.scalar`; unknown, duplicate, or empty list entries are rejected. This is a semantic artifact input, not a solver budget.

## Validation bounds

Budget validation requires positive query/method rlimits, with query no larger than method, and positive method/project times, with method no larger than project. Parallelism must be 1 through 4. Expression depth must be 1 through 256. Cache maximum size must be positive and no larger than 512 MiB. Termination grace accepts 1 through 300000 milliseconds.

[ProtocolJson.cs](../src/SharpProof.Worker.Protocol/ProtocolJson.cs) caps JSON input at 16 MiB with maximum JSON depth 32 and validates UTF-8 and shape. This per-file cap differs from aggregate cache eviction. Oversized or malformed cache envelopes become misses; invalid requests or responses fail closed.

The compiler manifest (`compiler-manifest.json`) has its own 32 MiB cap (`MaximumCompilerManifestBytes` in the same file). It records a line map entry for every source line of every syntax tree plus lowered evidence for every selected method, so a large project's manifest can pass 16 MiB even when it selects nothing; SharpProof's own `SharpProof.Worker.Tests` (about 114,000 lines) does. The collector, worker, launcher, evidence tool and publication validator all apply this one bound. Callers selected only for their calls stop being added at 24 MiB. A project whose manifest still exceeds 32 MiB fails with SP0049, naming the manifest size and the limit; split the project to verify it. Verification is never skipped.

## Fixed construction bounds

The typed frontend's `MaximumRegionSteps` is 4096, enforced for region traversal, CFG/instruction work, and related construction. The passive VC builder also limits steps to 4096 and bounds construction work. These are internal bounds, not user-configurable proof budgets. Raising `MaximumRegionSteps` was measured across all 50 corpus repositories at 16384 and 32768 and not adopted: each gains more exact methods than 4096, but loses more methods that lower exactly on `origin/master` (115 and 51, against 11 at 4096), and more methods run into the 10-second audit limit. See [analyzer-audit.md](analyzer-audit.md) for the measurements.

In the original cap sweep, some methods that lowered exactly at 4096 exhausted the larger budget. All four losses at 32768 and above were in ILSpy. Ordinary sessions share an allowance across calls and refund only limit hits from a recovery pool of three times the cap. An expansion that fails for another reason keeps its spent steps, so a larger initial budget can leave the caller with less work. Refunding every fallback on the first pass gained 1,931 entries and lost 44 at 32768. A recovery pool at 100 times the cap gained 71 and lost 13 on two repositories. Both changes together gained 1,990 and lost 48 across the full corpus, including 29 timeouts. The default policy stays in place. `SourceCallBudgetRecoveryTests` checks the per-session bound. See [analyzer-audit.md](analyzer-audit.md).

After the retries that refuse the newer callee extensions, a lowering that still ran out of work can retry with eight times the work and eight times the recovery allowance (`RoslynProgramLowering.EnlargedBudget`). The larger lowering replaces the first only when it is exact. The per-body instruction and block limits stay at 4096. Eight times is where the gain flattened in the original eight-repository experiment. Among 214,335 methods it made 2,922 more exact, none fewer, and the slowest method took 2.7 seconds. Thirty-two times made 153 more exact and one method took 9.5 seconds. See [the measurements](analyzer-audit.md).

When all earlier attempts fail, one final retry can reclaim work spent expanding a source call whose body failed to lower and was discarded. It requires an enlarged session that exhausted its shared budget after retaining such work. It prefers the attempt with ordinary calls unexpanded if that attempt also qualifies. The retry uses the same eightfold budget, three-budget recovery allowance and one-budget reserve for the root. Only the expansion after the call's preconditions can be refunded. The call must already qualify for opaque fallback, and all its unknown effects remain. Only an exact result replaces the original failure.

The portable analysis surface has its own bounded CFG and expression work. Its admission is separate from native worker admission; a bound in one pipeline does not define the other pipeline's supported language surface.

Natural loops can be admitted with checked invariants. Bounded witness search does not prove arbitrary loops. Exhausted construction produces abstention rather than a partial proof.

## String state across opaque calls

String content and length are state. A non-interned string can change through `MemoryMarshal`, unsafe code, or reflection, so the analyzer does not hold a string's content or length fixed across an opaque call whose effects include `Writes`, including delegate invocation. The worker has no model of that state, so it declines the callable (`UnsupportedBody`) when a string observation can follow such a write, or when a postcondition observes a string in a body with one; [string observations across writes](design/string-observation-effects.md) records the rule.

The rule is conservative. It assumes no interning, immutability, or alias freedom for strings, and it adds no trust premise. The cost is that string-heavy methods which call opaque writers lose exactness. Literal comparisons are not exempt. Calls that are not opaque keep their existing treatment. Regression tests: `StringStateAcrossUnknownCallTests` and `StringStateTrustedBoundaryTests` in `SharpProof.Worker.Tests`. The trusted-boundary test reproduces the unsound proof this rule closes: on the parent of the guard commit (6335469df), a trusted writer's literal comparison was proven, and master declines it.

## Regular expressions in type initializers

A static `Regex` built from constants is a fresh value in a type initializer when the pattern is in the recognized subset, the options change no syntax and any match timeout is one the constructor accepts. `SEMANTICS.md` lists the subset.

This rests on one assumption about the host. `Regex`'s own type initializer reads the `REGEX_DEFAULT_MATCH_TIMEOUT` application context value once, for every constructor, including those given an explicit timeout. If a host sets it to something that is not a `TimeSpan`, or to a `TimeSpan` out of range, every use of `Regex` in the process throws `TypeInitializationException`. The analyzer assumes the host does not do that; it does not check the value, so a claim about a type that holds a static `Regex` does not cover such a host.

Matching is not modeled. `IsMatch`, `Match`, `Replace` and the rest stay opaque calls, so no claim is proven from what a pattern matches.

Admitting such a type expands calls that were unknown before. A body that
used this admission and is not exact is lowered again without it, so the
admission does not make a body stop being exact.

## Output paths and concurrency

Verifier targets place default compiler manifest, request, result, and cache paths beneath the project's intermediate `SharpProof` directory. Invocation paths under `runs` isolate active builds. Configured publication paths are normalized and validated; multitarget builds project them into target-framework-specific paths.

`SharpProofVerifySarifFile` opts into SARIF output. The launcher projects validated results under the same publication boundary; SARIF cannot change semantic outcomes or build policy. Configure dedicated cache directories, and do not reuse arbitrary application output paths.

See [preview support](preview-support.md) for local filesystem requirements and concurrent publication behavior.

## Acceptance-only thresholds

The [corpus ratchet](../tests/SharpProof.Gates/Corpus/unknown-reason-ratchet.json) owns supported-case floors and Unknown caps. [eng/acceptance/contract.json](../eng/acceptance/contract.json) owns automation CPU and wall-time budgets. These are qualification criteria, not user-configurable worker limits.

Use the [container commands](container-development.md) to run the corresponding gates. PR testing does not implicitly run every nightly, corpus, coverage, or security gate.

## Outcome behavior at a limit

Method/project timeout, cancellation, resource exhaustion, and backend failure remain explicit run or claim evidence. Unsupported syntax remains Unknown. None of these establishes the contract or a definite violation.

Incomplete runs are not eligible complete cache evidence. The cache accepts only validated complete responses with no run failure or protocol errors; stable semantic Unknown results may be reused. See [Unknown reasons](unknown-reasons.md).
