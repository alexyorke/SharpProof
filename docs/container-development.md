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

The wrapper derives `COMPOSE_PROJECT_NAME` identically to `ci.sh`, validates Git paths, supplies read-only worktree metadata mounts, supports `--ci-parity` and `--clean-cache`, and runs `ci`, `preflight`, and `doctor`. Doctor verifies that the running container image's toolchain catalog, fingerprint manifest (`/opt/sharpproof/tooling-fingerprint.json`, covering `eng/container/` and `eng/lint/package*.json`), and native Z3 payload match the checked-out pins, and evaluates trusted consumer project configuration and existing restore assets without restoring or building. Ordinary clone commands above remain valid.

For each impacted preflight gate on Windows, the wrapper checks tracked edits, untracked files, and ignored `nupkgs/` inputs with host Git. When the manifest is empty and the container sees the same commit, the task uses its detached clone directly. Uncommitted changes, package inputs, or a changed commit select the usual snapshot copy. Full and CI parity runs use the standard container checks.

## Persistent development

Open [.devcontainer/devcontainer.json](../.devcontainer/devcontainer.json) with a compatible Dev Container client. The `dev` service uses a container-owned Git workspace in a named volume, not the host source bind mount. Initialization uses `SHARPPROOF_ORIGIN_URL` and optional `SHARPPROOF_DEV_REF`.

Inside that workspace, `sp` dispatches the same command profiles:

```text
sp test -Target src/SharpProof.Analyzer.Tests/SharpProof.Analyzer.Tests.csproj -TestFilter FullyQualifiedName~DocumentationSnippetTests
sp pr
```

Intentional source-writing maintenance such as `sp corpus-update -Configuration Release` belongs in a persistent container workspace. Review and commit those changes there. Finite task copies are disposable.

## Edit-test loop

The `loop` service keeps one container, a named workspace and compiler servers between runs, for editing on the host and testing repeatedly:

```text
.\ci.ps1 test -Target SharpProof.Frontend.Tests -TestFilter FullyQualifiedName~ArrayClearAdmissionTests -Fast
.\ci.ps1 -Stop
```

For local runs (outside `GITHUB_ACTIONS=true` and `--ci-parity`), [Invoke-SharpProof.ps1](../eng/scripts/Invoke-SharpProof.ps1) and `.\ci.ps1` automatically use `-Mode loop -Storage ram` with the shared NuGet cache for iterative commands (`build`, `test`, `test-changed`, `quick`, `worker-tests`, `portable-tests`, `restore`), and switch to `-Mode hybrid -Storage ram` when `SHARPPROOF_UPDATE_GOLDEN=1` or `corpus-update` needs live host source writes. It handles linked Git worktrees automatically, computes the changed-file manifest natively on the host (avoiding multi-second `9P` directory walks), enables incremental restore stamping (`SHARPPROOF_INCREMENTAL_RESTORE=1`), defaults `SHARPPROOF_USE_MSBUILD_SERVER=0` to avoid MSBuild server connection timeouts under heavy multi-container load, and defaults `SHARPPROOF_MSBUILD_MAX_CPU_COUNT=4` for peak multi-worker throughput.

Direct Compose invocation remains supported on ordinary clones:

```text
docker compose up -d loop
docker compose exec loop sharpproof-loop test -Target src/SharpProof.Analyzer.Tests/SharpProof.Analyzer.Tests.csproj -TestFilter FullyQualifiedName~DocumentationSnippetTests -Fast
docker compose rm -sf loop
```

Each command brings the workspace up to date with the checkout, writing only the files whose content changed, so MSBuild rebuilds only what they affect. `bin` and `obj` stay in the volume; other artifacts are exported to `artifacts/`. A project that a `-Fast` run built is not analyzed again until it is recompiled, so use `tooling` to see analyzer results. One command runs at a time.

The checkout is mounted read-only in `loop`, so golden expectation writes automatically use `hybrid` when `SHARPPROOF_UPDATE_GOLDEN=1`. The loop and hybrid scripts are part of the tooling image: rebuild it after a change.

## High-throughput workflows (Docker Desktop and WSL 2, opt-out by default)

On Windows Docker Desktop with WSL 2, small-file I/O across a host bind mount (`9P`) is orders of magnitude slower than native Linux storage inside WSL 2. Three composable Compose overlays under `eng/dev/` and the default local policy in [Invoke-SharpProof.ps1](../eng/scripts/Invoke-SharpProof.ps1) / `.\ci.ps1` enable fast RAM-backed execution by default for local iterative work while keeping CI (`GITHUB_ACTIONS=true`), `--ci-parity`, `./ci.sh`, and certifying/qualification commands (`pr`, `coverage`, `coverage-changed`, `pack`, `security`, `layout`, `docs`, `lint`, `preflight`, `doctor`) on canonical ephemeral `tooling`:

