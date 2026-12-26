# Comparing SharpProof with other .NET verification tools

Different tools check different classes of defects at different costs. SharpProof focuses on build-time SMT proofs of C# contracts, effects, allocations, exceptions, capabilities, and bounded resource usage without leaving the standard `.csproj` build.

## Comparison matrix

| Capability | SharpProof | Nullable Reference Types (`NRT`) | Standard Roslyn Analyzers | `Dafny` | Legacy .NET Code Contracts | Fuzzing (`FsCheck` / `SharpFuzz`) |
| --- | --- | --- | --- | --- | --- | --- |
| Works directly on ordinary C# projects | Yes (`PackageReference`, plus safe VB.NET consumption of verified C# libraries) | Yes (compiler feature) | Yes (NuGet analyzer) | Separate language compiled to C# | Discontinued / legacy `.NET Framework` | Separate test harness |
| Automatic BCL guard recognition | Yes (`ArgumentNullException.ThrowIfNull`, `ArgumentOutOfRangeException.ThrowIf*`, `ArgumentException.ThrowIfNullOr*`, `ObjectDisposedException.ThrowIf`) | Null guards only (`NotNull`) | Limited / custom rules | Manual specification | Manual contracts | Runtime execution only |
| Arithmetic, range, and overflow proofs | SMT solver (`Z3`) | No | Heuristic only | Full deductive verification | Abstract interpretation | Random / coverage-guided sampling |
| Non-null and precondition checking | Exact SMT proof + call-site checks | Flow-sensitive warnings (unsound casts/suppression) | Syntactic / local rules | Full deductive verification | Abstract interpretation | Runtime execution only |
| Purity, allocation, capability, and exception contracts | Yes (static proofs) | No | Limited pattern rules | Specification-level | No | No |
| Concrete counterexamples on failure | Yes (replayable inputs) | No | No | Counterexample model (optional) | Limited | Yes (shrunk failing input) |
| Soundness on unsupported C# constructs | Reports explicit `Unknown` with reason; never claims `Proven` | Best-effort warnings | Best-effort warnings | Requires full specification | Best-effort / incomplete | Finds bugs only; cannot prove absence |
| Runtime overhead | Zero (static only; contracts elided) | Zero | Zero | Zero (verified extraction) | Optional IL rewriting | Test-time only |
| Incremental brownfield adoption | One project at a time, advisory mode, SARIF 2.1.0, baseline ratchet | File/project opt-in | Per-rule severity | New modules / rewrite | Whole-project rewriter | Per-target harness |

## When to combine them

SharpProof complements rather than replaces other tools:

- Keep **Nullable Reference Types** enabled for fast editor feedback across the entire codebase, and use SharpProof where you need mathematical guarantees on invariants, ranges, purity, allocations, or call preconditions.
- Keep **Roslyn Analyzers** for style, API usage, and framework patterns outside formal contracts.
- Keep **unit tests and fuzzing** at untrusted external boundaries, serialization edges, and asynchronous workflows outside the supported static subset. Contracts describe static obligations and do not replace runtime input validation.

## Real-world evidence and highlights

- **[23-claim showcase](showcase.md):** A single runnable file demonstrating loop invariants, purity, zero-allocation checks, call preconditions, and an overflow bug caught at build time with a concrete counterexample.
- **[500-repository OSS corpus](../tests/oss-corpus/README.md) and [audit status](audit-status.md):** SharpProof is developed against a pinned corpus of 500 Linux-buildable C# open-source repositories, tracking exact admission rates, abstention reasons, and verifier cost.
- **[Coverage and limits](coverage-and-limits.md):** Construct-by-construct breakdown of what SharpProof proves today and where it conservatively reports `Unknown`.
