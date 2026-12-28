# Contributing

See [build and test instructions](docs/development-workflows.md) for SDK prerequisites and commands.

## Start a change

Check the branch, HEAD, upstream, worktrees, and dirty state. Preserve unrelated edits. Work on a branch from the intended base; fetch before merging or rebasing.

For a bug, reproduce the failure or trace the incorrect behavior before editing. Add a focused regression that exercises the actual failing boundary. A passing test must establish the required behavior, not merely mirror the implementation.

## Find the first useful check

| Change | Start here | First useful check |
| --- | --- | --- |
| Portable diagnostic | `SharpProof.Analyzer`, analyzer tests | Focused analyzer regression and diagnostic help link |
| Contract API/docs | `SharpProof.Attributes`, Attributes tests | Public API/XML checks and documentation snippets |
| Language semantics | Collector, frontend, verifier and replay boundaries | A compiler-backed regression covering affected stages |
| Package/MSBuild integration | `SharpProof.Package`, `SharpProof.Verifier`, package tests | Package-backed external consumer reproducing the issue |
| Protocol/cache/publication | Worker protocol and validator tests | Matching-evidence, malformed-input and compatibility regressions |
| Guides/templates | `docs`, `src/SharpProof.Templates` | Documentation checks, snippet tests and exact-feed template smoke check |

Run the smallest test that covers your change, then run the relevant test project. The [architecture guide](docs/architecture.md) maps the pipeline. Describe what you tested and any prerequisites you could not satisfy in the pull request.
