# Handoff: state on 2026-12-13

This branch only holds notes. Do not merge it.

## The work in hand

1. Done: the merged line-coverage floor is 100% ([PR #621](https://github.com/alexyorke/SharpProof/pull/621), merged).
2. Done: faster coverage lane and corpus audit ([PR #658](https://github.com/alexyorke/SharpProof/pull/658), merged).
3. Open: tests from a commit that missed #628 ([PR #659](https://github.com/alexyorke/SharpProof/pull/659), squash auto-merge on; branch updated after #658, checks rerunning).

## Standing rules from the repository owner

- No method may stop being exact compared with an audit of master. Check this before pushing anything that can change the lowering.
- A false proof is the most serious defect.
- Open a PR for each branch of finished work, turn on squash auto-merge, and fix CI failures until it merges.
- Follow [AGENTS.md](https://github.com/alexyorke/SharpProof/blob/master/AGENTS.md): run .NET and PowerShell in the tooling container.

## Branches

| Branch | What it is | State |
| --- | --- | --- |
| `test/cover-guard-alias-writes` | PR #659. | Open. |
| `wip/snapshot-*` | Uncommitted files found in old worktrees, committed as they were. | Unreviewed and unbuilt. |
| `wip/cov-wt-detached` | Merge commits that were on no branch. | Kept for safety only. |
| `verify/combined` | The coverage work and an earlier form of the speedups together; the measurements ran on it. | Not for merging. |
| `measure/*`, `scratch/*`, other `test/*`, `docs/*`, `feature/*`, `fix/*`, `wip/*` | Older branches. | Checked on 2026-12-13: already in master, superseded, or measurement only. |

## Measured on 28 processors

| Run | Before | After |
| --- | --- | --- |
| Full local coverage | 15 min | 12 min 35 s |
| Semantic tests inside it | 496 s | 317 s |
| Coverage report merge | 51 s | 6 s, same 60,188 lines |
| Corpus audit, 100 repositories | about 9 min | 8 min 0 s |

- Coverage: 100.00%, 60,188 of 60,188 lines.
- Audit of the combined tree against master with #656: 855,133 method records, 546,549 exact on both, 0 gained, 0 lost. 1,125,680 non-method records, 823,940 exact on both, 0 gained, 0 lost.
- The package stage (about 4 min) did not get faster: 244 s before, 241 s and 270 s with four hosts and case-count weighing, which were taken back out. Its test cases run from a few seconds to 23 s, so balancing it needs per-case durations.

## Remaining

Watch #659 merge. If auto-merge does not fire on a clean PR, `gh pr merge 659 --squash`. Nothing else from this work is open.

## Open points to tell the owner, or to decide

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
- 53 old worktrees were removed on 2026-12-13. Those left belong to the main checkout, four Claude sessions and the open PRs at the time. No branch was deleted.
- Modified corpus submodule working trees and `audit-summary-2.txt` in the main session worktree. Leave them uncommitted.
- WSL on the original machine is set to 28 processors.

## Update 2026-12-13 (later)

- alexyorke/SharpProof#659 merged.
- alexyorke/SharpProof#660 (bare `default` literal and omitted struct arguments): corpus gate
  expectations updated and pushed, auto-merge on. Confirm it merged.
- Branch `gap/struct-field-stores` (WIP, no PR): plain stores into nullable and unmodeled struct
  fields. Targeted tests pass. Audit against master: +2,371 methods, +3,804 other entries, but
  **2 lost**: protobuf-net `src/protobuf-net/Meta/RuntimeTypeModel.cs:1390` `Compile` (two target
  frameworks) now reports `AuditTimeout: 10s`. No losses are accepted, so find out whether it is
  load noise or real extra work before opening a PR. Then run the corpus gates and the Frontend,
  Worker and Analyzer suites, merge master and refresh the audit status page.
