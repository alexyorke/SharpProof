# Container development

Run repository .NET, PowerShell, packaging, tests, and acceptance commands in the canonical Linux amd64 container. The host needs Docker Engine or Docker Desktop with Compose v2 and Linux-container support.

For command selection, CI evidence, advanced script options, acceptance, and fuzzing modes, see [development workflows](development-workflows.md).

## Finite tasks from the host checkout

From the repository root:

```text
docker compose build tooling
docker compose run --rm tooling test -Target src/SharpProof.Worker.Tests/SharpProof.Worker.Tests.csproj -TestFilter FullyQualifiedName~NameOfTest
docker compose run --rm tooling pr
```

`tooling` starts a finite task. Its entrypoint clones/copies the source snapshot into a private workspace under `/tmp`, then invokes [Invoke-SharpProofContainer.ps1](../eng/scripts/Invoke-SharpProofContainer.ps1). Dirty tracked changes are included for ordinary development commands. Builds do not reuse host `bin` or `obj`. Artifacts are exported through the repository's `artifacts` mount.

`pack`, `nightly`, and `fuzz-nightly` require clean exact-commit source. Commands that need source comparison also require usable Git metadata. Ignored `nupkgs` release inputs are copied explicitly; do not assume arbitrary ignored host files enter a finite task.

For Git worktrees with metadata outside the checkout (or Windows PowerShell 5.1+/7+ CI parity), invoke the host wrapper instead of direct Compose:

```text
.\ci.ps1 preflight
.\ci.ps1 doctor
.\ci.ps1 --ci-parity --clean-cache test -Target src/SharpProof.Worker.Tests/SharpProof.Worker.Tests.csproj
pwsh -File eng/scripts/Invoke-SharpProof.ps1 pack -Configuration Release
pwsh -File eng/scripts/Invoke-SharpProof.ps1 doctor -Target src/samples/Preconditions/Preconditions.csproj -Format Json
```

The wrapper derives `COMPOSE_PROJECT_NAME` identically to `ci.sh`, validates Git paths, supplies read-only worktree metadata mounts, supports `--ci-parity` and `--clean-cache`, and runs `preflight` and `doctor`. Doctor verifies that the running container image's toolchain catalog, fingerprint manifest (`/opt/sharpproof/tooling-fingerprint.json`), and native Z3 payload match the checked-out `eng/container/` files, and evaluates trusted consumer project configuration and existing restore assets without restoring or building. Ordinary clone commands above remain valid.

## Persistent development

Open [.devcontainer/devcontainer.json](../.devcontainer/devcontainer.json) with a compatible Dev Container client. The `dev` service uses a container-owned Git workspace in a named volume, not the host source bind mount. Initialization uses `SHARPPROOF_ORIGIN_URL` and optional `SHARPPROOF_DEV_REF`.

Inside that workspace, `sp` dispatches the same command profiles:

```text
sp test -Target src/SharpProof.Analyzer.Tests/SharpProof.Analyzer.Tests.csproj -TestFilter FullyQualifiedName~DocumentationSnippetTests
sp pr
```

Intentional source-writing maintenance such as `sp corpus-update -Configuration Release` belongs in a persistent container workspace. Review and commit those changes there. Finite task copies are disposable.

## Edit-test loop

The `loop` service keeps one container, a named workspace and the compiler servers between runs, for editing on the host and testing repeatedly:

```text
docker compose up -d loop
docker compose exec loop sharpproof-loop test -Target src/SharpProof.Analyzer.Tests/SharpProof.Analyzer.Tests.csproj -TestFilter FullyQualifiedName~DocumentationSnippetTests -Fast
docker compose rm -sf loop
```

Each command first brings the workspace up to date with the checkout, writing only the files whose content changed, so MSBuild rebuilds only what they affect. `bin` and `obj` stay in the volume; other artifacts are exported to `artifacts/`. A project that a `-Fast` run built is not analyzed again until it is recompiled, so use `tooling` to see analyzer results. One command runs at a time.

The checkout is mounted read-only, so golden expectation writes fail. A linked Git worktree also needs its metadata mounted, which `up` does not do. The loop script is part of the tooling image: rebuild it after a change.

## Command reference