1. **Fast `loop` mode (default for local `build`/`test`)** — uses [loop-command.sh](../eng/container/loop-command.sh) with a host-computed Git manifest, linked worktree metadata mounts, and incremental restore stamping so edits stay on Windows while compilation and tests run at native Linux speed.
2. **Hybrid mode** — enabled with `-Mode hybrid` (or automatically for `SHARPPROOF_UPDATE_GOLDEN=1` and `corpus-update`) and [compose.hybrid.yaml](../eng/dev/compose.hybrid.yaml): source files stay bind-mounted and directly editable on Windows (`D:` or `C:`), while `artifacts/` (`bin/`, `obj/`, `toolset/`, `tmp/`) lives on a per-worktree native Linux Docker volume (`sharpproof-hybrid-artifacts`). Non-build evidence (logs, test results, packages, coverage) is exported back to host `artifacts/` after each run. Supports in-place edits, golden updates, `dotnet watch` (via `DOTNET_USE_POLLING_FILE_WATCHER=1`), and portable/embedded PDB debugging with zero sync step.
3. **RAM-backed `tmpfs` storage (default locally)** — uses [compose.ram.yaml](../eng/dev/compose.ram.yaml) (`-Storage ram`): backs per-worktree `sharpproof-hybrid-artifacts`, `sharpproof-loop-workspace`, and `sharpproof-workspace` with Linux `tmpfs` (`driver: local`, `type: tmpfs`) inside WSL 2. Keeps Docker base images and NuGet packages on the SSD while keeping `obj/`, `bin/`, intermediates, and (for `loop`/`dev`) the Linux working copy strictly in RAM with zero SSD write churn and zero extra host software.
4. **Shared NuGet package cache (default locally)** — uses [compose.shared-cache.yaml](../eng/dev/compose.shared-cache.yaml): maps `sharpproof-nuget` across worktrees to a single shared volume (`SHARPPROOF_SHARED_NUGET_VOLUME`, default `sharpproof-shared-nuget`) instead of downloading a separate ~1.2 GiB store per worktree. Cross-container package extraction synchronizes through shared `NUGET_SCRATCH=/home/sharpproof/.nuget/packages/.scratch` file locks while isolating per-container `NUGET_HTTP_CACHE_PATH`, `NUGET_PLUGINS_CACHE_PATH`, and `DOTNET_CLI_HOME` in `/tmp`.
5. **Full Linux-native WSL 2 checkout**: cloning or placing a working tree directly inside a WSL 2 distro's native `ext4` filesystem (for example `~/work/SharpProof` with Docker Desktop WSL integration enabled and VS Code Remote-WSL or `\\wsl$\...`) eliminates `9P` completely and gives native Linux `inotify` for `dotnet watch`.

### Usage and opt-out examples

```text
# Default local fast workflow (RAM tmpfs loop + host git manifest + shared NuGet cache + -m:4)
.\ci.ps1 test -Target SharpProof.Frontend.Tests -TestFilter FullyQualifiedName~ArrayClearAdmissionTests -Fast

# Switch to in-place Hybrid mode on RAM tmpfs (Windows-editable source, zero SSD writes for bin/obj)
.\ci.ps1 -Mode hybrid test -Target SharpProof.Frontend.Tests -Fast

# Opt out to classic ephemeral /tmp tooling, Docker ext4 storage, per-worktree NuGet cache, or uncapped MSBuild -m
.\ci.ps1 -Mode tooling -NoSharedNuGetCache test -Target SharpProof.Frontend.Tests -Fast
.\ci.ps1 -Storage ext4 -MsbuildMaxCpuCount 0 build -Target SharpProof.Frontend.Tests

# Mirror exact CI limits and throwaway caches (always uses canonical tooling)
.\ci.ps1 --ci-parity --clean-cache test -Target SharpProof.Frontend.Tests

# Equivalent direct Compose invocation (ordinary non-worktree checkout)
docker compose -f compose.yaml -f eng/dev/compose.hybrid.yaml -f eng/dev/compose.ram.yaml -f eng/dev/compose.shared-cache.yaml up -d hybrid
docker compose -f compose.yaml -f eng/dev/compose.hybrid.yaml -f eng/dev/compose.ram.yaml -f eng/dev/compose.shared-cache.yaml exec -T hybrid sharpproof-hybrid test -Target SharpProof.Frontend.Tests -Fast
```

