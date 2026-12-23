# Lowering without the retry ladder

Status: prototype, off by default. `TotalLoweringContext.PerCallFallback` turns it on, and the audit gate sets it when
`SHARPPROOF_LOWERING_CORE=per-call`.

## Problem

`RoslynProgramLowering.LowerCandidate` lowers a body with every admission on. If the result is not exact, it lowers the
whole body again with admissions refused in callees (`CalleeExtension`), with a larger budget, or both. In an allocation
study of the audit, retries were most of the lowering's allocation.

A call can already fail alone: a callee is lowered into its own builder and context, and copied into its caller only if
it is exact. What kept the whole body being lowered again:

1. A callee with `ref` or `out` arguments had no fallback, because its arguments were bound to its own frame before it
   was expanded.
2. The body and its callees shared one budget, so one callee could leave the rest of the body without work.
3. An admission that expands a callee can change what the caller can then do with the call's result.

## Design

- A call is expanded before anything is emitted for it. If it cannot be bound, is not exact or does not fit, it is
  bound again as an unknown call through the existing eligibility rules (`RunsUnexpandedAfterFailure`). No new IR shape
  is emitted: order, faults, writes, aliases, preconditions and type initialization are those of the existing unknown
  call.
- The body and its callees draw on separate pools of 32,768 steps each, eight times the ordinary budget: the size a
  retry has today. Work a discarded callee spent is returned to its pool. All callee work, returned or not, is capped at
  four times that, which bounds the time.
- The 4,096-instruction limit and the region budget are unchanged. The body keeps a quarter of the instruction limit,
  plus six instructions per call, for itself.
- A callee stops at its first abstention, since it is discarded whole.
- A call that finds no work to expand and cannot run unexpanded ends the lowering as incomplete.

One second pass remains, for item 3 and for a copy that outgrows its estimate. If the first pass overflows, or is
inexact after expanding a callee, the body is lowered once more with no expansion that can be refused, and with a
quarter of the instruction limit for copies. An estimate by callee size is not enough: copied into a `try`, a callee
grows by the caller's dispatch at each throw, to about twice its size in the measured case.

## Not handled

- A callee under a caller's catch filter shares the caller's builder, so a trial decides and the callee is then lowered
  again into that builder.
- A mutating struct member has no unknown-call form that writes its receiver back.
- The same failing callee is lowered again at each call site.

## Where the old code would go

Replacing the ladder removes the ladder in `LowerCandidate`, the recovery allowance of `TotalSourceCallSession`, and the
refused and bound masks as far as no admission needs them once there is one pass and one fallback. Eligibility rules,
budgets and the unknown call stay.