| Command | Purpose |
| --- | --- |
| `docs` | Check local Markdown links and anchors, and that the audit status page matches its inputs |
| `layout` | Check the source inventory, pinned `eng/common` files, project references and output paths |
| `lint` | Repository quality checks; run it through the `lint` service or the host wrapper; see [quality gates](../eng/lint/README.md) |
| `doctor` | Inspect a consumer project's configuration and restore assets without restoring or building |
| `restore` | Locked restore of `-Target` |
| `format-check` | Check C# formatting, PowerShell parsing/lint/format, ShellCheck and shfmt for all tracked scripts, never write source changes |
| `build` | Locked restore and build of `-Target` |
| `test` | Targeted project/solution testing |
| `test-changed` | Change-based test selection |
| `quick` | Debug changed tests with `-Fast`; development feedback |
| `semantic-tests` | Scheduled semantic test suite |
| `portable-tests` | Portable test solution |
| `worker-tests` | Worker test project |
| `package-tests` | Package test scheduler and package-backed harness |
| `check` | Developer-check plan: restore, build, semantic and package validation |
| `pr` | Release `pr-gates` profile |
| `pr-gates` | Documentation links, repository layout, solution build, semantic/package tests excluding Performance, Coverage, and Corpus categories; requires Release |
| `self-apply` | Apply packaged analysis to the source project set and samples |
| `samples` | Package-backed sample matrix; packs a feed if none is supplied |
| `pack` | Clean exact-commit package graph build |
| `pack-tool` | Optional Tool, CodeFixes, and Templates packages |
| `corpus` | Canonical corpus and support-ratchet checks |
| `corpus-update` | Intentional corpus observation update |
| `oss-census` | Blocker and effect census over the pinned corpus and census-only sources |
| `oss-audit` | Classify what lowers exactly in the extracted [corpus repositories](../tests/oss-corpus/README.md); `-OssSource` selects some |
| `effect-oracles` | The five native effect oracles over the selected open-source methods, then over every method of each pinned source |
| `coverage` | Release Cobertura line coverage of the C# sources with a merged summary |
| `coverage-changed` | Pre-push check that selected tests run the changed `src/` lines |
| `dependency-audit` | Locked restore and dependency vulnerability audit |
| `security` | Dependency audit and full Release build with banned-API enforcement |
| `perf-baseline` | Solver work over the pinned corpus against the reviewed reference |
| `perf-self` | Verification cost of SharpProof's own `src/` projects; advisory |
| `library-build` | Build the pinned NodaTime source as a user of the packed package |
| `fuzz-nightly` | Clean exact-commit fuzz campaign |
| `nightly` | Dependency audit, corpus, effect oracles, performance baseline, fuzz campaign, self-verification cost and the NodaTime library build |

`dev` opens a shell directly through the container entrypoint:

```text
docker compose run --rm tooling dev -lc 'pwd'
```

With `tooling dev`, the shell works in the host bind-mounted checkout and can change host source files. This differs from the named-volume `dev` service and from finite private task copies. Use the persistent Dev Container for sustained development, or this direct shell for a specific container-only operation in the host checkout.

## Parameters and package inputs

`-Configuration` accepts Debug or Release and normally defaults to Debug. Profiles such as `pr`, `security`, and coverage choose Release internally. `-Target` defaults to `SharpProof.slnx`. `-TestFilter` accepts the normal .NET test filter.

`-NoBuild` applies only to reusable test commands in an already built workspace; separate finite runs create separate workspaces. `-Fast` applies only to non-qualifying test commands and disables build analyzers while retaining generation and tests. `-ReuseTestHarness` is supported only for `package-tests`. These switches are not substitutes for qualification.

`-SemanticCohort All|Remaining|Gates`, `-TaskGroup`, and `-TestResultsDirectory` are supported by `pr`, `pr-gates`, and `semantic-tests`; a task group other than `All` requires the `Remaining` cohort. Task-group values are `All`, `Worker`, `WorkerA`, `WorkerA4`, `WorkerB`, `Projects`, `ProjectsA`, `ProjectsB`, `GatesCorpus`, `GatesCorpusA`, `GatesCorpusB`, and `GatesShards`. `coverage -CoveragePart Semantic` also accepts `-TaskGroup`. Partitions require retained results and the canonical category filter; use `semantic-tests` for Gates alone.

After packing clean source, copy the exported packages into `nupkgs/`, the ignored
feed that finite tasks import explicitly, then test those bytes:

```text
docker compose run --rm tooling dev -lc 'mkdir -p nupkgs && cp artifacts/container-packages/*.nupkg artifacts/container-packages/*.snupkg nupkgs/'
docker compose run --rm tooling samples -Configuration Release -PackageSource nupkgs
```

## Coverage

```text
docker compose run --rm tooling coverage -Configuration Release
```

Coverage builds Release, collects Cobertura line coverage of the C# sources from the semantic and package tests, and writes a merged per-project summary to `artifacts/coverage/summary.md`. This command only reports; the 100% floor on the merged total is enforced by `./ci.sh coverage`. See [development workflows](development-workflows.md#coverage).

## Long-running fuzz campaign

The `LongFuzz` NUnit category in `src/SharpProof.Worker.Tests/LongFuzz` holds six explicit generative harnesses. `typed-features` rotates 15 compile-valid feature families, derives `Ensures` or `[DoesNotThrow]` claims from CLR observations, and records per-family Worker verdicts and Unknown reasons. Unknown outcomes remain recorded by feature family and reason. `analyzer-pipeline` runs generated `[DoesNotThrow]`, `[EnforcePure]`, `[ZeroAllocations]`, and `Ensures` claims through the analyzer, collector, worker, and a CLR oracle. `control-flow` nests exception and control-flow leaves in try/finally, filter, loop, switch, and goto wrappers and checks worker outcomes against CLR execution. `typed-width` covers all nine integral types with shift counts around 31/32 and 63/64, plus bounded and unbounded checked casts from signed and unsigned sources; it compares Worker verdicts with a Release CLR input grid. `composition` combines typed operations with cleanup and catch scopes, checking return values, exceptions, and state against CLR execution. `contract-matrix` varies precondition domains, direct and caller/callee claims, and paired `Ensures` and `[DoesNotThrow]` claims; it matches each Worker result by claim ID and checks admitted CLR inputs. All six are `[Explicit]`, so `semantic-tests`, `pr`, and required CI checks skip them. Select them by category:

