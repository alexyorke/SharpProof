# Editor feedback and debugging

SharpProof's portable analyzer provides editor diagnostics when the editor's Roslyn host meets the [support boundary](preview-support.md). Native verification runs at build time, not on every keystroke. Automated Roslyn workspace tests cover code-fix behavior; this is not certification of every IDE/version or extension combination.

Interactive Visual Studio, VS Code with the Microsoft C# extension, and Rider sessions
are not qualified; a command-line SDK does not qualify an IDE.

## Safe fixes

The packaged SP0024 code fix can correct the type argument of `Contract.Result<T>()` to the enclosing method's return type inside an `Ensures` clause, when it can identify the actual SharpProof contract API. A companion SP0024 code fix can also move a misplaced contract clause into the contiguous method prologue when it does not reference locals declared after the prologue. A call-site code fix on `SP0027` and `SP0051` (**Propagate callee precondition as Contract.Requires**) propagates closed parameter preconditions (`[NonNull]`, `[Positive]`, `[InRange]`) from a called method to the caller's contract prologue. Two additional refactorings help author and adopt contracts: **Add SharpProof contract prologue** scaffolds a starter prologue on a method, and **Mirror runtime guard as Contract.Requires** mirrors `ArgumentNullException.ThrowIfNull`, `ArgumentOutOfRangeException.ThrowIfNegative`, `ThrowIfNegativeOrZero`, `ThrowIfZero`, `ThrowIfLessThan`, `ThrowIfLessThanOrEqual`, `ThrowIfGreaterThan`, `ThrowIfGreaterThanOrEqual`, `ThrowIfEqual`, `ThrowIfNotEqual`, `ArgumentException.ThrowIfNullOrEmpty`, `ObjectDisposedException.ThrowIf`, or simple `if (...) throw ...` parameter guards into `Contract.Requires(...)` while preserving the runtime guard. Preview the diff and rebuild. None of these actions establish a postcondition's truth, add assumptions, or weaken predicates.

The code-fix assembly is a design-time payload so command-line compilation does not acquire Roslyn Workspaces dependencies. If an editor offers no fix, check the actual diagnostic and editor compiler-host compatibility. A supported command-line SDK alone does not establish the editor's Roslyn version.

The optional matching `SharpProof.CodeFixes` package also supplies the informational
SPED0001 suggestion, **Generate SharpProof contract companion**. It exposes the action
through diagnostic UI as well as the existing refactoring. Reference the package with
`PrivateAssets="all"`; removing it removes this optional suggestion. Generation and
missing-member repair have no Fix All, retain throwing placeholders, and decline
ambiguous/incompatible or source-generated edits. They do not infer valid contracts.
The diagnostic suggestion also declines cross-file partial types; the existing
explicit refactoring can handle compatible cross-file partials. Missing a suggestion
on an ineligible shape is different from an eligible action failing to load.

## Attach to managed processes

[Build the solution](development-workflows.md) and attach your managed debugger to the relevant worker, host or compiler process.

Worker processes can be short-lived. Start with a reproducible focused test and a breakpoint in the owning managed stage. Analyzer code runs in the compiler/analysis host, collector code during final compilation, build tasks in Core MSBuild, and native verification in the out-of-process host/worker. Do not attach to an unrelated build or change proof budgets simply to hide a failure.

For consumer package debugging, use available Source Link/portable symbols and the exact package source revision. Inspect the package/symbol identity when a breakpoint does not bind. Local binlogs can help diagnose evaluated configuration, but review them for private properties and credentials before sharing; see [support](support.md).
