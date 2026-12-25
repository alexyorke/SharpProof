# SharpProof audit handoff · 2026-12-22

**Keep this notes-only branch separate. Never merge `handoff` into `master`.** Its source tree is old. Read the [current agent instructions](https://github.com/alexyorke/SharpProof/blob/master/AGENTS.md) in the implementation checkout.

The extension-block fix landed in [#697](https://github.com/alexyorke/SharpProof/pull/697). The direct return of an async local function landed in [#698](https://github.com/alexyorke/SharpProof/pull/698) as squash commit `86aeba2971c5346c940d557e8ef7ef00f39f5cec`. Source-generated native imports (`LibraryImport`) landed in [#699](https://github.com/alexyorke/SharpProof/pull/699) as squash commit `2a908acbf`. Plain statements before a directly returned async local function landed in [#700](https://github.com/alexyorke/SharpProof/pull/700) as squash commit `78606ae91`. The extensions-package `ValueTask` in a direct task return landed in [#701](https://github.com/alexyorke/SharpProof/pull/701) as squash commit `844e9bb4d`. The census `[type-initializer]` label now follows the verifier's rule in [#702](https://github.com/alexyorke/SharpProof/pull/702), squash commit `f52841379`. A call with an omitted null array outside the value domain landed in [#703](https://github.com/alexyorke/SharpProof/pull/703) as squash commit `5d641092e`. An `Interlocked` or `Volatile` call on a variable landed in [#704](https://github.com/alexyorke/SharpProof/pull/704) as squash commit `1fc279214`. A framework `out` call in a protected region or on a root `ref` or `out` parameter landed in [#705](https://github.com/alexyorke/SharpProof/pull/705) as squash commit `5c427460c`. A framework struct constructor as an unknown call that builds an unknown value landed in [#706](https://github.com/alexyorke/SharpProof/pull/706) as squash commit `d11683880`. A declared constructor of an unmodeled source struct as an unknown call landed in [#707](https://github.com/alexyorke/SharpProof/pull/707) as squash commit `cadb2ddbf`. A branching value stored to a property of `this` landed in [#708](https://github.com/alexyorke/SharpProof/pull/708) as squash commit `4443935a6`. A branching value stored through the receiver of an object of a reference type landed in [#709](https://github.com/alexyorke/SharpProof/pull/709) as squash commit `ba3c3e98a`. A coalescing assignment to a property or a field of an object landed in [#710](https://github.com/alexyorke/SharpProof/pull/710) as squash commit `3b0c5e175`. When asked to resume **source-calls**, continue through the remaining actionable cases and report policy blockers separately. A compound assignment or increment of a property with accessors landed in [#711](https://github.com/alexyorke/SharpProof/pull/711) as squash commit `b02c2773d`. A store to an `init` accessor of an auto-property landed in [#712](https://github.com/alexyorke/SharpProof/pull/712) as squash commit `97f1b2e89`, and a compound assignment whose right-hand side branches, on a local or a parameter, in [#713](https://github.com/alexyorke/SharpProof/pull/713) as `45f62b012`. A follow-up (a branching value stored to a `ref` or `out` parameter of the method being verified) is being developed in the linked checkout on `codex/ref-branching-stores`; nothing of it is pushed, so treat it as not started if that branch is absent. The OSS audit snapshot was re-baselined on a corpus rebuilt from the checked-in scripts in [#714](https://github.com/alexyorke/SharpProof/pull/714) (squash commit `a5d256785`). A branching value stored to a `ref` or `out` parameter landed in [#715](https://github.com/alexyorke/SharpProof/pull/715) (squash commit `af48321f8`). A target-typed creation of a class with an object initializer landed in [#717](https://github.com/alexyorke/SharpProof/pull/717) (squash commit `13309ae32`), and a class constructor with an `in` argument whose base class is not a source class in [#718](https://github.com/alexyorke/SharpProof/pull/718) (squash commit `0817fe560`). [#719](https://github.com/alexyorke/SharpProof/pull/719) corrected one claim in the #718 notes (the cause it named was never tested and was wrong). A struct passed by `in` to a class constructor that runs as an unknown call landed in [#720](https://github.com/alexyorke/SharpProof/pull/720) (squash commit `2aaae807b`), which is the real cause (see its section). A deconstruction of a framework tuple into locals and discards landed in [#721](https://github.com/alexyorke/SharpProof/pull/721) (squash commit `34b6ccda6`, see its section). Refined census labels landed in [#722](https://github.com/alexyorke/SharpProof/pull/722) (squash commit `b4b573e08`, see its section).

**Environment, 2026-12-19 and 20 (read before running anything in a container).** Docker Desktop updated itself from 4.101.0 to 4.103.0 at about 15:22 local time, during a whole-suite run, and came back with an empty data disk. The owner approved a rebuild and it is done: the tooling image `sp-tuple-tooling:local` and the lint image `sp-struct-field-stores-lint:local` (`docker compose build lint` with `SHARPPROOF_TOOLING_IMAGE=sp-tuple-tooling:local`) were rebuilt from `eng/container/Dockerfile` and `eng/lint/Dockerfile`, and the corpus was rebuilt from the checked-in scripts (the section on #714 below says how and what changed). At 15:50 the engine hung (the VM log shows a flood of `dns.leases` lines for `api.nuget.org`, then `docker version` gets no answer) while three corpus builds and the gates suite shared it; the owner approved a restart of Docker Desktop, and every image and volume survived it. Rules that came out of this: run corpus builds two at a time and never beside a test task; on a cold NuGet volume run a worker or gates task before the frontend task, because `GenuineNativePeIsAReadableUnsupportedPayload` needs the `Microsoft.Z3` package and the frontend task does not restore it; use `--user 0` to change files in `sp-oss-corpus`, because the SDK containers wrote them as root. The wrapper scripts of that session lived in its scratchpad and are gone; the Runbook commands are the reference.

## Start here

Read "Current state" below first; the table here describes an older point (the #698 merge).

| Checkout or ref | State at the #698 merge |
| --- | --- |
| `C:/w/PurelySharp` | Clean `master` at `8e0dbf072` (#740, the extensions package's `ValueTask` as an async root and the awaited `ValueTask` callee that does not expand), matching GitHub when last checked. #739 (the creation of an async iterator) is `e3fb6aa23`. #738 (a delegate-typed primary constructor parameter) is `dbcde07b8`. #737 (a static method group of the compilation) is `486b0d9b9`. #736 (a struct's primary constructor parameter) is `a3b542288`; #735 (the receiver of an extension block member) is `27d65d4ca`. #733 (an empty collection expression) is `4657ca15c`. #734 (the audit's framework API specs; no lowering change) is `0d8c50100`; #732 is `e3e2bbc6a`; #731 is `899aded00`; #730 is `a4ed77ae9`; #729 is `72dc99a0d`; #728 is `df6fdfe95`; #727 is `6429e6e41`; #726 is `75ab6a837`; #725 is `697dc3e45`; #724 is `a889c23bc`; #723 is `b5430b72f`; #722 is `b4b573e08`; #721 is `34b6ccda6`; #720 is `2aaae807b`; #719 (docs and backlog text only) is `44cb08bdd`. |
| `%USERPROFILE%/.codex/worktrees/struct-field-stores/PurelySharp` | Reuse this linked checkout for its local reports and probes. Its historical directory name is unrelated to the current work. Its branch changes with each task, so read `git status -sb` first. The local branch `codex/omitted-null-array-constructors` (commit `41b60e0bd`, never pushed) holds a change that has no effect on the corpus; do not ship it (see the #718 section). After #706 it held `codex/framework-struct-creations`, whose tree matches the #706 squash merge (do not submit it again). Start the next change with `git switch --no-track -c codex/<name> origin/master`. |
| Local reports in the linked checkout | `artifacts/oss-audit-baseline/` is a copy of the verified #740 report (`artifacts/oss-audit-baseline-8e0dbf072/`, audited commit `eb74c9e01`; the squash commit adds only the audit record, the status page and the backlog note; hashes in the #740 section). The #739 report is `artifacts/oss-audit-baseline-e3fb6aa23/` (audited commit `ee3e8a040`) with an extra copy `artifacts/oss-audit-baseline-739-copy/`. The first full report of #740, which lost 8 methods before the awaited callee fix, is `artifacts/oss-audit-report-740-first/`; `-740-subset1`, `-740-subset2` and `-740-subset3` are the two-repository (restsharp, refit) runs of that fix. The #738 report is `artifacts/oss-audit-baseline-dbcde07b8/` (audited commit `3d0270b3c`) with an extra copy `artifacts/oss-audit-baseline-738-copy/`; the #737 report is `artifacts/oss-audit-baseline-486b0d9b9/`.
| Other GitHub refs | Preserve `archive/codex/hm-inference-prototype` at the owner's request. Old local staging branches, remote-tracking names, stashes and ignored probes are not a merge queue. |

Use `git worktree list` to locate the linked checkout. Run these there. Stop and inspect unexpected local edits or differences from the baseline before starting a new branch.

```powershell
git status -sb
git fetch --no-tags origin master
git rev-parse HEAD origin/master
git diff --stat 1f361d8282e6bb473d3c4117d98b7ffda9eaabe6 origin/master
gh pr list --repo alexyorke/SharpProof --state open
Get-Content artifacts/oss-audit-baseline/comparison.md
```

If master has moved, check whether the audited inputs or implementation changed and refresh the baseline if needed. Once ready, use `git switch --no-track -c codex/source-async-local-returns origin/master` in the linked checkout. Start from the merged code. A fresh clone includes the implementation, tests and status snapshot but lacks the full corpus, local reports and draft files. See the runbook below.

## Non-negotiable checks

- **No false proofs.** Preserve exact earlier expansions. When using an unknown call, model evaluation order, faults, writes, aliases, exposed storage on both exits, and unchecked contracts. Never assume purity, non-null results, successful completion or a precondition that was not bound. Keep the advisory and verifier paths distinct.
- **Keep the existing type-initialization policy.** The owner explicitly decided this. Do not reopen that question, bypass the check, or count policy refusals as solved. See [the design](https://github.com/alexyorke/SharpProof/blob/master/docs/design/type-initializer-effects.md) and [SEMANTICS.md](https://github.com/alexyorke/SharpProof/blob/master/SEMANTICS.md).
- Before a lowering change merges, compare the full 100-repository audit with a verified master baseline. Push the branch and open the PR as soon as its targeted tests pass, so that CI runs while the audit does (the owner's instruction of 2026-12-20), and arm auto-merge only when the comparison is clean; see the loop in the #729 section. Require zero previously exact methods **and** non-methods lost. Investigate any added or removed keys, timeouts, analyzer exceptions, missing inputs or build failures. Compare individual records. A net increase can hide losses. Keep the timeout, work limits, canonical expectations and 100% merged line-coverage floor intact. The audit counts lowering, not proofs: when a lowering admits a new array or reference shape, also write a worker test with a callee that returns it under a branch and a claim the callee refutes, because a run can `Fail` where the audit shows only gains (see #733). Compare with the #734 report or later, since earlier reports could not see the framework's API specs.
- Use the canonical Linux amd64 tooling container for repository .NET, PowerShell, tests, formatting, packaging and acceptance. Keep the pinned SDK and `eng/common` intact. Use one isolated task at a time per checkout. Leave resource limits to Docker.
- Use a `codex/` implementation branch, one finished change at a time. The owner authorized commit, push, ready PRs and squash auto-merge. Fix failures through merge, verify the merged tree and fast-forward clean local master. Keep notes on `handoff` only.

## A user-defined conversion declared in another assembly, completed in #741

Merged as `dd7e8e2c9`. Such a conversion lowers as one unknown call. Census labels name a span, so these were
counted as `Literal of System_String` and similar. The first audit lost ABP `SolutionModuleAdder.AddAsync` to the work
budget; callee conversions now bind only in the first lowering (`CalleeExtension.MetadataConversion`). Final audit
against #740: 3,538 newly exact methods (2,408 distinct), 549 other entries, 0 lost, added or removed. Methods SHA-256
`6f791856…0662`, non-methods `c3b9604c…8ded`, summary `caf43fc5…6583`. Canonical corpus re-pinned (SP0002 279, SP0047
119). The local baseline `artifacts/oss-audit-baseline` is now this report.

## Events, collection expressions, floating point and strings, completed in #743, #745, #744 and #742

One combined full audit covered all four (and a final one with #746 matched it on every row): 15,134 newly exact
methods (6,580 distinct) and 4,373 other entries, 0 lost, added or removed, none over 10 s. Report hashes for the
baseline now in `artifacts/oss-audit-baseline`: methods `36d4f6ba…f634`, non-methods `78058ef7…4c88`, summary
`b4d4f367…a39a`. Canonical corpus is at SP0002 286, SP0047 112. Batching several branches into one audit saved most of
the audit time; merge them into a throwaway branch and compare by key.

## Audit speed, #746 (auto-merge armed) and the retry ladder

#746 gives the audit a 512 MB generation 0 budget and caches some strings (small gain). IrFactory locks are not
contended (891 of 571 million entries). Retries are the largest allocator; skipping repeat attempts saves about 8%
but moves labels of non-exact methods. The owner accepted label moves; a branch is being built and needs a full audit
(no method may stop being exact).

#747 (skip repeat retry attempts) passed a full audit (0 lost, 29 labels moved) but saves only 1.8% of allocation
on the full run; it waits for the owner's decision. #748 (auto-merge armed) fixes the worker tests whose tautology
control passed bodies that did not lower; write such controls with a probe early return.

Leads left open: string `+=` on property, field or element; string ranges and from-end indexing.

## Current state, 2026-12-22 (evening)

**Merged today, lowering changes each after a clean audit:** #754-#761, #762 (ask once per callee), #763 (label
catalog), #764 (type-parameter values: 2,922 methods and 514 non-methods newly exact, 0 lost), #765 (structured
labels) and #766 (large objects). #765 and #766 were audited together on current master: rows identical, 589 s.

**#767 (expression trees that capture nothing)** merged after a clean audit: 1,556 method rows and 36 other rows
newly exact, 0 lost. Its report is now `artifacts/oss-audit-baseline` in the struct-field-stores checkout.

**Lambdas, next.** In a six-repository sample of 4,202 lambda-only blocked methods: about 1,800 capture objects in
`async` methods (needs a soundness argument), about 800 are expression trees that capture something, the rest are
reads after exposure, loops, changed captures and local functions.

**Open question for the owner:** interface casts do not model `IDynamicInterfaceCastable`, as existing downcasts
do not.

**#768 (one lowering per body, per-call fallback; no retry ladder)** has auto-merge on. Full audit against the #767
report: 355 methods and 22 other rows newly exact, 0 lost; about 23,000 inexact method rows changed labels only.
The ladder guaranteed that a newer admission could not make a body stop being exact; now only the audit checks
that. Its report (`full-2` in the session scratchpad) becomes the baseline once #768 is on master; until then the
baseline is the #767 report.

**Merged:** #768 (one lowering per body), #769 (failing fuzz sources in the run log), #771 (expression trees that
capture), #772 (IDynamicInterfaceCastable false proofs), #773 (method groups on `this`), #774 (async captured
objects). Open with auto-merge: #775 (partial properties). Each lowering change had a full audit with no exact
entry lost; master after #774 has 3,914 more distinct exact methods than the #768 report.

**Since then, each after a clean full audit (0 exact lost):** #775 (partial properties), #776 (generic static method
groups, about 66 method rows), #777 (unbound extension method groups, about 390), #778 (plain reads from ref structs,
562 method and 243 other rows), #779 (class constructors with unsupported `params` arrays, 455 method and 9 other
rows; auto-merge on when written). The report of #779 is `artifacts/oss-audit-baseline` in the struct-field-stores
checkout; `-baseline.prev` is #778's.

**Merged 2026-12-23/24:** #782 (instance receiver method groups), #784 (System.Threading.Lock: graph built from a
model with nullable analysis off), #785 (volatile reads), #786 (string to `ReadOnlySpan<char>`), #787 (decimal
operators), #790 (audit speed: about 11% less wall time on a five-repository sample, identical rows), #792
(virtual and interface method groups: 0 lost, 1,889 method and 125 non-method rows).

**Also merged 2026-12-24:** #788 (foreach deconstruction), #789 (lambda reference captures). #793 (delegates over
methods with `Requires` count as unchecked calls) changes only that count, and is merged too.

**Baseline:** a combined audit of #788, #789 and #793 lost nothing (9,800 method and 729 other rows newly exact
against #785's report) and is now `artifacts/oss-audit-baseline` in the struct-field-stores checkout; #785's is
`oss-audit-baseline.785`.
A further large audit speed-up would need one lowering per
method across target frameworks; more workers or GC heaps did not help.

**Decided 2026-12-23:** keep `[EnforcePure]` rejecting a method that can throw a default-message framework exception,
even when it catches it (building the message takes a resource lock). Do not relax it.

**Also since:** #780 (static framework method groups). The nightly `RefutedNotObserved` warnings were test-harness
gaps, not false refutations; fix in #781.

