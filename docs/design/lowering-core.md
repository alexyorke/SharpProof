# Lowering with a per-call fallback

## Problem

`RoslynProgramLowering.LowerCandidate` used to lower a body with every admission on. If the result was not exact, it lowered the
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
- The body and its callees draw on separate pools of 32,768 steps each, eight times the ordinary budget: the size the
  largest retry had. Work a discarded callee spent is returned to its pool. All callee work, returned or not, is capped at
  four times that, which bounds the time.
- The 4,096-instruction limit and the region budget are unchanged. The body keeps a quarter of the instruction limit,
  plus six instructions per call, for itself.
- A callee stops at its first abstention, since it is discarded whole.
- A call that finds no work to expand and cannot run unexpanded ends the lowering as incomplete.

One second pass remains, for item 3 and for a copy that outgrows its estimate. If the first pass overflows, or is
inexact after expanding a callee, the body is lowered once more with no expansion that can be refused, and with a
quarter of the instruction limit for copies. An estimate by callee size is not enough: copied into a `try`, a callee
grows by the caller's dispatch at each throw, to about twice its size in the measured case.

A body that overflowed and is still not exact gets a third pass. It refuses only by-value and writable-reference calls,
so calls with `in` arguments or ref-like inputs, value-task callees and local functions are expanded, and it copies no
callee that can run unexpanded. The full audit needed it for two methods: one whose own instructions left less room than
a quarter of the limit, and one that was not exact with every expansion refused.

## Reusing a translation

A callee that succeeds is often called again. Its translation is kept for the lowering session and copied for a later
call that would translate it the same way: the same method, the same choices on its frame and the same binding types.
The copy gets its own variables, sites and allocation runtime types, made in the order the
translation made them, so it is what lowering the callee again would have produced. It charges the same work, and a
call that might run out on the way lowers the callee instead.

A translation is not kept when a later one could differ: it ran out of work, filled a cache of the session, was refused
because of which methods were running, made a fresh identity, an impure call or a string evaluation, or carries state of its caller
(captures, forgotten cells or preconditions).

## Not handled

- A callee under a caller's catch filter shares the caller's builder, so a trial decides and the callee is then lowered
  again into that builder.
- A mutating struct member has no unknown-call form that writes its receiver back.
- The same failing callee is lowered again at each call site.

## What was removed

The ladder in `LowerCandidate`, the recovery allowance of `TotalSourceCallSession`, and the refused and bound masks
(`CalleeExtension`). Eligibility rules, budgets and the unknown call stay.

One guarantee went with the ladder: a newer admission could not make a body stop being exact, because the body was
lowered again without it. Now a callee that has no unknown-call form and needs more work than is left ends the
lowering. The audit comparison is the check on this.
