# SharpProof audit handoff · 2026-12-18

**Keep this notes-only branch separate. Never merge `handoff` into `master`.** Its source tree is old. Read the [current agent instructions](https://github.com/alexyorke/SharpProof/blob/master/AGENTS.md) in the implementation checkout.

The owner paused the continuing goal and asked for this handoff. On resumption, continue the **source-calls** gap until no actionable cases remain. Report any remaining policy blockers explicitly. The next step is to finish the already audited extension-block change, then investigate async local functions. No source-call PR was open at this checkpoint.

## Start here

| Checkout or ref | State verified on 2026-12-18 |
| --- | --- |
| `C:/w/PurelySharp` | Clean `master` at `ed600e2ee05198109bab0178d19bdc96cec7735b`, matching GitHub after [#695](https://github.com/alexyorke/SharpProof/pull/695). |
| `%USERPROFILE%/.codex/worktrees/struct-field-stores/PurelySharp` | **Active implementation checkout.** The directory name is historical. Local branch `codex/source-extension-receivers`, HEAD `cefb6aaa190edac4778e7d9b113d8cc0057fc743`. No upstream or PR yet. Both commits are required. |
| Work in that checkout | Keep the uncommitted `SEMANTICS.md` paragraph and the `in-progress` status in `tests/oss-corpus/audit-backlog.json`. The report is complete. The snapshot, history, backlog note, final checks, push and PR are pending. |
| Other GitHub refs | Preserve `archive/codex/hm-inference-prototype` at the owner's request. [#693](https://github.com/alexyorke/SharpProof/pull/693) and [#694](https://github.com/alexyorke/SharpProof/pull/694) were separate Dependabot CodeQL updates. Recheck current state. Old local staging branches, remote-tracking names, stashes and ignored probes are not a merge queue. |

Use `git worktree list` to find the active checkout, then run these there. Preserve the two local commits and the two uncommitted edits. Stay on this branch through the documentation commit. Leave unrelated worktrees alone.

```powershell
git status -sb
git log -3 --oneline
git diff -- SEMANTICS.md tests/oss-corpus/audit-backlog.json
git fetch --no-tags origin master
git rev-parse HEAD origin/master
git diff --stat origin/master...HEAD
gh pr list --repo alexyorke/SharpProof --state open
```

A fresh clone lacks the unpushed commits, worktree edits, corpus and diagnostics. On this machine use the shared Git repository to access the branch. If transferring machines, carry the branch and working diff separately. If they are unavailable, start from current master and use the behavior and regression cases below to reconstruct the change. Do not claim the local audit for a different tree.

## Non-negotiable checks

- **No false proofs.** Preserve exact earlier expansions. When using an unknown call, model evaluation order, faults, writes, aliases, exposed storage on both exits, and unchecked contracts. Never assume purity, non-null results, successful completion or a precondition that was not bound. Keep the advisory and verifier paths distinct.
- **Keep the existing type-initialization policy.** The owner explicitly decided this. Do not reopen that question, bypass the check, or count policy refusals as solved. See [the design](https://github.com/alexyorke/SharpProof/blob/master/docs/design/type-initializer-effects.md) and [SEMANTICS.md](https://github.com/alexyorke/SharpProof/blob/master/SEMANTICS.md).
- Before pushing a lowering change, compare the full 100-repository audit with a verified master baseline. Require zero previously exact methods **and** non-methods lost. Investigate any added or removed keys, timeouts, analyzer exceptions, missing inputs or build failures. Compare individual records. A net increase can hide losses. Keep the timeout, work limits, canonical expectations and 100% merged line-coverage floor intact.
- Use the canonical Linux amd64 tooling container for repository .NET, PowerShell, tests, formatting, packaging and acceptance. Keep the pinned SDK and `eng/common` intact. Use one isolated task at a time per checkout. Leave resource limits to Docker.
- Use a `codex/` implementation branch, one finished change at a time. The owner authorized commit, push, ready PRs and squash auto-merge. Fix failures through merge, verify the merged tree and fast-forward clean local master. Keep notes on `handoff` only.

## Finish the extension-block change first

1. Verify the refs above and read `artifacts/oss-audit-report/comparison.md` **before starting any new audit**. `artifacts/oss-audit-baseline/` is the full #695 report for the tree merged to master. `artifacts/oss-audit-report/` is the corrected candidate. Preserve both, including `summary.json`, `methods.jsonl` and `non-methods.jsonl`. The latest report replaced the failed run. It was written around 12:12 UTC. No repeat is needed solely because the session ended. If the audited code or base changed, revalidate tree identity or regenerate the baseline and comparison.
2. Review both commits. `0452781ad` added C# extension-block handling. Alone it lost **53 methods and 23 other entries**. Language-ext gained 21 and lost 21. `cefb6aaa1` restored all 76 by limiting the new restrictions to the opaque fallback. Never ship the first commit alone. The corrected comparison and a separate ordered key-by-key read of all 1,980,813 entries agree.
3. In `TotalSourceCallSession.cs` and `RoslynTotalProgramLowerer.Calls.cs`, preserve existing property and method expansion. A by-value extension receiver is evaluated once before the arguments and can be null. Computing it can throw. The fallback requires an admitted enclosing static class, no bound preconditions, no by-ref or ref-like receiver and no ref-like result. Keep static extensions on their existing path. Regressions in `TypedSourceCallLoweringTests.cs` and `UnexpandedSourceCalleeTests.cs` cover null receivers, argument faults, output invalidation, inlining, generic outputs and checked versus unchecked contracts. The pinned test Roslyn uses `LanguageVersion.Preview`. Do not upgrade it for this.
4. The corrected implementation passed 3,849 frontend, 822 focused worker and 141 blocker census tests. Run the outstanding documentation and repository checks below, including canonical corpus/replay tests. Refresh the snapshot with code commit `cefb6aaa1` once. Add the measured deltas and limits to `docs/analyzer-audit.md` before “Seventh pass (50 repositories)”. Update the backlog note, return `source-calls` to `open` because gaps remain, and render and check the generated page.
5. Commit only the five documentation and tracking files listed below. Fetch master again and confirm the code and baseline still match. Push, open the PR, enable squash auto-merge and watch all checks. If any implementation change is needed, repeat the full comparison before pushing. A test-only correction still needs tests and CI.
6. Once merged, compare the audited PR tip with the new master tree. Only after equality is verified, archive the former baseline and copy the successful full report to `artifacts/oss-audit-baseline/` for the next branch. Keep the original report until the copy is verified.

## Measurements to record

| Measure | Merged #695 | Local `cefb6aaa1` |
| --- | ---: | ---: |
| Exact methods / 855,133 | 577,363 | 577,404 |
| Exact other entries / 1,125,680 | 832,113 | 832,115 |
| Exact total / 1,980,813 | 1,409,476 | 1,409,519 |
| Ranked source-call methods | 1,696 | 1,626 expected |
| Sole source-call methods, all labels | 1,944 | 1,880 |
| Sole source-call other entries | 628 | 626 |
| Source calls plus other blockers, methods | 10,354 | 10,347 |
| Source calls plus other blockers, other entries | 166 | 166 |

The candidate covers 100 repositories and 3,067 projects with no compile errors, missing references, failed builds or missing inputs. Zero entries were lost, added or removed. Gains were 21 methods in language-ext, 12 in Elsa, six in RestSharp, one in Refit, one in DSharpPlus and two language-ext conversions. Of the 41 methods, 34 had only source-call blockers and seven had mixed blockers.

The ranked count uses the 400 most frequent sole labels and the **first matching** item in `audit-backlog.json`. Confirm the generated number on render. Of the 70 departures, 34 became exact, 30 changed reason and six dropped below the cutoff. New reasons were 15 interface, six class and one struct parameter references, plus eight method references. The ranked row alone cannot establish completion. For the full counts apply the same ordered patterns to each entry's labels in both JSONL files. Key on repository, project including target framework, file, line, method and kind. Keep duplicates. A raw substring count also picks up other backlog categories.

## Remaining source-call work

**Policy accounting.** Matching the remaining sole-blocker keys against earlier local traces found failed type-initialization checks on 757 methods and 549 other entries. Examples include 304 Spectre.Console methods, 91 OoplesFinance methods, 66 MessagePack methods and 441 LiteDB lambdas. A further 29 methods hit initialization on a conversion operator, 28 in MassTransit and one in language-ext. A failed check can coexist with other refusal reasons. These counts are diagnostic matches, not a prediction of recoverable entries. Keep these separate from the ranked `static-state` row.

**Next experiment.** In the active checkout, `artifacts/source-terminal-local/` has three untracked draft files based on the corrected extension code. They have **not been built, tested or audited**. Compare each with its counterpart in `src/SharpProof.Frontend/` or `src/SharpProof.Frontend.Tests/`. Port the differences onto a fresh branch after the extension merge. Avoid overwriting newer source. The draft changes `RunsUnexpanded`, adds `ImmediatelyReturnsTask`, and proposes `AnAsyncLocalWithCapturedReferencesRequiresADirectReturn`. The separate instrumented `artifacts/terminal-stage/` is diagnostic only. Never commit files from either directory directly.

- Investigate 59 direct returns of parameterless async local calls, including Reactive `AsyncObserver.CoreAsync()`. Start with `Buffer.cs` and `Window.cs`. The caller should be a synchronous ordinary class method returning the exact same framework task type. Check the direct return, complete capture inventory, absence of earlier closure exposure, by-ref owner inputs, custom builders, implicit cleanup, conversions, handlers and any postcondition that reads captured cells. Preserve all possible effects, including a throw. Assume neither completion nor any particular result.
- Try positive and negative frontend, worker and census tests. Cover guard throws, nested captures, unknown tasks, callee preconditions, `using`, `finally`, storing the task and reading captured storage afterward. Respect the existing precise expansion path. Decline cases where safety is unclear. Read [captured storage](https://github.com/alexyorke/SharpProof/blob/master/docs/design/captured-storage.md) before broadening the rule. A captured reference can leave stale collection, identity and alias facts. Review `AnonymousFunctionCreation.cs`, `TotalLoweringContext.cs` and `RoslynTotalProgramLowerer.ReferenceInputs.cs`.
- The existing `artifacts/oss-audit-heap-stage/` traces, matched to surviving report keys, provide leads. After removing the initialization matches, 1,094 methods and 77 non-methods remain in the sole source-call group. The trace shapes overlap. They include 264 methods with ref-like arguments, 239 with local functions (81 async), 204 with dispatch and 66 with `params`. Reproduce against the current code before treating a trace as the cause.
- Start ref-like and dispatch investigations with Garnet `GarnetApiUnifiedCommands.cs`, Orleans `IValueSerializer.Deserialize` and `BitStreamFormatter.Format`, protobuf-net `MapSerializer.Write` and FASTER `IFasterEqualityComparer.GetHashCode64`. Distinguish unscoped caller storage from locals, newly constructed readers, temporaries, ref returns and storage passed through an inlined frame. Evaluate receivers and indices once. Preserve aliased writes on normal and exceptional exits.
- Other recurring leads include Reactive `Zip.Generated.cs` and `Amb.cs` local observers, QuestPDF `StartSemanticScopeWithNodeId` followed by disposal, Newtonsoft.Json `DynamicProxyMetaObject.GetArgs` and delegate creation, and the parameter/method-reference cases exposed by the extension change. For non-methods inspect BenchmarkDotNet validation lambdas, MudBlazor, MassTransit and `Bits.Set` in CSConsoleFormat.
- Re-rank after each merge. Trace both the first refusal and the deepest operation that failed. A source-call label can conceal an argument, conversion, dispose call or unsupported callee body. Revisit mixed blockers and the tail below the cutoff. A zero ranked count alone is insufficient.

## Broader backlog on merged master

The [live status page](https://github.com/alexyorke/SharpProof/blob/master/docs/audit-status.md), [ordered backlog](https://github.com/alexyorke/SharpProof/blob/master/tests/oss-corpus/audit-backlog.json) and [audit history](https://github.com/alexyorke/SharpProof/blob/master/docs/analyzer-audit.md) supersede these figures as changes land. This is the full open/design list at #695, ordered down the left column then the right. Counts are methods with one ranked reason. Continue source calls first unless the owner redirects.

| Item | Methods | Item | Methods |
| --- | ---: | --- | ---: |
| `static-state` (design) | 24,383 | `floating-point` | 2,475 |
| `anonymous-functions` (design) | 12,553 | `anonymous-objects` | 2,009 |
| `method-references` (design) | 7,285 | `events` | 1,984 |
| `assignments` | 7,139 | `unmodeled-locals` | 1,723 |
| `struct-values` | 6,970 | `source-calls` | 1,696 |
| `new-source-types` | 6,433 | `type-parameters` | 1,671 |
| `framework-calls` | 5,671 | `interpolated-strings` | 1,598 |
| `contract-targets` | 5,245 | `spans` | 1,294 |
| `collections-and-arrays` | 5,174 | `work-budget` | 1,101 |
| `patterns` | 4,367 | `field-initializers` | 1,028 |
| `captured-parameters` | 3,500 | `operators` | 1,007 |
| `framework-value-types` | 3,248 | `control-flow` | 896 |
| `conversions` | 2,911 | `await-values` | 659 |
| `strings` | 2,589 | `queries` | 349 |
| `class-members` | 2,500 |  |  |

At #695, 277,770 methods were inexact, 200,822 with one reason. Of the ranked reasons, 1,937 methods were unclaimed. Another 8,478 were below the cutoff. Start unclaimed triage with integer literals (311), struct instance references (247), nullable conditionals (109) and `sizeof` (101). The 70,949 declarations without a body are classified as `not-a-gap`. Catch variables are done.

For the next independent open work, investigate compound assignments/increments on unsupported fields, struct mutations and deconstruction, derived constructors, and the highest-count framework calls. Preserve the captured-storage and initialization design boundaries. Earlier broad lambda and method-group attempts produced false proofs. Keep NaN, infinity and rounding semantics explicit before attempting floating-point support.

## What already landed

- #621 set the 100% coverage floor. #658 and #664 improved audit speed. #659, #660 and #661 merged, including the old struct-field store work. Do not restart the retired `gap/struct-field-stores` branch. #665 handled parenthesized token writes. #666 added checks for parameter attributes and exported preconditions on referenced binary operators. Verify the specific operator kind before assuming wider coverage.
- #662–#689 brought bounded retries, generic and reference arguments, local receivers, conversions, async calls, delegate dispatch, span forwarding and related regressions. #672 recovered snapshot tests. See the merged history for individual changes. The older #654 computing `field` getter exception deserves care when revisiting initialization. Check current semantics and the non-method comparison before changing it.
- [#690](https://github.com/alexyorke/SharpProof/pull/690) added 2,161 methods and 475 other entries. [#691](https://github.com/alexyorke/SharpProof/pull/691) added 176 methods and one conversion. [#692](https://github.com/alexyorke/SharpProof/pull/692) added 180 methods and two constructors. [#695](https://github.com/alexyorke/SharpProof/pull/695) added 130 methods for local functions with scalar captures. Each comparison had zero losses. #695 covered all 60,687 measured lines. Its generated page records pre-squash code commit `312e9fe3a`.

## Runbook

Run from the implementation checkout. These are host PowerShell commands for Git and Docker orchestration. Repository scripts execute inside the container. The notes branch's older helper scripts predate the built-in comparison.

### Linked worktree on the original Windows machine

The linked checkout's `.git` file points to a Windows path. Supply a read-only Git directory and a temporary Linux pointer for container tasks. Verify `git rev-parse --git-dir` first. On a regular clone use the standard tooling image setup from the current repository and set `$mounts = @()` instead. The local image and volume below are machine-specific.

```powershell
$env:COMPOSE_PROJECT_NAME = 'sp-struct-field-stores'
$env:SHARPPROOF_TOOLING_IMAGE = 'sp-tuple-tooling:local'
$gitDir = (git rev-parse --absolute-git-dir).Replace('\','/')
if ($gitDir -ne 'C:/w/PurelySharp/.git/worktrees/PurelySharp') { throw 'Check the linked worktree Git path first' }
$pointer = Join-Path $env:TEMP 'sp-struct-field-stores.git'
[IO.File]::WriteAllText($pointer, "gitdir: /git-common/worktrees/PurelySharp`n", [Text.UTF8Encoding]::new($false))
$mounts = @('--volume','C:/w/PurelySharp/.git:/git-common:ro','--volume',"${pointer}:/workspace/SharpProof/.git:ro")
docker volume inspect sp-oss-corpus --format '{{.Name}}'
```

### For the next full comparison

Capture inputs are outside Git. The original machine has the `sp-oss-corpus` volume. On a different machine follow the capture section of the current audit history. Start with a known master report from the same inputs. If missing, run a clean master audit in an isolated checkout without a baseline, then copy its complete report into the candidate's `artifacts/oss-audit-baseline/`. Never use a filtered or instrumented run as a baseline. Save the current report before rerunning because this command replaces it.

```powershell
docker compose run --rm @mounts --volume sp-oss-corpus:/workspace/SharpProof/artifacts/oss-audit:ro --env SHARPPROOF_OSS_AUDIT_PARALLELISM=6 tooling oss-audit
if ($LASTEXITCODE -ne 0) { throw 'Inspect the audit and comparison before continuing' }
Get-Content artifacts/oss-audit-report/comparison.md
```

Use six workers here and let the audit run alone. Recent full runs took roughly 12 minutes. Eight workers alongside other builds caused a 10-second Actions Runner timeout. Check `ConvertToReferencedWorkflow`, `ConvertToOnTrigger` and ABP `SolutionModuleAdder.AddAsync` across target frameworks if budget or timing changes. Do not raise the timeout or add host memory monitoring. For research, `-OssSource 'language-ext,elsa-core'` selects repositories and `-OssOneFramework` samples frameworks. Isolate the output from the full report.

### Tests and release checks

Run sequentially and check every exit code. Adjust the filters to the affected code. The project-level test command uses a private container workspace.

```powershell
docker compose run --rm @mounts tooling test -Target src/SharpProof.Frontend.Tests/SharpProof.Frontend.Tests.csproj -Configuration Release
docker compose run --rm @mounts tooling test -Target src/SharpProof.Worker.Tests/SharpProof.Worker.Tests.csproj -Configuration Release -TestFilter 'FullyQualifiedName~UnexpandedSourceCalleeTests|FullyQualifiedName~CallPreconditionClaimTests|FullyQualifiedName~InSourceCalleeTests|FullyQualifiedName~RefOutSourceCalleeTests|FullyQualifiedName~RootReferenceParameterTests|FullyQualifiedName~MetadataOutArgumentTests|FullyQualifiedName~OriginalArrayLengthNineHitFindsCompiledClrWitness|FullyQualifiedName~LocalFunction|FullyQualifiedName~Captured|FullyQualifiedName~AnonymousFunction'
docker compose run --rm @mounts tooling test -Target tests/SharpProof.Gates.Tests/SharpProof.Gates.Tests.csproj -Configuration Release -TestFilter 'FullyQualifiedName~SnapshotUpdateReproducesTheReviewedCanonicalSnapshot|FullyQualifiedName~AnalyzerMatchesCanonicalCorpusAndReplayModes|FullyQualifiedName~CorpusUpdateCommandReproducesTheReviewedSnapshot|FullyQualifiedName~BlockerCensusTests'
```

#690 initially broke array witness replay and changed the canonical diagnostic for `OSS0237`. Preserve array identity and the advisory boundary. Check the tests above before proposing snapshot changes. If coverage rounds to 100.00% but fails, compare the covered and total line counts. The CI `coverage-lines-*` artifacts contain per-lane `lines.tsv` files. Union their hits by source file and line to find the gap.

### Snapshot and PR

Use the first command once for the measured code revision. For later candidates substitute their verified hash. After editing the history and backlog, run the remaining commands. Keep `docs/audit-status.md` generated.

```powershell
docker compose run --rm @mounts tooling dev -lc 'cd /workspace/SharpProof && pwsh -NoProfile -File eng/scripts/Update-OssAuditStatus.ps1 -Commit cefb6aaa1'
docker compose run --rm @mounts tooling dev -lc 'cd /workspace/SharpProof && pwsh -NoProfile -File eng/scripts/Update-OssAuditStatus.ps1 -Render && pwsh -NoProfile -File eng/scripts/Update-OssAuditStatus.ps1 -Check'
docker compose run --rm @mounts tooling layout
docker compose run --rm @mounts tooling format-check
docker compose -f compose.yaml -f eng/ci/compose.prebuilt-lint.yaml run --rm @mounts lint dev -lc 'cd /workspace/SharpProof && cspell lint --config cspell.json --no-progress --no-cache'
git diff --check
git status -sb
git diff --exit-code cefb6aaa1 -- src tests/SharpProof.Gates tests/SharpProof.Gates.Tests
```

The prebuilt lint command assumes the original machine's lint image. Use `docker compose run --rm @mounts tooling lint` for the standard lint task. Before committing, verify the current branch and the exact list of staged paths.

```powershell
git add -- SEMANTICS.md docs/analyzer-audit.md docs/audit-status.md tests/oss-corpus/audit-backlog.json tests/oss-corpus/audit-status.json
git diff --cached --check
git diff --cached --stat
```

After reviewing, commit the documentation, confirm a clean tree and unchanged master, then push `codex/source-extension-receivers`. Make the ready PR against `master` with the audit counts, limitations and tests. Enable squash auto-merge and monitor CI plus CodeQL. If auto-merge stalls, confirm all checks passed and the PR is clean, then use `gh pr merge <number> --squash --match-head-commit <verified-full-PR-head>`. Fetch master and run `git diff --exit-code <verified-full-PR-head> origin/master --stat` before reusing that report. Fast-forward the clean main checkout with `git merge --ff-only origin/master`. If trees differ, inspect the changes and establish a new verified baseline.