**Span preconditions (checked 2026-12-23, not a soundness bug):** when a callee's `Requires` reads a span
(`t.Length > 0`), none of that callee's preconditions gets a claim, not even an unrelated `n > 0`; the call is
counted in `UncheckedCallSites`, and the caller's postcondition came out Unknown in the probes. Possible follow-up:
bind span `Length` in preconditions. String `+=` on properties and elements is done (#749).

**Owner decisions:** delegate conversions of methods with `Requires` count as unchecked calls (#793). Refactor items
3-4 are open (recommended: skip). Type-initialization policy unchanged.

**Owner decided 2026-12-24:** do not bind span `Length` in preconditions; those calls stay counted as unchecked.
**Refactors, asked for 2026-12-24:** item 2 is moot (#768 removed the retry ladder). Item 3 is #794 (work budget
and graph builders out of `TotalSourceCallSession`, identical audit rows; admission rules not split). Of item 4,
#795 splits the two large package integration test files; the expression lowerer is untouched. Both are merged.

**Nightly:** the runs through 2026-12-22 had FalseProven hits from before #759; one replayed seed is now Unknown.

**Approved refactor plan:** item 1 is done. Items 2-4 (retry table, splitting `TotalSourceCallSession`) only if the
owner asks; the prototype may make item 2 moot.

## Allocation and verification speed, 2026-12-24

#796 (auto-merge on) cuts audit allocation about 12% with identical rows; audit wall time did not measurably change.
Profiled ceiling: on an 8-repository, one-framework sample, repeat callee expansions took 230 of 456 classification
worker-seconds. Reusing a callee's lowering is designed but not started: high risk of changing rows, weeks of work, and
the owner decides. Also the owner's call: 12 workers (22% less wall on the sample, unmeasured on the full run) and
skipping compile diagnostics (about 7% of worker time). Splitting into processes and workstation GC did not help.

## Calls the census missed, 2026-12-24

#797 (auto-merge on) checks or counts calls with preconditions that the source does not spell: operators,
conversions, pattern members such as Dispose or Deconstruct, and conditional accesses. A foreach over an
enumerator with preconditions stays counted even when claimed. A bug hunt is logging more to BUGS.md on the
local branch codex/bug-reports (D:\w\sp-bughunt); nothing there is pushed or filed without the owner.

## Interlocked and Volatile calls on a variable, completed in #704

Branch `codex/framework-atomic-references`, code `b6d5d766b`, a docs commit, the snapshot and a CI fix `a502fc47b`, on top of #703. Squash commit `1fc279214`, tree identical to the PR head, 26 checks passed and auto-merge fired.

**Change.** A static method of `System.Threading.Interlocked` or `System.Threading.Volatile` with a `ref` argument was refused because a metadata method had no path to the validated-reference unknown-call retry that source methods already had. `InlineAtomicFrameworkCall` (now `InlineFrameworkReferenceCall`, in `RoslynTotalProgramLowerer.Calls.cs`, before `ExactVirtualTarget`) sends it there when its `ref` arguments name a local or a mutable field of the root's own `this`, and `Volatile.Read`'s `ref readonly` is taken as writable (`includeReadOnly` on `ReferenceArguments`, and `RefReadOnlyParameter` accepted in `OpaqueCall`). The result is unknown, the call may throw and change memory, and every variable it was given is forgotten before either exit. Preconditions are bound only to metadata methods without by-reference parameters, so these methods have none; the code keeps the call refused if one is ever bound.

**Audit.** Against the verified #703 report: 1,535 methods newly exact (751 distinct methods), 267 other entries, 0 lost, 0 added, 0 removed, 746 methods and 25 other entries changed label. Exact methods 579,100 of 855,133, exact entries 1,411,482 of 1,980,813. Largest gains: Orleans, Garnet, MassTransit, FASTER, LiteDB, Elsa, Sharding Core, Quartz.NET.

**CI caught what my local runbook missed.** `worker-b` failed three body-abstraction tests (`CompilerBodyAbstractionTests`, `CompilerFrontendInstructionBoundContractTests`, `CompilerOwnedBodyAbstractionEffectAdmissionTests`): they used `Interlocked.Increment(ref local)` as their unsupported void statement. They now use `double scale = 1.5; var unsupported = scale * scale;` as their scalar variants do. **My `verify.ps1` ran a focused worker list (about 960 tests). For any change that makes something lower, run the whole worker project, which is 10,978 tests and takes about 3.5 minutes: `sp.ps1 test -Target src/SharpProof.Worker.Tests/SharpProof.Worker.Tests.csproj -Configuration Release`.** Also expect existing tests that assert a refusal for the construct you admit (one frontend case in `UnknownReferenceCallsStillRequireIsolatedStorage` did).

**Baseline.** The verified #704 report is `artifacts/oss-audit-baseline/` in the linked checkout.

| File | SHA-256 |
| --- | --- |
| `methods.jsonl` | `5DF0F5DB8E3A4B4F15E38B88CA6B930877EA41E5068CC5791E75063247F4B09D` |
| `non-methods.jsonl` | `A29853BB1D25BDFAA34AD5505921A818091E498959A7B6E47C28358FF078B037` |
| `summary.json` | `8AEB8309DA8E13819D969198EA24080AE2948BB33F30C8B51F9DC6E17073B52E` |

**What remains.** 213 distinct methods still have an `Interlocked` or `Volatile` call as their only blocker: a static field (`Volatile.Write(ref _isUnloading, true)`, needs the type-initialization policy), an array element (`Interlocked.Add(ref slots[i], delta)`, needs the null and bounds checks ordered before the call) or a field of a field (`Interlocked.Increment(ref this.metrics.count)`).

## Corpus rebuilt and snapshot re-baselined, completed in #714

Branch `codex/rebaseline-oss-audit`, docs `a91ffd6c5` and snapshot `e83ddf3e6`, squash commit `a5d256785`, tree identical to the PR head, 26 checks passed (one skipped). Docs and snapshot only, no code.

**Why.** The Docker data disk was lost (see the environment note), and with it the `sp-oss-corpus` volume the audit reads. The audit of master on a corpus rebuilt from the checked-in scripts differs from the earlier report in four repositories, so the snapshot had to be re-measured before any later change could be compared with a baseline that can be reproduced.

**How the corpus was rebuilt.**

1. Sources need no download: all 100 pinned commits are in the cached module data of the `oss-csharp-submodules` worktree of the main checkout (`C:/w/PurelySharp/.git/worktrees/oss-csharp-submodules/modules/tests/oss-corpus/repos/<id>`; the folders under `tests/oss-corpus/repos` are empty on the host). Read them only with `git --git-dir=<that> archive --format=tar -o <id>.tar <pinned sha>` (pins from `git ls-tree HEAD tests/oss-corpus/repos/`, 4.7 GB extracted) and extract with Linux `tar` into a volume `sp-corpus-src`, one folder per id.
2. Run each repository's `audit` service from a copy of `tests/oss-corpus/builds/<id>/compose.yaml` in which `../../repos/<id>` is the `sp-corpus-src` volume with `subpath: <id>`, `../../build` and `../../locks/<id>` are absolute paths, and `../../../../artifacts/oss-audit/<id>` is the output (`sp-oss-corpus` with `subpath: <id>`). `docker compose -f <copy> run --rm audit`, two at a time. All 100 took 96 minutes (elsa-core 26, abp 23, semantic-kernel 17).
3. Check every `build-status.txt` for a non-zero target and every `missing.txt`.

**The steeltoe trap.** With the output on a named volume, steeltoe's dump copies the same shared source files from several project builds at once and the volume enforces file locks: MSBuild reports `MSB3026` ("cannot access the file"), the target exits 1, and 125 of the dumped paths differ from a clean run. The other 99 built cleanly on the volume. Rebuilding steeltoe with `/audit-out` bound to a host folder gave status 0, and that output was copied into the volume as root (`cp -a`, `--user 0`). A bind-mount rebuild of garnet, kavita, ilspy and restsharp was identical in content to their volume builds (a few nondeterministic generated-file paths aside).

**Result.** The audit of `45f62b012` on the rebuilt corpus, compared row by row (repository, project, file, line, method, kind) with the #713 report: every row present in both has the same exactness and the same labels (854,932 method rows, 1,125,083 other rows). Nothing was added. 201 method rows (104 exact) and 597 other rows (335 exact) are gone: garnet 109 and 77, kavita 78 and 358, ilspy 8 and 0, restsharp 6 and 162. The cause for garnet, kavita and ilspy is verified: their `.editorconfig` files mark those files `generated_code = true` (`metrics/HdrHistogram`, the released `Kavita.Server/ManualMigrations` folders, `Sha1ForNonSecretPurposes.cs`) and the audit does not classify such files; the rebuilt dumps list the configs and no input is missing. restsharp's missing rows are all in its source generator's output, which the dump keeps under `/audit-out/generated/` where the earlier report had it under `obj/Release/<target framework>/generated/`. Why the earlier corpus classified those files is not known; it is gone. Exact methods 591,544 to 591,440 of 855,133 to 854,932; exact entries 1,426,548 to 1,426,109 of 1,980,813 to 1,980,015. The status page's "Since" lines therefore read -104 and -439; that is the corpus, not a regression.

**Baseline.** The report of master on the rebuilt corpus is `artifacts/oss-audit-baseline-a5d256785/` in the linked checkout (superseded as the active baseline by the #715 report). Compile errors, missing references, failed builds and missing inputs are all 0 with 3,067 projects.

| File | SHA-256 |
| --- | --- |
| `methods.jsonl` | `25376ECE18CB5D5E3B522955A687D51688155802B1675DFED6996A758A582F08` |
| `non-methods.jsonl` | `D85BDBBC50533346029B87B8F164A3A6757583CDE6622389AC9746CDDC2F077F` |
| `summary.json` | `1D669304BE30BBC18D849B377823DAFEFFA0EB816750A01DAD713B935886A1B3` |

**Tooling lesson.** Compare reports by key (repository, project, file, line, method, kind), never by position: when rows are missing a positional comparison misaligns for most of the file and reports a handful of changes where there are hundreds.

## Audit speed, completed in #731

Branch `codex/audit-speed` (pushed, deleted by the merge): `92eae2dc0` parallel comparison, phase and process logging, and the first caches; `fe88ffddd` the rest and the eight-heap setting. Squash commit `899aded00`; its tree equals the PR head's (`9aa59a6dc`). No lowering result changed: the full 100-repository audit (six workers, alone) equals the #730 report on all 854,932 method rows and 1,125,083 other rows (0 newly exact, 0 lost, 0 label-only, 0 added, 0 removed), with no timeouts. It took 739 s wall (866 to 925 s before), 5,529 s of processor time, 1,582 GB allocated and 140 s of collector pause. Total method time fell from 3,816 s to 3,328 s; `ConvertToReferencedWorkflow` 9.3 s to 5.5 s (exact), `ConvertToOnTrigger` 6.3 s to 4.8 s, `TryCreate` 6.6 s to 5.1 s, `CreatePlan` 6.5 s to 5.7 s, `AddAsync` 2.5 s to 2.1 s. Hashes are unchanged from the #730 report except the milliseconds. The whole frontend test project passes (4,406 tests); `RegionDataFlowTests` is new.

Measured on the one-framework sample (`SHARPPROOF_OSS_AUDIT_ONE_FRAMEWORK=1`, `-OssSource` set to these 20 repositories: ooplesfinance-stockindicators,pdfsharpcore,newtonsoft-json,docusign-esign-csharp-client,abp,orleans,ilspy,steeltoe,emailvalidation,wasmersharp,fluentvalidation,minecraft-mod-language-package,nopcommerce,security-identity,elsa-core,dapper,aelf,fastgenericnew,refit,redlock-net),
748 projects, about 36,000 methods, six workers. A container task takes about 4.5 minutes: copy 15 s, build 19 s,
audit 160 to 190 s, in-container comparison 18 s (it was 44 s before the comparison read the two reports side by
side), export 5 s. The audit now logs its phases and ends with a `Process:` line: wall, processor time, cores busy,
time the collector paused every thread, collections, allocation. Compare runs by processor seconds, collections and
allocation, not by wall seconds: wall time on this machine moved 10 to 15 percent between identical runs.

What the numbers say:

- The machine is not the limit. Six workers keep 8 to 9 of 28 cores busy on average. The lowering is the long pole:
  830 s of the 1,570 to 1,750 s of processor time is `TotalBodyLowering.Lower` on six threads, so 80 percent or more of
  the wall time is those six threads. The rest is Roslyn compiling each project (parallel) and the census.
- 12 workers cut the sample wall time by 27 percent but made the slowest methods 35 to 40 percent slower
  (`TryCreate` 8.9 s against 6.2 s), so it is unsafe against the 10 s limit. The full audit lost 2 methods to the
  timeout with 12 workers. Keep six.
- Server GC was on with one heap per core (28). Each collection woke 28 collector threads for six lowering threads.
  `System.GC.HeapCount=8` with `System.GC.NoAffinitize` (now in `SharpProof.Gates.csproj`) took the sample from
  1,750 s of processor time to 1,292 s (-26 percent), collections from 609 to 247 and wall from 187 s to 162 s
  (-13 percent). 12 heaps: 158 s, 1,319 s, 22 s pause. 6 heaps: 201 s, 1,482 s, 39 s pause. Not measured: concurrent
  GC off, a gen0 budget cap.
- Collector pause is about 17 percent of the wall (28 s of 162 s) and did not move when allocation fell. A trace of
  the GC events shows 50 to 58 collections on the 4-repository subset, 100 to 180 ms each, promoting 200 to 650 MB
  each out of a heap of about 1.5 GB: the pause follows what survives (Roslyn's bound trees, graphs, the working set
  of six threads), not the amount of garbage. Less garbage means fewer collections and less processor time, not a
  shorter pause per collection. To shorten the pause, reduce what is retained: for example, the caches added in #731
  (per graph operation lists) retain arrays until the graph dies.
- Allocation is 3.7 MB per method (370 GB on the sample), 80 percent of it in the lowering. An allocation-tick
  trace (below) found, as percentages of the lowering's allocation: `FrameCapture` 8.3 percent (its
  `model.AnalyzeDataFlow` results are lazy, so the cost shows when `CapturedInside` is read, not when the call
  returns), `SpecializeSourceType.Substitute` 6.3, `RoslynTypeMapper.Map` and `RegisterClassChain` 6.7 (a type's
  display string, and a `CancellationTokenSource` with a timer per type per method), `TotalLoweringContext`
  construction 3.7 to 5.3 (34 collection builders per callee frame), `IrFactory.Variable` 3.8 (dictionary
  growth), `IsFrameworkCollectionMember` 1.5 (built a tuple array per call), the seven `Track*` passes about 3.
  #731 removes the first, second and last two of these: allocation on the sample fell from 371 GB to 323 GB (-13
  percent), on the 4-repository subset from 73 GB to 62 GB, with processor time -9 percent.
- Left for a follow-up: cache a type's display string, closed and sealed certification and class chain per symbol
  (about 8 percent of the lowering's allocation, and a global timer queue touched per type per method); build the 34
  builders of a `TotalLoweringContext` lazily; the closures in `NullableBody` and `IsInExpressionTree`, the
  `Nullable<IrVariable>[]` arrays in `ReferenceArguments` and `ReadOnlyArguments` and the `ImmutableStack` in
  `HasOwnIteratorBody`, each about 1 percent.
- The retry ladder is a quarter of the lowering: the as-before stage runs 12,000 attempts (240 s) and gains 47 exact
  methods in the sample. 1,700 of those attempts are methods whose first lowering ran out of work (190 s, 47 gains),
  and 1,400 more abstained before binding any of the newest features (about 30 s, no gains). A skip for the second
  group needs the argument that the as-before run repeats the first abstention, plus the full-audit zero-loss gate;
  `stopAtFirstAbstention` cannot simply be turned on for them because a limit hit after the first abstention triggers
  the stage retries.

How it was measured (no downloads):

- `DOTNET_EnableEventPipe=1`, `DOTNET_EventPipeOutputPath=/workspace/SharpProof/artifacts/prof/trace-{pid}.nettrace`,
  `DOTNET_EventPipeOutputStreaming=1`,
  `DOTNET_EventPipeConfig=Microsoft-Windows-DotNETRuntime:14C14FCCBD:5` records GC events and one allocation tick
  per 100 KB with its stack (add `Microsoft-DotNETCore-SampleProfiler:0:5` for processor samples, which slows the
  audit by 78 percent and is biased toward safe points). The folder must exist first: EventPipe does not create it.
  Pass the variables through `docker compose run --env`.
- Host `dotnet-trace` (9.0.661903) is in `~/.dotnet/tools` and can `report` a trace, but idle threads dominate. A small
  console project that references TraceEvent 3.1.21 (restored offline from the global NuGet cache with
  `dotnet restore --source <empty dir>`) sums allocation ticks by type, by nearest SharpProof frame and inclusively,
  and lists GC pauses by generation and reason (`proftool <x.nettrace> alloc|gc`). It is not committed. Delete trace
  folders before the next container run: 3 GB under `artifacts` made `docker compose run` start in 52 s instead of
  1.6 s.
- Unbiased counters: a temporary class that records calls, milliseconds and `GC.GetAllocatedBytesForCurrentThread()`
  per key around a site, dumped on process exit. Never commit it. A scope around `model.AnalyzeDataFlow(...)` alone
  measured nothing, because Roslyn does the work when a result property is read.

Dev Drive: Docker Desktop mounts only the drives listed under Settings, Resources, File sharing (a Docker Desktop
restart applies a change). With `D:` listed, a container mounts it as a 9p `drvfs` share. On the host a Dev Drive
reads cold files 10 to 50 times faster and writes twice as fast, but the audit is processor and collector bound.
Measured: the same 20-repository sample task from a `D:` worktree (a Dev Drive shared into Docker as above) and from `C:`
on the merged #731 tree took the same time in the audit itself (165 s wall, 1,294 s of processor time against 164 s and
1,271 s). The container copies the worktree into its own workspace first, so the audit never reads the bind mount; the
`D:` task ended 18 s sooner only because it had no baseline to compare. Do not move the checkout for audit speed. The
`sp-dev-d_sharpproof-dotnet-home` and `sp-dev-d_sharpproof-nuget` Docker volumes and the `D:/w/sp-dev` worktree are
leftovers of that test.

## An empty collection expression, completed in #733

Branch `codex/empty-collection-expressions` (pushed, deleted by the merge). Squash commit `4657ca15c`; its tree equals the PR head's (`291a4f273`, commit `28373bb4c`). Audited on `7224f718d` (the later commit adds a test and docs) merged with #734, against the #734 report.

**Change.** `[]` whose target is an array, `IEnumerable<T>`, `IReadOnlyCollection<T>` or `IReadOnlyList<T>` is the cached `Array.Empty<T>()` the compiler returns (`EmptyCollectionRuntimeTests` runs the compiler on each target; `ICollection<T>` and `IList<T>` get a fresh `List<T>`). It lowers as that call does: `factory.EmptyArray`, with the call's `Allocates` boundary recorded at the expression, through the session's owned `Array.Empty` model (`TotalSourceCallSession.PrepareEmptyArray`, beside `PrepareEmptyParamsArray`). The code is `RoslynTotalExpressionLowerer.EmptyCollections.cs` and `CSharpOperationSemantics.EmptyCollectionElement`. An interface holds the array as any widened array is held (`Cast(object)` then `Cast(interface)`), so it needs `AllowObjectWidening || AllowOpaqueCalls` and `AdmitExtension(ArrayWidening)`, which is on only in the lowering of a claim (`AdmitsUnknownInitializerCalls`; the advisory analyzer does not have it). A new callee extension `EmptyCollection` is in `FirstLoweringOnly`. The lowerer of protected regions got the model through a `PrepareEmptyArray` hook of its own (`RoslynTotalProgramLowerer.Regions.cs`); without it `[]` inside a `try`, `catch` or `finally` stayed refused.

**The audit cannot see everything: a worker run failed.** The first audit had 1,299 newly exact methods, with auto-merge armed. A worker test for a callee that returns `[]` as `IEnumerable<string>` under a branch then showed `RunStatus Failed`: the worker cannot replay a counterexample about an array held as an interface (the failure #723 found for arrays of elements, `CounterexampleReplayFailed`; see the leads of #723). The audit counts lowering, not proofs, so it could not show that. Auto-merge was turned off, and the interface view is now lowered only in the body being verified (`RootBody`, and not in the initializer of a constructed class); a callee that returns one stays an unknown call and its claim is `Unknown`. An empty array held as an array is expanded in a callee, and a claim about it is refuted and replayed. **Whenever a lowering admits a new array or reference shape, write a worker test with a callee that returns it under a branch and a claim the callee refutes, before the audit.**

**Audit** against the #734 report (`0d8c50100`): methods 854,932 rows both, **1,256 newly exact (491 distinct), 0 lost, 0 added, 0 removed**, 944 label-only; other entries 246 newly exact (99 distinct), 0 lost, 0 added, 0 removed, 122 label-only. Exact methods 604,966 to 606,222. No timeout. 692 s wall, 5,041 s of processor time, 1,506 GB allocated. `ConvertToReferencedWorkflow` 4.9 s, `ConvertToOnTrigger` 4.9 s, `AddAsync` about 2.1 s, `CreatePlan` 5.4 s, `TryCreate` 4.9 s (not exact). The sole blocker `CollectionExpression of array [empty]` fell from 537 methods to 52 and `of interface [empty]` from 807 to 132 (`ICollection<T>`, `IList<T>`, nested targets); the other sole-blocker rows of `CollectionExpression ... [elements]` rose (interface 723 to 804, array 365 to 378) because the methods that were blocked by an empty collection first now show the next blocker.

| File | SHA-256 of the #733 report |
| --- | --- |
| `methods.jsonl` | `F63222ACA91FC50557E54AEBF139712F24421B0DB0D55EEAACE20458F9A0D629` |
| `non-methods.jsonl` | `F2E03EF954C8DB513BC81096D13E75D42B22D08C5E27073FCC9E77B427C08A0C` |
| `summary.json` | `26FBE0291B5D61F19A9E3719700BABD39C7F72F47FA57DCBE5C6659D41C71EC8` |

**Other findings on the way.** A coverage line is missed by CI, not by the local test run: the identity cast `(int[])[]` is an `IConversionOperation` over the collection expression, which only a test of the cast reaches (`AnIdentityCastOfAnEmptyArrayLowersExactly`). A worker test (`WorkerVcReferenceTests.UnsupportedReferenceOperationsRemainUnenrolled`) held `int[] Target() { ... return []; }` as a case that stays unlowered; it now uses `ICollection<int>`.

**Leads this change leaves.** (1) `[]` of a class (`List<T>`, 501 methods as sole blocker) and a struct (23): Roslyn emits `new List<T>()` (`ConstructMethod` is the parameterless constructor), which is an unknown framework constructor on a fresh object; `ICollection<T>` and `IList<T>` (132 with the nested targets) are the same `new List<T>()` widened to the interface. (2) `[elements]`: interface 804, array 378, class 323, and `[spread]`: array 185, class 222, interface 83. An interface target of elements is not an array (the compiler synthesizes a read-only wrapper), so it must not be modeled as one: a type test or cast back to the array would be wrong. A call argument array is the largest remaining array group (see #723's lead 2).

## The extensions package's ValueTask and the awaited ValueTask callee, completed in #740

Branch `codex/extensions-value-task` (pushed, deleted by the merge). Squash commit `8e0dbf072`; its tree equals the PR head's (`bbf11cadefcf12fedf74b81db43d4d8c6caaabbe`, commit `94ce60898`). Audited on `eb74c9e01`; the last commit is the audit record, the status page and the backlog note. CI on the PR head: 26 checks passed, 1 skipped.

**Change 1.** On an older target (`netstandard2.0`, `net462`) `ValueTask` and `ValueTask<T>` come from the `System.Threading.Tasks.Extensions` package, not the core library. `TotalLoweringContext.AsyncResultKind` accepted only the core library's, so an `async ValueTask` method there stopped at `ContractBinding: UnsupportedTarget: async return of struct` (765 sole-blocker methods before) though the same method was exact on a newer target. The package's structs are the core library's (same awaiter, same default builder), so `AsyncResultKind` now accepts a `ValueTask` whose assembly is named `System.Threading.Tasks.Extensions` (`TotalSourceCallSession.IsExtensionsValueTask`, the name-only identity the unknown-call retry already used; a public-key-token check would break the existing unsigned stub tests). `IsTaskType` is wider with it, so the completed-await shapes and `ConfigureAwait(false)` apply to it too.

**Change 2 (found by the first audit of change 1, which lost 8 methods).** RestSharp `ExecuteAsync<T>` (3 older targets) and Refit `DispatchResponseAsync` (5) were exact on older targets only because their awaited callee returned the package's `ValueTask` and was an unknown call; admitting the type made it expand like the core library's, and a *generic callee returning a `ValueTask` of a constructed type* (`ValueTask<RestResponse<T>>`, `ValueTask<T?>`) has no frame that can be prepared, so the whole caller was inexact, as already on `net8.0`. Awaited callees were never allowed to run unexpanded (`unexpanded` in `InlineSourceMember` excluded `awaited`). Now `RunsUnexpanded(..., awaited)` is consulted for an awaited call, binds `CalleeExtension.ExpandedAwaitedCallee` (134217728) when it is a `ValueTask` callee the opaque-async frame accepts (`CanBindOpaqueAsync`), and `TryPrepare` takes `opaqueAsync` for awaited calls too, so the frame is the existing contract-only opaque one; `Opaque()` already emitted the unknown await for an awaited callee. The new last stage of `RoslynProgramLowering.LowerCandidate` refuses it once (`Attempt(ExpandedAwaitedCallee, EnlargedBudget)`), after every other attempt, so a callee that expands keeps its body. A callee with an entry clause is refused by the frame and is not run this way. `Task` callees were tried and need none of it (every shape lowered without it), so `CanBindOpaqueAsync` is unchanged; a combined stage with `ExpandedCallee` had no test shape and the two-repository audit did not need it, so it was dropped. Both targets agree now, which also made the `net8.0` variants exact.

**Tests.** Worker `ExtensionsValueTaskRootTests` (18) runs each body with the core `ValueTask` and with a stub of the package (`eng/testing/ExtensionsValueTaskStub.cs`, emitted to disk because the producer captures referenced files; linked into both test projects) and requires the same outcome: proved, refuted and unknown; ten fail without change 1. Worker `AwaitedValueTaskCalleeTests` (9): a claim is proved only by a path that never reaches the unknown call (three fail without change 2: `EnforcePure`, `DoesNotThrow`), never proved or refuted by what the callee would do; a callee with an entry clause stays `Unknown`. Frontend `ExtensionsValueTaskRootLoweringTests` (12; seven fail without change 1, two without change 2) and `AwaitedValueTaskCalleeLoweringTests` (9: the first lowering is not exact, the one refusing `ExpandedAwaitedCallee` is, the ladder reaches it, a `Task` callee and one that expands are not refused). Note for tests: the frontend harness does not set `AdmitsUnknownInitializerCalls`, so `RunsUnexpanded` returns false at its first guard; a probe of unknown calls needs `new TotalLoweringContext(..) { AdmitsUnknownInitializerCalls = true, AdmitsAsync = true }`, as the audit and the verifier set it.

**Audit.** Six workers, alone, against the #739 report: **536 newly exact methods (398 distinct), 0 no longer exact, 0 added, 0 removed**; **5 newly exact other entries (2 distinct)**, 0 lost; 479 methods and 66 other entries are label-only. 444 of the newly exact methods were the signature label (BenchmarkDotNet 77, Reactive 71, Polly 69, Refit 46, MassTransit 41, Faster 39); no method carries `async return of struct` any more. The other 92 are callers whose awaited callee did not expand. No timeouts (the four entries that match the word are MassTransit `Timeout` `MethodReference` labels, identical to the baseline), none over 10 s; `ConvertToReferencedWorkflow` 5.2 s, `ConvertToOnTrigger` 4.3 s, `AddAsync` 2.2 s; 754 s wall (the audit with CI running beside it). Exact methods 611,061 to 611,597. Hashes: methods `4E7E25F94C1FCAA02E29B2E2B3AA8F9C7E6BF3B39FB561991368BBB598122AF7`, non-methods `693A150D61E78E218B4866FF9F36A580D9490E9DB660E78CBA6D186BAF37DD1E`, summary `498B8B1CABEEC0D59907563BA7EA333E66FF6205DE7DBC265F9533AD5009835B`. A two-repository audit (`restsharp,refit`, all frameworks, `stamp-subset.ps1`) is a 72 s way to check a fix for a specific regression.

**Leads.** Remaining signature blockers (sole label, #740 report): pointer parameters 819 (+144 `ref` of pointer), `out` parameter of a struct 483, array parameters 356 and returns 300, `ref` returns 291, `async void` 268, `dynamic` parameters 165 and returns 121. Awaited callees that are `Task`-returning and fail inside the callee body still make their caller inexact if the body does not lower (no shape found that needs the fallback; the audit's remaining `Await of ...` labels, 493 `class`, 224 `struct`, 138 `type parameter`, 519 `System_Void` before this change, are worth re-reading from the #740 report to see which are awaited source callees and which are awaits of unknown tasks). Callers of async iterators could use the creation's allocation instead of an unknown call with all effects.

## The creation of an async iterator, completed in #739

Branch `codex/async-iterator-creation` (pushed, deleted by the merge). Squash commit `e3fb6aa23`; its tree equals the PR head's (`b3a781ca5103feeeb7556f319681a36fb4da6655`, commit `213a6b8af`). Audited on `ee3e8a040`; later commits drop a dead census label and its pin, record the audit and refresh the status page. CI on the PR head: 26 checks passed, 1 skipped (the first head failed `gates-shards` on a census test that pinned the old `async iterator` label).

**Change.** `ContractBinding: UnsupportedTarget: async iterator` stopped every method returning `IAsyncEnumerable<T>` or `IAsyncEnumerator<T>` with a `yield`, because `HasScalarSignature` admitted an `async` method only as a task-returning root. Calling an async iterator runs none of its body, awaits included: the call creates the compiler's object (receiver and arguments) and returns it, as for a synchronous iterator. `TotalLoweringContext.IsAsyncIterator` (core-library interface, `async`, no method builder) is now admitted by `HasScalarSignature` without `AdmitsAsync`, `LowerIteratorCall` lowers it as one fresh allocation (its `!IsAsync` guard excepts it), and `CallableSubset` supports it as a root (the compiler collector's `allowAsync: true`). The census no longer has an `async iterator` signature label.

**Not changed (still conservative).** A call to an async iterator from another body is the verifier's unknown call with all effects (`TotalSourceCallSession.TryPrepare` still refuses to expand an async callee that is not an admitted task-returning one); a clause (`Requires`, `Ensures`, `Assume`) on one is refused, since it would describe the enumeration; `await foreach` over one stays unknown. Effect claims describe the creation only, as the synchronous iterator's do (a reader should not take `DoesNotThrow` on an async iterator as a claim about the stream).

**Tests.** Worker `AsyncIteratorCallTests` (14): `EnforcePure` and `DoesNotThrow` proved for creations whose bodies would throw, divide by zero, await, write static or instance state or take a cancellation token; `ZeroAllocations` refuted; a clause, an `await foreach` and a call from another body stay `Unknown`. Frontend `AsyncLoweringTests`: one allocation, no call, no assumption, with and without async admission and opaque calls, also for a generic root (`Target<T>`, which the root signature admits as it does for synchronous generic methods). The two pins that required an async iterator to stay unlowered (`ExpressionBoundaryTests`, `AsyncLoweringTests`, `AsyncMethodTests`) were removed. Census `AnAsyncIteratorLowersAsTheCreationOfItsObject` (5).

**Audit.** Six workers, alone, against the #738 report: **1,271 newly exact methods (306 distinct), exactly the methods this label blocked on their own, and 27 newly exact other entries (16 distinct), 0 no longer exact, 0 added, 0 removed**; 30 other entries are label-only. No timeouts, none over 5 s (`ConvertToReferencedWorkflow` 4.89 s, `ConvertToOnTrigger` 4.39 s, `AddAsync` 2.0 s); 766 s wall; exact methods 609,790 to 611,061. Semantic Kernel 746, BenchmarkDotNet 147, Elsa 99, Refit 54, Ooples 38, ABP 30, Orleans 24. Hashes (SHA-256, #739 report): methods `8BA45CE2884D49D06A35AC7B428252B2DF73A43C20F3F3880FEEE772F4513AA6`, non-methods `E3CFD508B5BACFA4231A3AC9380C45DFE631D845E7B442198DC2203D552B94C6`, summary `BC42EDB6CD366B2B2806B77F54DE102D8C625E244C8205180FF9D2B7B35449BA`.

**Leads.** The remaining signature blockers (sole label, #739 report): pointer parameters 819 (+144 `ref` of pointer), async methods returning a struct 765, `out` parameter of a struct 483, array parameters 356 and returns 300, `ref` returns 291, `async void` 268, `dynamic` parameters 165. Callers of async iterators could use the creation's allocation instead of an unknown call with all effects (a follow-up with its own tests: the callee's frame would need to be expanded in `TryPrepare`).

## A delegate-typed primary constructor parameter, completed in #738

Branch `codex/delegate-parameters` (pushed, deleted by the merge). Squash commit `dbcde07b8`; its tree equals the PR head's (`46b0254a91303ba8d969d9ede6194bdf0c7603f2`, commit `b36062dd9`). Audited on `3d0270b3c`; later commits are docs and the status page. CI on the PR head: 26 checks passed, 1 skipped.

**Change.** `CapturedPrimaryParameter` (`RoslynTotalExpressionLowerer.CapturedParameter.cs`) admitted a captured primary constructor parameter of class, interface, string or scalar type; a delegate type is now admitted too (`TypeKind.Delegate`). The read is an unconstrained, possibly null reference (Approximation havoc); invoking it was already an unknown call (all effects), as a delegate parameter of a method is. A write, an increment, a `ref`/address use and a tuple element stay refused (`IsValueUse`), pinned for `action = null` and `action += ...`.

**Tests.** Worker `CapturedDelegateParameterTests` (9): each case proves a tautology about the same member first, so a member that stops lowering cannot pass the refusals by being `Unknown`; a claim about the delegate's presence, its result, two reads agreeing (`source == source`) or the state `action()` changes is not proved, and a claim true for every delegate is. (A claim `Count == 1` after `Count = 1; return limit > 0 ? Count : Count` came out `Unknown`, `CounterexampleNotReplayable`, a conservative result for a field write on the class: the provable case uses a plain return.) Frontend `CapturedPrimaryParameterLoweringTests`: reads, invocations (`source()`, `action()`, `action?.Invoke()`, a readonly struct) lower; the writes abstain. Census: three admitted shapes, one refused write.

**Audit.** Six workers, alone, against the #737 report: **265 newly exact methods (100 distinct), 5 newly exact other entries (2 distinct), 0 no longer exact, 0 added, 0 removed**, 91 label-only methods, no timeouts, none over 5 s (`ConvertToReferencedWorkflow` 4.64 s, `ConvertToOnTrigger` 4.41 s, `AddAsync` 2.01 s); 742 s wall; exact methods 609,525 to 609,790. MudBlazor 140, Elsa 72, Orleans 10, GrandNode 10, Semantic Kernel 6, QuestPDF 5. Hashes (SHA-256, #738 report): methods `47C6EBD3CB60BDC18E9E051CA1B6607DF593457625A5522414FEB8AA75E815F8`, non-methods `6088FE6907E5053B720FA00639245C7F127B18A25E1AFC75E2FE37E2AFE047D1`, summary `6D0191EAE4DF21FE2BFD846772086980B3D7C67529D07F00945F907A561FF59B`.

**Sole blockers after #738 (methods, #738 report).** ContractBinding no body 70,931 (not a lowering item); `AnonymousFunction` 13,786; `field source class static` 10,018 and the `[type-initializer]` call labels 5,609 + 4,269 + 1,561 + 1,051 (type-initialization policy; do not bypass); `MethodReference` 6,378 (instance, virtual, extension, generic and framework groups; need the captured-storage design); `new source class` 2,724 (Stateless 409, MassTransit 244, Ooples 195); `property source class static` 1,629 (ModernUO 301, Semantic Kernel 272, Reactive 216); `SimpleAssignment of System_Double to indexer` 1,524 (all Ooples); `property source class` 1,416; `async iterator` 1,271; `(lowering work budget exhausted)` 1,222 (do not raise the budget); `EventReference of delegate` 1,137; `conversion to type parameter` 1,049. `ParameterReference of delegate` as the only label fell out of the top: the MassTransit and MudBlazor members that had it were mostly in primary-constructor types.

## A static method group of the compilation, completed in #737

Branch `codex/static-method-groups` (pushed, deleted by the merge). Squash commit `486b0d9b9`; its tree equals the PR head's (`635a5ef8b85d162e88be03f8d6a27a1b07bcdce1`, commit `71bd59b97`). Audited on `64f9d5e3b`; later commits are docs, the status page, and two coverage fixes (an unreachable pointer branch removed, the type-parameter test written as one expression). CI on the PR head: 26 checks passed, 1 skipped (the first two heads failed the 100 % line-coverage floor on `MentionsTypeParameter`).

**Design.** This is the first increment of `docs/design/method-group-delegates.md`: `IsStaticSourceMethodGroupConversion` (in `CSharpOperationSemantics.Allocations.cs`) admits a conversion of an ordinary, non-generic, concrete (not abstract or virtual) static method declared in the compilation, in a type with no type parameters in its chain, to a delegate type that mentions no type parameter. `RoslynTotalExpressionLowerer.cs` lowers it through `LowerAnonymousFunctionCreation(captures: false)` with the boundary `method-group`: an `Allocates` opaque call and an unknown reference (Approximation havoc), as for a non-capturing lambda. The target's type must have no static constructor, or `TypeInitializationFree` must hold (not in a shadow skeleton): the type-initialization policy is unchanged. Invoking the delegate stays an unknown call (`OpaqueCall`, all effects).

**Found while testing.** In the control flow graph the `IMethodReferenceOperation` for `value.Extension` has `Instance == null` and `Method.IsStatic` (the semantic model's tree shows `Instance == s`). A predicate on `Instance: null` therefore admits a delegate closed over `value` as a static group, losing the receiver evaluation. `IsExtensionMethod: false` is part of the predicate and tested (`value.Extension` and the unreduced `Extension` group keep `MethodReference`).

**Tests.** Worker `StaticMethodGroupTests` (16): each case proves a tautology about the same body first (so a non-lowering body cannot pass as `Unknown`), then checks that a claim about the state the target changes, the target's result, or the identity of two conversions is not proved (and equality of two conversions is not refuted), including a callee that returns the delegate under a branch. Census `AStaticMethodGroupConvertsToAnUnknownDelegateReference` (16: five admitted, eleven that keep `MethodReference`). Frontend `MethodGroupRefusalRegressionTests`: the six old pins still pass (an instance, virtual or static state-changing method group stays unproved); new lowering cases use `LowerSourceCalls(false, opaqueCalls: true)`, since the harness's default mode refuses a cross-type group argument.

**Audit.** Six workers, alone, against the #736 report: **1,272 newly exact methods (525 distinct), 91 newly exact other entries (41 distinct), 0 no longer exact, 0 added, 0 removed**, 520 and 33 label-only, no timeouts, none over 10 s (`ConvertToReferencedWorkflow` 4.63 s, `ConvertToOnTrigger` 4.47 s, `CreatePlan` 4.63 s, `AddAsync` 2.0 s); 737 s wall; exact methods 608,253 to 609,525. Elsa 279, Polly 270, ABP 128, ModernUO 91, MassTransit 80, Ocelot 78, Orleans 70. `MethodReference` as the only label: 7,645 to 6,378. Hashes (SHA-256, #737 report): methods `D4EDC479FCE5D7AE75264F3754697ECB456B29FEA288CA0475A0B95747866AA4`, non-methods `0C899ADBCFAF250019BCDF37417FDF8C497EBD4B97F9049512E6878D36870ACE`, summary `20C315C9E8D79E9CBE99B35E450B93E1F90325ED14BD35AFA59CB5E99AFB9ACA`.

**Leads (design-gated).** The 6,378 remaining `MethodReference` methods convert an instance, virtual, extension, generic or framework method group; they need the receiver kept reachable from the delegate (`docs/design/captured-storage.md`: the receiver must be exposed to an unknown call that receives the delegate, and the pins in `MethodGroupRefusalRegressionTests` must stay refused until it is). Event operations are blocked too: `EventReference of delegate` (reading a field-like event in its declaring type; Roslyn does not expose the hidden backing field through `GetMembers`, so it needs an unknown delegate read with a receiver check) and `EventAssignment` (`o.E += h`; the accessor of a field-like event has no syntax, `IsImplicitlyDeclared`, and could go through `OpaqueCall(..., assigned: handler)`); most handlers are method groups or lambdas, so they wait on the same item.

## A struct's primary constructor parameter, completed in #736

Branch `codex/primary-parameter-struct` (pushed, deleted by the merge). Squash commit `a3b542288`; its tree equals the PR head's (`7ee374f2ec004a45a377e67a9298e9bd0d9c3635`, commit `1265be3b0`). Audited on `7923d3236` (the later commits add only the docs and the refreshed status page); CI on the PR head: 26 checks passed, 1 skipped.

**Change.** `CapturedPrimaryParameter` in `RoslynTotalExpressionLowerer.CapturedParameter.cs` admitted a captured primary constructor parameter only for a class. It now also admits one of a struct (`TypeKind.Class or TypeKind.Struct`); the value is the same unconstrained Approximation havoc, for a class, interface, string or scalar parameter, read as a value. A write, an increment, a `ref`/`out`/`in` use and a parameter of a struct type stay refused. The old reason for excluding structs ("a copy of the struct carries the storage") is a loss of precision, not of soundness: two reads, or reads through two copies, are not related.

**Tests.** Worker `StructPrimaryParameterTests` (16): proofs for every value, claims true only for some value are `Unknown` (never `Refuted`), including the one that is true at run time only because a copy carries the same value, and a caller of a readonly struct's member, including one that returns the captured reference under a branch (the run stays `Complete`). Frontend `CapturedPrimaryParameterLoweringTests` (readonly struct callers, writes still abstain; a caller of a non-readonly struct member does not lower for another reason, the struct receiver) and census `AStructPrimaryConstructorParameterIsReadAsAnUnconstrainedValue` (8: a struct member as the root).

**Audit.** Six workers, alone, against the #735 report: **304 newly exact methods (125 distinct), 20 newly exact other entries (7 distinct), 0 no longer exact, 0 added, 0 removed**, 110 and 5 label-only, no timeouts, none over 10 s (`CreatePlan` 5.01 s, `ConvertToReferencedWorkflow` 4.97 s, `ConvertToOnTrigger` 4.59 s, `AddAsync` 2.04 s); 757 s wall; exact methods 607,949 to 608,253. Orleans 142, OoplesFinance 116, BenchmarkDotNet 40, Meziantou 4. Hashes (SHA-256, #736 report): methods `4BDD5A9DC4A3BC21EB3D77D392D5ED6CE352F090EE62E91E28DBA2795DA09557`, non-methods `38CE6BD6B71540FF8BF938A5D03C6CF8034C792BAFEB68960A9AA454FD4EF802`, summary `C8221DCE093A95C13C052246B26DB2D9E00F7DB6316EA18FAA5BE0E077003037`.

**Leads.** The methods that stay blocked now show `new source struct DynamicAwaiter` (5), `binary GreaterThan on System_Double`, `ParameterReference of struct` (a struct-typed captured parameter), `call source class instance ref/out`. A caller of a non-readonly struct's member does not lower (the receiver call), which a struct member as root avoids.

## The receiver of an extension block member, completed in #735

Branch `codex/extension-receiver` (pushed, deleted by the merge). Squash commit `27d65d4ca`; its tree equals the PR head's (`93c237175975a2e0d58b3d39ef523170773bd7f8`, commit `44789e7c3`). Audited on `02e84269a` (the later commit adds only the audit docs and the refreshed status page); CI on the PR head: 26 checks passed, 1 skipped.

**Finding.** An instance member of a C# 14 extension block, `extension(Box b) { int Get() => b.N; }`, reads its receiver `b`, a by-value parameter of the block. The lowering bound neither `b` nor a `this` for it, so a body that read it stayed `ParameterReference of class|interface|System_String`. Worse, `ModelReceiver()` took the extension type for a reference type and modeled it as the member's `this`, a trailing receiver the worker assumes is **not null** (`PassiveCallableVcBuilder.ReceiverAssumption`, `TotalCallableVerifier`, `NativeResourceViolationReplay.EntryModelIsOwned`), although `((Box)null).Get()` is legal.

**Change.** `TotalLoweringContext.ExtensionReceiver(method)` and `ModelExtensionReceiver()`: the receiver is added to `Parameters` after the member's own parameters (named `entry:<n>`, the artifact codec checks the names by position), not as `Receiver`, so no worker or codec change is needed and it is an ordinary nullable, aliasable input. `ModelReceiver()` now returns for an extension container. `CompilerTotalCallableLowerer` calls `ModelExtensionReceiver()` in both its root lowerings and `BlockerCensus` in the census; `CompilerContractExports.Export` does not (an export has no receiver) and callee frames do not (an extension member is expanded only as a contract). Not admitted, still refused: a receiver taken by `ref`/`in`/`ref readonly`, a ref-like receiver, a block with type parameters of its own (`extension<T>(...)`: the language-ext and part of the Orleans methods).

**Tests.** Worker `ExtensionBlockRootTests` (25): Proven and Refuted with replay for class, string, int and struct receivers, `Contract.Old` of the receiver, a null receiver (`b == null` is refuted both ways; a store through the receiver is vacuous on the null path), the receiver aliasing an argument of its type, `in`/`ref` receivers and a body that does not lower staying `Unknown`, and a static member of the block. Census `AnExtensionBlockReceiverIsAnInputOfItsMember` (8). The first attempt bound the receiver as `Receiver` (the trailing `this`) and the worker **proved** `Ensures(result == false)` of `b == null` (a false proof); this is why it is a parameter. `SEMANTICS.md` and `docs/analyzer-audit.md` ("The receiver of an extension block member") describe it.

**Audit.** Six workers, alone, against the #733 report: **1,727 newly exact methods (433 distinct), 0 no longer exact, 0 added, 0 removed, 0 other entries changed**, 361 label-only, no timeouts, none over 10 s (`CreatePlan` 5.18 s, `ConvertToReferencedWorkflow` 5.13 s, `ConvertToOnTrigger` 4.77 s, `AddAsync` 2.1 s); 785 s wall; exact methods 606,222 to 607,949. By repository: RestSharp 609, Elsa 597, Refit 417, Quartz.NET 71, DiscordChatExporter 11, Kavita 10. Sole blocker `ParameterReference of class` 1,248 to 409, `of interface` 1,074 to 169 (what remains: blocks with type parameters of their own, receivers by reference, `of type parameter` 452, `of delegate` 450). Hashes (SHA-256, #735 report): methods `66F96CE203C743C9553E35E612BD7F2D15EBA5C833024E2653F08E2F725A58AE`, non-methods `803AE3257896DFD18205F5660F52FCB75EFA3A4CFCEB3BDE510E5C67A8BBB78A`, summary `3C7271498B93193C5EE1B158FFDCCC808980D8ED9E186FA3570ED26D2055FE89`.

**An audit that was killed.** Two audit attempts exited with 137 (SIGKILL): one after 640 s and one 19 s after planning. In both, containers named `nitrome-multiplayer-dev-run-*` (not this repository's, so not stopped or touched) were started within seconds of the kill. The third attempt, with the same code and script, finished normally. If a run is killed again, look for another Docker workload before suspecting the code, and do not stop that workload.

**Next leads.** `extension<T>(...)` blocks (the containing type's type parameters need the same handling as a generic method's), `in`/`ref readonly` receivers, extension members that call a sibling with the implicit receiver, and the by-reference receivers.

## The audit sees the framework's API specs, completed in #734

Branch `codex/audit-framework-specs` (pushed, deleted by the merge). Squash commit `0d8c50100`; its tree equals the PR head's (`78fb54d7b`). No lowering changed, but the audit's measurement did, so the #734 report is the baseline for everything after it.

**Finding.** The audit loads each reference assembly from a copy named by a hash of its path (`artifacts/oss-audit/<repo>/refs/<hash>`, written by `tests/oss-corpus/build/build-project.sh`). The API specs take a framework assembly's reference family from the path (`ReferenceFamilyMarkers` in `EffectContractMappingCatalog.cs`: `/MICROSOFT.NETCORE.APP.REF/` and the like), so every framework assembly in the audit was `UnapprovedReferenceFamily: Unspecified`. For a jellyfin project the resolved table held 5 specs and 85 failures: every audited method ran as if the framework had no spec (no `Array.Empty`, `String.Concat`, `Math.Abs`, `DateOnly` model). This was so since the audit began (#545). The product analyzer resolves them, because its references keep their paths. Probe that found it: `throw new InvalidOperationException(...)` of `apiSpecs.Failures` after `Resolve` in `TotalBodyLowering.Lower`, run on one repository, then read from the report's `Detail` (do not commit it).

**Change.** `OssAudit.BuildCompilation` creates the reference as `AssemblyMetadata.CreateFromFile(copy).GetReference(filePath: recordedPath)`: the bytes come from the copy, the path is the one in the dump. 67 of the 90 specs resolve for a .NET 10 project; the 23 failures are types a .NET Framework compilation does not have (`DateOnly`). Test: `AReferenceKeepsThePathTheBuildRecorded`.

**Audit** against the #732 report (`e3e2bbc6a`): methods 854,932 rows both, **439 newly exact (192 distinct), 0 lost, 0 added, 0 removed**, 499 label-only; other entries 27 newly exact, 0 lost, 22 label-only. Exact methods 604,527 to 604,966. No timeout; no method over 5 s (4 before). 691 s wall, 5,061 s of processor time, 1,492 GB allocated. The newly exact methods call a source method whose body calls a framework member the specs model; `call source class instance` blockers fell from 602 to 41 as a family.

| File | SHA-256 of the #734 report |
| --- | --- |
| `methods.jsonl` | `0A00EBB545B2AD980B099943B40992B118EBEDB7FEA683C2F764301BDEC42A03` |
| `non-methods.jsonl` | `4C201614EC9BFB013DBA9E64CDD2F6F649CD0B7B3680C8AB8E14E4AAB5CAD9D1` |
| `summary.json` | `9A69E1C7039271D082F844D4FB7BADFFD417A0284D0F38BD335C93EF3237D088` |

**What this means for earlier work.** Anything an earlier audit reported as unchanged because it depends on a framework model was not measurable. Anything that needed no spec (all the shapes before #733) was measured correctly; the 439 are the only rows that moved. Compare new audits with the #734 report or later.

## Type shapes, completed in #732

Branch `codex/type-shapes` (pushed, deleted by the merge). Squash commit `e3e2bbc6a`; its tree equals the PR head's (`65e5edccd`). No lowering result changed: the full 100-repository audit (six workers, alone) equals the #730 report on all 854,932 method rows and 1,125,083 other rows (0 newly exact, 0 lost, 0 label-only, 0 added, 0 removed), with no timeouts. It took 740 s wall, 5,421 s of processor time (5,529 s on #731), 1,483 GB allocated (1,582 GB) and 152 s of collector pause in 1,002 collections. Total method time 3,816 s to 3,355 s; `ConvertToReferencedWorkflow` 9.3 s to 6.0 s (exact), `ConvertToOnTrigger` 6.3 s to 4.9 s, `TryCreate` 6.6 s to 4.6 s, `CreatePlan` 6.5 s to 4.8 s, `AddAsync` 2.5 s to 2.3 s. Hashes of the archived report: `methods.jsonl` `42E73E068CA6918896076C13C3F7FEA5BD026BDDAE161A5F22756498C9BFB64A`, `non-methods.jsonl` `54773B55ABAA1829D516E6D96C0EB91E234D1D3C6EC82C247C32F01567027EBE`, `summary.json` `4D0C9E9F4B4ADBB36F61C735D66519BE38C11575CCC4D3C5CD50CF01DD8AEF97`.

What it does: mapping a type formatted its assembly identity and documentation id (`CompilerIdentityBridge.CreateTypeDisplay`) and ran the closed and sealed checks and the class chain, each with a work budget and a `CancellationTokenSource` timer, for every method that met the type. One display string and one `RoslynTypeShape` per symbol are now shared through a `ConditionalWeakTable`; a cancelled check stores nothing. On the sample: allocation 323 to 304 GB (-6 percent), processor time 1,271 to 1,164 s (-8 percent), collector pause unchanged at 28 s, so the GC handles of the table did not cost. The whole frontend test project passes (4,412 tests); `RoslynTypeShapeTests` is new.

Still open in the speed work, each about 1 to 5 percent of the lowering's allocation: the 34 collection builders of every `TotalLoweringContext`, `IrFactory.Variable`'s dictionary growth, the `NullableBody` and `IsInExpressionTree` closures, the `Nullable<IrVariable>[]` arrays in `ReferenceArguments` and `ReadOnlyArguments`, and the retry-ladder skip described above. Allocation is no longer the limit worth a PR of its own; take these only when a profile points at them.

## An anonymous object creation, completed in #730

Branch `codex/anonymous-object-creation` (pushed, deleted by the merge): `d7d48e83f` code and tests, `059aba4e1` fixes to the tests that used an anonymous object as their unlowerable example, `5a4f7ce4d` docs and snapshot, `2144575d2`/`f4afc9d0c` coverage test and spelling and render fixes, `16c023bf2` the final restructuring (audited). [#730](https://github.com/alexyorke/SharpProof/pull/730) is squash commit `a4ed77ae9a5d1842925dd92d37635960f5ddbaa6` (tree `99f702f4...`, identical to the PR head `16c023bf2`). `C:/w/PurelySharp` is fast-forwarded to it.

**Change** (`RoslynTotalExpressionLowerer.AnonymousObjects.cs`, a case in `LowerBodyValue` after the core object creation). `new { A = a, B = b }`: the values are lowered left to right, then `AllocateValue` makes one allocation and `CallSnapshot` records an opaque call to the compiler's constructor with the values as arguments and effects `Writes` only (no throw, no allocation: the compiler's constructor only stores its parameters). The worker treats a `Writes` opaque call as a store with no region, so it forgets the heap; a member read of the object is an unknown getter, so a claim about what the object holds is `Unknown`. A callee that holds one is the callee extension `AnonymousObject` (33554432), part of `FirstLoweringOnly`: only the first lowering of a body admits it and the root body always does. The Roslyn CFG captures every value that is not a constant, a local or a parameter, so the creation only reads captures back and a value that does not lower is refused at its capture, before the creation is visited; an early `return Approximate(...)` inside the loop was therefore a line no input reaches and failed the 100 percent line floor in CI. The classification is now read once after all values are lowered (`First`, as `ApplyBody` does), in one ternary line, `StoreAnonymousObject` holding the rest.

**Tests.** `AnonymousObjectCreationLoweringTests` (12: exactness, order, fault before the call, one allocation and one `Writes`-only call, a value that does not lower, extension binds unless refused, the root body admits it) and `AnonymousObjectCreationTests` (7 worker claims). Thirteen existing tests used `new { N = n }` as their unlowerable example (`ReusedAttemptTests`, `EnlargedBudgetRetryTests`, `DeconstructionAssignmentLoweringTests`, `ReferenceArrayInitializerLoweringTests`, `TypedSourceCallLoweringTests`, worker `UnexpandedSourceCalleeTests`, `BlockerCensusTests`); they now use `__refvalue(__makeref(x), int)` (census label `InvalidOperation: None of System_Int32`) or `var a = __makeref(n);`. The next change that lowers `AnonymousFunction`, decimal arithmetic or `__refvalue` will meet the same kind of test failures: look for the canary before choosing a new one.

**Audit.** Run twice, the second on the merged code, six workers, run alone (866 s and 925 s). Against the verified #729 report: methods 2,294 newly exact (1,531 distinct), 0 lost, 0 added, 0 removed, 549 label-only; other entries 494 newly exact, 0 lost; the two runs agree on every row. Exact methods 602,233 to 604,527 of 854,932; non-methods exact 836,112 + 494 of 1,125,083. The sole blocker `AnonymousObjectCreation of class` fell from 2,200 rows to none; of 514 rows with the label that stay blocked, 164 are now blocked by an anonymous function, 59 by the work budget, 48 by a static field of a source class, 22 by a method reference. No timeouts. `ConvertToReferencedWorkflow` took 5.9 s in the first run and 9.3 s in the second (7.7 s at the baseline; exact each time), so it moves by about 3 s with machine load and sits close to the 10 s limit: do not run anything else during an audit. Hashes of the second run: methods `92d0ba83f3db72ac00b576ae404236c5b996636769e961c9e4fb2015d5ab9bff`, non-methods `7d64f4ad1b3d74406d98b434d6fe6a41d2d59ff002bb6d2bc6627ce4f8c63d73`, summary `4656894479a4912ff4a08747c89efcb19b04b35516221eb1df07c68e401d8459`.

**Where CI time goes (measured on the runs of #729 and #730).** 21 lanes run in parallel and the wall time is 7 to 7.5 minutes: the slowest lane is about 6 minutes (`package-3` 372 s, `gates-shards` 368 s, `gates-corpus-b` 316 s; the shortest `worker-a1` is 133 s), setup of the tooling image 23 to 33 s in every lane, then `coverage` 17 s and the final check 5 s after all lanes. The sum of lane durations is about 4,700 s, so rebalancing the five slowest lanes toward the mean (about 250 s) could save at most about 2 minutes; CI overlaps the 14 to 15 minute audit, so it is not what delays a merge. Not done.

**Twelve audit workers lost two methods to the timeout** (see the runbook). **Dev Drive:** the owner has a Dev Drive `D:` (ReFS, 500 GB, 458 GB free). The checkout sizes are small (`.git` 4 GB, the linked checkout 12 GB of which nearly all is old `artifacts/oss-audit-*` reports, the Windows NuGet cache 12 GB); Docker's disk image is 161 GB of which 108 GB is reclaimable volumes. Whether moving them speeds anything up has not been measured.

## Iteration speed, and a lowering that was repeated, completed in #729

Branch `codex/reuse-equivalent-attempts` (pushed): `4ce4ae161` on top of #728 (`df6fdfe95`). [#729](https://github.com/alexyorke/SharpProof/pull/729) is squash commit `72dc99a0d05a5a7ac8fde2ce04a6f68f8299dd94` (tree `34eac169b`, identical to the PR head; its 25 checks passed before the audit finished). `C:/w/PurelySharp` is fast-forwarded to it, and the report below is archived as `artifacts/oss-audit-baseline-72dc99a0d/` and copied to `artifacts/oss-audit-baseline/`. It changes no verdict and no label; it makes the lowering faster. The owner asked on 2026-12-20 why an iteration took so long, then to push each branch for CI while its audit runs and to profile and speed things up.

**Where the time of one change went (measured).** The full audit takes **14 to 17 minutes** wall (an earlier note said 65; that was a sum over workers). The local chain took about 30 minutes: the plain whole-suite runs (worker 3.5 min, frontend 0.8, gates 6.9) repeat what the six coverage shards run, which have exactly the same tests (11,289 worker, 4,388 frontend; the shard counts add up to the plain counts), so they were about 13 minutes of repetition, and the chain is the same set of checks that CI runs (25 checks, 8 to 10 minutes, in parallel). A failed chain costs another 30 minutes. In the audit, 92 percent of the summed time is classification (load 182 s, diagnostics 230 s, classification 5,010 s at #728), and 854,932 rows are only 396,336 distinct methods: each project is audited once per target framework, 55 percent of method time is a method already seen under another framework, but only 0.74 percent of those repeats differ in the exact verdict, so a one-framework audit is a rough check, not the gate. Docker has 28 CPUs and 42 GB; six workers give 15 minutes of ideal wall time and twelve would give 7.5, but a twelve-worker run was stopped at 11 minutes with 641 of 3,067 projects done, so twelve is unproven (eight workers next to other builds timed out earlier). The audit's server GC is already set in `SharpProof.Gates.csproj`.

**Profile** (counters in `handoff-tools/lowering-profile.patch`, applied with `handoff-tools/apply-profile.py <checkout>`, which prints one `PROFILE` line per key to the audit log; aggregate with `handoff-tools/profile.py <log>`; never commit it). Sample of 20 repositories before #729, one framework: binding the contract 3 percent of the time, control-flow graph 1, per-lowering setup 0.1, **the lowering 97**. Bodies that lower exactly at the first attempt cost 1.8 ms each and are 18 percent of the lowering time; bodies that are not exact are 70 percent. The repeat of a body that is not exact with the newest callee features refused (`LowerAsBefore`) was **35 percent** of the lowering time and produced an exact body for **47 of 36,491** bodies.

**Change** (`RoslynProgramLowering.LowerCandidate`, `Attempt`). Lowering is deterministic and a session records every feature it consults and admits (`BoundExtensions`), which `Retry` already used to skip a retry. `Attempt` now does the same for any attempt: an earlier attempt with the same budget, stop and recovery mode that refused nothing this one does not, and never consulted what this one refuses beyond it, did what this would do, so its result is returned and the lowering is not run again. The first repeat (28,500 of 36,000 in the sample) and every combination of newest features that no callee consulted are gone. The retry ladder, the budgets and the 10 s limit are unchanged. Temporaries are numbered from a counter that the context never resets, so a later successful lowering of such a body can number its temporaries lower than before; nothing compared them in any test or in the audit.

**Test.** `ReusedAttemptTests`: a body that abstains at an anonymous object and consults no callee feature reports its first abstention once (twice before). A test that makes a callee consult a newest feature was not written: those features need a callee that is expanded although ordinary calls are opaque, and `InterpolatedStringLoweringTests` and `EnlargedBudgetRetryTests` cover the paths where the repeat must run. One frontend test failed in the fresh checkout only (`GenuineNativePeIsAReadableUnsupportedPayload` needs the native Z3 package in that checkout's package cache) and passed in CI.

**Audit** against the #728 report, run on `4ce4ae161`: methods 854,932 rows both, **0 newly exact, 0 lost, 0 added, 0 removed, 0 label changes**; other entries 1,125,083 rows both, all unchanged. Exact methods 602,233 both. No timeout; the slowest method 9.69 s to 7.66 s. Total method time **4,351 s to 3,699 s (15.0 percent less)**; the audit took 861 s. Sample of 20, same code with and without: classification 1,424 s to 1,184 s; the two label differences were timeouts of the run without it. `CreatePlan` 9.7 s to 6.3 s, `TryCreate` 8.1 s to 6.2 s, `CreateCatalogMaps` 5.4 s to 3.6 s, `AddAsync` 3.4 s to 2.7 s (6 rows), `ConvertToReferencedWorkflow` 7.5 s to 7.7 s, `ConvertToOnTrigger` 6.2 s to 7.1 s (both exact; the last two did not gain).

| File | SHA-256 of the #729 report |
| --- | --- |
| `methods.jsonl` | `65b64e6dde96673e4650119d220cba2d3b0130695a368d724b50e0fbc18c27e3` |
| `non-methods.jsonl` | `3af05309ea3ed5b70179d7e0fd3aea523039abf2fcf314a918015b8fce48aa8c` |
| `summary.json` | `316d73fc1acc475dca97430e42e4e3229a62ec7f23df2792c3121059f5dcf28b` |

**Tried and dropped.** `DOTNET_TieredPGO=0`, `DOTNET_GCgen0size=0x20000000` and `DOTNET_gcConcurrent=0` each made the sample slower (classification time +19, +15 and +11 percent; run-to-run noise here is about 10 percent), so the defaults stay. Raising the work budget was tried earlier and did not pay.

**The loop from now on.**
1. Run the targeted tests (`tooling test -Target ... -TestFilter ...`). Do not run the plain whole suites and the coverage shards both; the shards are the suites.
2. Commit, push and open the PR **at once**, without arming auto-merge. CI runs the whole chain (suites, coverage floor of 212 launcher lines, docs, layout, format, lint) in 8 to 10 minutes. The local 30-minute chain is not needed for a change CI will check.
3. While CI runs, audit. For hotspots and regressions while developing, use the sample and one framework: `pwsh -NoProfile -File handoff-tools/perf-audit.ps1 -Sources (Get-Content handoff-tools/audit-sample.txt) -Workers 8 -OneFramework 1` from the checkout (about 4 minutes; 56 percent of the corpus time; the sample is the 6 repositories that take the most time plus 14 chosen with `random.seed(728)`, because a pure random 20 gave exact, non-exact and work-budget time shares that swung from 19 to 36 percent while this one stays within 3 points over five seeds). Then run the **full** audit once (`-Workers 6`, about 15 minutes), alone, and compare by key with `handoff-tools/compare2.py` and `timing.py`: zero lost, zero added or removed, no timeout, the three watched methods in budget. Only a full run proves zero losses; a sample cannot.
4. When the comparison is clean, arm `gh pr merge <n> --repo alexyorke/SharpProof --squash --auto` (it merges at once when CI is green), verify the merged tree, fast-forward `C:/w/PurelySharp`, archive the report, update this file.
Two linked checkouts can be used at once: `git worktree add C:/w/sp-<name> -b codex/<name> origin/master` with its own `COMPOSE_PROJECT_NAME`; edit one while the other's container task runs (never edit a checkout while its own task is copying it, and never run two timed audits together).

**Where the time is now** (sample, after #729): bodies that lower at the first attempt 227 s of 1,237 s; first attempts that run out of work 118 s; the as-before repeat with newest features refused at the enlarged budget 190 s (1,745 abstaining at 65 ms, 431 out of work at 178 ms) for about 47 gains. Candidates, none started: (1) that repeat is 25 percent of the lowering time; skipping a branch whose refused features were bound only after the first abstention would be exact for the first attempt but not for the retry stages that follow an attempt that ran out of work, so it needs the full-audit zero-loss gate and an argument, not a guess; (2) the fixed cost of 1.8 ms per body (seven graph-walking `Track*` passes per lowering, a session per attempt); there is no sampling profiler in the image (`dotnet-trace` is not installed and downloading it needs the owner's permission).

## A foreach over an array of references, completed in #728

Branch `codex/array-loop-elements` (pushed): `1e63b39c1` code and tests (audited commit), `67a9f0f4d` docs, `0edb31874` snapshot, `c3a3bbb02` the census test that this construct made stale, on top of #727 (`6429e6e41`). [#728](https://github.com/alexyorke/SharpProof/pull/728) is squash commit `df6fdfe9559f2063e80d808efefbddea7f705f6f` (`src`, `tests`, `docs`, `eng` and `SEMANTICS.md` of master are byte-identical to the PR head `c3a3bbb02`). `C:/w/PurelySharp` is fast-forwarded to it, and the report below is archived as `artifacts/oss-audit-baseline-df6fdfe95/` and copied to `artifacts/oss-audit-baseline/`.

**Change** (`RoslynTotalExpressionLowerer.ForEachElements.cs`, a call in front of the `ReferenceDowncast` block). The control-flow graph reads an array through its non-generic enumerator and casts `Current` (an `object`) to the loop variable's type with a conversion the compiler generates: `IOperation.IsImplicit` is true and `Conversion.IsImplicit` false, which `ReferenceDowncast` filters out with `IsImplicit: false`, so `downcast to class`, `downcast to System_String` and `downcast to interface` were one construct. `foreach` over `int[]` already lowered (an unboxing). The cast now lowers when its syntax parent is a `ForEachStatementSyntax` whose expression has a one-dimensional array type whose element type equals the cast's type (a string, a class or an interface; not `object`, a type parameter, an array or a delegate): the operand `Current` is an unknown call and the value a fresh unknown of the element type (one `Approximation` havoc, null included), with no fault, because the cast of an element of that array cannot fail. An `ArrayList` loop, a loop variable of another type and a multidimensional array keep their refusal.

**Tests.** `TypedSourceCallLoweringTests`: 6 loops that lower at the root, 4 casts that keep their refusal. `ArrayLoopElementTests`: 7 worker claims (4 Proven for what holds for every element, 3 Unknown for what depends on one). `BlockerCensusTests`: 4 cases, and `ForeachImplicitConversionIsNotReportedAsVariableDeclarator` now loops over an `ArrayList` (it expected exactly this construct to be refused).

**Audit** against the #727 report, run on `1e63b39c1`: methods 854,932 rows both, **4,128 newly exact (2,285 distinct), 0 lost, 0 added, 0 removed**, 1,951 label-only; other entries 59 newly exact (23 distinct), 0 lost, 0 added, 0 removed, 59 label-only. Exact methods 598,105 to 602,233. No timeout (slowest 9.69 s). Total 4,351 s (4,110 s): +212 s over unchanged methods and +29 s over changed ones, median ratio 1.04, mean 1.06 over methods above 2 s, because a callee that was an unknown call is now lowered inside its caller. `ConvertToReferencedWorkflow` 7.5 s, `ConvertToOnTrigger` 6.2 s, `SolutionModuleAdder.AddAsync` 3.3 to 3.6 s (2.5 to 2.9 s before; exact both times), Orleans `CreatePlan` 9.7 s (8.2 s) and `TryCreate` 8.1 s (6.6 s), both not exact and the methods nearest the 10 s limit, `CreateCatalogMaps` 5.4 s.

| File | SHA-256 of the #728 report |
| --- | --- |
| `methods.jsonl` | `b4a1a176f6e710ee3edde1bdece4ecab56fc4d61435a6cac2f79147eca489fb2` |
| `non-methods.jsonl` | `4135e5de6ddfa45ed8cecb85e9a58927b65f31f4e8dddcffcb0b5e9f9d813cfa` |
| `summary.json` | `271fe2579c1bf4517b1afed7c4062dd95a7f69673cc15b790d7f246b6693ae66` |

**Checks.** The local chain on `0edb31874`: worker 11,289 passed (1 skipped), frontend 4,388, gates one failure (the stale census test, fixed by `c3a3bbb02` and passing in the gates coverage shards that ran after it), the six coverage shards leave exactly the 212 launcher lines, docs, layout, format-check and lint pass. The 25 checks of the PR passed about 10 minutes after the push and the PR merged by itself.

**Remaining downcast sole blockers** (methods whose only blocker is the label, on the #728 report): `downcast to System_String` 403, `class` 265, `type parameter` 252, `array` 158, `delegate` 105, `interface` 19. **Largest sole blockers that are not type-initialization policy:** `AnonymousFunction` 13,435, `MethodReference` 7,562, `new source class` 2,682, `AnonymousObjectCreation of class` 2,200, `SimpleAssignment of System_Double to indexer` 1,508, `property source class` 1,385, `ParameterReference of class` 1,230, `call source struct instance` 1,143, `CollectionExpression of interface [empty]` about 800 and `[elements]` about 720.

## Property patterns over a reference, completed in #727

Branch `codex/property-patterns` (pushed): `ff74d129a` code and tests (audited commit), `4cb2207d0` docs, `6b3f1181d` snapshot, `da535633a` the fixes the first full chain found, on top of #726 (`75ab6a837`). [#727](https://github.com/alexyorke/SharpProof/pull/727) is squash commit `6429e6e41e1d584867aa82acf94b49ed64b9c39d` (`src`, `tests`, `docs`, `eng` and `SEMANTICS.md` of master are byte-identical to the PR head `da535633a`). `C:/w/PurelySharp` is fast-forwarded to it, and the report below is archived as `artifacts/oss-audit-baseline-6429e6e41/` and copied to `artifacts/oss-audit-baseline/`.

**Change** (`RoslynTotalExpressionLowerer.PropertyPatterns.cs`, a `RuntimeTypeBody` case, an allowance in `Reject` and a `TryLeaf` case for `InstanceReferenceKind.PatternInput`). `x is { P: 1, Q: > 0 }`, `x is T { ... } v` and `x is not { ... }` over a reference (class, interface, string, array) lower: type and null test, the tested value held in a temporary (a getter run by an earlier subpattern cannot change what a later one reads), then each member read in order on the held value, the first failing subpattern ending the test. Subpatterns are anything `BuiltInPattern` builds (constants, null, relational, `and`/`or`/`not`). Refused: a nested recursive or declaration subpattern, `var`, a member of a nullable or struct, a string or array variable from an object, a captured variable, a type parameter. Two traps: `Reject` runs before `TryLeaf` and refuses every instance reference but implicit `this` (the `PatternInput` case must be admitted there as well), and an abstention in the middle must route its open block to the join block, or `IrProgramBuilder.Build` throws "Every program block must end in a control-flow terminator".

**Tests.** `RuntimeTypeLoweringTests`: 24 replay cases against the CLR, 8 refusals (including an inexact input and an inexact member, which the coverage gate needed). `PropertyPatternTests`: 22 worker claims (effects of a getter seen only after the earlier subpatterns pass). `ReferenceNullPatternFlowTests`: `s is { Length: > 0 } ? s.Length : 0` is now Proven (was Unknown; the CLR oracle in that test agrees) and `s is { Length: > 0 } ? 0 : s!.Length` is Refuted. A source getter that throws cannot be replayed by the frontend harness (`Unsupported`). The spelling list `eng/lint/project-words.txt` gained `subpattern` and `subpatterns`.

**Audit** against the #726 report, run on `ff74d129a`: methods 854,932 rows both, **1,318 newly exact (609 distinct), 0 lost, 0 added, 0 removed**, 1,216 label-only; other entries 263 newly exact (134 distinct), 0 lost, 0 added, 0 removed, 46 label-only. Exact methods 596,787 to 598,105. No timeout. Total 4,110 s (3,964 s); +140 s over unchanged methods and +5 s over changed ones, median ratio 1.02, p90 1.22 over 151 methods (machine spread). `ConvertToReferencedWorkflow` 7.9 s, `ConvertToOnTrigger` 6.4 s, `SolutionModuleAdder.AddAsync` 2.5 to 2.9 s, Orleans `CreatePlan` 8.2 s and `TryCreate` 6.6 s (not exact), `CreateCatalogMaps` 6.5 s.

| File | SHA-256 of the #727 report |
| --- | --- |
| `methods.jsonl` | `dabf91abb5fc54fe1dc0e33d2f60c04525184418d76a2a1d77b74c92c93f9979` |
| `non-methods.jsonl` | `c452c61397472aea4950d5a5d7a7fe593f972563dedeb6c5b7f0749d6c1e9611` |
| `summary.json` | `2bf1c9e519bcc07a91032a68cc8f8b616dd61acf95cda81820f96744de7df100` |

**Checks on the final commit.** Worker whole 11,282 passed (1 skipped), frontend 4,378, gates 765; the six coverage shards leave exactly the 212 launcher lines; docs, layout, format-check and lint pass. The first full chain on the same change failed three ways (a worker test whose Unknown became Proven, two uncovered refusal lines, the spelling list) and the fixes were committed before the second run.

**Remaining type-pattern groups** (sole-blocker methods on the #727 report, 1,322 in all): `System_Object [declaration,to-string]` 289, `type parameter [declaration]` 180, `System_Object [declaration,to-value-type]` 139, `System_Object [declaration,to-type-parameter]` 114, `class [declaration,to-type-parameter]` 99, `System_Object [declaration,to-array]` 47, and about 270 property patterns with nested, `var` or declaration subpatterns (`interface [constant,property,recursive]` 59, `class [constant,property,recursive]` 41, `class [declaration,property,recursive]` 29).

**Done in #728: foreach over an array of references** (the section above).

## The type pattern label, and a string or array tested through its own type, completed in #726

Branch `codex/type-pattern-labels` (pushed): `2fcd4a5ec` label, `f3e232c28` code and tests (audited commit), `ba9a4e33e` docs, `901270c6e` snapshot, on top of #725 (`697dc3e45`). [#726](https://github.com/alexyorke/SharpProof/pull/726) is squash commit `75ab6a837f30b940767495942efa0aaf79862f31` (27 checks passed, 1 skipped; `src`, `tests`, `docs`, `eng` and `SEMANTICS.md` of master are byte-identical to the PR head `901270c6e`). `C:/w/PurelySharp` is fast-forwarded to it, and the report below is archived as `artifacts/oss-audit-baseline-75ab6a837/` and copied to `artifacts/oss-audit-baseline/`.

**Change.** The census label of a type pattern (`BlockerCensus.cs`) is now `type pattern on <input kind> [<pattern kinds>]`, with `to-string`, `to-array`, `to-type-parameter`, `to-value-type` or `to-dynamic` added when the matched type is one of those (`PatternShape(pattern, matched: true)`). In `RuntimeTypeBody`'s `TypePattern` a declared variable for a string or an array is refused only when the input's static type is not already the matched type: `s is { } t`, `s is string t`, `a is int[] b` bind the same reference.

**Sole-blocker methods by label** (report of this change; a sole blocker is a method whose only label is the one): property patterns 1,307 (`class [constant,property,recursive]` 515, `interface [constant,property,recursive]` 206, `class [property,recursive,relational]` 77, `interface [property,recursive,relational]` 66, `System_String [property,recursive,relational,to-string]` 40), string from an object 287 (`System_Object [declaration,to-string]` 286), type parameter 249 (`type parameter [declaration]` 180, `System_Object [declaration,to-type-parameter]` 114, `class [declaration,to-type-parameter]` 99), value type from an object 149 (`System_Object [declaration,to-value-type]` 137), array from an object 61, other 187.

**Audit** against the #725 report, run on `f3e232c28`: methods 854,932 rows both, **276 newly exact (168 distinct), 0 lost, 0 added, 0 removed**, 5,008 label-only; other entries 30 newly exact (16 distinct), 0 lost, 0 added, 0 removed, 679 label-only. Exact methods 596,511 to 596,787. No timeout. Total 3,964 s (4,193 s). Median ratio over the 177 unchanged methods above one second 0.91, p90 1.09. `ConvertToReferencedWorkflow` 7.8 s (7.9 s), `ConvertToOnTrigger` 6.3 s (6.9 s), `SolutionModuleAdder.AddAsync` 2.5 to 2.9 s, Orleans `CreatePlan` 7.8 s and `TryCreate` 6.6 s (not exact), `CreateCatalogMaps` 6.8 s.

| File | SHA-256 of the #726 report |
| --- | --- |
| `methods.jsonl` | `186f9bce5cf69ac1fa3c4601958f5c890eb2f65a648158395dcebce8ac8d8377` |
| `non-methods.jsonl` | `6d32b7b2845b3b464fc3cfbcff3925faf3164da1a2a01a8f291ef45bc07fc2aa` |
| `summary.json` | `fdd443c44c390c9ccfa3d0f65b6244e4a33fe0266f8ee536fb1fb178c36e4af9` |

**Checks on the final commit.** Worker whole 11,259 passed (1 skipped), frontend 4,346, gates 765; the six coverage shards leave exactly the 212 launcher lines; docs, layout, format-check and lint pass.

**Done in #727: property patterns** (next section).

## Patterns over a nullable, completed in #725

Branch `codex/nullable-property-patterns` (pushed): `59181e572` code and tests, `602d6336d` docs, `56b7b91e6` snapshot (audited commit `59181e572`), on top of #724 (`a889c23bc`). [#725](https://github.com/alexyorke/SharpProof/pull/725) is squash commit `697dc3e45f81a2c2a02a469c1d9dfa567ea4faa8` (checks passed; `src`, `tests`, `docs`, `eng` and `SEMANTICS.md` of master are byte-identical to the PR head `56b7b91e6`). `C:/w/PurelySharp` is fast-forwarded to it, and the report below is archived as `artifacts/oss-audit-baseline-697dc3e45/` and copied to `artifacts/oss-audit-baseline/`.

**Change** (`RoslynTotalExpressionLowerer.Nullables.cs`). `x is null`, `x is not null`, `x is { }`, `x is T v`, `x is { } v` and `and`, `or`, `not` of those over a `DateTime?`, `Guid?` or `DateTimeOffset?` lower. The pattern case that served the modeled nullables (`WithParts`) moved into `NullablePatternValue`, which now also binds a variable of an empty recursive pattern. A new case `UnknownNullablePattern` (only with `AllowOpaqueCalls`, only when `ModeledNullableUnderlying` is null) lowers the operand once and takes the has-value fact and the value as two separate approximated temporaries. Over a modeled nullable `NullablePattern` accepts a recursive pattern with no subpatterns and `NarrowedType` equal to the underlying type as the has-value test. Refused as before: a member pattern, a variable below `and`, a closure over the variable, a type that is not the value's own.

**The artifact validator.** The first version havocked both facts in one `IrHavocInstruction`. `CompilerTotalCallableArtifactCodec.IsSourceInstruction` admits a havoc of exactly one variable, so serializing a method with it failed with "The Total source program contains unsupported executable evidence" and "The compiler manifest callable payload is invalid". The audit would not have shown it (it never serializes); only the worker tests that go through `CompilerTotalCallableArtifactTests.CreateArtifact` or `ShadowTestProject` do. Every new lowering that havocs must emit one `Havoc` per variable.

**Tests.** Frontend: nine `{ }` replay cases in `NullableValueLoweringTests` (and the shapes that stay closed there), thirteen lowering cases in `TypedSourceCallLoweringTests` (`APatternOverAnOpaqueStructNullableRunsItsOperandOnce`). Gates: `BlockerCensusTests` had a case that now lowers (`d is System.DateTimeOffset x && x.Year > 1`); it was replaced by two cases that still refuse (`[property,recursive,relational]` and `[and,declaration,property,recursive,relational]`). Worker: `UnmodeledNullablePatternTests`, 36 claims (patterns pure, an impure operand a violation, member patterns unknown, `int?` claims decided, `(d is null) == (d is null)` and its kin Unknown with `CounterexampleNotReplayable`, not Refuted and not Failed).

**Audit** against the #724 report, run on `59181e572`: methods 854,932 rows both, **471 newly exact (233 distinct methods), 0 lost, 0 added, 0 removed**, 949 label-only; other entries 77 newly exact (44 distinct), 0 lost, 0 added, 0 removed, 43 label-only. Exact methods 596,040 to 596,511. No timeout. Total 4,193 s (4,062 s); the sum of the differences over methods whose labels did not change is +125.7 s and over changed methods +4.8 s, so the lowering is not the cause. Median ratio over the 159 unchanged methods above one second 1.03, p90 1.33. `ConvertToReferencedWorkflow` 7.9 s (7.8 s), `ConvertToOnTrigger` 6.9 s (6.3 s), `SolutionModuleAdder.AddAsync` 2.6 to 3.1 s, Orleans `CreatePlan` 9.0 s and `TryCreate` 7.2 s (not exact either time), `CreateCatalogMaps` 5.8 s.

| File | SHA-256 of the #725 report |
| --- | --- |
| `methods.jsonl` | `84087638882670a0b2ff66e8989ac87dff0150b10546f123aa5e70e3b1b90d30` |
| `non-methods.jsonl` | `94e5f452d9eabd612f4c1c2d63c24fb00aa2c23dda451c59acc91037152c82d9` |
| `summary.json` | `8abdf6e27557685b8774287a0ff78a48c40b65d727e527aa1b87611ccd7ec0db` |

**Checks on the final commit.** Worker whole 11,251 passed (1 skipped), frontend 4,338, gates 761; the six coverage shards leave exactly the 212 launcher lines (Host 92, Worker 120); docs, layout, format-check and lint pass (the contributor-covenant.org link answered). The chain script `final-arr.ps1` must be started with `pwsh -NoProfile -File`; `powershell.exe` stops at the first step because the container's progress lines on stderr become errors.

**Done in #726: the type-pattern label.** The census rule `IIsPatternOperation { Pattern: IDeclarationPatternOperation or ITypePatternOperation or IRecursivePatternOperation }` over a reference or type parameter (`BlockerCensus.cs`, "type pattern on …") says nothing about why the pattern is refused. Sole-blocker methods on the #724 report: class 895, `System_Object` 670, interface 456, type parameter 235, `System_String` 201, array 59 (about 2,500). Samples show three reasons: a string or array match (`value is string s`, refused in `TypePattern` because an object is not bridged to a string or array value), a type parameter (`tokens[i] is TResult token`), and a property subpattern (`candidate is DbException { IsTransient: true }`). `PatternInput` instance references are not handled anywhere in the frontend. Name those three in the label first (as #722 did), then pick the largest.

## Type and null tests joined by `and`, `or` and `not`, completed in #724

Branch `codex/type-pattern-combinators` (pushed): `763af2994` code and tests, then the docs and snapshot commit, on top of #723 (`b5430b72f`). [#724](https://github.com/alexyorke/SharpProof/pull/724) is squash commit `a889c23bc49c646f1ef0dbf9a89b109d8df41e1e` (27 checks passed, 1 skipped; `src`, `tests`, `docs`, `eng` and `SEMANTICS.md` of master are byte-identical to the PR head `94b5f0f85`). `C:/w/PurelySharp` is fast-forwarded to it, and the report below is archived as `artifacts/oss-audit-baseline-a889c23bc/` and copied to `artifacts/oss-audit-baseline/`.

**Change.** `o is A or B`, `o is not (A or B)`, `o is null or A` and `o is not null and not A` over a reference input (class, interface, `object`) lower. `RuntimeTypeBody` in `RoslynTotalExpressionLowerer.RuntimeTypes.cs` has a second `IIsPatternOperation` case after the single-test one: `IsCombinedTypePattern` accepts a binary pattern (or `not` of one) whose leaves are type tests with no variable and `null`, with at least one type test, and `CombinedTypePattern` lowers the input once and builds the term with `TypeTestPattern`. `TypeTest` is the shared leaf (the non-null test when the input's static type converts to the matched type by identity or an implicit reference conversion, else `RuntimeTypeIs`). Refused: a variable, a property, recursive or list pattern, a type parameter, a value type that is not boxable (`System.DateTime`), nesting deeper than 256. The input's own abstention is kept. An object the body allocated has a known type, so the claim is proven or refuted; a parameter's test stays unknown.

**Tests.** Frontend `RuntimeTypeLoweringTests`: ten replay cases against the CLR, four refusals, the deep chain and an inexact operand. Worker `CombinedTypePatternTests`: 18 claims (11 proven, 4 refuted, 3 not proven). The replay cases use `object`-typed variables on purpose: `A a = x > 0 ? new B() : new A();` abstains on the reference upcast of a conditional, with or without this change, so a base-class-typed local is not a usable test input.

**Audit** against the verified #723 report, run on `763af2994`: methods 854,932 rows both, **559 newly exact (250 distinct, 33 repositories; `modernuo` 47, `ilspy` and `elsa-core` 24, `meziantou-analyzer` 22, `ooplesfinance-stockindicators` 21, `jellyfin` 20, `quartznet` 17), 0 lost, 0 added, 0 removed**, 446 label-only; other entries 92 newly exact (45 distinct), 0 lost, 0 added, 0 removed, 6 label-only. Exact methods 595,481 to 596,040. No timeout. Total 4,062 s (4,339 s on #723); the median ratio over the 174 methods above one second with unchanged labels was 0.90, p90 1.15. `ConvertToReferencedWorkflow` 7.8 s (7.0 s), `ConvertToOnTrigger` 6.3 s (7.2 s), `SolutionModuleAdder.AddAsync` 2.7 to 2.9 s, Orleans `CreatePlan` 8.5 s and `TryCreate` 7.2 s (7.6 s and 6.3 s; not exact either time). None of the slower ones holds a combined type pattern. Do not raise the 10 s limit. The canonical corpus snapshot is unchanged.

| File | SHA-256 of the #724 report |
| --- | --- |
| `methods.jsonl` | `81F3E5EB19C225F0B5A1E08447CA88067C5B42AC06B19D9690FEC0A79478B10E` |
| `non-methods.jsonl` | `924A3251F62E059C625F7EA3A8368BD3715C3C6B4B1D14095187F5D62EB5B92A` |
| `summary.json` | `B18D878CF81840762F452C6D13C118C997CD65806B50343CC584803852E71A40` |

**Checks on the final commit.** Worker whole 11,215 passed (1 skipped), frontend whole 4,317, gates whole 760; the six coverage shards leave exactly the 212 launcher lines uncovered; docs, layout and format-check pass. **Lint failed twice on the link check** (`https://www.contributor-covenant.org/version/2/1/code_of_conduct/` answered 500 from the container, in `CODE_OF_CONDUCT.md`, which this change does not touch) and passed on the third run; a header-only request from the host returned 200. If CI reports that link, rerun the failed job.

**Left in the group** (sole-blocker methods on the #724 report): `IsPattern on nullable [recursive]` 78, `class [constant,not,property,recursive]` 58, `System_Object [declaration,not]` 46 (a declaration of a string or array under `not`), `nullable [null]` 44, `nullable [not,null]` 30, `System_String [not,recursive]` 22, `System_Object [constant]` 20. The nullable groups were not read yet.

## Arrays and collection expressions of reference elements in the verified body, completed in #723

Branch `codex/reference-element-arrays` (pushed): `6cfaca7c6` code and tests, `d25f9eea4` initializer limit, `acee02aed` docs and snapshot, on top of #722 (`b4b573e08`). [#723](https://github.com/alexyorke/SharpProof/pull/723) is squash commit `b5430b72fa23975def1b28fa320bed2a60e5f2fa`; `src`, `tests`, `docs`, `eng` and `SEMANTICS.md` of master are byte-identical to the PR head `acee02aed`, all 27 checks passed (one skipped), and `C:/w/PurelySharp` is fast-forwarded to it.

**Change.** `new object[] { a, b }`, `new[] { Name(x), "c" }` and `string[] x = [s, "c"]` (class, interface, string, delegate and object elements) lower as `Allocate` plus one `ElementWrite(block, FreshWriteSite(element), array)` per element, in order (`LowerElementwiseArray` in `RoslynTotalExpressionLowerer.BodyValueCases.cs`; the shape test is `IsSupportedReferenceArrayInitializer` and `IsSupportedReferenceArrayCollection` in `CSharpOperationSemantics.Allocations.cs`). No element value is kept, so a read gives an unknown value and a call given the array forgets memory. The dispatch is gated by `AdmitReferenceArray` in `RoslynTotalExpressionLowerer.cs`, which refuses three places:

1. A callee. `RootBody` (`IsRootBody()` in `RoslynTotalProgramLowerer.cs`, the hook the property mutation already uses) is false there, so a callee that holds an array stays an unknown call, as before.
2. A field initializer of a class the body constructs. `StoreConstructionInitializers` lowers those under the caller's context, so they looked like the root's own code. A counter (`_constructionInitializers`, hook `InConstructionInitializer`) makes `AdmitReferenceArray` refuse them. Without it two canonical corpus methods, Humanizer `OSS0492` (`RomanianOrdinalNumberConverter.Convert`) and `OSS0493` (`RomanianNumberToWordsConverter.Convert`), moved from SP0047 to SP0002, because both construct `RomanianCardinalNumberConverter` with three array fields. The corpus snapshot and ratchet are unchanged.
3. An array that is a call's argument, directly or through conversions (`Use(new object[] { a })`, a `params` array, `Task.WhenAll(new Task[] { ... })`). Arguments keep the handling the call gave them.

**What the first version taught.** It had no limits, gained 2,506 rows and broke 17 pinned tests (the unchecked call sites of a `params` call, the fork-join resource plan) and the canonical corpus. The corpus break was `NodaTime` `BclDateTimeZoneSource.GetIds`: it calls a callee that returns `new[] { local.Id }` as an `IEnumerable<string>` under a branch, and the whole worker run was `Failed (CounterexampleReplayFailed)`. A `CalleeExtension.ReferenceArrays` flag was tried and dropped; root-only plus the argument rule is simpler and keeps the callee path as it was.

**Audit** against the verified #722 report (`b4b573e08`), run on `d25f9eea4` (the docs commit changes no code): methods 854,932 rows both, **508 newly exact (283 distinct, 43 repositories), 0 lost, 0 added, 0 removed**, 1,745 label-only; other entries 208 newly exact (113 distinct), 0 lost, 0 added, 0 removed, 38 label-only. Exact methods 594,973 to 595,481. No timeout. Total time 4,339 s (3,639 s on #722); the median ratio over the 123 methods above one second with unchanged labels was 1.14, p90 1.40, so most of it is the machine. `ConvertToReferencedWorkflow` 7.0 s, `ConvertToOnTrigger` 7.2 s (5.8 s; its body has no array literal and other `actions-runner` methods near 2 s took 1.2 to 1.4 times as long), `SolutionModuleAdder.AddAsync` 2.6 s, nopcommerce `CreateCatalogMaps` (not exact) 6.9 s (5.0 s). An earlier run of the version without the initializer limit timed out Orleans `CreatePlan` and `TryCreate` (7.7 s and 6.4 s before, 10 s); they took 7.6 s and 6.3 s this time and neither holds an array, so it was noise. Do not raise the 10 s limit.

| File | SHA-256 of the #723 report |
| --- | --- |
| `methods.jsonl` | `456BE2A512B6C6EA039F7AA656ADF2D976D212F391A0E5BD56B6BFFA507286AF` |
| `non-methods.jsonl` | `4DB48DE871C288379F82F487738771C75FC89071FC6C08D51571E2F597ABEE17` |
| `summary.json` | `C20FB99CDD84CF5707130543AF19F48619F5F928F88C631768A78DEA25270106` |

**Checks on `acee02aed`.** Worker whole 11,197 passed (1 skipped), frontend whole 4,301, gates whole 760; six coverage shards (`ProjectsA`, `ProjectsB`, `WorkerA`, `WorkerB`, `GatesCorpus`, `GatesShards`) leave exactly the 212 launcher lines (Host 92, Worker 120) uncovered; docs, layout, format-check and lint pass.

**Pitfalls found on the way.**

- `BlockerCensusTests.Compile` takes the **last** method declaration. A census case written `M(...) => Use(new object[] { a }); Use(...) => x;` measures `Use`, which lowers exactly, and the label is `(lowers exactly)`. Put the method under test last.
- `TypedProgramSubject.LowerSourceCalls(arrayModels: false)` leaves `opaqueCalls` false, so it does not show what the census and the advisory analyzer see. For a case that depends on unknown calls use `RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, ct, opaqueCalls: true)` with `AdmitsUnknownInitializerCalls` and `AdmitsReferenceParameters` set, as `LowerAsVerified` in `ReferenceArrayInitializerLoweringTests` does.
- The Gates project filters fine with `-TestFilter "Name~A|Name~B"`; a whole-suite run is only needed for the final check.

**Leads this change leaves.**

1. **Replay failure for an interface view of an array (pre-existing, found here).** `[EnforcePure] IEnumerable<string> GetIds() { return Local(); } static IEnumerable<string> Local() { var local = Shim.Local; if (local != null) { return new string[1]; } return null; }` makes the worker run `Failed` with `CounterexampleReplayFailed`; `return new[] { "a" };` does the same. The cause, from instrumenting `ProofKernel.ReplayCounterexample`: the model read-back (`BvEncoder.References.cs`, Decode) gives a nominal (interface or class) view and a built-in (array or string) token separate objects (`token = "nominal:" + token`), so a callee-summary assumption `result == cast(cast(array))` under a path guard evaluates false in replay, and `WorkerResultAssembler.cs:307-319` turns one such claim into a failed run. It is not caused by this change and is hidden from the corpus only because a callee with an array stays an unknown call. Fixing it would let callee arrays lower.
2. **Arrays as call arguments** are the largest remaining array group in the root body. Sole-blocker distinct methods on the #723 report: `CollectionExpression of interface [elements]` 385, `[empty]` 312; `ArrayCreation of array [initializer,class elements]` 226; `CollectionExpression of class [elements]` 213; `CollectionExpression of array [empty]` 180 and `[elements]` 165; `ArrayCreation ... System_String elements` 113 and `System_Object elements` 69; `CollectionExpression of array [spread]` 78. The `params` expansion, its retries and the fork-join analysis each read the argument array, so reading them first is part of the work.
3. Patterns: `IsPattern of System_Boolean on class [or,type]` 138 and on `nullable [recursive]` 78 are the largest.

## Census labels for deconstructions, patterns and arrays, completed in #722

Branch `codex/census-operation-shapes`: labels `aa067d6b3` and docs, snapshot and backlog `bbbe2f6e9`. [#722](https://github.com/alexyorke/SharpProof/pull/722) is squash commit `b4b573e08ea98b57f4573371ec7bc068c37806e6`; `src`, `tests`, `docs`, `eng` and `SEMANTICS.md` of master are byte-identical to the PR head `bbbe2f6e9`, and `C:/w/PurelySharp` is fast-forwarded to it. The lowering is untouched.

**Change.** `tests/SharpProof.Gates/Corpus/BlockerCensus.cs` now names more in four labels. `DeconstructionAssignment of <type> from <tuple | metadata <kind> | source Deconstruct> to <kinds of target>`; `IsPattern of System_Boolean on <input kind> [<pattern kinds>]` (`and`, `or`, `not`, `constant`, `null`, `relational`, `type`, `declaration`, `recursive`, `property`, `list`, `slice`, `discard`); `ArrayCreation of array [sized|initializer,<element kind> elements(,multi-dimensional)]`; `CollectionExpression of <target kind> [empty|elements|spread]`. `tests/oss-corpus/audit-backlog.json`: `struct-values` claims every `DeconstructionAssignment` label. `eng/scripts/Update-OssAuditStatus.ps1` keeps the largest 600 sole-blocker labels (was 400), because the distinct labels grew from 1,988 to 2,154 and at 400 the labels below the cutoff would have held 7,402 methods (6,318 before; 4,607 at 600). A ranked row on the status page counts only the labels the snapshot keeps, so a row can move without a method changing.

**Audit.** Against the verified #721 report: 0 newly exact, 0 lost, 0 added, 0 removed; 16,285 method rows and 2,346 other entries changed only their labels. `SharpProof.Gates.Tests` whole 760 passed; docs, layout, format-check and lint pass. Nothing under `src/` changed, so the coverage floor was not rerun.

| File | SHA-256 of the #722 report |
| --- | --- |
| `methods.jsonl` | `5FB96FD5FFA5C407F056CDE46A5573831A551BE79FEBF6E282E2CDB281680A27` |
| `non-methods.jsonl` | `35EF08E4F6CC133DC65C540E70825D3FCFC8366851F1F7BA9B247787013B50EB` |
| `summary.json` | `03D354B17A9CCB2AB8C0A76AAB94CF62553314CF881BFB06951848DCF00CABF3` |

**What the refined labels show** (distinct methods with the label as their only blocker, on the #722 report; the array rows are before the array change):

| Methods | Label |
| --- | --- |
| 383 | `CollectionExpression of interface [elements]` |
| 337 | `ArrayCreation of array [initializer,class elements]` |
| 312 | `CollectionExpression of interface [empty]` |
| 213 | `CollectionExpression of class [elements]` |
| 207 | `CollectionExpression of array [elements]` |
| 203 | `ArrayCreation of array [initializer,System_String elements]` |
| 171 | `CollectionExpression of array [empty]` |
| 138 | `IsPattern of System_Boolean on class [or,type]` |
| 116 | `CollectionExpression of class [empty]` |
| 84 | `ArrayCreation of array [initializer,System_Object elements]` |
| 78 | `IsPattern of System_Boolean on nullable [recursive]` |
| 58 | `IsPattern of System_Boolean on class [constant,not,property,recursive]` |
| 46 | `IsPattern of System_Boolean on System_Object [declaration,not]` |
| 44 | `IsPattern of System_Boolean on nullable [null]` |
| 30 | `IsPattern of System_Boolean on nullable [not,null]` |
| 28 | `IsPattern of System_Boolean on interface [or,type]` |
| 28 | `IsPattern of System_Boolean on nullable [not,recursive]` |
| 20 | `DeconstructionAssignment of struct from metadata struct to local` |
| 20 | `DeconstructionAssignment of struct from metadata class to local` |
| 17 | `DeconstructionAssignment of struct from tuple to local` |

Patterns are spread over many shapes; the largest is a type test of a class with `or` (138). The `is null` and `is not null` groups of a nullable (44 and 30) have not been read yet, so nothing is known about how hard they are.

## Deconstruction of a framework tuple into locals, completed in #721

Branch `codex/deconstruction-assignment`: code and tests `70174eede`, docs `f3f3a19a6`, snapshot `5795b5fe8` and a coverage and test fix `3efecfbe5`. [#721](https://github.com/alexyorke/SharpProof/pull/721) is squash commit `34b6ccda64337763ecc47e9a466fc2db3f1419df`; `src`, `tests`, `docs`, `eng` and `SEMANTICS.md` of master are byte-identical to the PR head `3efecfbe5`, and `C:/w/PurelySharp` is fast-forwarded to it.

**Change.** A new `CalleeExtension.Deconstruction` (in `All`, at the front of the retry ladder) admits `var (a, b) = value`, `(a, _) = value` and the typed forms when the value is a framework tuple of two through seven elements that the frontend leaves unmodeled and every target is a discard or a plain local of the element's own type. `CSharpOperationSemantics.FrameworkDeconstruction` decides that; the new `RoslynTotalExpressionLowerer.Deconstruction.cs` lowers the value, then stores a fresh unknown value of its type into each local target (an extracted `StoreLocal` helper, shared with the simple-assignment path). Targets that are fields, properties, parameters, `ref` locals, tuples of generic elements, `System.Tuple` classes and source types with a `Deconstruct` method keep their refusal.

**Tests.** `DeconstructionAssignmentLoweringTests` (frontend, 30; 19 fail without the change) and `DeconstructionAssignmentTests` (worker, 12; 5 fail without it). Five proven claims do not depend on the elements. Seven stay not proven: an overwritten local, an element value, a swap in both directions, a `Counted()` write, `[DoesNotThrow]` with a throwing tuple call and `[EnforcePure]`.

**Audit.** Against the verified #720 report on the same corpus (by key): methods 859 rows newly exact (446 distinct methods in 45 repositories; 684 rows had the deconstruction as their only blocker, 175 other reasons, among them the work budget), 0 lost, 0 added, 0 removed, 2,760 label-only; other entries 89 newly exact, 0 lost. Exact methods 594,114 to 594,973. The distinct methods with `DeconstructionAssignment of struct` as the only blocker fell from 515 to 126. No timeouts. Three methods were over 5 s before and five are now: orleans `ProxyGenerator.CreatePlan` (3.4 s to 7.3 s) and `SerializerFactoryGenerator.TryCreate` (3.3 s to 6.1 s) now spend their budget on the extra relowering and still end at "work budget exhausted", not exact. `ConvertToReferencedWorkflow` 6.8 s, `ConvertToOnTrigger` 5.7 s and `SolutionModuleAdder.AddAsync` at most 2.6 s. The 10 s timeout is unchanged.

| File | SHA-256 of the #721 report |
| --- | --- |
| `methods.jsonl` | `A2CEFE7CD567D325A8AB80D02917B76EDF1C4A44044FE2C067B576A40F9CE307` |
| `non-methods.jsonl` | `886ABD698ADCDC1941642EC7E902E96409F11510BC96AE7144A908C8A8413F01` |
| `summary.json` | `0B1CB180EA2F34B9053E7194AB6ACF4B333103759BBEE737260105A33504D0CE` |

**Verification.** Worker 11,182 passed (1 skipped), frontend 4,276, gates 744. The six coverage shards left 212 uncovered lines, all in the `SharpProof.Host` and `SharpProof.Worker` launchers. Docs, layout, format-check and lint pass.

**What remains of the 126 methods.** Small groups: a `System.Tuple<...>` class deconstructed through the extension `Deconstruct` (kavita `OPDSController`, `var (baseUrl, prefix) = await GetPrefix()`), field and property targets (`(model.X, model.Y, _) = ...`), parameter targets, source types with a `Deconstruct` method (orleans `VersionedSuccessor`), tuples with generic element types (masstransit `(var message, IPipe<SendContext<T>> sendPipe)`) and 5-element tuples with discards (ooples `var (input, _, _, _, _)`, cause not diagnosed). None is large; the next larger groups are in the census table below.

## A struct passed by `in` to an unknown class constructor, completed in #720

Branch `codex/unknown-constructor-in-struct`: code `f7f47d300`, docs `4038823c1`, snapshot `5210cf5f5` and a test expectation `a1f91e079`. [#720](https://github.com/alexyorke/SharpProof/pull/720) is squash commit `2aaae807bf4fb69a2cdc3fbb6faf4cf1c5eceeff`; `src`, `tests`, `docs`, `eng` and `SEMANTICS.md` of master are byte-identical to the PR head `a1f91e079`, and `C:/w/PurelySharp` is fast-forwarded to it. [#719](https://github.com/alexyorke/SharpProof/pull/719) is squash commit `44cb08bdd57f2023f1e7cd731ebd4bf7a165b1a7`.

**Cause of the remaining `new source class` creations after #718.** The #718 section said the cause of the 68 openra methods was not identified. It is now. I traced, with temporary uncommitted instrumentation (every `return null` and `return false` of `RoslynTotalProgramLowerer.Calls.cs`, `TotalSourceCallSession.cs` and the audit's callee callback, plus the census label), which exit refused each of the 65 creations that have that label as their only blocker. For 17 of them the refusing check is the callee frame's signature check in the audit's callback (`BindTotalCalleeRequires`, `TotalLoweringContext.cs`, `HasScalarSignature`): an `in` parameter that is neither a scalar nor a reference type is admitted only when the frame forgets its reference outputs, which a frame does only for an unexpanded method. An unknown constructor was not one, so `in Target`, `in WVec`, `in WRot` failed it. My replicas and #718's frontend tests passed because the test callee callback accepts every frame (`static _ => true`); only the production callback makes the check.

**Change.** `TotalSourceCallSession.TryPrepare` sets `ForgetsReferenceOutputs` for a declared constructor that runs as an unknown call, and the call site (`RoslynTotalProgramLowerer.Calls.cs`, the `graph == null` branch) forgets its `in` arguments afterwards as it does for an unexpanded method. `ref` and `out` arguments, mutable places, elements and creations in protected regions keep their refusal, and a constructor that the lowerer expands keeps the narrow rule.

**Tests.** `UnknownConstructorInStructLoweringTests` (frontend, 15, with the production signature check; 8 fail without the change) and `UnknownConstructorInStructTests` (worker, 9: a value the struct cannot reach is kept; the struct itself, a static the constructor writes and the object it builds are not; the constructor may throw; a zero-allocation claim is refuted). `SourceConstructionCoverageTests` moved `new Event(m)` with `Event(in Mark)` from the conservative group to the proven group (a local whole-suite run found it). Whole suites: worker 11,170 (1 skipped), frontend 4,246, gates 744. Coverage: all six shards, 60,192 lines, 212 uncovered, all launcher lines. A soundness probe on merged #718 found that a constructor that writes its `in` argument through a captured closure or `Unsafe.AsRef` is Unknown, not Proven, and a quiet constructor keeps the local, as designed.

**Audit.** Against the verified #718 report on the same corpus: methods 22 rows newly exact (21 distinct: 20 in openra, among them `DeliverBulkOrder.OnFirstRun` and `OnLastRun`, `FlyOffMap.OnFirstRun`, `PickupUnit.OnFirstRun`, `Aircraft.MoveTo`, `OnBecomingIdle`, and the scripting properties `Move`, `Land`, `Capture`, `DeliverCash`, `DeliverExperience`, `Paradrop`; and orleans `CounterAggregatorGroup.FindOrCreate` on two targets), 0 lost, 0 added, 0 removed, 8 label-only; other entries unchanged. Exact methods 594,092 to 594,114 of 854,932; distinct methods whose only blocker was `new source class` 1,331 to 1,313. Timing unchanged: three methods over 5 s (`ConvertToReferencedWorkflow` 7.0 s, `ConvertToOnTrigger` 6.0 s, `CreateCatalogMaps` 5.4 s), no timeouts.

| File | SHA-256 of the #720 report |
| --- | --- |
| `methods.jsonl` | `01D5C854CAC2BFBCB67719BFDDECD64C2AB45A748692AB829F93389BCEAFE275` |
| `non-methods.jsonl` | `6D4895F85031362087B22F81770CE4E6AADF4F012092BFE896DD17535C575AE6` |
| `summary.json` | `390A1F5720FB55CD124DFC15A107CFEC8EB81C222065CCE437D9AFD717788A81` |

**What remains of the 51 openra methods with `new source class` as the only blocker.** About 26 are the type initializer policy (`MiniYaml`, `Manifest`, `TDGunboat`, `ShroudPalette`, `TSVeinsRenderer`; never bypass). About 12 are plain constructors with an `in` struct parameter (`ModelRenderable.WithPalette`, `OffsetBy`, `WithAlpha`, `WithTint`, `TeslaZapRenderable`, `BeamRenderable`): `TotalSourceCallSession.TryPrepare` does not retry a plain constructor that is not active or recursive as an unknown call (the `contractOnly && !unknownInitializer && !unexpanded && !IsActive(method)` exit), a design question. Six pass `order.Target`, which is a `ref readonly` property over a readonly field of the class `Order` (`MadTank`, `InstantlyRepairs`, `Captures`, `DeliversCash`, `TransformsIntoTransforms`, `Order.FromGroupedOrder`): `ReadOnlyArguments` refuses a ref-returning property as a variable, and an instance getter that returns by reference is not modeled as a value read, so this needs ref returns modeled, not a one-line change. Four pass a mutable `Target` field of `this` by `in` (`FlyAttack` twice, `DeliverUnit`, `UnloadCargo`): `ReadOnlyArguments` refuses a mutable field on purpose, because an expanded callee could see a write through an alias; widening it for an unknown call needs its own soundness argument. Two are generic `Matrix<T>` and `VertexBuffer<T>`.

## Class constructor with an `in` argument and a base class from another project, completed in #718

Branch `codex/metadata-base-in-argument-constructor`: code and tests `e45837d26`, docs `0683f685b`, snapshot `eac07ffa6` and a test expectation `db84505f8`. [#718](https://github.com/alexyorke/SharpProof/pull/718) is squash commit `0817fe5600370cd391b88c2d0f39af4779a693ab`; `src`, `tests`, `docs`, `SEMANTICS.md` and `eng` of it are identical to the PR head `db84505f8`, 26 checks passed and auto-merge fired. `C:/w/PurelySharp` is fast-forwarded to it.

**Change.** `new Land(self, Target.FromActor(p), WDist.FromCells(0), offset)` was refused (`new source class`) although `new Wait(period)` lowered. A declared constructor of a class whose base class is not a source class (an OpenRA activity deriving from a class of another project) has no body the lowerer can expand, so it runs as an unknown call. The first `TryPrepare` fails for it by construction (a non-direct constructor needs `contractOnly`), and the fallback `TryPrepare(contractOnly: true, ...)` in `InlineSourceMember` (`RoslynTotalProgramLowerer.Calls.cs`) did not pass `readOnlyArguments`, so any `in` parameter, including the implicit `in` of a struct argument, refused the whole creation. It now passes them for a constructor outside protected regions, with the rule the first path uses (a local, a parameter or a value that is not a variable). `ref` and `out` arguments, a mutable field or an array element passed by `in`, and a creation in a protected region keep the refusal. The method's own `in` parameter is the caller's storage, which an unknown call may change, so the verifier does not keep it across the call. Additive: it cannot lose a method that was exact.

**Changed expectation.** `SourceConstructionFallbackTests.UnexpandedConstructorsRunAsUnknownCalls` had two cases (`new Event(m)`, `new Event(new Mark(x))` with `Event(in Mark start)` deriving from `EventArgs`) that expected a refusal; its header said "an unknown call does not take a struct by `in`". That described the gap, not a safety rule, so they now expect an exact lowering. Local whole-suite runs found it; CI did not have to.

**Tests.** `MetadataBaseInArgumentConstructorLoweringTests` (frontend, 15; 10 fail without the change) and `MetadataBaseInArgumentConstructorTests` (worker, 10: a value the constructor cannot reach is kept, the method's own `in` parameter is not kept across the call, with a writing and a quiet constructor, nothing about the object is proven, a zero-allocation claim is refuted). Whole suites: worker 11,161 (1 skipped), frontend 4,231, gates 744. Coverage: all six shards, 60,191 lines, 212 uncovered, all `SharpProof.Host` (92) and `SharpProof.Worker` (120) launcher lines.

**Audit.** Against the verified #717 report on the same corpus: methods 19 newly exact (19 distinct, all openra: `GetAttackActivity` of seven attack traits, and `MoveFollow`, `MoveToTarget`, `MoveIntoTarget`, `MoveOntoTarget` and two `MoveWithinRange` overloads in each of `Aircraft` and `Mobile`), 0 lost, 0 added, 0 removed, 4 label-only; other entries unchanged. Exact methods 594,073 to 594,092 of 854,932; exact entries 1,428,873 to 1,428,892 of 1,980,015. Distinct methods whose only blocker was `new source class` fell from 1,351 to 1,331. Timing unchanged: three methods over 5 s (`ConvertToReferencedWorkflow` 6.9 s, `ConvertToOnTrigger` 5.8 s, `CreateCatalogMaps`), methods over 2 s 42 to 28, ABP `AddAsync` up to 2.7 s, no timeouts, 49 analyzer-exception rows as before.

| File | SHA-256 of the #718 report |
| --- | --- |
| `methods.jsonl` | `5D30CB97DB252B672A81F5481A7BE018F2B225971CFF43A2BD23F97515C5C055` |
| `non-methods.jsonl` | `F0DD1334513105B81E2249366EF1A6CAA8B778F146FD3EB907F9927E0E718854` |
| `summary.json` | `A9651C3CDDE614217673636122A94C50FAAC93FEDBCECE097986B88D2268895B` |

**A claim I wrote and had to retract.** The #718 docs and PR description said another cause in this group is a constructor whose optional parameter is an array outside the value domain (`CPos[] clearCells = null`), and that it was the next change. That was an untested hypothesis. I wrote the change (an omitted null array handed to an unknown class constructor, `TotalSourceCallSession.TryPrepare`, 14 frontend and 7 worker tests, 5 of the 14 fail without it; commit `41b60e0bd` on the unpushed local branch `codex/omitted-null-array-constructors`) and ran the full audit: it changed no row at all (854,932 method rows, 0 newly exact, 0 label changes against the #718 report), so it is not shipped. A two-assembly model of `Land` with its real overloads (`in Target`, `in WVec`, `WAngle?` and `Color?` defaults, `CPos[] clearCells = null`) lowers exactly on master without it, so `CPos[]` is a value-domain array and not the blocker. [#719](https://github.com/alexyorke/SharpProof/pull/719) removes the claim from `docs/analyzer-audit.md`, the `new-source-types` backlog item and the generated row of `docs/audit-status.md`. Lesson: build a model of the shape and see it refused before writing a cause into the docs or a PR.

**Leads after this change (superseded: the cause was found in #720, see its section).** 68 openra methods still had `new source class` as their only blocker (list at the end of the probe notes: `new Land(...)` and `new Fly(...)` in `DeliverBulkOrder`/`FlyAttack`, `new Folder(path)`, `new MiniYaml(...)`, `Create(ActorInitializer init) { return new X(init.Self, this); }` in `ModelRenderable`, `TeslaZapRenderable`, `BeamRenderable`, generic `Matrix<T>` and `VertexBuffer<T>`). The two-assembly models Q0 to Q6 and R0 to R3 (`Wait(int)` through `QueueChild`, every `Land` overload, `Target.FromActor`, `WDist.FromCells`, nullable and array defaults, the `DeliverBulkOrder.OnFirstRun` statement itself) are all exact, so the cause is something the models do not have. Rows with a sole label carry no detail (`Detail` is null). The direct way to find it: compile the real project in the container and lower one method with an `ApproximationObserver` (as the probe harness does) to print the refused operation, instead of guessing at shapes. Candidates not yet tested: a creation whose arguments include `this` or `init.Self`, classes with a source base class chain and static state, generic classes, constructors of classes with events or field initializers.

## Target-typed creation of a class with an object initializer, completed in #717

Branch `codex/target-typed-initializer-creation`, code and tests `fedb7c28c` and `04c23a6e5`, docs `dfddf7163` and the audit snapshot `ec6337c3a`, on top of #715. [#717](https://github.com/alexyorke/SharpProof/pull/717) is squash commit `13309ae322a96ca8f065c1becad02f387ae488c0`; `src`, `tests`, `docs`, `SEMANTICS.md` and `eng` of master are byte-identical to the tested commit. 27 checks passed (one skipped). Reaching the merge took two extra steps that are not about the change: #716 landed first, so the branch was behind master and the repository requires an up-to-date branch (`gh pr update-branch 717`, not an admin merge), and `worker-b` then failed once on `FixedTestedTypesMatchSampledPreservationAndAllocationImplication` (4,096 calls of `value is T` measured 98,352 bytes while the claim was proven, with a "project timed out before loading the compiler manifest" line in the same job log). That test has no object creation, passed on the identical code before and after, and passed on `gh run rerun <run> --failed`: treat it as a load-sensitive allocation sample, not as a regression.

**Change.** `P q = new() { A = x };` and `return new(args) { Id = id };` were refused, although `new P(args) { ... }` lowered. With an initializer Roslyn captures the created object, stores the initializer values on the capture and converts the captured reference to the type it creates; `IsTargetTypedCreation` accepted that conversion only over a creation expression. It now accepts a captured creation too. A target-typed creation of a struct with an initializer keeps the refusal of `new S() { ... }`. The first full audit lost 3 rows of one method, `ExecuteAsync` of elsa-core's `AdmissionExecutionService` on three target frameworks (`(lowering work budget exhausted)`): the callee `RunOwnedAsync` ends in `return new() { ... }`, which was an unknown call and is now expanded, and the expansion spent work the caller needed. The new `TargetTypedInitializer` callee extension (`CalleeExtension`, bit 8388608) is admitted like `StoreReceiver`: `FirstLoweringOnly = StoreReceiver | TargetTypedInitializer`, `RoslynProgramLowering.Refusing()` adds both after the first lowering, and the body being verified always admits it. A second audit found 0 lost.

**Tests.** `TargetTypedInitializerCreationLoweringTests` (frontend, 19, including the callee-extension binding test, the verified-body test and `ARetryRecoversABodyWhoseCalleesCreationsExhaustedTheWork`, which fails when the forced refusal is removed) and `TargetTypedInitializerCreationTests` (worker: 7 proven, 7 not proven, one refuted `[ZeroAllocations]`). Whole suites: worker 11,151 (1 skipped), frontend 4,216, gates 744.

**Audit.** Against the verified #715 report on the same corpus: methods 2,131 newly exact (852 distinct, 40 repositories; elsa-core 747, semantic-kernel 454, refit 224, ocelot 129), 0 lost, 0 added, 0 removed, 958 label-only; other entries 129 newly exact (93 distinct), 0 lost, 25 label-only. Exact methods 591,942 to 594,073 of 854,932. Distinct methods whose only blocker was `new source class` fell from 1,713 to 1,351. Methods over 5 s: 3 before and after (`ConvertToReferencedWorkflow` 7.2 s, `ConvertToOnTrigger` 6.4 s, `CreateCatalogMaps` 5.4 s); over 2 s 32 to 42; ABP `AddAsync` 2.4 to 2.8 s; no timeouts or analyzer exceptions. Coverage: six shards, 60,188 lines, 212 uncovered, all launcher lines.

| File | SHA-256 of the #717 report |
| --- | --- |
| `methods.jsonl` | `D6958CFF10E52342062D6354F9C0931AA4AD9472A01CEABD93A7F53E9EA5604E` |
| `non-methods.jsonl` | `6F7517DCA8613A985745D06769133555C65DAA7C6A105F2C2D1CEFBD78EF42F4` |
| `summary.json` | `1003FAE5E4517EEE9828F763644C7F6CAB6BD201F4FABFAE4018C4A0B201FDD5` |

**Leads after this change.** The probe over 14 repositories (about 2,000 of 2,911 `new source class` methods; census labels carried a temporary shape suffix, not committed) found 1,201 distinct sole-blocker methods. Target-typed with initializer was the largest shape (at least 216, now done). Next: a declared constructor with arguments of a class whose base class comes from another project (`<declared-ctor base:metadata args>`, 144 sole methods in the probe, for example openra `GetAttackActivity` creating a nested `ChargeAttack : Activity`; done for the `in` argument cause in #718, which fixed 19 of them, and the cause of the rest is not known: see the #718 section); a class whose constructor or type initializer is named by the type initialization policy (89 `<declared-ctor base:object args static-state>` and the other `static-state` groups: policy blockers, never bypass); generic classes; primary constructors.

## CodeQL actions bumped together, completed in #716

Dependabot PRs 693 (`analyze`) and 694 (`init`) each bumped only one of `github/codeql-action/init` and `github/codeql-action/analyze` to 4.39.6. CodeQL warns when the steps of one workflow use different versions ("Not all workflow steps that use `github/codeql-action` actions use the same version"), and that failed the three `Analyze` jobs of each PR; both branches were also behind master. [#716](https://github.com/alexyorke/SharpProof/pull/716) (branch `codex/codeql-action-4.39.6`, squash commit `7e74928a8cc1624bf528d199537e340a71b3823d`, 26 checks passed) bumps both steps in `.github/workflows/codeql.yml` to `819595899d1cfe1cc8699600736abce75d59edb3` (v4.39.6) and adds a `codeql-action` group (`github/codeql-action/*`) to the github-actions entry of `.github/dependabot.yml`, so the two steps arrive as one PR from now on. Dependabot closed 693 and 694 itself as up to date once #716 merged. The owner authorized fixing and merging the failing PRs.

## Work budget probe, 2026-12-20: nothing shipped

The owner said the lowering work budget may be raised (the 10 s per-method timeout stays). About 15,800 method rows carry `(lowering work budget exhausted)` in the audit, and they are fast (median 23 ms, 99th percentile 0.55 s, slowest 3.8 s, none over 5 s), so there was room to try. Two probes ran the 14-repository subset (`modernuo`, `language-ext`, `elsa-core`, `aelf`, `orleans`, `dsharpplus`, `ooplesfinance-stockindicators`, `openra`, `sonarr`, `radarr`, `lean`, `litedb`, `masstransit`, `quartznet`; 279,210 method rows) with a changed constant, each compared by key with the full audit of the target-typed change (#717):

| Constant | Newly exact | Lost | Work-budget rows | Total time | Over 5 s | Timeouts |
| --- | --- | --- | --- | --- | --- | --- |
| `EnlargedBudget` in `RoslynProgramLowering` 8 to 32 | 0 | 0 | 8,652 to 8,652 | 1,495 s to 1,792 s | 0 to 4 (slowest 7.6 s, `TryCreateFromTypedOptions`) | 0 |
| `MaximumRegionSteps` in `RoslynTotalProgramLowerer.Regions.cs` 4,096 to 16,384 | 7 rows (3 distinct methods: elsa-core 3 rows, masstransit 3, lean 1) | 0 | 8,652 to 2,139 | 1,495 s to 2,559 s (+71%) | 0 to 3 | 1 (`CreateProxyMethods` in orleans, 10 s) |

Conclusion: the label mostly names the point where the lowering gave up, not the reason the body cannot lower. With 4 times the work the label drops by three quarters, but the bodies move to the next blocker (an unsupported operation, a policy refusal) and only 3 methods become exact, at a 71% cost in time and one new timeout. Raising the larger retry factor alone changes nothing, because a body that ran out of work is retried once and the base allowance is what runs out. Both edits were reverted and nothing was committed. Spend the effort on the blockers behind the label (sole-blocker census) rather than on a larger budget. A budget change would need a full audit and the timing checks of the runbook, and the three slowest methods (`ConvertToReferencedWorkflow` 7.2 s, `ConvertToOnTrigger` 6.4 s, `CreateCatalogMaps` 5.4 s) already sit well above the rest.

## Branching value stored to a `ref` or `out` parameter, completed in #715

Branch `codex/ref-branching-stores`, code and tests `602b1414c`, docs `5983e7272` and the audit snapshot `6fb2ebd66`, on top of #714; squash commit `af48321f8`, tree identical to the PR head, 26 checks passed (one skipped). `C:/w/PurelySharp` is fast-forwarded to it.

**Change.** `value = x ?? d;`, `ok = a && b;`, `size = n > 0 ? n : -n;` and `y += h ? 1 : 2;` were refused for a `ref` or `out` parameter of the claimed method (`SimpleAssignment of ... to parameter`). Roslyn captures the parameter before the branches; the storage-capture recorder in `RoslynTotalProgramLowerer.cs` named only locals and by-value parameters. It now also names a `ref` or `out` parameter for which `TotalLoweringContext.IsWritableRootReference` holds, so the store after the branches takes the plain-store path: the write is visible to the caller (`IrWriteRegion.Parameter`) and every other reference parameter is forgotten, because a caller may pass one variable twice (a claim about the first of two `out` parameters after the second is written stays unproved by design). A compound assignment reads the parameter before the right-hand side runs; a faulting branch stores nothing; a root that does not admit reference parameters, and the operand types a compound assignment to a local refuses, keep the earlier refusal. `TotalLoweringContext.Comparables.cs` (`ManagedValueReceiverLocation`) keeps a comparer receiver from taking a captured reference parameter as a variable location.

**Tests.** `ReferenceParameterBranchingStoreLoweringTests` (frontend, 41: 22 differential cases against compiled code, 4 fault cases, the write the caller sees with the forgotten other parameter, 12 matrix lowering cases, 2 refusals) and `ReferenceParameterBranchingStoreTests` (worker, 15: 8 proofs, 6 must-not-prove, one refuted `[EnforcePure]`; `out` only, because the worker has no `ref` parameters and answers `UnsupportedCallable`). Without the two source edits 36 of 41 and 8 of 15 fail. Whole suites: frontend 4,197, worker 11,136 (1 skipped), gates 744.

**Audit.** Against master on the same rebuilt corpus: methods 502 newly exact (193 distinct, 46 repositories), 0 lost, 0 added, 0 removed, 321 label-only; other entries 2 newly exact, 0 lost, 8 label-only. Exact methods 591,440 to 591,942 of 854,932; exact entries 1,426,109 to 1,426,613 of 1,980,015. Timing: three methods over 5 seconds as before; `ConvertToReferencedWorkflow` 7.2 s, `ConvertToOnTrigger` 6.7 s (6.1), ABP `AddAsync` 2.6 s (3.1). Distinct methods with a single assignment-family label as their only blocker fell from 2,834 to 2,680; the target `parameter` fell from 205 to 50 (the rest are compound assignments of a string 33, double 6, delegate 4, decimal 2, struct 2, type parameter 1, and two plain assignments of a struct and a type parameter). The canonical corpus did not move.

**Coverage.** All six shards: 60,186 lines, 212 uncovered, all `SharpProof.Host` (92) and `SharpProof.Worker` (120) launcher lines.

| File | SHA-256 of the #715 report |
| --- | --- |
| `methods.jsonl` | `DE74C981768FC483F13A5E0886A38FC16231946F15C0B8CA9B95063E34B91F28` |
| `non-methods.jsonl` | `1640822EA3F216E9A866DB68B27E460B614E5A16F3C5C7C1C33AB732644ABAF4` |
| `summary.json` | `6AF88CCC5DD4E0EFE0DB7EA730E6A9E4EBE15A839277C76494304F4CD2634CC3` |

**Leads after this change.** Compound assignments and increments that remain as sole blockers, by target: field of a struct `this` 62, property with accessors 38 explicit and 29 automatic, property of a struct from metadata 27, field of `this` 14, indexer 13, field of another object 10. Volatile-field stores as effect-only writes (about 57 methods; `IsSupportedFieldWrite` excludes volatile, and the model must not record a `FieldStore` so reads stay unknown). Source-call sole blockers: instance calls on a source class of the same type 253, static `ref`/`out` of the same type 149, interface `ref`/`out` 92. Indexer stores are 774, of which 581 are `Span<double>` in OoplesFinance (a ref-like policy blocker). Do not bypass the policy and design blockers: static state and type initialization, anonymous functions, method references, ref-like values, captured storage, mutating struct receivers and recursive async.

## Compound assignment with a branching value to a local or a parameter, completed in #713

Branch `codex/branching-compound-locals`, code and tests `744dfbd90`, a corpus review `32c33289c`, docs `99b0fcbe8` and the audit snapshot `54953281d`, on top of #712. Squash commit `45f62b012`, tree identical to the PR head, 26 checks passed (one skipped) and auto-merge completed it.

**Change.** `t -= h ? 1 : 0`, `n += a ?? b`, `x += c && d ? 1 : 0` and `var r = (t *= f ? 2 : 3)` were refused for a local or a parameter (`UnsupportedOperationKind: CompoundAssignment of ... to local`), although `t++` and a compound assignment without a branch lowered. C# reads the variable first, so Roslyn captures its value before the branches (`FlowCapture id0 = ParameterReference t`), branches (`FlowCapture id1 = <value>` in each arm), and compound-assigns `(FlowCaptureReference id0, FlowCaptureReference id1)` in the join block. `RoslynTotalProgramLowerer` already recorded, for every capture group naming one non-ref local or parameter, which variable it names (`RecordStorageCapture`), for a plain assignment through a capture. `RoslynTotalExpressionLowerer` now has a dispatch case for an `ICompoundAssignmentOperation` whose target is such a capture, and `Compound(...)` takes an optional captured target: the captured value is the old value, the operator rule is `CSharpOperationSemantics.Compound`, and the result is stored to the variable. A right-hand side that assigns the variable (`t += h ? (t = 5) : 0`) still leaves the old value read, which a differential test checks. A string, a floating-point value, a nullable integer and a user-defined or lifted operator keep their earlier refusal.

**Tests.** `BranchingCompoundLoweringTests` (frontend, 41: 35 differential cases for `+= -= *= /= %= <<= &= |= ^=` on parameters and locals, run once, `&&`, `||`, `??`, loops, narrow and wide integers; fault cases for divide by zero and checked and unchecked overflow; three refusals) and `BranchingCompoundTests` (worker, 16: 9 proofs, 7 must-not-prove). A postcondition reads a reassigned by-value parameter as it is at exit, so a worker claim that assigns a parameter must name an untouched copy parameter.

**Canonical corpus.** C-Sharp-Algorithms' `BinomialMinHeap._mergeForestOnly` (OSS0142, `whichCase += (treeRoot2 == null ? 0 : 2)`) moved from SP0047 to SP0002; its verdict stays Unknown (it resizes and stores into its own `_forest` and calls `_combineTrees`). The SP0047 ceiling fell 121 to 120 and the SP0002 ceiling rose 277 to 278. **Four gate tests failed until this was done, and only the whole gates project showed it (744 tests, about 7 minutes): run it before pushing, not a subset.** Procedure that worked: `shell.ps1 'sp corpus-update -Configuration Release'` in the persistent shell (the plain `sp corpus-update` task writes only its disposable copy and changes nothing), then `unknown-reason-ratchet.json`, the counts in `CorpusGateTests.cs`, a note before "## Contracts on real code" in `tests/SharpProof.Gates/Corpus/README.md`. `git diff` after the update showed one snapshot line and two cells of `verdicts-by-source.md`.

**Audit.** Against the verified #712 report: methods 62 newly exact (30 distinct), 0 lost, 0 added, 0 removed, 237 label-only changes; other entries 7 newly exact (6 distinct), 0 lost, 8 label-only. Exact methods 591,482 to 591,544 of 855,133, exact non-methods 834,997 to 835,004 of 1,125,680, exact entries 1,426,479 to 1,426,548 of 1,980,813. No compile errors, missing references, failed builds or timeouts. Slowest method `ConvertToReferencedWorkflow` 7.2 s (6.5), `CreateCatalogMaps` 7.1 s (7.0), `ConvertToOnTrigger` 6.1 s (6.4), `AddAsync` 2.9 to 3.1 s (2.5 to 2.8); methods over 5 s 3 (4). Total method time rose about 10 percent in every repository (Newtonsoft.Json 23 percent), including ones that gained nothing, so it is contention of the six workers; no method over 1.5 s slowed by more than 40 percent, none of the three slowest holds the construct, and the 62 newly exact methods took 0.5 s together. Thirty method rows gained or lost the work budget label: 8 lost it and became exact, 6 lost it and stayed inexact, 16 (8 distinct, mostly OoplesFinance and one Semantic Kernel `InternalSplitTextParagraphs`) gained it while staying inexact, because they now get further. Sole assignment-family blockers (distinct methods, counted by repository, file, line and name): 2,399 to 2,370; `CompoundAssignment` 265 to 236; the target `local` 28 to 0. Compound and increment sole blockers that remain, by target: field of a struct `this` 62, property with accessors 38 (explicit) and 29 (auto), property of a metadata struct 27, field of `this` 14, indexer 13, metadata property 10, field of another object 10, field of a struct value 8.

**Coverage.** All six shards re-run on the final tree: 60,184 lines, 212 uncovered, all `SharpProof.Host` (92) and `SharpProof.Worker` (120) launcher lines, none in the frontend.

**Baseline.** The verified #713 report is `artifacts/oss-audit-baseline-45f62b012/` in the linked checkout, and the same files are `artifacts/oss-audit-baseline/` until the next report replaces them.

| File | SHA-256 |
| --- | --- |
| `methods.jsonl` | `ADF4BED0BA5A204D75BC001F5B4C7511F4FFCCB46C5A5A86FDC0E8CD7E1D55FD` |
| `non-methods.jsonl` | `888CF7DF718422B1E4053D8DE53EAA117E8E6CFA05004B3FA7CD0C39159823B8` |
| `summary.json` | `07CCF4FF22E08979DD7938A2D1106247D4F34C6F817EA1A0CA202A9AE7DDC589` |

## Store to an init accessor of an auto-property, completed in #712

Branch `codex/init-only-stores`, code and tests `26221e751`, docs `9497bca65`, audit snapshot `5eefa2f7e`, on top of #711. Squash commit `97f1b2e89`, tree identical to the PR head, 26 checks passed and auto-merge completed it.

**Change.** `new Reply { Name = n, Size = 3 }`, `new() { Id = id }` and a constructor assigning its own `init` property were refused: the census named the target `property source auto init` and 203 distinct methods had nothing else in their way. The compiler declares the backing field of an `init` accessor readonly, and `IsSupportedFieldWrite` rejected every readonly field. `CSharpOperationSemantics.InitSetterField` names the backing field of an `init` accessor the compiler implements (a nonvirtual instance property of a class, an accessor with no body, one declaration), and `IsSupportedFieldWrite(..., initializing: true)` admits that one readonly field; `RoslynTotalExpressionLowerer` stores it with `FieldWrite` before the opaque setter call. C# lets only an object initializer, a `with` expression and the type's own constructors and init accessors call such an accessor. **Do not widen `SetterField`**: a first attempt did, and it removed `init` properties from the compound path of #711, which relies on `SetterField` being null for them. Struct properties, a record's positional property, bodies, virtual and overridden properties and values outside the field model keep the earlier handling.

**Tests.** `InitOnlyStoreLoweringTests` (frontend, 22: 18 differential cases against the compiled code, plus a matrix with the struct refused; 20 of the 22 failed before the change) and `InitOnlyStoreTests` (worker, 12: 8 proofs, 4 must-not-prove). A constructor with `A += 2` on an `init` property is not a case: a callee that holds a compound store stays an unknown call (#711).

**Audit.** Against the verified #711 report: methods 518 newly exact (281 distinct), 0 lost, 0 added, 0 removed, 1,077 label-only changes; other entries 134 newly exact, 0 lost, 74 label-only. Exact methods 590,964 to 591,482 of 855,133, exact non-methods 834,863 to 834,997 of 1,125,680, exact entries 1,425,827 to 1,426,479 of 1,980,813. No compile errors, missing references, failed builds or timeouts. Slowest method `CreateCatalogMaps` 7.05 s (7.14), `ConvertToReferencedWorkflow` 6.5 s (6.8), `ConvertToOnTrigger` 6.4 s (6.1), `AddAsync` 2.4 to 2.8 s (2.6 to 3.0); methods over 5 s 4 (3): `BindTransforms` in OoplesFinance 5.5 s on net8.0 and 4.8 s on net10.0 (3.5 before), 3.15 s on net461 (3.3): an inexact lambda list with no init store. unicode-net took 45 percent longer in the full run (its long methods are lists of static reads, inexact in both); run alone, master's code took 4.2 to 4.4 s for them and this branch 3.9 to 4.2, so that is contention between the six workers (per-repo totals moved by up to 40 percent in both directions). Sole assignment-family blockers (distinct methods): 2,610 to 2,420 (`SimpleAssignment` 2,195 to 2,005; the other four unchanged); `property source auto init` fell from 203 to 7 (a type parameter or a struct the field model cannot hold). By target what remains of `SimpleAssignment`: indexer 774 (581 are `Span<double>` stores in OoplesFinance, a policy blocker), field of `this` 315, field of a struct `this` 216, source explicit property 201, parameter 158, source auto-property 158, static field 116, field of a struct value 91, field of another object 65, static property 59. The 298 sole-blocker "field of this" stores break down, by a rough text scan, into about 57 stores to a `volatile` field, 85 in a generic class's file and 130 others; a volatile store is a candidate (record the write, keep reads unknown), not yet tried.

**Baseline.** The verified #712 report is `artifacts/oss-audit-baseline-97f1b2e89/` in the linked checkout, and the same files are `artifacts/oss-audit-baseline/` until the next report replaces them.

| File | SHA-256 |
| --- | --- |
| `methods.jsonl` | `CF4F8A38DA77AB126EB4A7E4DDFE41C5293AB717837BC67B3EA039A06BD725D7` |
| `non-methods.jsonl` | `AF18CA0237905EA2B53BA887F31E0EBCD5FE38DB608639BA2097A7F70632C868` |
| `summary.json` | `9B0947D041BA5DEED95E60CD92413B3155BDCCFB43D02432E30B3F62BE0D8D42` |

**Lessons.** A coverage `lines.tsv` is keyed by file and line, so a change that shifts lines in a source file makes every shard stale for that file: re-run all six. A postcondition reads a reassigned by-value parameter as it is at exit: a worker test that assigns a parameter must name an untouched copy in its claim. The audit export step exits with code 2 (`tar` cannot set times on the bind mount) after the report is complete; check `comparison.md` and the summary lines instead of the exit code.

## Compound assignment and increment of a property with accessors, completed in #711

Branch `codex/property-compound-stores`, code, tests and docs `514b93a45`, docs spacing `060d58bc4`, audit snapshot `0ce1333c6`, extra refusal tests `d0760ab97`, on top of #710. Squash commit `b02c2773d`, tree identical to the PR head, 26 checks passed (one skipped) and auto-merge completed it.

**Change.** `m.Level += 4`, `m.Level++`, `--m.Level` and `return m.Level -= x` were refused when the property has real accessors. `PropertyMutation` (new file `RoslynTotalExpressionLowerer.PropertyMutation.cs`) lowers the operation as C# runs it: evaluate the receiver once (pinned with the #709 machinery), call the getter, pin the old value, evaluate the right-hand side, apply the language operator (`CSharpOperationSemantics.Increment` or `Compound`, so lifted, user-defined, enum and non-integer operators stay refused), pin the computed value, call the setter with it (an expandable source setter through the new `InlineSourceSetter`, otherwise an unknown call), and give the old value for a postfix operator and the computed one for the others. The target must be an instance property of a reference type with no arguments, a getter and a setter, neither returning by reference, of integer or boolean type, whose setter is not the compiler-implemented one (those keep the field path and its receiver limits). The receiver is implicit `this` of a reference type, or an explicit one of a reference type that is not an instance reference. A null receiver faults at the getter, after the receiver was evaluated and before the right-hand side.

**Lesson: admit it only in the root.** The first version admitted the shape in callees too (a `StoreReceiver` extension like #709), and the audit showed no loss but a timing regression: `AddAsync` 2.5 s to 7.0 to 7.7 s on six frameworks, orleans `TryCreate` 3.3 to 6.4 s, `CreatePlan` 3.1 to 6.2 s, methods over 5 s from 3 to 12 (all under the 10 s limit). Admitting an extension for a callee makes `TotalSourceCallSession.AdmitExtension` bind that callee under the extension, so callees that had been unknown calls were expanded in the first all-admitted lowering and cost extra lowerings. Admitting it for the root costs nothing, so `RootBody` (wired from `RoslynTotalProgramLowerer.IsRootBody`, backed by the new `TotalSourceCallSession.IsRoot`) restricts the lowering to the method being proven; a callee holding the shape stays an unknown call. `SourceSetter` now takes the store operation, the property and the assigned value.

**Tests.** `PropertyMutationLoweringTests` (frontend, 54 cases: a differential set against the compiled code (34), callees not expanded (2), and a matrix with refusals: struct receiver, instance-reference receiver, array creation as receiver or right-hand side, enum `+=` for the rule refusal, a getter that cannot lower with unknown calls off) and `PropertyMutationTests` (worker, 29: proofs, must-not-prove, and a struct `this`). With the dispatch disabled 43 of the 49 original frontend cases failed.

**Audit.** Against the verified #710 report: methods 259 newly exact (204 distinct), 0 lost, 0 added, 0 removed, 271 label-only changes; non-methods 37 newly exact (15 distinct), 0 lost, 2 label-only. Exact methods 590,705 to 590,964 of 855,133, exact non-methods 834,826 to 834,863 of 1,125,680, exact entries 1,425,531 to 1,425,827 of 1,980,813. No compile errors, missing references, failed builds or timeouts. Timings: `AddAsync` 2.7 to 2.95 s (baseline 2.5 to 2.7), `ConvertToReferencedWorkflow` 6.8 s (6.4), `ConvertToOnTrigger` 6.1 s (6.2), methods over 5 s stayed at 3, `CreateCatalogMaps` 7.1 s against 5.6 s in a full run and 4.2 s alone (an inexact `AnonymousFunction`-blocked body, so noise: total method seconds drifted +11 percent). Sole assignment-family blockers (single-label methods, distinct by file, line and name): 2,805 to 2,610 (`CompoundAssignment` 419 to 293, `Increment` 89 to 52, `Decrement` 43 to 10, `CoalesceAssignment` 60, `SimpleAssignment` 2,194 to 2,195). By target what remains of compound and increment: field of a struct `this` 71, source auto-property 46, source explicit property 39, indexer 38, local 34, metadata property 28, metadata struct property 27, field of a struct value 16, field of `this` 15, field of another object 12. The `SimpleAssignment` leaders: indexer 735, field of `this` 298, source auto-property with an `init` accessor 203, source explicit property 162, field of a struct `this` 143, parameter 141, source auto-property 112, static field 81.

**Baseline.** The verified #711 report is `artifacts/oss-audit-baseline-b02c2773d/` in the linked checkout, and the same files are `artifacts/oss-audit-baseline/` until the next report replaces them.

| File | SHA-256 |
| --- | --- |
| `methods.jsonl` | `1B074301FF9C32399756498B81429CE7AA78718F9908D7788ADA2E9E5431395B` |
| `non-methods.jsonl` | `A62E4DE0BD4AB27EC99E73ACD1B5B41ED975FCD3965F2828F27209326E8E4440` |
| `summary.json` | `43E62FEB003C5B835F4C0A8EF2ED4C09D0E207F0474E282EBC92DB5EC152142C` |

## Coalescing assignment to a property or a field of an object, completed in #710

Branch `codex/coalesce-property-stores`, code and tests `021ebb2e5`, docs fix `27e76f065`, audit snapshot `bc28c21fc`, on top of #709. Squash commit `3b0c5e175`, tree identical to the PR head, 26 checks passed (one skipped) and auto-merge completed it.

**Change.** `Items ??= new List<int>()`, `box.Name ??= x`, `k.Next ??= j` and `(k.Items ??= new()).Add(1)` were refused when the target was a property, or a field reached through an explicit receiver (a field of `this` already lowered). The graph is the one recorded under #709: B1 captures the target reference (an explicit receiver is evaluated there), B2 copies the capture into a second capture that a branch tests for null, B3 stores through the first capture. The earlier changes accepted a capture only if every use of it was a store target. `TotalLoweringContext.TrackStoreTargetCaptures` now also accepts a use that is the value of another `IFlowCaptureOperation` (the copy), when `FollowsCapture` shows nothing can run between the two: the copy is the statement right after the capture in the same block, or the first operation of a block whose only predecessor reaches it by an unconditional regular edge from the block ending in the capture. `LowerBodyValue` reads a captured property through its ordinary read path after the receiver pinned by #709 (`_context.CapturedProperty(operation)` then `LowerBodyValue(property, ...)`), so the getter runs once, on the object evaluated first, and the null branch stores through the existing path. A null receiver faults at the read, before the right-hand side. Struct receivers, static members, parameters, indexers and compound assignments with a branching right-hand side keep the earlier refusal. No new extension: the store-receiver admission of #709 gates it.

**Tests.** `CoalescedStoreLoweringTests` (frontend, 30 cases: 20 differential cases against the compiled code with `ConsumedApproximation` false, covering property and field, the value of the expression, the right-hand side running once and only for null, accessors with counters, a reassigned receiver, a receiver with an effect, a null receiver; plus a matrix with the struct receiver refused) and `CoalescedStoreTests` (worker, 23: 15 proofs and 8 must-not-prove). The census test that used `h.Next ??= v` as its refused example now expects field and property to lower and names a struct field and a static field as the still-refused shapes. The `k.Next ??= j` row of `CapturedStoreReceiverLoweringTests` was removed (admitted).

**Audit.** Against the verified #709 report: 523 methods newly exact (219 distinct), 41 other entries (15 distinct), 0 lost, 0 added, 0 removed, rows aligned in both files. 440 methods and 12 other entries changed label with the same exactness. Exact methods 590,705 of 855,133, exact non-methods 834,826 of 1,125,680, exact entries 1,425,531 of 1,980,813. No compile errors, missing references, failed builds, `MissingInputs` or `ErrorCodes`, no timeouts. Slowest method 6.4 s (`ConvertToReferencedWorkflow`, baseline 6.9 s); `AddAsync` 2.4 to 2.7 s on all six frameworks; methods over 5 s stayed at 3 (`CreateCatalogMaps` 5.4 to 5.6 s). Sole assignment-family blockers (single-label methods, distinct by file, line and name): 3,028 to 2,805; the `CoalesceAssignment` ones fell from 286 to 60 (static field 33, parameter 15, static property 8, field of `this` and of a struct 2 each). What remains in the family by target: indexer 772 (581 store into a `Span<double>`, a policy blocker), field of `this` 315, source property with an explicit setter 277, field of `this` struct 216, source auto-property with an `init` accessor 203, source auto-property 158, parameter 157, static field 116, metadata property 102, field of a struct value 91, field of another object 65, static property 58.

**Baseline.** The verified #710 report is `artifacts/oss-audit-baseline-3b0c5e175/` in the linked checkout, and the same files are `artifacts/oss-audit-baseline/` until the next report replaces them.

| File | SHA-256 |
| --- | --- |
| `methods.jsonl` | `E3D351C6FCCD7E454AD9DF6DB44AC649C6F772B79FC8B4B12AE2E2BB26E11A9C` |
| `non-methods.jsonl` | `F3CE9C87815E1408B9B745C447600CAAAB18FA13A5E0063B10052A8005F1A90B` |
| `summary.json` | `5E8310FC771BF10FB58A50F4C51D1FD2B77B6CC304B4A5DB2304D4AB775E6311` |

## Branching value stored through the receiver of an object, completed in #709

Branch `codex/explicit-receiver-stores`, code and tests `ae5944517`, audit snapshot `3afbd5b58`, on top of #708. Squash commit `ba3c3e98a`, tree identical to the PR head, 26 checks passed (one skipped) and auto-merge completed it.

**Change.** `box.N = a ? 1 : 2`, `k.Z = a && b`, `box.Next.Q = a ?? b` and `Last(items).Total = x ? 1 : 2` capture the target before the branches run, as #708's `this` case does, but the capture holds an explicit receiver (the capture value is the whole `PropertyReference(k.Q)` or `FieldReference(k.Z)` with its receiver inline). `RoslynTotalProgramLowerer` has two new statement cases (a non-static property with no arguments, and a non-static field, each with an explicit `Instance`), guarded by `IsStoreTargetCapture`, `IsPinnableStoreReceiver` (not `this`, not an instance reference, a **reference type**) and `AdmitExtension(CalleeExtension.StoreReceiver)`. They call `RoslynTotalExpressionLowerer.PinStoreReceiver`, which lowers the receiver once, `Pin`s it to a temporary and keys that temporary by the receiver *operation* (`TotalLoweringContext.PinOperand`); `LowerBodyValue` consults `PinnedOperand` first, so the store after the branches names the object evaluated first. A branch that reassigns the receiver variable, advances a counter the receiver uses or throws therefore behaves as in C#, and a null receiver faults after the right-hand side has run. A struct receiver is a place (a held value would store to a copy), so it keeps the earlier refusal, as do compound assignment and `??=`.

**Callee extension `StoreReceiver` (4194304), admitted once.** A callee holding such a store used to be an unknown call and is now expanded, which spends work a later call can need. The extension is **not** in `RoslynProgramLowering.s_newest`: `LowerCandidate` lowers the all-admitted staged ladder once (`LowerStaged(CalleeExtension.None)`); if that is not exact it sets `storesRefused` and every later `Attempt` and `Retry` refuses `StoreReceiver` (`Refusing(refused)`), so the rest of the ladder is exactly master's. Cost: master plus one lowering, never a second copy of the ladder. Two earlier versions were measured and replaced, and the reason is worth keeping:
- Putting it in `s_newest` like the older extensions lost two methods in the full audit, abp `SolutionModuleAdder.AddAsync` on two target frameworks (`WorkBudgetExhausted`): an awaited async callee still expands in the final `ExpandedCallee` fallback attempt, where the ladder otherwise runs ordinary callees as unknown calls, so the store spent the work there.
- Repeating that fallback with the store refused repaired the loss but doubled the ladder for every body that bound the extension and was not exact: `AddAsync` took 2.7 to 7.6 s (limit 10 s), orleans `SerializerFactoryGenerator.TryCreate` 3.3 to 6.7 s, MessagePack `CollectArray` up to 8.0 s, methods over 5 s went from 2 to 7.
Tests: `ACalleesStoreBindsUnlessTheRetryRefusesIt`, `ARetryRecoversABodyWhoseCalleesStoresExhaustedTheWork` and `OnlyTheFirstLoweringAdmitsAStoreInACallee` (an async root awaiting twenty such callees), each failing when the forced refusal is disabled.

**Audit.** Against the verified #708 report: 1,107 methods newly exact (600 distinct), 121 other entries (51 distinct), 0 lost, 0 added, 0 removed, rows aligned one to one in both files. 1,210 methods and 94 other entries changed label with the same exactness. Exact methods 590,182 of 855,133, exact non-methods 834,785 of 1,125,680, exact entries 1,424,967 of 1,980,813. No compile errors, missing references, failed builds, `MissingInputs` or `ErrorCodes`, no timeouts. Slowest method 6.9 s (`ConvertToReferencedWorkflow`, baseline 6.8 s); `AddAsync` 2.4 to 2.7 s on all six frameworks. Methods over 5 s went from 2 to 3: nopcommerce `CreateCatalogMaps` (inexact) 3.4 to 5.4 s and Ooples `BindTransforms` 2.1 to 3.7 s are most likely bodies that now bind the extension in the first lowering and then stay inexact, so they pay the one extra lowering (not checked per method). That is the accepted cost of a single admission, but re-time those two if budgets change. Sole assignment-family blockers on the #709 report (single-label methods whose label is a `SimpleAssignment`, `CoalesceAssignment`, `CompoundAssignment`, `Increment` or `Decrement`; a different definition from the #708 figures): 3,028 distinct methods. By operation: SimpleAssignment 2,191, CompoundAssignment 419, CoalesceAssignment 286, Increment 89, Decrement 43. By target: indexer 772 (581 are `Span<double>` stores in Ooples, a ref-like design blocker), field of this 313, property source auto 311, property source explicit 285, field of this struct 216, property source auto init 202, parameter 157, property metadata 154, static field 113, field of a struct value 91, field of another object 72, static property 58, array element 38, property metadata virtual 36.

**What the next items need (found while probing, before #709 merged).** Roslyn's graph for `P ??= x` is: B1 `FlowCapture t0 = <target reference>` (receiver inline), B2 `FlowCapture t1 = FlowCaptureReference t0` and a branch on `IsNull(t1)`, B3 `SimpleAssignment(FlowCaptureReference t0, x)`. A branching compound (`P += c ? 1 : 2`) captures the target reference, branches, then runs `CompoundAssignment(FlowCaptureReference t0, FlowCaptureReference rhs)`, which reads the target only then. On master a **captured field of `this`** is recorded as a location (`RecordFieldCapture`) and a store through it is an effect site only (`FieldMutation`, `Store(..., receiver ?? (captured ? null : ImplicitReceiver(instance)), ...)`: the write is recorded but its value is not modeled, "a capture of a field of `this` reads at a different time than C# does"), so `z = 5; z += b ? 1 : 2; return z;` lowers exactly but cannot prove `z`'s value. Probe results on #709's code for non-branching shapes: `k.W = 5` (explicit setter), `sb.Length = 0` (metadata), `Q += 2` and `Q++` (auto property of this) are exact; `k.W += 2`, `k.W++`, `sb.Length += 1` and `sb.Length++` (any accessor-backed property compound or increment) and every `??=` on a property refused. Sole blockers by shape: `??=` on a property about 215 (source auto 153, metadata 52, explicit 8), compound and increment on an accessor-backed property about 280 (metadata 87, explicit 79, metadata struct 27, metadata virtual 20, `Increment` and `Decrement` on explicit 36). The compound shape needs the getter read before the right-hand side and the setter called with the computed value: pin the receiver, read through the getter, compute, then pass the result to the setter, for example by pinning the compound operation itself to a temporary and handing it to `InlineSourceMember` as the assigned operation.

**Lessons.**
- **A body lowers more than once over the same operations with one `TotalLoweringContext`.** An operand-keyed pin from an earlier pass named a temporary the later pass never set, and the verifier reported an incomplete body (`UnsupportedBody`). `PinStoreReceiver` calls `ReleaseOperand` before it lowers.
- **A new callee extension that expands more callees can lose work in the fallback ladder.** Compare per-method timings against the baseline, not just exactness, and check the handoff's watch list (`ConvertToReferencedWorkflow`, `ConvertToOnTrigger`, abp `SolutionModuleAdder.AddAsync`, across target frameworks). Bisect a loss by disabling the new cases (control run) before diagnosing, then trace which attempt fails: here it was the `ExpandedCallee` fallback, not the tree.
- **A refusal line whose only covering test now lowers fails coverage.** Re-run all six coverage shards and diff by content.
- **PowerShell cannot feed a here-string to `git commit -F -`**; commit from bash with a heredoc.
- **Corpus sources are keyed by the SHA-256 of the dumped path, not of the content** (`/c/<repo>/files/<sha256>` in the `sp-oss-corpus` volume): find a method by `grep -l` on its name and check the line number. In Git Bash set `MSYS_NO_PATHCONV=1` before `docker run -v ...:/s:ro` or the container path is mangled.
- `TypedProgramSubject.Create` roots a static `Subject.Target`; to probe an instance method (`this` receiver) build the compilation directly: parse, `CSharpCompilation.Create`, `ControlFlowGraph.Create(method, model)`, `new TotalLoweringContext(factory, symbol)` and `RoslynProgramLowering.LowerCandidate(..., opaqueCalls: true)`, with `AdmitsUnknownInitializerCalls = true`.

**Baseline.** The verified #709 report is `artifacts/oss-audit-baseline-ba3c3e98a/` in the linked checkout, and the same files are `artifacts/oss-audit-baseline/` until the next report replaces them.

| File | SHA-256 |
| --- | --- |
| `methods.jsonl` | `94D009A808165610E6DB12AD8AF744495DB948C0F94ED9F39755F68F54BE605D` |
| `non-methods.jsonl` | `9D9A9057F456C1B0790F954D2E189B25412D470B783BFF57E0F902484EF6FE29` |
| `summary.json` | `CCF58A68A2A4C772E425D31ABA0E9671BDC48225584656DA48951F967E992467` |

## Branching value stored to a property of `this`, completed in #708

Branch `codex/captured-property-stores`, code and tests `cfc5e9b37`, docs `69893fece` and a snapshot refresh `45952c8c9`, on top of #707. Squash commit `4443935a6`, tree identical to the PR head, 26 checks passed (one skipped) and auto-merge completed it.

**Change.** An assignment whose right-hand side branches (`P = c ? a : b`, `P = x || y`, `P = a ?? b`) makes Roslyn capture the assignment target in the first block and store through the capture in the last. A capture that only ever stands for a store target used to hit the generic capture case, which reads the property, so a property of `this` stopped a method at `SimpleAssignment ... to property` (the census label). `TotalLoweringContext.StoreCaptures.cs` now marks such captures (`TrackStoreTargetCaptures`: every use is the `Target` of a non-ref `ISimpleAssignmentOperation`, `IsStoreTargetCapture`), records the captured property (`RecordPropertyCapture`, `CapturedProperty`) and the statement lowering names the property without running the getter. `StoredProperty(ISimpleAssignmentOperation)` in `RoslynTotalExpressionLowerer.cs` resolves the property for the inline-setter, opaque-setter and backing-field paths, and the `SourceSetter` delegate and `InlineSourceSetter` in `RoslynTotalProgramLowerer.Calls.cs` take it. Only `this` (implicit or explicit) is covered. A property of another object needs its receiver evaluated at the capture (see the #709 section above), and compound or `??=` forms capture the target as a read too, so they stay refused.

**Audit.** Against the verified #707 report: 418 methods newly exact (195 distinct), 222 other entries (121 distinct), 0 lost, 0 added, 0 removed, rows aligned. 24,378 methods and 6,873 other entries changed label (the census now names the store target). Exact methods 589,075 of 855,133, exact non-methods 834,664 of 1,125,680, exact entries 1,423,739 of 1,980,813. No compile errors, missing references or failed builds, the same two unaudited F# projects, `MissingInputs` 0, `ErrorCodes` empty, slowest method 6.8 s (baseline 6.8 s). Work-budget-exhausted methods 16,048 to 16,035. Sole assignment-family blockers 3,741 to 3,547 distinct methods.

**Census.** `BlockerCensus.Describe` in `tests/SharpProof.Gates/Corpus/BlockerCensus.cs` now appends the store target to an assignment refusal (`to property source auto`, `to indexer`, `to field of this`, `to parameter`, ...), which is why so many labels changed. The backlog ranks by the FIRST `audit-backlog.json` item whose regex matches, so keep a new label inside the existing assignment pattern.

**What remains in the assignment family** (100-repository #708 report, sole-blocker distinct methods): `SimpleAssignment ... to indexer` 733 (581 are `System_Double` stores into a `Span<double>` indexer in Ooples Stock Indicators, a ref-like design blocker, not a lowering gap), property source auto 353, field of `this` 295, property metadata 213, property source auto init 201, property source explicit 176, `CoalesceAssignment ... property source auto` 150, field of `this` struct 143, parameter 141, `CompoundAssignment ... property metadata` 84. Sampling the real shapes shows the commonest left is a branching value stored through an explicit receiver (`_dto.percentage = (pageNum ?? 0) / (float) pages;`, `_record.CurrentOperation = currentOperation ?? _record.CurrentOperation;`, `auto.EventTimings = info.EventTimings ?? EventTiming.PostStartup;`), then object initializers with branching values, `??=` on properties, and static-field stores (`_isConfigured = false;`), which are type-initialization and static-state policy blockers that must stay refused.

**Lessons.**
- **New files must use LF.** `format-check` failed on `ENDOFLINE` because a test file written from Windows had CRLF. Convert with Python (`newline='\n'`) before committing.
- **Find uncovered lines by running every coverage shard, then diff by content.** `sp.ps1 coverage -CoveragePart Semantic -TaskGroup <ProjectsA|ProjectsB|WorkerA|WorkerB|GatesCorpus|GatesShards>` (run unfiltered, because shards partition tests by class and a filter usually matches nothing). Union the six `lines.tsv` files. Only `src/` lines count: `tests/` files such as `BlockerCensus.cs` are not in it. The only uncovered lines locally were launcher lines in `SharpProof.Worker` and `SharpProof.Host` that other CI shards cover.
- **`UnsupportedBody` means the verifier did not complete, not that lowering failed.** `CallableVerificationPolicy.Native.cs` fills the claim reason with `UnsupportedBody` for any claim that was not completed. In the decoded worker result that is Coverage 2 (Incomplete), Reason 4 (SemanticUnknown). Probe the lowering in the frontend first (it shows exact), then in the worker.
- Worker test helper: wrap the member in `public sealed class C { ... }`, pick the claim whose `CallableId` contains `C.M`, assert `WorkerClaimOutcome.Proven`, and add a "not more than it is" sibling that must not prove.
- `Pin(IOperation, IrTerm, IrBlockId)` allocates a temporary, emits the assignment and returns the variable (a null term is returned unpinned). A body is lowered more than once with the same `TotalLoweringContext` in the worker (see the #709 lessons), so per-operation lowering state must be released before it is set.

**Baseline.** The verified #708 report is `artifacts/oss-audit-baseline-4443935a6/` in the linked checkout, and the same files are `artifacts/oss-audit-baseline/` until the next report replaces them.

| File | SHA-256 |
| --- | --- |
| `methods.jsonl` | `B2BCF6A72F0215C3F0C7DEAF3B8C6408FC4770D7E3893C4805C8384159342739` |
| `non-methods.jsonl` | `7BF21FEED0E8FDB34293320446412D5FD22B127812616BCB91B992F5FCF3B379` |
| `summary.json` | `ED5F2016CF6D12DB45704C4BA658C4E1003817EA2EE4246F92929DA9BAB9ADD1` |

## Unmodeled source struct construction, completed in #707

Branch `codex/source-struct-constructions`, code `64aece10f`, a canonical corpus re-pin, docs, a snapshot refresh, a corrected audit commit name and a coverage test `31c2803f2`, on top of #706. Squash commit `cadb2ddbf`, tree identical to the PR head, 26 checks passed and auto-merge completed it.

**Change.** A source struct with a field the IR has no value for (`double`, `float`, `decimal`, a generic over such a field) is "unmodeled": `IsModeledStruct` is false, so its `new` stopped a method at `new source struct <name>`. Its declared constructor now runs as an unknown call, as a class constructor the lowerer does not expand already did. `InlineSourceConstruction` in `RoslynTotalProgramLowerer.Calls.cs` sets `opaqueStruct` (`CSharpOperationSemantics.IsUnmodeledStructConstruction`: a declared constructor with no by-reference parameter on a non-ref-like, non-`Nullable<T>` source struct that is in the opaque domain and not modeled). The arguments run once, left to right, `InlineSourceMember(..., opaqueConstructor)` emits one opaque call with every effect and its throw, `Requires` clauses are checked at the call, and there is no allocation: the struct is a fresh unknown of its type. **The constructor gate in `TotalSourceCallSession.TryPrepare` (~line 772) was the real blocker, not `InlineSourceConstruction`**: it let only classes take the contract-only path, and a probe that touched only the lowerer refused everything. A target-typed `new(arguments)` is accepted in `RoslynTotalExpressionLowerer.LowerBodyValue` beside the metadata struct case. Still refused: an object initializer, the implicit parameterless constructor, a primary constructor, a ref struct, `Nullable<T>`, a by-reference constructor parameter and a struct whose type initializer is not admitted. The type initialization policy is unchanged.

**Audit.** Against the verified #706 report: 4,212 methods newly exact (1,443 distinct), 1,468 other entries (390 distinct), 0 lost, 0 added, 0 removed, rows aligned, 8,720 methods and 1,888 other entries changed label, no compile errors, missing references, failed builds, timeouts or analyzer exceptions. Exact methods 588,657 of 855,133, exact non-methods 834,442 of 1,125,680, exact entries 1,423,099 of 1,980,813. Cleared labels (distinct methods): `StreamingIndicatorStateResult` 575, `RocBankValue` 78, `CommandDefinition` 48, `ReferenceFraction` 47, `ExactInteger` 19, generic `HashMap` 18, `Fraction` 16. Sole `new source struct` blockers fell from 2,195 to 767 distinct methods. What remains there: language-ext generic `Seq`, `Map`, `Lst`, `Arr`, `Set`, `HashMap`, `record struct` with a primary constructor (`TypePair`, `RequestParameterModel`), ref structs (`GridCell`) and `Temperature`.

**Canonical corpus.** One method moved from SP0047 to SP0002: MoreLINQ `ListLike.AsListLike` (OSS0251, `new((IList<T>)list)`). Its verdict stays Unknown. The ratchet, `CorpusGateTests.cs` counts (SP0002 277, SP0047 121), the reviewed snapshot, `verdicts-by-source.md` and the corpus README note were updated. Procedure: run `sp corpus-update -Configuration Release` through the dev shell, then edit `tests/SharpProof.Gates/Corpus/unknown-reason-ratchet.json`, the expected counts in `tests/SharpProof.Gates.Tests/CorpusGateTests.cs` and add a note before "## Contracts on real code" in the corpus README.

**Lessons.**
- **The `coverage` job needs every covered line to stay covered, not just every new line.** Taking a source struct creation out of a refusal left `UnmodeledStructRead` (receiver that does not lower) with no test: one line, 99.99 percent, a red `coverage` job and a red aggregate `build-and-test`. I found it by running coverage shards locally and diffing line hits: `sp.ps1 coverage -CoveragePart Semantic -TaskGroup <ProjectsB|WorkerA|WorkerB|ProjectsA|GatesCorpus|GatesShards> [-TestFilter ...]` exports `artifacts/coverage/semantic-<group>/lines.tsv` (`path:line<TAB>hits`). Intersect the lines the first shard leaves uncovered with the other shards. A refused construct that used to feed a rarely reached abstention line is the usual cause; keep a refused sibling (an object initializer, a by-reference argument) in the frontend test so the line stays reached.
- `sp.ps1 lint` in the tooling image lacks cspell and apicompat. Use the prebuilt lint service: `docker compose -f compose.yaml -f eng/ci/compose.prebuilt-lint.yaml run --rm lint`.
- Run the whole worker project and the whole gates project before pushing. The four corpus gate tests (`AnalyzerMatchesCanonicalCorpusAndReplayModes`, the two update-reproduction tests and `DefaultCorpusCommandVerifiesTheReviewedCorpus`) catch a bucket move.

**Baseline.** The verified #707 report is `artifacts/oss-audit-baseline-cadb2ddbf/` in the linked checkout, and the same files are `artifacts/oss-audit-baseline/` until the next report replaces them.

| File | SHA-256 |
| --- | --- |
| `methods.jsonl` | `95017B6630712A628796DFA74F9B477AD896237705DAB35CAB8D19769AB8495D` |
| `non-methods.jsonl` | `55E5C415E79D069BFE966D0969882C381FD090A9AB4826F510A61A070AC604BC` |
| `summary.json` | `9832109F967D0013D17E13A4C85FE01096EC9E6FC930BB69E557CCDE7DAFCCCC` |

## Framework struct construction, completed in #706

Branch `codex/framework-struct-creations`, code `abf044bb6`, a canonical corpus re-pin, docs, a snapshot refresh and a documentation link fix `4ccd240c1`, on top of #705. Squash commit `d11683880`, tree identical to the PR head, 26 checks passed and auto-merge fired.

**Change.** A `new` of a struct that comes from metadata (`DateTime`, `KeyValuePair<K, V>`, `TimeSpan`, `Guid`, `DateTimeOffset`, `ValueTask<T>`, a struct of another project of the repository) now takes the path a metadata class already took: `OpaqueConstruction` in `RoslynTotalExpressionLowerer.cs` evaluates the arguments left to right, emits an opaque call with every effect and its throw, and returns a havoc'd temporary of the struct's type. There is no allocation. `CSharpOperationSemantics.IsOpaqueStructCreation` admits a non-ref-like struct whose constructor and type are both metadata, whose type is in the opaque domain, and that is not `Nullable<T>`. A target-typed `new(arguments)` is an `IConversionOperation` over the creation (`IsTargetTypedCreation`), so a separate case lowers its operand. Ref structs, `Nullable<T>` and a constructor with a by-reference parameter stay refused. The type initialization policy is unchanged.

**Audit.** Against the verified #705 report: 3,060 methods newly exact (1,492 distinct methods), 547 other entries (376 distinct), 0 lost, 0 added, 0 removed, rows aligned, 4,001 methods and 302 other entries changed label, no compile errors, missing references, failed builds, timeouts or analyzer exceptions. Exact methods 584,445 of 855,133, exact non-methods 832,974 of 1,125,680, exact entries 1,417,419 of 1,980,813. Cleared labels: `new System.Threading.Tasks.ValueTask` (910 methods), `DateTime` (385), `KeyValuePair` (256), ModernUO `Server.Point3D` (132), `DateTimeOffset` (100), `IntPtr` (90).

**Canonical corpus.** Five methods moved from SP0047 to SP0002 (NodaTime `ToDateTimeUnspecified`, Humanizer `PrecisionHumanize`, `In.TheYear`, `InDate.TheYear` and `PrepositionsExtensions.At`), because they now lower and the constructor is an unknown call. Each was reviewed against its body. The procedure, as for #660: run `sp corpus-update -Configuration Release` in the persistent shell, then update `unknown-reason-ratchet.json` (SP0002 271 to 276, SP0047 127 to 122), the expected counts in `CorpusGateTests.cs` and add a reviewed note to `tests/SharpProof.Gates/Corpus/README.md`. **Run the whole gates project (739 tests, about 6 minutes) before pushing, not a subset:** the canonical snapshot, ratchet and census tests only fail there.

**Lessons.**
- A pinned test can already assert that the construct is unsupported. `NativeOpaqueCallTests.StructValuesAreOpaque` used `new DateTime(1)` as its "stays unsupported" statement. It moved to the proven cases, and a case that reads `created.Ticks` keeps the Unknown outcome.
- **Run the documentation check before pushing: `sp.ps1 docs`.** The checker reads a link target up to the first closing parenthesis, so a link written inside parentheses, `([guide](../x.md))`, names a file with a trailing `)` and fails the repository lane as a broken link. CI reported it as `Failed: docs`. The grype table that precedes it in the log lists only medium and low findings and does not fail the lane (`--fail-on high`); do not chase it.
- The frontend tests that admit a construct should assert the call's effects (`IrOpaqueCallEffects.All`) and the absence of an allocation. The admitted cases fail on the unchanged source.

**Baseline.** The verified #706 report is `artifacts/oss-audit-baseline-d11683880/` in the linked checkout, and the same files are `artifacts/oss-audit-baseline/` until the next report replaces them.

| File | SHA-256 |
| --- | --- |
| `methods.jsonl` | `485499F46B4E0180B0372ACACE5FDDFDD8034C6D2E47FA0EFAD7FF38D48D157D` |
| `non-methods.jsonl` | `B7EFB7A53ADA5E11B7C6DB775D32E87F440EFAD423F020128F4181BFD1A3E68A` |
| `summary.json` | `2258C071A89EF64B319BA4AAD2CC6BE11F8305692E3481B92A7730FF26536C1C` |

**What remains.** Among sole-blocker constructions after #706: `new` of a source class 3,757 distinct methods, `new string(...)` 108, `ReadOnlySpan<T>` 67, `Dictionary` 39, `OpenRA.Order` 36, `Span<T>` 24 and `XElement` 15. The 2,195 sole `new source struct` blockers are the next change.

## Framework `out` calls in protected regions and on root references, completed in #705

Branch `codex/framework-out-calls`, code `2c4e058cb`, docs `6d0be491a`, a snapshot refresh, a test fix, a spelling fix and a coverage fix `91597ddf2`, on top of #704. Squash commit `5c427460c`, tree identical to the PR head, 26 checks passed and auto-merge fired.

**Change.** A framework method whose writable parameters are all `out` now takes the validated-reference unknown call that `Interlocked` and `Volatile` use (#704), but only where the plain out retry cannot: the call sits in a protected region (`try`, `lock`, `finally`), or an argument is the root's own `ref` or `out` parameter (`return _inner.TryGetValue(key, out value)`). The result is unknown, the call may throw and change memory, and every variable it was given is forgotten before either exit. A call outside a protected region with isolated variables or discards keeps the earlier lowering, so there is no label churn there. Struct receivers, ref-like parameters and results and an `out` argument that names a static field, another object's field or an array element stay refused. The code is `InlineFrameworkReferenceCall` in `RoslynTotalProgramLowerer.Calls.cs` (the #704 hook, generalized).

**Lesson: the retry ladder.** The first full audit of the unrestricted change lost one previously exact method, ILSpy `TransformDisplayClassUsage.ValidateDisplayClassUses` (a local function that recurses into the root). `RoslynProgramLowering.LowerCandidate` stops at the first abstention. A callee that used to fail at an out call was recovered by running it as an unknown call. With the out call now lowering inside the callee, the first abstention moved to the recursive call of the root, which nothing recovers. Reduced probes did not reproduce it. Only the corpus did. The retry is therefore restricted to the root body (`_context.Target == _calls.Root`), and a filtered audit (`SP_SOURCES=ilspy`) confirmed the method is exact again before the full run. **Any change that makes something deeper in an inlined callee lowerable can hide a loss behind a net gain.** Compare record by record, not by totals.

**Lesson: the coverage floor.** CI `coverage` failed on one uncovered line: my defensive `if (MetadataCallee?.Invoke(method) != null) { return null; }`, which cannot run because no precondition is bound to a method with a by-reference parameter. Fold such a guard into the returned condition, which keeps the safety check and leaves no line that a test cannot reach.

**Lesson: a test that passed because nothing was proven.** `MetadataOutArgumentTests` had a `try { int.TryParse(s, out v); } catch { } return 1;` case in its not-proven list. It passed only because the `try` stayed unlowered. The claim is true, so it moved to the proven cases, and the not-proven cases now read the variable in the handler and after the region.

**Audit.** Against the verified #704 report: 2,285 methods newly exact (987 distinct methods), 45 other entries, 0 lost, 0 added, 0 removed, rows aligned one to one, 1,996 methods and 19 other entries changed label, no compile errors, missing references, failed builds, timeouts or analyzer exceptions. Exact methods 581,385 of 855,133, exact entries 1,413,812 of 1,980,813. Gains: MassTransit, Semantic Kernel, Elsa, Orleans, ABP, Lean, PdfSharpCore, Newtonsoft.Json. Three distinct methods still have a `Dictionary`, `IDictionary` or `IReadOnlyDictionary` `ref/out` call as their only blocker.

**Baseline.** The verified #705 report is `artifacts/oss-audit-baseline-5c427460c/` in the linked checkout. The audit ran on the tree before the coverage fix, which only reordered one condition.

| File | SHA-256 |
| --- | --- |
| `methods.jsonl` | `71447924BE6B99491181A83B578D42E51E4912989028F1322A7C524F7808FC1D` |
| `non-methods.jsonl` | `33E295D66099D9BB6D638569091C7958433DC270C7E61DBF7ACA8C553AB56B51` |
| `summary.json` | `A7529684354C802209BF6C476DE957D8B243D71A4A6CD14307607CC049F53A6D` |

**What remains.** `Interlocked` (145 distinct methods with the generic overloads), `System.Text.Json.JsonSerializer` (30), `Volatile` (46), `Unsafe` (25) and `Array` (23) framework `ref/out` calls remain the largest of that family, and `out` into a static field, an array element or another object's field stays refused. The type initialization policy is unchanged.

## Omitted null arrays outside the value domain, completed in #703

Branch `codex/source-omitted-null-arrays`, code `40b87f8b0`, worker test `e96d9d9ec`, docs `4a7978a52` and a coverage fix `95b8c72ce`, on top of #702. Squash commit `5d641092e`, tree identical to the PR head, 26 checks passed.

**Change.** An optional parameter such as `double[][]? external = null` refused the whole call, because the value domain holds neither an array of arrays nor a multidimensional array. When the caller omits the argument no value of that type exists in the caller, and the unknown-call retry needs none. The retry already handed an omitted `null` to a `dynamic` parameter; it now does the same for an optional array parameter outside the value domain, only for the compiler's own omitted default (`TotalSourceCallSession.IsOmittedNullArray`, the `useCallSiteArguments` rule, the null argument in `RoslynTotalProgramLowerer.Calls.cs` and the call-site signature check in `TotalLoweringContext.HasScalarSignature`). An explicit `null`, `default`, a real jagged or multidimensional argument, a required parameter and a callee precondition keep the call refused.

**CI caught one thing local checks did not.** The first push failed the 100% merged line-coverage floor (60,762 of 60,763 lines): the per-argument check I added after the parameter check was unreachable, because the parameter check already refuses everything but an omitted null. I removed the dead refusal (`95b8c72ce`) rather than test it. After a change to `TotalSourceCallSession` expect this kind of redundancy to show up only in the coverage lane.

**Audit.** Full 100-repository run against the verified #702 report: 79 methods newly exact (26 `*Outputs` methods in Stock Indicators on each of three targets, which call a same-type overload with `double[][]? external = null`, and OpenRA `MapCache.LoadMap`, which calls `LoadMapInternal` with `MiniYamlNode[][] modDataRules = null`), 0 lost, 0 added, 0 removed, non-methods unchanged. Three inexact Stock Indicators methods changed label to `ArrayCreation of array`. Exact methods 577,565 of 855,133; exact entries 1,409,680 of 1,980,813. Sole source-call methods 1,445 to 1,363. Tests: 3,926 frontend, 948 worker, 156 gates; layout, format-check, status check, cspell and the full lint passed.

**Baseline.** The verified #703 report is `artifacts/oss-audit-baseline/` in the linked checkout.

| File | SHA-256 |
| --- | --- |
| `methods.jsonl` | `3E95C7129273A8A5A5BAA0A8E21A7EEEBAC05A93F62827DAE4B6E3ECC0BEC999` |
| `non-methods.jsonl` | `E13F55DAA94C58A7F3CEDD21B600CE86CCCEE1F1080588DC13D30B894DADDCE5` |
| `summary.json` | `56448129CDC6D9A709F2745E2C65B01951A971B9BAE06033185D9B0813297A49` |

### What the tail of source-call work looks like after #703

733 methods (1,363 entries) still have a source-call blocker alone. The backlog regexes matter when counting: a label containing `source struct` (`call source struct instance ...`) is ranked under `struct-values`, not `source-calls`, so about 670 `struct instance` methods that look like source-call gaps belong to the struct item. Of the 733, the large clusters are design blockers, each checked against the code this session:

- **Ref-like locals and arguments.** Orleans `BitStreamFormatter.Format` passes a local `Reader<...>` ref struct by `ref` to a generic same-type overload, and protobuf-net `BclHelpers` does the same with `ProtoReader.State`. The retry accepts a ref-like value only when it is an unscoped input of the root, and Roslyn exposes no public safe-to-escape query, so a local built from caller-lifetime values cannot be told from one that holds the frame's storage.
- **Unsafe pointer-backed conversions.** Garnet `GarnetApiUnifiedCommands.cs` (9) converts `PinnedSpanByte`, a struct over a pointer, to `ReadOnlySpan<byte>` by a user conversion. The result has no caller lifetime. Reductions of the shape (generic struct caller passing `ref` field and ref-like key) lower exactly, so the pointer conversion is the cause.
- **Captured storage.** Reactive `Amb.cs` and `Zip.Generated.cs` build observers from lambdas that capture locals and call local functions: the captured-storage design.
- **Ref struct results.** QuestPDF `using var scope = canvas.StartSemanticScopeWithNodeId(id)` returns `SemanticScope`, a `readonly ref struct` whose fields are all non-ref-like. Treating a ref struct with no ref-like or ref fields as an ordinary struct is a possible design extension; nothing in the code does so today.
- **Jagged arrays.** ModernUO `Loot.cs` (26) passes a `Type[][]` static field to `Construct<T>(params Type[][])`. Arrays of arrays stay outside the value domain.
- **Mutating struct receivers.** `TryStructReceiver` refuses a mutating call on `this` of a root struct member, a root `ref` struct parameter and any non-local place, and `TryPrepare` admits an unmodeled struct receiver only for a `readonly` method (`CanOmitStructReceiver`). Passing the receiver as an implicit `ref` argument to the unknown call is the natural extension and the largest single pool (about 670 methods across MessagePack, MassTransit, protobuf-net, PdfSharpCore and others), but it belongs to `struct-values` and needs a receiver cell, write-back or havoc, and ref-like receiver lifetime design.
- **Recursive async.** `await _superstate.ActivateAsync().ConfigureAwait(flag)` inside the same async method (Stateless `StateRepresentation.Async.cs`, 4) abstains because a `Task`-returning async callee cannot be a retry (`CanBindOpaqueAsync` admits only `async void`, `IAsyncEnumerable`, `IAsyncEnumerator` and `ValueTask`). A probe showed the same method lowers exactly without the recursion.

The framework side is larger and more tractable: `System.Threading.Interlocked` (704 methods with it as the sole blocker) and `System.Threading.Volatile` (159) are refused only because a metadata method with a `ref` argument has no path to the unknown-call retry. The change in flight at the time of this note adds one (see the next section if it has landed).

## The census type initializer label, completed in #702

Branch `codex/census-type-initializer-label`, code `d10710616` and docs `c40f2f748`, on top of #701 (`844e9bb4d`), merged as `f52841379` with an identical tree. GitHub auto-merge fired once the required checks passed. This is a measurement change: only `tests/SharpProof.Gates/Corpus/BlockerCensus.cs` changed, and no lowering and no policy changed. Local validation passed 3,913 frontend tests, 942 focused worker tests and 156 census, snapshot and replay tests, plus `layout`, `format-check`, the audit status check, cspell and the full lint (APICompat included).

**What changed.** The audit's `[type-initializer]` suffix used to look only at the callee's own type. The verifier's rule in `TotalSourceCallSession` is different: it reads the callee's type and every enclosing type (a member of an extension block runs the initializers of the class around the block, and a nested type those of its outer class), and it skips a callee declared in the caller's own type (an enclosing type does not qualify for that exception). The suffix now follows the same rule. The suffix remains a syntax heuristic that does not say why a call was refused (`docs/design/type-initializer-effects.md`).

**Audit.** Full 100-repository run against the verified #701 report: 0 methods newly exact, 0 lost, 0 added, 0 removed, non-methods unchanged. 8,262 methods and 813 other entries changed label; a set comparison showed each differs only by this suffix. 2,817 methods gained it and 4,329 lost it.

| Measure | #701 | #702 |
| --- | ---: | ---: |
| Exact methods / 855,133 | 577,486 | 577,486 |
| Sole source-call methods, all labels | 1,798 | 1,445 |
| Sole source-call other entries | 626 | 103 |
| Source calls plus other blockers, methods / other entries | 10,347 / 166 | 13,169 / 177 |
| Status page `static-state` row | 24,381 | 25,247 |
| Status page `source-calls` row | 1,526 | 1,212 |

778 methods and 549 other entries moved from sole source-call to type initialization: 304 methods in Spectre.Console `netstandard2.0` (the `Polyfill` extension block, as described above, so the earlier 304-method figure was right), 72 in Dapper (`DapperRow` inside `SqlMapper`), and others. 425 methods and 26 other entries moved the other way, to source calls, because the only blocker is a call in the caller's own type that the initializer check never saw. These are the largest pool of real source-call candidates now.

**Baseline.** The verified #702 report is `artifacts/oss-audit-baseline/` in the linked checkout.

| File | SHA-256 |
| --- | --- |
| `methods.jsonl` | `1DFD5072FE44B0487EFCB1C3386E335D449253E980F0379835E811DC5D4483F5` |
| `non-methods.jsonl` | `308FFDED40BA373C9460D9C4D425AAB8AEBF9E2D4DBD4E073C80D7766CE51194` |
| `summary.json` | `B77F5BE2EB02552C56BACCAB292BAB3558D3405C0A81743DE7E4945B2E4209A7` |

### What the relabeled pool looks like

Ranked by unique sole source-call methods after #702 (the first rows are the largest): DSharpPlus `BaseDiscordMessageBuilder.cs` 22 (type parameters, see above); ModernUO `Loot.cs` 26 (a `params ReadOnlySpan<Type>` argument converted from a `Type[]`: the retry accepts a span argument only when it is an unscoped input of the root, so an array-to-span conversion would need its own rule); Garnet `SessionFunctionsWrapper.cs` 14 and `GarnetApiUnifiedCommands.cs` 9 (generic ref-struct and `ref` dispatch); protobuf-net `BclHelpers.cs` 13 unique methods over six targets (a local `ProtoReader.State` ref struct passed by `ref` to a same-type overload: the retry refuses a ref-like local, which can hold the frame's storage, so this is by design); Reactive `Zip.Generated.cs` 12; ModernUO `GridEntryExtensions.cs` 9 and `BaseCreature.cs` 7.

**A label can misattribute.** A statement-level refusal is named after the approximated operation of that statement. Jellyfin's `ConfigurationController` (6 methods, `call source class static`) is really `return ConfigurationMapper.MapToDto(...)` converted to `ActionResult<T>`, a struct: a probe with a source struct result reports `UnsupportedType`, not a call refusal. Struct values belong to the `struct-values` item.

## Extensions-package value tasks completed in #701

Branch `codex/source-extension-valuetask-local`, code `ce2cb0e9a`, test `f8afdc5ef` and docs `9dc18bc3d`, on top of #700 (`78606ae91`), merged as `844e9bb4d` with an identical tree. CI passed 26 checks and GitHub auto-merge fired. Local validation passed 3,913 frontend tests, 942 focused worker tests and 145 census, snapshot and replay tests, plus `layout`, `format-check`, the audit status check, cspell and the full lint (APICompat included).

**What changed.** A `netstandard2.0` project gets `ValueTask` and `ValueTask<T>` from the `System.Threading.Tasks.Extensions` package, not the core library. `ImmediatelyReturnsTask` and the local-function branch of `TryPrepare` accepted only the core library's types, so the same code was exact on newer targets and refused there. `TotalSourceCallSession.IsAdmittedLocalAsync` now also accepts that package's struct, with the same name, namespace, arity, no source declaration and no builder attribute. `IsExtensionsValueTask` is shared with `CanBindOpaqueAsync`, which already accepted it for resolved class methods. The frontend test builds a stub assembly with the package's name behind an extern alias, so the test target does not matter.

**Audit.** Full 100-repository run against the verified #700 report: 13 methods newly exact (eleven `netstandard2.0` in Reactive: six `Window`, three `Prepend`, `GroupByUntil`, `SubscribeSafeAsync`; two `DisposeAsync` in MassTransit), 0 lost, 0 added, 0 removed, non-methods unchanged, and no label list changed. The first full run reported two `actions-runner` methods (`ConvertToReferencedWorkflow`, `ConvertToOnTrigger`) at the 10 second limit. They took 7.4 and 7.9 seconds at baseline, passed alone and in a second full run, and were load noise. Treat a timeout near the limit as a reason to rerun the repository alone before suspecting a change.

| Measure | #700 | #701 |
| --- | ---: | ---: |
| Exact methods / 855,133 | 577,473 | 577,486 |
| Exact total / 1,980,813 | 1,409,588 | 1,409,601 |
| Sole source-call methods, all labels | 1,811 | 1,798 |
| Sole source-call other entries | 626 | 626 |
| Source calls plus other blockers, methods / other entries | 10,347 / 166 | 10,347 / 166 |

The status page's ranked `source-calls` row fell from 1,557 to 1,526, which overstates the change: `call source class instance [throws] [same-type]` (18 methods) fell below the snapshot's label cutoff. The real row is 1,544.

**Baseline.** The verified #701 report is `artifacts/oss-audit-baseline/` in the linked checkout.

| File | SHA-256 |
| --- | --- |
| `methods.jsonl` | `99A06E3267AE17C727688B6EF1DFEE8B83A96EFF1EB0619A915C9A277D5D1E88` |
| `non-methods.jsonl` | `E8FCD6AC7A6B29F26A459030AD862CD1F0871C81C246385BC7103148086CB3A5` |
| `summary.json` | `894DBC72BC50417E0F0F4E968B7C2EEFF7DBFB5A7B54393778861CF6DE4B92C1` |

### What the netstandard2.0 split showed

Over a thousand source-call entries fail only on one target framework while the same method is exact on another. The causes found are all the type-initialization policy, none is a source-call gap to fix:

- Spectre.Console `netstandard2.0`, 288 methods labelled `call source class static [throws]`: `ArgumentNullException.ThrowIfNull` resolves to a Polyfill extension block static member. The enclosing `static partial class Polyfill` has other parts with non-constant static initializers (`static ThreadSafeRandom threadSafeRandom = new();`, `RandomNumberGenerator.Create()`), so `TryCheckTypeInitialization`, which walks enclosing types, refuses the call. A probe with a plain extension block static member and no initializer lowers exactly. The census tag missed it (see below).
- semantic-kernel `netstandard2.0`, about 580 entries labelled `call source class static [type-initializer]`: the callee type declares initializer syntax on that target. Only `KernelVerify.cs` was read: it uses `#if NET` `GeneratedRegex` and an `#else` `static readonly Regex` field with an initializer, so the older target has a type initializer that the newer one lacks. The other top files (`NonNullCollection.cs`, `FunctionName.cs`, `SecureFileSystem.cs`, `DataUriParser.cs`) were not read; confirm before relying on this.
- Dapper `DapperRow` (4 methods in 8 projects): the enclosing `SqlMapper` has static fields and a static constructor, and the policy walks enclosing types.

### Remaining blockers that are not source-call gaps

- DSharpPlus `BaseDiscordMessageBuilder.cs`, 22 sole methods: callees use `(T)this` (`downcast to type parameter`), and `IB IB.With(c) => With(c)` converts a type parameter to an interface. Backlog item `type-parameters`.
- MessagePack integer readers: `Decoders.Int64JumpTable[...]`, a static readonly field read, plus interface dispatch with a ref-like argument (policy and ref-like).
- Garnet `SessionFunctionsWrapper` and `GarnetApiUnifiedCommands`: generic ref-struct, `in` and `ref` dispatch on type-parameter fields, and `ref` to a field of `this` in a generic struct. Orleans `BitStreamFormatter.Format`: generic ref-struct `Reader<TInput>`. FASTER `VarLenBlittableAllocator`: a `ref GetKey(...)` argument over unsafe pointers. All design work.
- ModernUO `BufferReader`: `private ref byte Take(int)` read by value from an instance ref return. The static ref-return copy retry does not cover instance methods; extending it would gain about 6 methods.
- Reactive after #701, by the labels in the #701 report: `Zip.Generated.cs` 90 `AnonymousFunction`, 36 `Tuple of struct` and 24 `call source class instance generic [same-type]`; `Zip.cs` 6, `Buffer.cs` 4 and `Amb.cs` 4 `AnonymousFunction`; `Buffer.cs` 6 `property source class static` and 6 `call source class instance [same-type]`; `TaskAsyncObservableExtensions.cs` 4 `call source class instance [same-type]`. The anonymous-function and tuple labels belong to other backlog items, not source-calls.

## Plain statements before a direct task return completed in #700

Branch `codex/source-async-return-preludes`, code `78ac9bbbb` and docs `beff10d6c`, on top of #699, merged as `78606ae91` with an identical tree. CI passed 26 checks and GitHub auto-merge fired. Local validation passed 3,907 frontend tests, 942 focused worker tests and 145 census, snapshot and replay tests, plus `layout`, `format-check`, the audit status check, cspell and the lint image.

**What changed.** `TotalSourceCallSession.ImmediatelyReturnsTask` used to allow only local function declarations, bound contract clauses and `if (...) throw` guards before `return Core();`. It now also allows plain top-level statements: local declarations, expression statements and `if` statements. Anything inside them may call, write and branch, but may not build a lambda, query or local function, name one of the owner's local functions, open a `using`, `lock`, `try`, `fixed` or `unsafe` region, jump with `goto` or a label, `await` or `yield`, or form a reference, pointer, `stackalloc`, or `ref`, `out` or `in` argument. The unknown call is unchanged: all effects, every captured variable forgotten on both exits.

**Audit.** Full 100-repository run against the verified #699 baseline: 12 methods newly exact (six Reactive `Window` overloads on `netstandard2.1` and six BenchmarkDotNet `WaitAsync` overloads on `netstandard2.0`), 0 lost, 0 added, 0 removed. Other entries unchanged. An independent ordered key-by-key read agreed. No compile errors, missing references, failed builds, timeouts or analyzer exceptions.

| Measure | #699 | #700 |
| --- | ---: | ---: |
| Exact methods / 855,133 | 577,461 | 577,473 |
| Exact total / 1,980,813 | 1,409,576 | 1,409,588 |
| Ranked source-call methods | 1,569 | 1,557 |
| Sole source-call methods, all labels | 1,823 | 1,811 |
| Sole source-call other entries | 626 | 626 |
| Source calls plus other blockers, methods / other entries | 10,347 / 166 | 10,347 / 166 |

**Baseline.** The verified #700 report is `artifacts/oss-audit-baseline/` in the linked checkout.

| File | SHA-256 |
| --- | --- |
| `methods.jsonl` | `7D0D4035CD7218D42924C5B6C1FA7E63B2B5234E48E2E62E3294B4AB9FD95152` |
| `non-methods.jsonl` | `17E649353E3335CC82190345D1F22F7528F1E7B35B3D610142010FA0783FB583` |
| `summary.json` | `102757F2FE4721557E1F80510F8C9D2219F4ECA782B27C72018D6FC3D1CE27FF` |

## Generated native imports completed in #699

Branch `codex/source-generated-native-imports`, code `9e6d7a164` and docs `f9a0aa609`, on top of #698 (`86aeba297`), merged as `2a908acbf` with an identical tree. CI passed 26 checks and GitHub auto-merge fired. Local validation passed 3,893 frontend tests, 931 focused worker tests and 145 census, snapshot and replay tests, plus `layout`, `format-check`, the audit status check, cspell and the lint image.

**What changed.** A `[LibraryImport]` method has a declaring part and a generated extern part with `[DllImport]` data. Roslyn reports the declaring part as extern too. `TotalSourceCallSession.TryPrepare` now treats the declaring part as a native import when its `PartialImplementationPart` is extern and has import data, and pairs it with that implementation. The earlier static `[DllImport]` retry then applies: unknown call, all effects, writable arguments forgotten on both exits, storage and initializer checks unchanged. A part with a body, an extern part without import data and a struct stay refused. Attributes on either part still bind call preconditions.

**Audit.** Full 100-repository run against the verified #698 baseline: methods 855,133 to 855,133 with 37 newly exact, 0 lost, 0 added, 0 removed. Other entries unchanged. An independent ordered key-by-key read agreed. Gains: Garnet 32 (28 in `NativeMethods.cs`, four in `DiskANNService.cs`), DSharpPlus 3 and SnapX 2. Two Garnet methods now report a `UIntPtr` conversion instead. No compile errors, missing references, failed builds, timeouts or analyzer exceptions.

| Measure | #698 | #699 |
| --- | ---: | ---: |
| Exact methods / 855,133 | 577,424 | 577,461 |
| Exact total / 1,980,813 | 1,409,539 | 1,409,576 |
| Ranked source-call methods | 1,606 | 1,569 |
| Sole source-call methods, all labels | 1,860 | 1,823 |
| Sole source-call other entries | 626 | 626 |
| Source calls plus other blockers, methods / other entries | 10,347 / 166 | 10,347 / 166 |

**Policy.** The 757 / 549 / 29 type initialization matches were not re-derived. The policy is unchanged. Two of the 37 gains (SnapX `LinuxAPI.cs`) carried a `[type-initializer]` tag only because their callee type declares an initializer. They are same-type calls, which the existing rule already exempts.

**Baseline.** The verified #699 report is `artifacts/oss-audit-baseline/` in the linked checkout.

| File | SHA-256 |
| --- | --- |
| `methods.jsonl` | `6E1FB246FA7E5BD178301DA348D8C44960C4B1369EEF394752FF6FE74516A9F1` |
| `non-methods.jsonl` | `69EB9CD045297E7D4908DADDAF2B8EADC06179F3EDDB977CE1C6737A27B6A33D` |
| `summary.json` | `14049482EFA4E03F73FFFEE511418CCF997B02BED3C94705C865D021B9738446` |

## Async local direct return completed in #698

Branch `codex/source-async-local-returns` in the linked checkout, code `18e3e5a91` and docs `5c604486b`, on top of master `1f361d828`, merged as `86aeba297`. Local validation passed: 3,884 frontend tests, 920 focused worker tests, 144 census, canonical snapshot and replay tests, `layout`, `format-check`, the audit status check, cspell and the full lint (APICompat included). [CI](https://github.com/alexyorke/SharpProof/actions/runs/50421946020) and [CodeQL](https://github.com/alexyorke/SharpProof/actions/runs/50421946101) passed on the PR (26 checks, one skipped). Coverage was 100.00% in every project, for example Frontend 15,025 of 15,025 lines and Worker 7,492 of 7,492. GitHub auto-merge was enabled but did not fire in the two and a half hours after CI finished, so the PR was merged with `gh pr merge 698 --squash --match-head-commit 5c604486bcee3e7c3453ae1e0c2ebce193ad3d30`. `git diff --exit-code 5c604486b origin/master` showed identical trees.

**What changed.** After the earlier expansions fail, `TotalSourceCallSession.RunsUnexpanded` accepts a parameterless `async` local function when `ImmediatelyReturnsTask` holds. The owner returns the call directly in its own method block, with the same `Task`, `Task<T>`, `ValueTask` or `ValueTask<T>` and no builder attribute. It has no `ref`, `in` or `out` parameters. Before the return it contains only local function declarations, bound spec clauses (`TotalLoweringContext.IsExcludedSpecificationSyntax`) and `if (cond) throw` guards whose condition has no invocation, closure, query or assignment. `TryPrepare` then allows reference captures for this shape only (`opaqueAsync`). `Opaque()` in `RoslynTotalProgramLowerer.Calls.cs` passes `CapturedCells()` as `exposedOutputs`, which forgets every captured owner variable on both exits. SEMANTICS.md (Calls and loops, and the async list) states the contract.

**False proof found while porting.** The untested draft in `artifacts/source-terminal-local/` allowed reference captures but forgot only scalar cells. Worker tests proved `Ensures(a != null)` after the local did `a = null`, `a.Length == 3` after it replaced the array, and `b != c` after `b = c`. The `CapturedCells()` change closes this. `AsyncLocalFunctionReturnTests` pins 15 hazard cases as not proven and four stable facts as proven. Never relax the forgetting without those tests.

**Audit.** Full 100-repository run against the verified #697 baseline: methods 855,133 to 855,133 with 20 newly exact, 0 lost, 0 added, 0 removed. Other entries 1,125,680 with no change. An independent ordered key-by-key read agreed. All 20 are Reactive `System.Reactive.Async` methods: Buffer, Skip, SkipUntil, Take, TakeUntil and three Timeout overloads on both targets, plus GroupByUntil and three Prepend overloads on `netstandard2.1`. No record has a `Detail`.

| Measure | #697 | #698 |
| --- | ---: | ---: |
| Exact methods / 855,133 | 577,404 | 577,424 |
| Exact total / 1,980,813 | 1,409,519 | 1,409,539 |
| Ranked source-call methods | 1,626 | 1,606 |
| Sole source-call methods, all labels | 1,880 | 1,860 |
| Sole source-call other entries | 626 | 626 |
| Source calls plus other blockers, methods / other entries | 10,347 / 166 | 10,347 / 166 |

**Counting definition that reproduces the handoff figures.** Map each label to the first backlog item whose pattern matches. A "sole source-call" entry is an inexact entry with **exactly one label** that maps to `source-calls`. A "source calls plus other blockers" entry has more than one label and at least one maps to `source-calls`. This gives 1,880 / 10,347 / 626 / 166 on the #697 baseline. Requiring every label to map to `source-calls` instead gives 2,015 methods, because 135 methods carry several source-call labels.

**Why 20, not 59.** The 59 candidates were direct returns by syntax. The others still report different reasons in the same files: `AnonymousFunction`, `property source class static` (the type initialization policy), `async return of struct`, `Tuple of struct`, `new System.Threading.Tasks.ValueTask`, `MethodReference`, `DelegateCreation` and work budget exhaustion. Do not treat them as a gap in this rule. The remaining ones that report `call source class instance [same-type]` in Buffer, Window, Timeout and Prepend deserve a trace of the deepest refusal.

**Not re-derived.** The 757 / 549 / 29 type initialization matches were not matched again against the #698 report. The policy is unchanged.

**Baseline.** The verified #698 report is archived in `artifacts/oss-audit-baseline-86aeba297/` in the linked checkout. The current baseline is the #699 report above.

| File | SHA-256 |
| --- | --- |
| `methods.jsonl` | `3602C552AFBD6D434136949EFEA798E8C71042A9C5E826892B5CF8B860110811` |
| `non-methods.jsonl` | `C2131D35FBF2598A711B924CEAE11EF706B45EE8D0EBA623B5282A998F6E395A` |
| `summary.json` | `52B2A52B1288F1CA2F891A9ECF0C46C5E4DB704F39A9463A5902C8B61AC03F18` |

The archived #697 baseline in `artifacts/oss-audit-baseline-1f361d828/` still matches the digests recorded in the #697 section below. Do not touch `artifacts/source-terminal-local/` or `artifacts/terminal-stage/` and never commit them.

**Lint note.** On the original machine the plain `tooling lint` task fails because the tooling image lacks `actionlint`, `zizmor`, `node`, `cspell`, `lychee` and `apicompat`. Use the lint image: `docker compose -f compose.yaml -f eng/ci/compose.prebuilt-lint.yaml run --rm @mounts lint` (exit 0 for #698) and the cspell command in the runbook.

## Extension-block fix completed in #697

The generated page records pre-squash code `cefb6aaa1`. The first attempt (`0452781ad`) lost 53 methods and 23 other entries. The correction limited the restrictions to the fallback and recovered all 76. Preserve the precise expansion path when changing the fallback. The full comparison and an independent ordered key-by-key read of all 1,980,813 entries agree.

In `TotalSourceCallSession.cs` and `RoslynTotalProgramLowerer.Calls.cs`, preserve existing property and method expansion. A by-value extension receiver is evaluated once before the arguments and can be null. Computing it can throw. The fallback requires an admitted enclosing static class, no bound preconditions, no by-ref or ref-like receiver and no ref-like result. Keep static extensions on their existing path. Regressions in `TypedSourceCallLoweringTests.cs` and `UnexpandedSourceCalleeTests.cs` cover null receivers, argument faults, output invalidation, inlining, generic outputs and checked versus unchecked contracts. The pinned test Roslyn uses `LanguageVersion.Preview`. Do not upgrade it for this.
Local validation passed 3,849 frontend tests, 822 focused worker tests and 144 census, canonical snapshot and replay tests. The audit status check, layout, format and spelling checks passed. [CI](https://github.com/alexyorke/SharpProof/actions/runs/50401375782) and [CodeQL](https://github.com/alexyorke/SharpProof/actions/runs/50401375808) passed on the PR. Coverage was 60,699 of 60,699 lines. The squash merge and PR head have identical trees.

## Measurements on merged master

| Measure | Merged #695 | Merged #697 |
| --- | ---: | ---: |
| Exact methods / 855,133 | 577,363 | 577,404 |
| Exact other entries / 1,125,680 | 832,113 | 832,115 |
| Exact total / 1,980,813 | 1,409,476 | 1,409,519 |
| Ranked source-call methods | 1,696 | 1,626 |
| Sole source-call methods, all labels | 1,944 | 1,880 |
| Sole source-call other entries | 628 | 626 |
| Source calls plus other blockers, methods | 10,354 | 10,347 |
| Source calls plus other blockers, other entries | 166 | 166 |

The audit covers 100 repositories and 3,067 projects with no compile errors, missing references, failed builds or missing inputs. Zero entries were lost, added or removed. Gains were 21 methods in language-ext, 12 in Elsa, six in RestSharp, one in Refit, one in DSharpPlus and two language-ext conversions. Of the 41 methods, 34 had only source-call blockers and seven had mixed blockers.

The ranked count uses the 400 most frequent sole labels and the **first matching** item in `audit-backlog.json`. Of the 70 departures, 34 became exact, 30 changed reason and six dropped below the cutoff. New reasons were 15 interface, six class and one struct parameter references, plus eight method references. The ranked row alone cannot establish completion. For the full counts apply the same ordered patterns to each entry's labels in both JSONL files. Key on repository, project including target framework, file, line, method and kind. Keep duplicates. A raw substring count also picks up other backlog categories.

The merged Git tree is `91177d37976c74f4fb7241cef01736e8afa7f9f1`. To verify the local baseline, compare the SHA-256 digests below with `Get-FileHash artifacts/oss-audit-baseline/*.json* -Algorithm SHA256` in the linked checkout.

| File | SHA-256 |
| --- | --- |
| `methods.jsonl` | `CD80C795855005FD9C8C29C52A39674B1F1180901B2C910B862C2BA74A897A6A` |
| `non-methods.jsonl` | `5CB4E0BE23068F589EEB015B1CECFF6C5E27C20B8AB838EEA0AAABD7EB3F799B` |
| `summary.json` | `C41F7CFA63AE1B90F1CFA1646C2BFB57E7D3E8D42813D59667C4EDC661565169` |

## Remaining source-call work

**Policy accounting.** Matching the remaining sole-blocker keys against earlier local traces found failed type-initialization checks on 757 methods and 549 other entries. Examples include 304 Spectre.Console methods, 91 OoplesFinance methods, 66 MessagePack methods and 441 LiteDB lambdas. A further 29 methods hit initialization on a conversion operator, 28 in MassTransit and one in language-ext. A failed check can coexist with other refusal reasons. These counts are diagnostic matches, not a prediction of recoverable entries. Keep these separate from the ranked `static-state` row.

**Done in #698.** The notes below on `artifacts/source-terminal-local/` describe the draft that #698 ported and strengthened. Skip the async-local experiment and the first bullet below. **Original description.** In the active checkout, `artifacts/source-terminal-local/` has three untracked draft files based on the corrected extension code. They have **not been built, tested or audited**. Compare each with its counterpart in `src/SharpProof.Frontend/` or `src/SharpProof.Frontend.Tests/`. Review and port only the relevant differences onto the new branch. Avoid overwriting newer source. The draft changes `RunsUnexpanded`, adds `ImmediatelyReturnsTask`, and proposes `AnAsyncLocalWithCapturedReferencesRequiresADirectReturn`. The separate instrumented `artifacts/terminal-stage/` is diagnostic only. Its `input.txt` lists 314 probes. Do not use the sample output in `artifacts/oss-audit-local-stage/` for comparison with the full corpus. Never commit files from either directory directly.

- Investigate 59 direct returns of parameterless async local calls, including Reactive `AsyncObserver.CoreAsync()`. Start with `Buffer.cs` and `Window.cs`. The caller should be a synchronous ordinary class method returning the exact same framework task type. Check the direct return, complete capture inventory, absence of earlier closure exposure, by-ref owner inputs, custom builders, implicit cleanup, conversions, handlers and any postcondition that reads captured cells. Preserve all possible effects, including a throw. Assume neither completion nor any particular result.
- Try positive and negative frontend, worker and census tests. Cover guard throws, nested captures, unknown tasks, callee preconditions, `using`, `finally`, storing the task and reading captured storage afterward. Respect the existing precise expansion path. Decline cases where safety is unclear. Read [captured storage](https://github.com/alexyorke/SharpProof/blob/master/docs/design/captured-storage.md) before broadening the rule. A captured reference can leave stale collection, identity and alias facts. Review `AnonymousFunctionCreation.cs`, `TotalLoweringContext.cs` and `RoslynTotalProgramLowerer.ReferenceInputs.cs`.
- The existing `artifacts/oss-audit-heap-stage/` traces, matched to surviving report keys, provide leads. After removing the initialization matches, 1,094 methods and 77 non-methods remain in the sole source-call group. The trace shapes overlap. They include 264 methods with ref-like arguments, 239 with local functions (81 async), 204 with dispatch and 66 with `params`. Reproduce against the current code before treating a trace as the cause.
- Start ref-like and dispatch investigations with Garnet `GarnetApiUnifiedCommands.cs`, Orleans `IValueSerializer.Deserialize` and `BitStreamFormatter.Format`, protobuf-net `MapSerializer.Write` and FASTER `IFasterEqualityComparer.GetHashCode64`. Distinguish unscoped caller storage from locals, newly constructed readers, temporaries, ref returns and storage passed through an inlined frame. Evaluate receivers and indices once. Preserve aliased writes on normal and exceptional exits.
- Other recurring leads include Reactive `Zip.Generated.cs` and `Amb.cs` local observers, QuestPDF `StartSemanticScopeWithNodeId` followed by disposal, Newtonsoft.Json `DynamicProxyMetaObject.GetArgs` and delegate creation, and the parameter/method-reference cases exposed by the extension change. For non-methods inspect BenchmarkDotNet validation lambdas, MudBlazor, MassTransit and `Bits.Set` in CSConsoleFormat.
- Re-rank after each merge. Trace both the first refusal and the deepest operation that failed. A source-call label can conceal an argument, conversion, dispose call or unsupported callee body. Revisit mixed blockers and the tail below the cutoff. A zero ranked count alone is insufficient.

## Broader backlog on merged master

The [live status page](https://github.com/alexyorke/SharpProof/blob/master/docs/audit-status.md), [ordered backlog](https://github.com/alexyorke/SharpProof/blob/master/tests/oss-corpus/audit-backlog.json) and [audit history](https://github.com/alexyorke/SharpProof/blob/master/docs/analyzer-audit.md) supersede these figures as changes land. This is the full open/design list at #697, ordered down the left column then the right. Counts are methods with one ranked reason. Continue source calls first unless the owner redirects.

| Item | Methods | Item | Methods |
| --- | ---: | --- | ---: |
| `static-state` (design) | 24,383 | `floating-point` | 2,475 |
| `anonymous-functions` (design) | 12,553 | `anonymous-objects` | 2,009 |
| `method-references` (design) | 7,293 | `events` | 1,984 |
| `assignments` | 7,139 | `unmodeled-locals` | 1,723 |
| `struct-values` | 6,970 | `type-parameters` | 1,671 |
| `new-source-types` | 6,433 | `source-calls` | 1,626 |
| `framework-calls` | 5,671 | `interpolated-strings` | 1,598 |
| `contract-targets` | 5,245 | `spans` | 1,294 |
| `collections-and-arrays` | 5,174 | `work-budget` | 1,101 |
| `patterns` | 4,367 | `field-initializers` | 1,028 |
| `captured-parameters` | 3,522 | `operators` | 1,007 |
| `framework-value-types` | 3,248 | `control-flow` | 896 |
| `conversions` | 2,911 | `await-values` | 659 |
| `strings` | 2,589 | `queries` | 369 |
| `class-members` | 2,500 |  |  |

At #697, 277,729 methods were inexact, 200,788 with one reason. Of the ranked reasons, 1,937 methods were unclaimed. Another 8,464 were below the cutoff. Start unclaimed triage with integer literals (311), struct instance references (247), nullable conditionals (109) and `sizeof` (101). The 70,949 declarations without a body are classified as `not-a-gap`. Catch variables are done.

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

Capture inputs are outside Git. The `sp-oss-corpus` volume on this machine was rebuilt on 2026-12-20 (see #714 below for the procedure); a different machine has to do the same. On a different machine follow the capture section of the current audit history. Start with a known master report from the same inputs. If missing, run a clean master audit in an isolated checkout without a baseline, then copy its complete report into the candidate's `artifacts/oss-audit-baseline/`. Never use a filtered or instrumented run as a baseline. Save the current report before rerunning because this command replaces it.

```powershell
docker compose run --rm @mounts --volume sp-oss-corpus:/workspace/SharpProof/artifacts/oss-audit:ro --env SHARPPROOF_OSS_AUDIT_PARALLELISM=6 tooling oss-audit
if ($LASTEXITCODE -ne 0) { throw 'Inspect the audit and comparison before continuing' }
Get-Content artifacts/oss-audit-report/comparison.md
```

Use six workers here and let the audit run alone. A full run takes 14 to 17 minutes (861 s of audit at #729). While developing, use the sample and one framework instead (`handoff-tools/perf-audit.ps1`, about 4 minutes; see the #729 section). Eight workers alongside other builds caused a 10-second Actions Runner timeout. **Twelve workers are unsafe (measured 2026-12-20 on master `72dc99a0d`, run alone):** the audit took 746 s instead of 861 s, but total method time rose from 3,699 s to 5,645 s, methods over 5 s went from 5 to 18, and two methods lost their exact result to `AuditTimeout: 10s` (`ConvertToReferencedWorkflow` and `TemplateSchema.Load` in actions-runner `Sdk [net8.0]`); `CreatePlan` reached 9.4 s and `TryCreate` 9.6 s. Stay at six. Check `ConvertToReferencedWorkflow`, `ConvertToOnTrigger` and ABP `SolutionModuleAdder.AddAsync` across target frameworks if budget or timing changes. Do not raise the timeout or add host memory monitoring. For research, `-OssSource 'language-ext,elsa-core'` selects repositories and `-OssOneFramework` samples frameworks. Isolate the output from the full report.

### Tests and release checks

Run sequentially and check every exit code. Adjust the filters to the affected code. The project-level test command uses a private container workspace.

```powershell
docker compose run --rm @mounts tooling test -Target src/SharpProof.Frontend.Tests/SharpProof.Frontend.Tests.csproj -Configuration Release
docker compose run --rm @mounts tooling test -Target src/SharpProof.Worker.Tests/SharpProof.Worker.Tests.csproj -Configuration Release -TestFilter 'FullyQualifiedName~UnexpandedSourceCalleeTests|FullyQualifiedName~CallPreconditionClaimTests|FullyQualifiedName~InSourceCalleeTests|FullyQualifiedName~RefOutSourceCalleeTests|FullyQualifiedName~RootReferenceParameterTests|FullyQualifiedName~MetadataOutArgumentTests|FullyQualifiedName~OriginalArrayLengthNineHitFindsCompiledClrWitness|FullyQualifiedName~LocalFunction|FullyQualifiedName~Captured|FullyQualifiedName~AnonymousFunction'
docker compose run --rm @mounts tooling test -Target tests/SharpProof.Gates.Tests/SharpProof.Gates.Tests.csproj -Configuration Release -TestFilter 'FullyQualifiedName~SnapshotUpdateReproducesTheReviewedCanonicalSnapshot|FullyQualifiedName~AnalyzerMatchesCanonicalCorpusAndReplayModes|FullyQualifiedName~CorpusUpdateCommandReproducesTheReviewedSnapshot|FullyQualifiedName~BlockerCensusTests'
```

#690 initially broke array witness replay and changed the canonical diagnostic for `OSS0237`. Preserve array identity and the advisory boundary. Check the tests above before proposing snapshot changes. If coverage rounds to 100.00% but fails, compare the covered and total line counts. The CI `coverage-lines-*` artifacts contain per-lane `lines.tsv` files. Union their hits by source file and line to find the gap.

### Snapshot and PR

Commit the implementation and tests locally before measuring. Only after a full no-loss comparison, run the snapshot update once for that code commit. Add the measured deltas to `docs/analyzer-audit.md` before “Seventh pass (50 repositories)”, update `SEMANTICS.md`, then update the backlog note. Mark `source-calls` as `in-progress` while investigating and return it to `open` at the end if gaps remain. Render and check the generated page. Check each exit code.

```powershell
docker compose run --rm @mounts tooling dev -lc 'cd /workspace/SharpProof && pwsh -NoProfile -File eng/scripts/Update-OssAuditStatus.ps1 -Commit "$(git rev-parse --short=9 HEAD)"'
docker compose run --rm @mounts tooling dev -lc 'cd /workspace/SharpProof && pwsh -NoProfile -File eng/scripts/Update-OssAuditStatus.ps1 -Render && pwsh -NoProfile -File eng/scripts/Update-OssAuditStatus.ps1 -Check'
docker compose run --rm @mounts tooling layout
docker compose run --rm @mounts tooling format-check
docker compose -f compose.yaml -f eng/ci/compose.prebuilt-lint.yaml run --rm @mounts lint dev -lc 'cd /workspace/SharpProof && cspell lint --config cspell.json --no-progress --no-cache'
git diff --check
git status -sb
git diff --exit-code HEAD -- src tests/SharpProof.Gates tests/SharpProof.Gates.Tests
```

The prebuilt lint command assumes the original machine's lint image. Use `docker compose run --rm @mounts tooling lint` for the standard lint task. Before committing, verify the current branch and the exact list of staged paths.

```powershell
git add -- SEMANTICS.md docs/analyzer-audit.md docs/audit-status.md tests/oss-corpus/audit-backlog.json tests/oss-corpus/audit-status.json
git diff --cached --check
git diff --cached --stat
```

After reviewing, commit the documentation, confirm a clean tree and unchanged master, then push the new implementation branch with `git push -u origin HEAD`. Make the ready PR against `master` with the audit counts, limitations and tests. Enable squash auto-merge and monitor CI plus CodeQL. If auto-merge stalls, confirm all checks passed and the PR is clean, then use `gh pr merge <number> --squash --match-head-commit <verified-full-PR-head>`. Fetch master and run `git diff --exit-code <verified-full-PR-head> origin/master --stat` before reusing that report. Fast-forward the clean main checkout with `git merge --ff-only origin/master`. If the trees match, archive the former baseline, copy the complete report to `artifacts/oss-audit-baseline/` and compare the file hashes before any rerun. If trees differ, inspect the changes and establish a new verified baseline. Update these notes on `handoff` separately.

## Five bugs from the hunt, #798, 2026-12-24

#798 merged (d2a1b6f55): BUG-4 to BUG-8 except boxing, including two false proofs (pattern, catch and foreach variables
counted as new objects; captured variables copied for ref, out and struct receivers). Full audit against the baseline:
0 exact lost or gained. BUGS.md stays local.

#799 merged (013fa5ae1): the owner decided that a box the compiler drops in Release no longer counts as an allocation
(ZeroAllocations is Unknown for it, not Refuted). Its package test case 2 needs a loop body whose boxes are kept. The
box change was part of the branch when #798's full audit ran (14:38), before it was split out.

## Callee translation reuse, started 2026-12-24

The owner asked for it. Measured on the 8-repository sample: 92 of 559 processor seconds translate a callee again, so
reuse saves at most 16%. Draft PR #800 (codex/callee-replay, D:\w\sp-reuse3), auto-merge off until a timing shows a
gain: a per-session cache, keyed on what the call sets on the callee's frame, that copies the translation with new
variables, sites and runtime types and charges the same budget. A translation that evaluated anything is not kept. A
temporary compare mode translated again on every reuse in a full audit: 8,289,305 expansions had a key, 1,841,809
copies were compared and 0 differed; the mode is removed. A clean full audit of 004394e48 matched the baseline in all
rows, labels included. 6a365cfdf (tests, one unreachable branch removed) passed CI; 02a928839 merges master with #799.
Still to do: a timing, and a full audit of the merged head against one of master.

## Speed-ups asked for on 2026-12-24

The owner asked for three: let an audit that is not being timed share the machine with one test run (done, local
scripts only), add -Fast to filtered test runs and fix the compose loop service (codex/loop-speed, being timed), and
rebalance the slow CI lanes (#801, auto-merge on; an 18-25 s shorter run is simulated, not measured, so compare a real
run's lane times with a median of 461 s). Bazel was assessed and rejected: compiling is 6-7% of local job time.