```text
docker compose run --rm -e SHARPPROOF_LONGFUZZ_MINUTES=5 -e SHARPPROOF_LONGFUZZ_SEED_START=1000 tooling test -Target src/SharpProof.Worker.Tests/SharpProof.Worker.Tests.csproj -TestFilter TestCategory=LongFuzz
```

`SHARPPROOF_LONGFUZZ_MINUTES` is the budget for the whole selection. The harnesses share it and generate new seeds until the deadline, then pass. `SHARPPROOF_LONGFUZZ_SEED_START` and the optional exclusive `SHARPPROOF_LONGFUZZ_SEED_END` bound the seeds. A harness name and seed identify one generated case; retain both when replaying a finding. `SHARPPROOF_LONGFUZZ_OUTPUT` defaults to `artifacts/long-fuzz`.

For each analyzer-pipeline postcondition refutation, exact replay decodes the worker's reported entry model and runs only those inputs against Release-compiled C#. It checks the CLR precondition and requires a normal return that falsifies the mirrored postcondition. It currently supports the generator's two Int32 parameters, null array parameter, and null or quoted UTF-16 string parameter. Opaque arrays/references and effect refutations without executable entry models are counted as `exact-replay:Unsupported`; no replacement inputs are guessed. Replay mismatches, invalid bindings, and CLR harness failures are error-severity findings retaining the model and generated source. Reproduced witnesses are counted as `exact-replay:Reproduced`. The existing input-grid search remains independent, and Unknown verdicts remain undecided.

Findings never fail the test. Each finding is written when it is found to `hits.jsonl` (harness, kind, severity, seed, claim, worker outcome, runtime observation, and full source) and as a standalone `hits/<harness>-seed<N>-<kind>.cs`. `stats-<harness>.json` holds the case and outcome counts. `events.log` carries live progress and `::error::`/`::warning::` lines, so `tail -F artifacts/long-fuzz/events.log` follows a local run. `FalseProven`, escaped exceptions, and worker errors are errors. `RefutedNotObserved` (a refutation that no grid input witnesses) is a warning.

The `fuzz-<n>` lanes of [ci.sh](../ci.sh), scheduled by [nightly.yml](../.github/workflows/nightly.yml), run the category nightly and on manual dispatch, with a `minutes` input and a generated seed base. It runs six parallel shards, each with a disjoint 250,000-seed range, about 300 fuzzing minutes, and a 350-minute job limit. It is not a pull-request check. Each shard streams findings as annotations and writes a job summary with counts. It fails if any error-severity finding was recorded; CI always uploads the shard's `artifacts/long-fuzz` as `fuzz-<n>-<run>-<attempt>`. To review a run, download the shard artifacts and read `hits.jsonl`, for example with `jq -s 'group_by(.Kind) | map({kind: .[0].Kind, count: length})' hits.jsonl`. Then reproduce a finding by compiling its `.cs` file in a focused regression test.

## Efficient test iteration

For local test iteration, combine related filters in one finite task to pay for one restore and build:

```text
docker compose run --rm tooling test -Configuration Release -Target src/SharpProof.Worker.Tests/SharpProof.Worker.Tests.csproj -TestFilter "FullyQualifiedName~ClaimManifestBuilderTests|FullyQualifiedName~CompilerManifestArtifactTests"
```

Use the persistent development workspace for repeated edits so normal builds reuse unchanged outputs. Separate finite tasks cannot share build outputs with `-NoBuild`.

## Multiple independent workspaces

Compose normally namespaces volumes by directory name. When worktree basenames collide, set a distinct `COMPOSE_PROJECT_NAME` before running commands. Do not run concurrent builds against a single bind-mounted set of `bin`, `obj`, or `artifacts`.

[compose.yaml](../compose.yaml) sets Linux amd64, a default 40 GiB memory limit, an 8 GiB `/tmp` tmpfs, and no CPU quota by default. Configure `SHARPPROOF_CONTAINER_MEMORY_LIMIT`, `SHARPPROOF_TMPFS_SIZE`, and `SHARPPROOF_CONTAINER_CPU_LIMIT` for your machine. `SHARPPROOF_TEST_PROJECT_PARALLELISM` caps test project lanes. Docker owns resource isolation; do not add host process-memory budgets.

Pinned SDK, runtime, PowerShell, and Z3 inputs are in [toolchain.json](../eng/container/toolchain.json). Rebuild the image after changing its Dockerfile, entrypoint, development initialization scripts, or pinned inputs.
