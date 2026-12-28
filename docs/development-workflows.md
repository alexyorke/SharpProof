# Development workflows and qualification evidence

Use the canonical Linux amd64 container for repository execution. Host commands below start at the repository root. Commands beginning with `sp`, `pwsh`, or `dotnet` run inside the persistent canonical development container; [container development](container-development.md) explains its workspace and the disposable finite task workspace.

## First run

From the repository root, with Docker Compose v2 and Linux containers:

```text
docker compose build tooling
docker compose run --rm tooling test -Target src/SharpProof.Analyzer.Tests/SharpProof.Analyzer.Tests.csproj -TestFilter FullyQualifiedName~DocumentationSnippetTests
docker compose run --rm tooling pr
```

`pr` runs Release build and PR semantic/package gates. Coverage, corpus, fuzzing, and security have separate commands; see the [container command reference](container-development.md). Finite tasks copy source into private container workspaces and export artifacts. Run repository .NET, PowerShell, packaging, and acceptance commands there.

## Choose a workflow

| Need | Entry point | Evidence and limits |
| --- | --- | --- |
| Fast edit-test iteration | `.\ci.ps1 test -Target <project> -Fast` or `.\ci.ps1 build -Target <project>` | Default (opt-out) local RAM `tmpfs` `loop` container with host-side fast sync, shared NuGet cache, and incremental restore (`-Mode tooling` opts out); see [container development](container-development.md#high-throughput-workflows-docker-desktop-and-wsl-2-opt-out-by-default) |
| One regression | `tooling test -Target <project.csproj> -TestFilter <filter>` | Restores/builds the project, then runs its assembly with the VSTest filter |
| Changed project feedback | `tooling test-changed` or `tooling quick` | Selects impacted tests from Git changes; `quick` selects Debug and `-Fast` |
| Full development check | `tooling check` | Restore/build, semantic tests, package tests, and timing profile |
| Pull request qualification | `tooling pr` | Documentation checks, Release contract/build, and semantic/package phases with the canonical category filter |
| Documentation links | `tooling docs` | Local Markdown links and anchors |
| Portable/worker/package suite | `tooling portable-tests`, `worker-tests`, or `package-tests` | Selects the corresponding suite; package tests use their scheduler |
| Repository analysis and samples | `tooling self-apply -Configuration Release` | Builds every tracked source project with advisory portable analysis, then runs the complete package sample matrix; required by PR CI |
| Corpus qualification | `tooling corpus -Configuration Release` | Snapshot, metamorphic invariance, support classifications, Unknown ratchets, and replay |
| Coverage | `tooling coverage` | Release Cobertura line coverage of the C# sources, merged into `artifacts/coverage/summary.md` |
| Clean package graph | `tooling pack -Configuration Release` | Exact-commit product packages; `tooling pack-tool` packs the optional developer packages |
| Retained and rotating fuzz | `tooling fuzz-nightly -Configuration Release` | Bounded clean-source campaign with validated per-run results |
| Verification performance | `tooling perf-baseline` | Verifies the pinned corpus on one solver lane and writes per-callable solver work and time to `artifacts/perf` |
| Self-verification cost | `tooling perf-self` | Verifies every tracked `src/` project with SharpProof applied, writes each worker result to `artifacts/perf/self/<project>.json` and per-project totals to `artifacts/perf/self-summary.md`; advisory |
| Whole-library build | `tooling library-build` | Packs the product, then builds all of the pinned NodaTime source as a user project: `[EnforcePure]` on every candidate method, `SharpProof` from the local feed, advisory verification. Writes build time, compiler manifest size against the 32 MiB limit, claim outcomes and SharpProof diagnostics to `artifacts/perf/library-nodatime`; fails only when the build crashes or exceeds 45 minutes |
| Scheduled nightly profile | `tooling nightly` | Runs the sequential nightly profile, including corpus, performance baseline, bounded fuzz and, last, self-verification cost; CI uploads all evidence |
| Exploratory generative campaign | `tooling test ... -TestFilter TestCategory=LongFuzz` | Explicit test harnesses; findings are recorded for review and CI checks error severity afterward |

The dispatcher [Invoke-SharpProofContainer.ps1](../eng/scripts/Invoke-SharpProofContainer.ps1) owns accepted commands and parameters. [contract.json](../eng/acceptance/contract.json) owns test parallelism and wall-time budgets. A successful selected test or feedback profile establishes only its selected scope.

The nightly fuzz runner rebuild uses the 600-second solution-build allowance. The
worker's default per-project wall-time budget remains 300 seconds; these measure
different boundaries. See [analysis limits](analysis-limits.md) before changing either
value.

## Lint and repository checks

Run all repository lint, spelling, package compatibility, and link checks inside
the unified canonical tooling image:

```sh
docker compose run --rm tooling lint
```

It writes reports under `artifacts/lint` and exits nonzero if a check fails. For
host Git worktrees or Windows PowerShell 5.1+/7+, use `.\ci.ps1 lint` or
`pwsh -File eng/scripts/Invoke-SharpProof.ps1 lint`. See
[quality gates](../eng/lint/README.md) for scope and individual checks.

## Parameters and test selection

The dispatcher defaults to `-Configuration Debug`, `-Target SharpProof.slnx`, no filter, and no supplied package feed. `pr` selects Release internally. `pr-gates` and `fuzz-nightly` require Release; coverage and packing build Release internally. `-Target` selects input for restore/build/test, rather than overriding specialized suites.

`-NoBuild` and `-Fast` are supported for `test`, `test-changed`, `semantic-tests`, `portable-tests`, `worker-tests`, and `package-tests`. `-NoBuild` requires existing outputs in the same workspace. `-Fast` disables build analyzers for development feedback; it does not remove generation or tests. `-ReuseTestHarness` is specific to `package-tests`. See [Invoke-SharpProofPackageTests.ps1](../eng/scripts/Invoke-SharpProofPackageTests.ps1) for package harness preparation and scheduling.

Change selection includes tracked differences and nonignored untracked paths. The comparison order is `-ComparisonRef`, `SHARPPROOF_CHANGED_BASE_REF`, `HEAD` for a dirty checkout, then `HEAD^` for a clean checkout. Selection follows project references, imports, linked inputs, and shared build files; uncertain ownership expands to the full graph. A first commit without `HEAD^` needs an explicit comparison. The dispatcher exposes the environment variable; script-only options are used in the persistent container:

```text
pwsh -NoLogo -NoProfile -File eng/scripts/Invoke-SharpProofChangedTests.ps1 -ComparisonRef origin/master -PlanOnly
pwsh -NoLogo -NoProfile -File eng/scripts/Invoke-SharpProofDevCheck.ps1 -Configuration Release -PlanOnly
```

`-PlanOnly` prints selection or the developer command plan without running the selected builds/tests. These script parameters are not dispatcher parameters. Sources: [changed-test selection](../eng/scripts/Invoke-SharpProofChangedTests.ps1), [developer check](../eng/scripts/Invoke-SharpProofDevCheck.ps1), and [command plan](../eng/scripts/Get-SharpProofDevCheckPlan.ps1).

## CI

Repository validation lanes are implemented in [ci.sh](../ci.sh) and mirrored on Windows PowerShell 5.1+ and PowerShell 7+ by [ci.ps1](../ci.ps1), which delegates to [Invoke-SharpProof.ps1](../eng/scripts/Invoke-SharpProof.ps1). The workflows fan them out to runners, manage the tooling image and artifacts, and coordinate dependency review, coverage merging and the final required check. Run the same validation lanes locally:

```text
./ci.sh ci                          # all 11 CI lanes in parallel with exact CI parity + 100.00% coverage merge
./ci.sh ci --jobs 4 --merge-master  # parallel CI over a detached synthetic merge of HEAD + origin/master
./ci.sh ci build repository         # named CI lanes with exact CI parity
./ci.sh preflight                   # impacted CI gates vs origin/master (--base <ref>, --plan, --full)
./ci.sh doctor                      # verify local tooling image freshness, upstream drift, and container doctor
./ci.sh --ci-parity --clean-cache preflight
./ci.sh                             # build the image, every PR lane in order, then the coverage merge
./ci.sh build worker-b              # just these lanes
./ci.sh --list                      # the PR lanes (ci.yml's matrix)
```

On Windows PowerShell (including linked Git worktrees), run the same commands through `.\ci.ps1` (for example `.\ci.ps1 ci`, `.\ci.ps1 ci -ParallelLanes 4 -MergeMaster`, `.\ci.ps1 ci build`, `.\ci.ps1 ci projects`, `.\ci.ps1 ci repository`, `.\ci.ps1 ci coverage`, `.\ci.ps1 preflight`, `.\ci.ps1 doctor`, or `.\ci.ps1 --ci-parity --clean-cache test -Target ...`).

- `ci` mirrors all 11 GitHub Actions lanes in parallel (`--jobs N` / `-ParallelLanes N`, defaulting to `max(1, min(4, CPUs / 4))`), giving every lane exact CI parity (`4 vCPU`, `12g RAM`, `4g tmpfs`, `GITHUB_ACTIONS=true`, `SHARPPROOF_CONCURRENCY_LEASE=0`, unique `COMPOSE_PROJECT_NAME`, and isolated throwaway NuGet/`.dotnet` volumes cleaned up on exit), printing live status and a finish-ordered timing table (`artifacts/ci-run/timings.md`), and running `tooling coverage-merge -MinimumLinePercent 100` inside the unified container when all 11 lanes pass. Pass `--merge-master` / `-MergeMaster` to run against a temporary detached Git worktree containing a synthetic merge of `HEAD` + `origin/master` (never modifying your branch or working tree, failing fast on dirty files or conflicts, and cleaning up the worktree automatically).
- `preflight` inspects changed files relative to `origin/master` (or `--base <ref>`) via [Get-SharpProofPreflightPlan.ps1](../eng/scripts/Get-SharpProofPreflightPlan.ps1), checks for stale-base or shared-gate drift (`tests/SharpProof.Gates/Corpus/*`, `eng/container/toolchain.json`, `eng/lint/package*.json`, `eng/Versions.props`, and files overlapping with `origin/master`), verifies local tooling image freshness, and runs the impacted CI gates (full Release analyzer build without `-Fast`, `format-check`, `coverage-changed`, cross-project `corpus` / `FixedSemanticEdges` / API evidence / architecture checks, `layout`, `docs`, `lint`, `tooling-regressions`, and packaging checks). Pass `--plan` to inspect selected gates without running Docker, or `--full` to mirror every CI lane and the merged 100% coverage floor.
- `doctor` checks host image availability and label parity, reports upstream drift (non-blocking when offline), and runs container `tooling doctor` to verify `/opt/sharpproof/toolchain.json`, `/opt/sharpproof/tooling-fingerprint.json`, `/etc/sharpproof/container-contract.json`, and the installed `libz3.so` size against the workspace's `eng/container/` and `eng/lint/package*.json` pins.
- `--ci-parity` mirrors CI's resource limits and environment (`SHARPPROOF_CONTAINER_CPU_LIMIT=4`, `SHARPPROOF_CONTAINER_MEMORY_LIMIT=12g`, `SHARPPROOF_TMPFS_SIZE=4g`, `GITHUB_ACTIONS=true`, `SHARPPROOF_CONCURRENCY_LEASE=0`, and `SHARPPROOF_CI_PACKAGE_VERSION=0.0.0-ci.1.1` unless overridden).
- Local `ci` lanes and `--clean-cache` use fresh RAM-backed NuGet and `.dotnet` volumes via [compose.clean-cache.yaml](../eng/ci/compose.clean-cache.yaml). This keeps package downloads and extraction off the Docker disk while testing cold restores. Docker allocates memory as files are written and releases it when the last container detaches. A later container in the same lane may need to download packages again.
- The cache limits default to 4 GiB for packages (`SHARPPROOF_RAM_NUGET_SIZE`) and 2 GiB for `.dotnet` including the HTTP and plugin caches (`SHARPPROOF_RAM_DOTNET_SIZE`). These volumes share the lane's memory budget with the 4 GiB `/tmp` workspace and the build.

The [CI workflow](../.github/workflows/ci.yml) starts all 11 lanes after the plan passes. On pull requests, the plan reviews dependencies before checkout. It compares the hosted matrix with `./ci.sh --list` even if dependency review fails. Either failure blocks `build-and-test`.

Pull request plans share a GitHub concurrency queue. GitHub admits plans in the order they enter the queue, so priority follows CI submissions rather than the date a pull request opened. A new commit still cancels the older run of that PR. Other events use independent plans.

One plan at a time checks the latest 100 PR runs for older jobs waiting for runners. It releases the full matrix as soon as those jobs have started, even while their tests continue. This leaves spare runners available to newer PRs. The plan checks every ten seconds for up to three minutes. An unavailable API or a timeout releases all lanes with a warning. The required checks and the local lane list stay the same.

- `build`: `security -IncludeIsolatedCoverage`, which runs the dependency audit, builds the complete Release solution with all analyzers and `-warnaserror`, and collects isolated `Attributes` and Fuzz-console coverage directly over that Release build, followed by `format-check`, which checks C# whitespace and PowerShell and shell lint and formatting (leaving C# code style to that build).
- `worker-a4`, `worker-b`, `projects`, `gates-corpus-b` and `gates-shards` run `coverage -CoveragePart Semantic -TaskGroup <group>`. The lane-to-group mapping is in `ci.sh`. Each lane builds only its task group's closure, without analyzers. CI runs `SharpProof.Fuzz.Tests` with the two Gates shards selected by class prefix (`GatesShardsCI`) and the remaining project suites in `ProjectsWithoutFuzz`. The `projects` lane checks the API inventory and catalog reports generated during coverage and includes them in its summary and artifact. To reproduce just those tests locally, run `tooling test -Target SharpProof.ApiEvidence.Tests.slnf -TestFilter 'FullyQualifiedName~DotnetApiInventoryTests|FullyQualifiedName~ApiSpecRuntimeOracleTests'`.
- `package-0`..`package-2` run `coverage -CoveragePart Package -PackagePartitionCount 3 -PackagePartition <n>`. Each test filter, heaviest first, goes to the partition with the least estimated time for its class. Cases renamed with `TestName=` and multi-case parameterized methods whose names match the exact-filter syntax are placed individually; other parameterized methods stay together. `eng/scripts/package-test-seconds.json` estimates seconds per case for expensive tests and fixtures that run many shorter consumer builds in sequence. Unlisted cases weigh 100 milliseconds in both partition assignment and shard ordering. Shards that need more than half of a partition’s slots start first so smaller shards can fill the remaining slots. Estimates affect scheduling only.
- `gates-corpus-b` also runs `docs`, `layout`, and the tooling and consumer-baseline regression suites.
- `self-apply` runs SharpProof's own analyzer over `src/` and the package-backed samples (skipping the .NET and code-style analyzers that `build` already enforces).
- `perf-self` (in `nightly`): the same `src/` builds with `SharpProofVerify=true`. It packs the verifier from the bootstrap build and imports it into each build, so the worker runs on SharpProof's own code with the response cache off. Build exit codes go to `artifacts/perf/self-builds.json`. Refuted claims, timeouts and cost changes never fail it, because the input changes with every commit; it fails only when the tooling itself fails or no project publishes a result.
- `repository`: `tooling lint`, `coverage -CoveragePart Semantic -TaskGroup GatesRepositoryCI`, and an in-container Grype scan (`tooling scan-image`) of the unified tooling image, which a pull request skips when it changes neither the image nor the scan. `GatesRepositoryCI` runs the snapshot workflows and the remaining Gates shard in separate test hosts using the same build.

The 11 lanes run .NET with `DOTNET_TieredPGO=0`, which spends less CPU on their short-lived processes; other commands, including `nightly` and its performance measurements, keep the runtime default.

The multi-check lanes (`build`, `gates-corpus-b`, and `repository`) run every component check and then fail if any failed. `gates-corpus-b` and `repository` run their checks side by side, after one short container has created the volumes they share.

The required `build-and-test` check waits for every lane, the plan, dependency review on pull requests and tooling image publication on master pushes. Each test suite runs once under the coverage collector with the filter `TestCategory!=Performance&TestCategory!=Coverage`, so CI also runs `Corpus` tests.

On the first attempt, each coverage lane checks once after uploading its evidence. A runner that sees all ten shards downloads them and runs `./ci.sh coverage` with its existing tooling image. The required check verifies that every expected lane supplied a nonempty `lines.tsv`. It reuses the passing summary only if the downloaded paths and contents match the merged inputs. On a rerun, a mismatch or a missing result, the required check prepares tooling and runs the same merge itself. Local CI runs that command directly after the lanes finish.

The final job lists completed jobs by finish time in the run summary and saves `timings.md` in the coverage artifact. Compare the start and finish columns to distinguish a late start from slow execution. Tooling setup and `ci.sh` are parts of the job duration. The report excludes jobs still running when it was collected. To include the final check or inspect an earlier attempt, set `RUN_ID` and `ATTEMPT` and run the following from the checkout.

```bash
gh api --paginate --slurp "repos/alexyorke/SharpProof/actions/runs/$RUN_ID/attempts/$ATTEMPT/jobs?per_page=100" |
  python3 eng/ci/timings.py
```

Other lanes: [nightly.yml](../.github/workflows/nightly.yml) runs `nightly` and `fuzz-0`..`fuzz-5`, [release.yml](../.github/workflows/release.yml) runs `release-packages`, and every workflow builds its image with `image` and `image-key`.

## Coverage

```text
docker compose run --rm tooling coverage
```

[Invoke-SharpProofCoverage.ps1](../eng/scripts/Invoke-SharpProofCoverage.ps1) builds Release, runs the semantic and package tests with the Microsoft collector (Cobertura), and collects `SharpProof.Attributes` and the Fuzz console in their own test hosts. It reduces the reports to repository-relative line hits in `lines.tsv`, then writes per-project and total line coverage to `artifacts/coverage/summary.md`; a line is covered when any report hit it. CI splits the same work with `-CoveragePart Semantic|Package|Isolated`; each shard writes its own `artifacts/coverage/<shard>/lines.tsv`, and `./ci.sh coverage` merges whatever shards are present.

The only enforced floor is on that merge: `./ci.sh coverage` passes `-MinimumLinePercent 100`, so the lane fails when the merged total is below 100%. The floor is on the total over all projects; per-project percentages are reported but not gated, and a single shard is never checked. A run below the floor prints the 25 files with the most uncovered lines and writes every uncovered line to `artifacts/coverage/uncovered-lines.txt`. Because the merge covers whatever shards are present, a local merge of only some lanes can fall below the floor. `tooling coverage` passes no floor and only reports.

### Changed lines before a push

```text
docker compose run --rm tooling coverage-changed
docker compose run --rm tooling coverage-changed -Target src/SharpProof.Worker.Tests/SharpProof.Worker.Tests.csproj -TestFilter FullyQualifiedName~ReplayTests
```

`coverage-changed` compares the worktree with the merge base of `HEAD` and the origin's `master` (fetched, or `origin/master` when offline; `-ComparisonRef <commit>` overrides it). It runs the test project named after each changed `src/` project, or `-Target`, under the collector and lists every added or edited line that was instrumented and not run. It also names changed files those tests did not load, which it cannot judge. The result is feedback, not the gate: another test project may cover a listed line, and only the merged `./ci.sh coverage` enforces the floor. `SharpProof.Attributes` is collected separately and is not judged here.

## Tooling image

CI first tries `./ci.sh image-pull` for the current `eng/container` and `eng/lint/package*.json` tree. A verified pull skips all three native cache downloads. If verification or the pull fails, the job restores native inputs and builds locally. On master pushes the publisher builds and attests a fresh image in parallel. A lane can use an earlier verified image for the same inputs. On a cold cache several lanes may build independently.

`./ci.sh image` builds the single unified tooling image with the default docker driver. It includes the .NET SDKs, PowerShell, Z3 native payloads, script tools, and lint tools (`node`, `npm`, `markdownlint`, `cspell`, `actionlint`, `zizmor`, `lychee`, `ApiCompat`), so every CI lane — including `repository` and `coverage` — runs in the exact same container image without a separate lint image or Docker socket mount. The `windows-native` stage, which compiles Z3 for win-x64 and win-arm64, takes about 14 of an uncached build's 15 minutes. With `SHARPPROOF_WINDOWS_NATIVE_CACHE` set to a directory, `ci.sh` reuses that stage's 53 MB `/payload` output from it through `--build-context windows-native=<payload>`, or saves a freshly built payload there. [setup-tooling](../.github/actions/setup-tooling/action.yml) keeps that directory in the Actions cache under `./ci.sh image-key`, which hashes the stage text, its base image, the [cross-build recipe](../eng/container/windows-native/README.md), and the `z3` section of `toolchain.json` (the only part the stage reads). `Prepare-NativePayload.ps1` still checks both DLLs against the pinned byte lengths, SHA-256 digests, and receipt provenance, so a cached payload must match what a fresh compile produces. Default-branch entries are readable by every pull request, and pull-request entries stay scoped to their own branch. Release tags and the weekly scheduled `build` lane skip the cache and compile from source, so the recipe keeps proving it reproduces the pins and releases never ship a cached payload; other scheduled lanes restore the cache. Base-image pulls and the rest of the image take under a minute, so no buildx layer cache is used.

## Corpus and native effect oracles

`corpus` prints a structured result with case counts, support counts, Unknown reasons, replay counts, and failures. [The corpus guide](../tests/SharpProof.Gates/README.md) describes the case universe and independent ratchets. Use `sp corpus-update -Configuration Release` only for an intentional observation refresh in a persistent workspace, then review the source changes. A finite task copy discards ordinary source edits.

The [Gates executable](../tests/SharpProof.Gates/Program.cs) also exposes five developer oracle modes: `exception-oracle`, `allocation-oracle`, `purity-oracle`, `capability-oracle`, and `effectcontract-oracle`. `tooling effect-oracles` runs all five over the selected methods and then, with `--source <source-id>`, over every method each pinned source declares; the nightly lane runs it after `corpus`. A `--source` report lists only contradicting rows. `blocker-census` lowers every method of every pinned source and writes `artifacts/corpus/blocker-census.md`: for each construct the frontend abstains on, the number of methods that report it and the number that report nothing else. A statement that cannot lower one of its operands is charged to the innermost operand that failed, such as a `typeof` argument, not to the call or operator around it. The second number is an upper bound on the gain from supporting that construct alone, because an abstaining operand hides blockers in its sibling operands. A method whose only blocker is a call into source code is also charged, in a second table, to the root cause below that call: the callee type's initializer, or the construct that blocks the callee's own body, followed through further calls. A body that exhausts the lowering work budget is reported as such, a declaration is labelled by its initializer, and a signature the lowering refuses names the feature, such as `async` or a `ref` parameter. `effect-census` does the same for the bodies that do lower exactly: it tabulates the effect sites that can keep them from being proved observably pure (writes outside locals, static reads, locks, and calls whose effects are observably impure). The individual modes are executable subcommands rather than `tooling` commands. Inside the canonical container:

```text
dotnet run --project tests/SharpProof.Gates/SharpProof.Gates.csproj -c Release -- exception-oracle --limit 5
```

Omit `--limit` or use zero for the full pinned method universe. Positive limits select method IDs in ordinal order and cannot exceed the universe size. A partial run is explicitly nonexhaustive. Reports include the universe hash/count, checked count, native outcomes/reasons, runtime observations, and reachable-source summary counts. [NativeEffectOracleGate.cs](../tests/SharpProof.Gates/Corpus/NativeEffectOracleGate.cs) consumes the compiler artifact and independently checks applicable IL/runtime witnesses. Some purity/capability/lock cases explicitly report an oracle as not run; a successful report is not a runtime witness for every effect verdict. These reports do not publish worker proof authority.

## Bounded fuzz campaigns

[Invoke-SharpProofFuzzCampaign.ps1](../eng/scripts/Invoke-SharpProofFuzzCampaign.ps1) combines a UTC-day rotating seed with [retained seeds](../eng/fuzz/retained-seeds.json). The current contract requests 10,000 rotating cases; the retained manifest requests 1,000 per seed. The total campaign cap is 1,000,000. The runner is rebuilt from clean exact-commit source, and source identity is checked again after rebuilding and after the campaign.

`tooling fuzz-nightly -Configuration Release` writes `artifacts/fuzz/nightly`. The script's advanced options are `-OutputDirectory`, `-RotatingSeed`, `-RotatingCases`, and `-RetainedCases`; zero case overrides use the configured budgets. Run advanced invocations in the persistent container. Output ownership is leased so overlapping writers cannot replace the same campaign. Each rotating/retained run produces `.stdout.json` and `.stderr.txt`; validated results feed `campaign.json`, including requested/observed counts, seeds, commit, and pass status. Missing, malformed, incomplete, or mismatched runner evidence fails the campaign.

Runner compilation retains `runner-build.stdout.txt` and `runner-build.stderr.txt`
under that output directory and uses the 600-second solution-build allowance. A failed
build prints bounded stream tails; exit 124 identifies the configured build timeout.
Retained invocations keep their 300-second limit and rotating invocations keep their
1200-second limit. The build fix does not change the campaign's seeds, case counts,
or worker proof budgets.

For a bounded individual replay, the fuzz executable accepts `--cases` (default 1,000, range 1..1,000,000), `--seed` (signed 32-bit integer, default `0x5A17`), and `--max-parallelism` (default 4, range 1..4):

```text
dotnet run --project tests/SharpProof.Fuzz/SharpProof.Fuzz.csproj -c Release -- --cases 1000 --seed 23063 --max-parallelism 4
```

Sources: [FuzzOptions.cs](../tests/SharpProof.Fuzz/FuzzOptions.cs), [FuzzRunner.cs](../tests/SharpProof.Fuzz/FuzzRunner.cs), and [evidence lifecycle](../eng/scripts/SharpProof.FuzzEvidenceLifecycle.ps1). A standalone replay does not produce a qualified clean-source campaign envelope. [nightly.yml](../.github/workflows/nightly.yml) schedules the full nightly profile and uploads its artifacts even on failure.

`--oracle resource-bounds` runs only the resource bound runtime oracle, which is off by default, so pull request lanes and the default runner never pay for it. It generates methods with nested loops, locals written in an enclosing loop, and allocations in loop headers and array dimensions. For each method it reads the proved cost from SP0060 and from the worker's verified program, then runs the compiled method at ten inputs and fails if a count exceeds either. Loop body entries, arrays and elements are counted by the same syntax tree rewritten with probes. The original build is measured in allocated bytes, which also sees allocations the probes do not mark. A proved bound that is too large to execute cheaply skips that input and is reported as `SkippedInputs`.

The campaign adds this as separate `resource-bounds-<seed>` runs on the rotating seed and each retained seed. They have their own case count and wall budget in [contract.json](../eng/acceptance/contract.json), and their own schema, validated by `Assert-SharpProofResourceBoundFuzzRunnerResult` in [the result validator](../eng/scripts/Assert-SharpProofFuzzRunnerResult.ps1). A failure's `Detail` names the metric, the proved bound and the input. The same `--seed` and `--cases` reproduce it, and `ViolatingCases` counts every failing case, past the 64 retained failures. The oracle does not generate source calls beyond one helper, constructors, delegates, recursion or a type or module initializer, so it says nothing about the bounds of those shapes. An Unknown result has no bound, so it is not executed.

## LongFuzz exploration and finding review

The six Explicit harnesses and their feature families are described in [container development](container-development.md#long-running-fuzz-campaign). They share the process's wall-clock budget; remaining time is apportioned among harnesses. Environment defaults in [LongFuzzSession.cs](../src/SharpProof.Worker.Tests/LongFuzz/LongFuzzSession.cs) are:

| Variable | Default | Meaning |
| --- | --- | --- |
| `SHARPPROOF_LONGFUZZ_MINUTES` | `5` | Whole selected run's time budget |
| `SHARPPROOF_LONGFUZZ_SEED_START` | `1` | First generated case seed |
| `SHARPPROOF_LONGFUZZ_SEED_END` | `int.MaxValue` | Exclusive seed limit |
| `SHARPPROOF_LONGFUZZ_OUTPUT` | `artifacts/long-fuzz` | Evidence directory relative to repository root, or absolute path |

Replay needs the harness identity and seed together. `hits.jsonl` records claim, worker outcome/reason, CLR observation, details, and full source; `hits/*.cs` preserves standalone sources with a header. `stats-<harness>.json` refreshes every 50 cases and at completion. `events.log` records live annotations. Sources can receive numeric suffixes when multiple findings share a harness/seed/kind.

The NUnit harnesses record findings and continue. The `fuzz-<n>` lanes of [ci.sh](../ci.sh), scheduled by [nightly.yml](../.github/workflows/nightly.yml), fail on error-severity findings; CI uploads the findings either way. It runs nightly or manually with six shards, disjoint 250,000-seed ranges, a default 300-minute budget per shard, manual range 1..320 minutes, and a 350-minute job timeout. It is advisory and does not run on PRs. Review errors and warnings separately; an unobserved refutation on a finite CLR input grid does not by itself establish an incorrect refutation. Turn a confirmed finding into a focused deterministic regression before editing expectations.

## Packed qualification and evidence inspection

`pack` exports the exact three-package graph to `artifacts/container-packages`; it requires clean exact-commit source. Run `package-tests` and `samples` against those bytes. The sample harness checks eight package-only projects, expected diagnostics, strict Proven claims, and mixed typed outcomes; see [samples](../src/samples/README.md).

[Release process](../eng/release/README.md) describes tag publication. Keep the uploaded package artifact's source identity with consumer results. [Golden tests](../tests/golden/README.md) documents all four fixture stages and guarded original-workspace updates.

When inspecting CI, begin with the failing phase's summary, source SHA, requested scope, and artifact name. Then inspect bounded failures in the matching report and timings. Keep raw corpus observations, coverage counts, bounded fuzz campaign evidence, and exploratory findings distinct: they establish different claims and have different stopping conditions.
