# Lowering without whole-body retries

Status: prototype, off by default. `TotalLoweringContext.PerCallFallback` turns it on, and the audit gate sets it when
`SHARPPROOF_LOWERING_CORE=per-call`.

## Problem

`RoslynProgramLowering.LowerCandidate` lowers a body with every admission on. If the result is not exact, it lowers the
whole body again with admissions refused in callees (`CalleeExtension`), with a larger budget, or both. In an allocation
study of the audit, retries were most of the lowering's allocation.

A call can already fail alone: a callee is lowered into its own builder and context, and copied into its caller only if
it is exact. Three things still need the whole body to be lowered again:

1. A callee with `ref` or `out` arguments has no fallback, because its arguments are bound to its own frame before it is
   expanded.
2. The body and its callees share one budget. A callee that fails, or one that succeeds and is large, can leave a later
   part of the body without the work it needs.
3. An admission that expands a callee can change what the caller can then do with the call's result.

## Design

One lowering of the body.

- A callee with writable arguments is expanded before anything is emitted for the call. If it is not exact, the call is
  bound again as an unknown call, through the same eligibility rules the last retry uses
  (`RunsUnexpandedAfterFailure`). No new IR shape is emitted: order, faults, writes, aliases, preconditions and type
  initialization are those of the existing unknown call.
- The body and its callees draw on separate pools, each eight times the ordinary budget, so a callee cannot starve the
  body. Work a failed callee spent is returned to its pool. A cap on all work, returned or not, bounds the time.
- Callees may copy at most three quarters of the instruction limit into a program.
- A callee stops at its first abstention, since it is discarded whole.

## Not handled

- Item 3 above. Such a body stays inexact where a retry made it exact.
- A callee under a caller's catch filter shares the caller's builder, so it cannot be discarded. It would need the
  builder to roll back.
- A mutating struct member has no unknown-call form that writes its receiver back.
- The same failing callee is lowered again at each call site.

## Where the old code would go

If the prototype replaced the ladder, `CalleeExtension`, the ladder in `LowerCandidate`, the refused and bound masks of
`TotalSourceCallSession` and the admission checks in the expression lowerers would be removed. Eligibility rules,
budgets and the unknown call stay.
