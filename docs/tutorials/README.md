# Learn SharpProof

Start with a caller obligation, then progress to native proofs, branching, loops, state, and reviewed API boundaries. Each lesson includes a complete C# example and captured output from the current implementation.

## Learning path

| Lesson | You will learn |
| --- | --- |
| [1. Your first contract](01-first-contract.md) | Install one main package, deliberately inspect portable feedback, and use closed attributes |
| [2. Catch mistakes while compiling](02-diagnostics.md) | Trigger real diagnostics and configure their severity |
| [3. Prove four effect contracts](03-effects.md) | Restore full verification on the same package and distinguish feedback from proof |
| [4. Verify decision logic](04-branching.md) | Write postconditions for branches, multiple returns, and entry values |
| [5. Verify loops and mutable state](05-loops-and-state.md) | Use supported loop, array, and field reasoning |
| [6. Read failures and Unknown](06-outcomes.md) | Interpret structured evidence and a build that correctly fails |
| [7. Describe an interface contract](07-companion.md) | Bind a companion by compiler symbols |
| [8. Review a trusted boundary](08-trusted-boundary.md) | Declare external effects and understand the assumption policy |

Read [getting started](../getting-started.md) first if you need the package/version overview. [Public API](../public-api.md), [diagnostics](../diagnostic-examples.md), and [semantics](../../SEMANTICS.md) are the detailed references.

Use [configuration](../configuration.md) when adapting the lessons to a project: it documents feature selection, profiles, policies, report paths, specification packs, budgets, and caching.

Use a separate consumer project for each lesson and a NuGet feed with the preview packages. The example in lesson 6 deliberately fails a build. Inspect the reported claims for each example.
