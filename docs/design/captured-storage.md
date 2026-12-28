# Captured storage for delegates

**Status:** design note. Parts have since been applied to anonymous functions, in [captured-storage admission](anonymous-function-delegates.md#captured-storage-admission); lambdas that change captured variables are not admitted yet. No implementation is proposed in this note. It sets the invariants and the regression cases that any lambda or method-group admission must satisfy first. [Anonymous-function delegates](anonymous-function-delegates.md) and [method-group delegates](method-group-delegates.md) each cover one shape. This note covers what they share.

## What exists on master

- `AnonymousFunctionCreation` admits a capture only when no anonymous or local function can mutate it. Anything else is refused.
- `RootParameterClosurePlan` certifies one restricted, immediately returned delegate with one root frame and bounded captures.
- `IrClosureFrameSite` and `IrDelegateCaptureSite` record a frame's initialized slots and a delegate's retained target, for resource accounting.

These cover a narrow set of delegate shapes. The `AnonymousFunction` census label includes refusals outside them.

## Invariants

1. **Shared storage.** A captured variable is the same storage for the owner and the closure. After `Action a = () => x++; a();`, the owner's next read of `x` must see the increment. Treating a capture as a copy taken at conversion is unsound.
2. **Invocation runs the body.** Conversion does not run the lambda or the method-group target. Invocation of the resulting delegate is an unknown call unless its target, captures, exceptions and effects are all justified.
3. **Escape.** A delegate can be passed to an unknown call, which may invoke it before returning or keep it for later. After any such call, every captured value and every heap location the call could change is unknown to the owner.
4. **Frame placement.** A closure frame is allocated at the compiler's scope entry, including on paths that never create the delegate. Loop iterations and nested scopes can allocate distinct frames. A frame certificate records actual placement, slots, initialization order and target edges. It cannot be reused for a broader body because the capture names match.
5. **Reachability.** Capturing `this`, a nested function, a compiler-generated cache, or several delegates on one frame changes what an object keeps alive. Resource accounting must count all of them.

## Cases that must stay refused until modeled

- **Reflection on a delegate target.** A callback can change a delegate's target or its captured fields through reflection, so a claim about those fields after an unknown call cannot rest on the value read before it. PR #553 added a regression test for this, and its closing comment records false proofs for some method-group shapes. That PR is closed and not on master, so treat its code as reference only.
- **Mutable captures in a shared frame.** The lambda draft's second increment is the first to admit these, and only for a frame whose allocation placement and aliases are known. The first increment admits read-only captures.
- **Non-static local functions.** Their captures can be missing from the lambda's data-flow capture set, so they are refused.
- **`ref` aliases and mutable struct receivers.** A by-reference capture or a struct receiver can alias storage the analysis does not track.
- **Async invocation and ref-like captures.** Each needs its own semantics. An `async` owner is admitted only where it never reads the captured reference once the delegate exists. Expression trees follow the delegate capture rules (the owner's decision): a tree holds its captured storage as a delegate's target does.
- **Copied strings.** A string can change through unsafe code or reflection even though it is a reference. The [string-state rule](string-observation-effects.md) declines a callable that observes a string after an opaque call that may write memory.

## Ordering

Captured storage should land before any lambda or method-group admission that reads a captured value after an unknown call. The order is:

1. Represent each captured variable as shared frame storage, with reads and writes from both the owner and the closure going through it. Refuse any frame whose placement is not known.
2. Invalidate that storage across unknown calls that may invoke or retain the delegate.
3. Admit method-group conversions and lambda shapes one at a time on top of step 2, one PR per shape.

## Required validation for each step

- Frontend tests for the owner write before and after conversion, a write inside the lambda, two delegates sharing one capture, nested and loop scopes, and an escaped delegate.
- Worker counterexamples for an unknown call that invokes the delegate, one that retains it, and one that mutates the target through reflection. A purity or value claim must fail on those.
- A corpus comparison against master, reporting newly exact and lost-exact entries separately, with each changed classification inspected before the next shape is admitted.

## Decisions

These answer the questions this note raised. They were chosen by the project owner on the recommended option.

- **Frame representation: one certificate per delegate shape.** A single frame covering the owner's whole scope would make every delegate in that scope depend on one proof, so a change for one shape could invalidate the others. Each lambda or method-group shape gets its own certificate, which also matches the one-PR-per-shape ordering above.
- **Invalidation after an unknown call: forget every captured value.** Any unknown call that may invoke or retain a delegate clears all captured values from the owner's view, not only those the callee could reach. This is simple and clearly sound. Its cost is lost exactness in call-heavy methods. That cost is to be measured on a corpus replay, and a narrower reachability rule is considered only if the measured loss is large. The solver-work gate and the 4096 lowering limit both apply.
- **`delegate.Target` reads: no separate rule.** A reflection read or write of a delegate's target is treated as an ordinary unknown call, so the general invalidation above covers it.
- **Step 1: the owner's variable is the shared cell.** A captured local or parameter keeps its one IR variable. No frame object is added to the IR. The owner reads and writes that variable, a delegate reaches it only when an unknown call invokes it, and every captured scalar variable is forgotten after an instruction that may write. Captured references read after a delegate can be reached are forgotten the same way; the [admission rules](anonymous-function-delegates.md#captured-storage-admission) list the values that are not, whose delegates stay refused there. `CapturedStorageTests` and `CapturedStorageLoweringTests` hold the validation listed above. The next admission is a lambda that changes scalar captures.
