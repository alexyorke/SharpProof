# Handoff: state on 2026-12-13

This branch only holds notes. Do not merge it.

## The work in hand

1. Raise the merged line-coverage floor to 100% and merge it ([PR #621](https://github.com/alexyorke/SharpProof/pull/621)).
2. Speed up the coverage lane and the corpus audit, profile what is slow, and merge that too.

## Standing rules from the repository owner

- No method may stop being exact compared with an audit of master. Check this before pushing anything that can change the lowering.
- A false proof is the most serious defect.
- Open a PR for each branch of finished work, turn on squash auto-merge, and fix CI failures until it merges.
- Follow [AGENTS.md](https://github.com/alexyorke/SharpProof/blob/master/AGENTS.md): run .NET and PowerShell in the tooling container.

## Branches

| Branch | What it is | State |
| --- | --- | --- |
| `chore/coverage-floor-100` | PR #621, tip `551996c77`. Includes master up to `d3df31d52` (#657). | Pushed. CI not checked yet. Auto-merge is off. |
| `chore/faster-test-lanes` | The speedups: 3 commits on master, tip `8ae7ffd01`. | Pushed. No PR yet. |
| `verify/combined` | Both of the above together. The measurements below ran on it. | Pushed. Not for merging. |
| `wip/snapshot-*` | Uncommitted files found in old worktrees, committed as they were. | Unreviewed and unbuilt. |
| `wip/cov-wt-detached` | Merge commits that were on no branch. | Kept for safety only. |
| `measure/*`, `scratch/*`, `test/*`, `docs/*`, `feature/*`, `fix/*`, `wip/string-state-alias-check` | Older local branches that had unpushed commits. | Pushed for safety. Not part of the work in hand. |

## Measured on 28 processors

| Run | Before | After |
| --- | --- | --- |
| Full local coverage | 15 min | 12 min 56 s with `d2f78b9d3` only |
| Semantic tests inside it | 496 s | 312 s |
| Package tests inside it | 244 s | 241 s (the case-count balancing is meant to fix this) |
| Corpus audit, 100 repositories | about 9 min | 8 min 0 s |
| Coverage report merge | 51 s | 6 s, same 60,188 lines |

- Coverage on the combined tree: 100.00%, 60,188 of 60,188 lines, no uncovered lines.
- Audit of the combined tree against master with #656: 855,133 method records, 546,549 exact on both, 0 gained, 0 lost. 1,125,680 non-method records, 823,940 exact on both, 0 gained, 0 lost.

## Remaining, in order

### A. Verify the speedup branch

1. A timed full coverage run of `82659efdf` on `verify/combined` was in progress when this was written. See "Latest run" below. Expect 100.00% and a shorter package stage. It does not include the last commit, which deletes the raw reports after the merge; that step was only tried on copies of two reports, so check that a full run leaves no `*.cobertura.xml` in `artifacts/coverage` (files from earlier runs stay there until deleted).
2. Run format-check on `chore/faster-test-lanes`. It has not passed: it failed on the script formatting of an intermediate commit, which stops before the C# check, so the C# changes are unchecked. The last commit removes the badly formatted block.
3. Run lint (it passed one commit earlier) and layout.
4. Open the PR to master. Body draft: [handoff/pr-speedups.md](handoff/pr-speedups.md); replace `RESULTS`. Turn on squash auto-merge.

### B. Finish PR #621

1. Check the `build-and-test` check and fix what fails. It runs `./ci.sh`, which enforces the 100% floor. The local `coverage` command does not enforce it: read `artifacts/coverage/uncovered-lines.txt`.
2. Run format-check and lint on the tip if you change anything; they were not confirmed on the exact tip.
3. Replace the PR body with [handoff/pr-coverage.md](handoff/pr-coverage.md), filling in `RESULTS` from the measurements above.
4. Turn on squash auto-merge. Master requires branches to be up to date: `gh pr update-branch 621`. If auto-merge does not fire on a clean PR, `gh pr merge 621 --squash`.

Both branches change `eng/scripts/Invoke-SharpProofCoverage.ps1`. The changes cherry-picked cleanly, but whichever merges second needs master merged in.

### C. Open points to tell the owner, or to decide

- #654: a computing `field` getter runs as an unknown call even in types with only static field initializers, and in the analyzer. This departs from `SEMANTICS.md`; refusing instead would lose 10 non-method audit records.
- Type initializers: a source class with `[type-initializer]` is unsupported on purpose. Admitting it would add about 11,000 exact methods but contradicts a project rule. Owner's decision.
- Possibly an older analyzer weakness, not confirmed: `CancellationFlowAnalyzer` may not see `(token) = x;` as a write.
- Operator preconditions from referenced assemblies are not checked.
- The ranked coverage gaps are in `docs/audit-status.md` (generated; its loop is described at the end of that page) and `docs/analyzer-audit.md`.

## Commands

Targeted test, format, lint, layout, coverage (from a worktree root; set `COMPOSE_PROJECT_NAME` if two worktrees share a folder name):

```powershell
docker compose run --rm tooling test -Target <project> -TestFilter <filter>
```

```powershell
pwsh -NoProfile -File eng/scripts/Invoke-SharpProof.ps1 format-check
```

```powershell
pwsh -NoProfile -File eng/scripts/Invoke-SharpProof.ps1 lint
```

```powershell
pwsh -NoProfile -File eng/scripts/Invoke-SharpProof.ps1 coverage
```

### Audit and compare

The captured compile inputs are not in Git. On the original machine they are in the `sp-oss-corpus` Docker volume and in `artifacts/oss-audit` of the main session worktree; `handoff/fill-corpus-volume.sh` refills the volume. Elsewhere, capture them as `docs/analyzer-audit.md` describes.

```powershell
.\handoff\run-audit-vol.ps1 -Worktree <path-to-worktree> -Tag <tag>
```

The report lands in `<worktree>/artifacts/oss-audit-report`. Copy its `methods.jsonl` and `non-methods.jsonl` to `full<tag>-methods.jsonl` and `full<tag>-nonmethods.jsonl`, do the same for a run of master, then run `python3 handoff/compare-audits.py <master-tag> <tag>`. The saved master reports were in a temporary folder, so plan to make a new baseline (about 8 minutes).

## Local state not on GitHub

- Four stashes from older sessions, left as they are.
- The corpus inputs and audit reports described above.
- Modified corpus submodule working trees and `audit-summary-2.txt` in the main session worktree. Leave them uncommitted.
- WSL on the original machine is set to 28 processors.

## Latest run

In progress.