Environment overrides for opt-out or tuning: `SHARPPROOF_DEV_MODE` (`auto`, `tooling`, `hybrid`, or `loop`), `SHARPPROOF_DEV_STORAGE` (`ram` or `ext4`), `SHARPPROOF_SHARED_NUGET_CACHE` (`1` default locally, `0` to opt out), and `SHARPPROOF_MSBUILD_MAX_CPU_COUNT` (`4` default in persistent local modes, `0` for uncapped).

### RAM `tmpfs` sizing, persistence, and rollback

- **Sizing**: Linux `tmpfs` allocates RAM lazily as files are written. Measured usage for `SharpProof.Frontend.Tests` is ~59 MiB in `hybrid` mode (`artifacts/` only) and ~199 MiB in `loop` mode (full synced workspace plus `artifacts/`). Both `SHARPPROOF_RAM_ARTIFACTS_SIZE` and `SHARPPROOF_RAM_WORKSPACE_SIZE` default to `4g`, safely leaving headroom within a 40 GiB WSL memory budget even with several concurrent workers.
- **Persistence**: Docker unmounts a `local` `type=tmpfs` volume when no container references it. Keeping the persistent `hybrid` or `loop` service running (`up -d`, which [Invoke-SharpProof.ps1](../eng/scripts/Invoke-SharpProof.ps1) manages automatically) keeps all build outputs in RAM across every `exec` run until the container is removed or WSL shuts down / reboots.
- **One-command opt-out and rollback**: stop and remove the persistent containers and their volumes, and set `SHARPPROOF_DEV_MODE=tooling` (or pass `-Mode tooling`) to return immediately to classic ephemeral `tooling` (no host system, `.wslconfig`, antivirus, or shared-cache state is ever modified):

```text
.\ci.ps1 -Stop
docker volume rm -f ${COMPOSE_PROJECT_NAME}_sharpproof-hybrid-artifacts ${COMPOSE_PROJECT_NAME}_sharpproof-loop-workspace
```

### Measured benchmarks (`AMD Ryzen 9 9950X3D`, 28 WSL CPUs / 40 GiB WSL RAM, Samsung 990 PRO)

256-file small-file I/O benchmark inside Linux amd64 containers (medians):

| Storage tier | Write (256 files) | Read (256 files) | Stat (256 files) |
| --- | ---: | ---: | ---: |
| Windows `D:` `ReFS` bind mount (`9P`) | 2,488.81 ms | 2,376.63 ms | 1,816.69 ms |
| Docker native `ext4` volume | 118.33 ms | 51.90 ms | 22.41 ms |
| Container `/tmp` `tmpfs` (RAM) | 29.29 ms | 20.02 ms | 21.61 ms |

Representative `SharpProof.Frontend.Tests` single-worker timings (warm NuGet cache, quiet load of 3–6 concurrent containers unless noted; cold NuGet volume on a brand-new worktree adds ~87 s on baseline `tooling`):

| Workflow configuration | Clean build | 1-file incremental build | 1-file edit + test (`-Fast`) | `-NoBuild` test | SSD writes (`obj`/`bin`) |
| --- | ---: | ---: | ---: | ---: | --- |
| Baseline `tooling` (ephemeral `/tmp` clone) | 56.03 s | 67.90 s | 64.82 s | — | Discarded each run |
| Legacy `loop` (`ext4`, in-container `9P` sync) | 70.31 s | 58.47 s | 40.64 s | 29.35 s | WSL `ext4` `VHDX` |
| Opt-in `hybrid` (`ext4` `artifacts/`) | 35.43 s | 26.72 s (`13.96 s` no-restore) | 15.98 s | 4.21 s | WSL `ext4` `VHDX` |
| Opt-in `hybrid` (`ram` `tmpfs` `artifacts/`, incremental restore) | 38.37 s | 22.13 s | 15.69 s | 3.77 s | None (~59 MiB RAM) |
| Upgraded `loop` (`ram` `tmpfs`, host manifest + incremental restore) | 33.16 s | 17.61 s | 10.49 s | 4.32 s | None (~199 MiB RAM) |
| Direct Linux-native `ext4` / `tmpfs` (zero `9P`) | 29.95–42.81 s | 11.50–13.58 s (no-restore) | 7.00–9.20 s (no-restore) | 2.64–2.72 s | `ext4` or None (RAM) |

Concurrent worker throughput (`N=4` isolated workers, shared NuGet volume with `NUGET_SCRATCH`, zero failures):

| Concurrent configuration (`N=4`, `SharpProof.Frontend.Tests` `-Fast`) | Wall time (4 workers) | Throughput | Speedup vs baseline |
| --- | ---: | ---: | ---: |
| Baseline `tooling` (ephemeral `/tmp` clone) | 56.60 s | 254 jobs/hr | 1.00x |
| Opt-in `hybrid` (`ext4`, incremental) | 17.69 s | 814 jobs/hr | 3.20x |
| Opt-in `hybrid` (`ram` `tmpfs`, incremental) | 16.37 s | 879 jobs/hr | 3.46x |
| Full Linux-native `tmpfs` (1-file edit + incremental restore, default `-m`) | 14.46 s | 996 jobs/hr | 3.92x |
| Full Linux-native `tmpfs` (1-file edit + incremental restore, `-m:7`) | 13.09 s | 1,100 jobs/hr | 4.33x |
| Full Linux-native `tmpfs` (1-file edit + incremental restore, `-m:4`) | 11.75 s | 1,225 jobs/hr | 4.82x |

### Limitations and caveats

- **File watching**: Windows bind mounts over `9P` do not reliably deliver Linux `inotify` events, so `hybrid` sets `DOTNET_USE_POLLING_FILE_WATCHER=1`. Use a native WSL 2 `ext4` checkout if you need low-overhead `inotify` watching.
- **Line endings and Git worktrees**: Keep `.gitattributes` LF rules intact when editing from Windows against WSL 2 checkouts. Do not share a single Windows linked worktree `.git` pointer file across both Windows `git.exe` and direct WSL `git` without mounting `/git-common` (which [Invoke-SharpProof.ps1](../eng/scripts/Invoke-SharpProof.ps1) handles automatically for containers).
- **Qualification remains on `tooling`**: Opt-in incremental restore (`SHARPPROOF_INCREMENTAL_RESTORE=1`) applies only to iterative `build` and `test` profiles and never alters `pr`, `security`, `pack`, `coverage`, or `nightly`. Run final pre-push verification with `tooling` (for example `tooling coverage-changed` and `tooling pr`).
- **Thermal headroom**: Sustained multi-worker compilations saturate all physical cores. When running 4 or more concurrent workers on high-TDP CPUs, capping per-worker MSBuild concurrency (`-MsbuildMaxCpuCount 4` or `7`) both increases aggregate throughput and reduces thread thrashing.

## Command reference

| Command | Purpose |
| --- | --- |
| `docs` | Check local Markdown links and anchors, and that the audit status page matches its inputs |
| `layout` | Check the source inventory, pinned `eng/common` files, project references and output paths |
| `lint` | Repository quality checks inside the unified canonical tooling image; see [quality gates](../eng/lint/README.md) |
| `scan-image` | Scan the assembled canonical tooling image root filesystem in place with `.grype.yaml` and the `syft` and `grype` releases pinned in `eng/security/scan-tools.json` |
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
| `coverage-merge` | Merge `artifacts/coverage/**/lines.tsv` inside the canonical container and enforce `-MinimumLinePercent` (default 100) |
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

`-SemanticCohort All|Remaining|Gates`, `-TaskGroup`, and `-TestResultsDirectory` are supported by `pr`, `pr-gates`, and `semantic-tests`; a task group other than `All` requires the `Remaining` cohort. Task-group values are `All`, `Worker`, `WorkerA`, `WorkerA4`, `WorkerB`, `Projects`, `ProjectsA`, `ProjectsB`, `GatesCorpus`, `GatesCorpusA`, `GatesCorpusB`, and `GatesShards`. `coverage -CoveragePart Semantic` also accepts `-TaskGroup`, including `GatesShardsWithFuzz` and the CI groups `ProjectsWithoutFuzz`, `GatesShardsCI` and `GatesRepositoryCI`. Partitions require retained results and the canonical category filter; use `semantic-tests` for Gates alone.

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

Coverage builds Release, collects Cobertura line coverage of the C# sources from the semantic and package tests, and writes a merged per-project summary to `artifacts/coverage/summary.md`. This command only reports; the 100% floor on the merged total is enforced inside the canonical container by `./ci.sh coverage` and `.\ci.ps1 coverage` (`tooling coverage-merge -MinimumLinePercent 100`). See [development workflows](development-workflows.md#coverage).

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
