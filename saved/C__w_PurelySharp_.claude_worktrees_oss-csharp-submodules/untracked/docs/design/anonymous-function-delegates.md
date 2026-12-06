# Anonymous-function delegate conversions

**Status:** narrow static-local-function increment tested; broader implementation and full-corpus measurement pending.

## Existing boundary

The frontend already handles some anonymous-function conversions. `AnonymousFunctionCreation` distinguishes captures, models possible compiler caching and allocation, and refuses captured variables that an anonymous or local function can mutate. `RootParameterClosurePlan` separately certifies a restricted immediately returned delegate with one root frame and bounded captures. `IrClosureFrameSite` and `IrDelegateCaptureSite` certify a frame's initialized slots and the delegate's retained target for resource accounting. The `AnonymousFunction` census label therefore includes failures outside these existing cases; it is not evidence that every lambda needs the same change.

## Required invariant

The lambda body executes on invocation, not conversion. Every captured variable denotes shared storage, not a copy of its value at conversion. For example, after `Action a = () => x++; a();`, the caller's subsequent read of `x` must allow the increment. A delegate may escape to an unknown call, which may invoke it before returning and may retain it for later. Unknown calls must invalidate every reachable captured value and memory that invocation could change; `ref` aliases and writes through a mutable struct require the same care. Treating a captured local as an independent IR variable after such a call is unsound.

Closure frames are allocated at the compiler's scope entry, including paths that do not evaluate a lambda; loop iterations and nested scopes can allocate distinct frames. Capturing `this`, nested functions, compiler-generated caches, and multiple delegates sharing a frame affect object reachability and resource accounting. A frame certificate must describe the actual placement, slots, initialization order, update rules, and target edges; it cannot be reused for a broader body merely because the capture names match.

## Proposed increments

1. Use the sampled refusal sites to identify a narrow conversion shape not already admitted. Extend creation only where captures are provably read-only and the current unknown-call model remains sound. Preserve possible cached identity and allocation, frame placement, and receiver reachability.
2. For mutable captures, first represent each captured variable as shared frame storage and route both the owner's and the closure's reads and writes through that storage. Invalidate it across an unknown call that may invoke or retain the delegate. Admit only scopes for which allocation placement and all aliases are known; refuse the rest.
3. Treat direct invocation and body inlining as separate work. Bind a specific target only when identity, dispatch, captures, recursive calls, exceptions, and effects are all justified. Otherwise retain an unknown call. Expression trees, ref-like captures, unsupported local-function interactions, and unmodeled nested or loop frames remain refused until their semantics are represented; async invocation needs its own analysis.

The first increment allows a lambda to contain, call, or reference a `static` local function. C# forbids such a function from capturing the enclosing method's variables, so it does not add an untracked closure edge. Writes to a captured variable passed by reference are still detected at the lambda's call site and refused. Non-static local functions remain excluded because their captures can be absent from the lambda's data-flow capture set. The static local function's body does not run at conversion; invocation of the resulting delegate remains an unknown call.

## Validation

- Test owner writes before and after conversion, lambda writes, multiple delegates sharing a capture, nested and loop scopes, escaped delegates, and unknown calls that invoke or retain them.
- Include proof counterexamples for no-throw, purity, value assertions, and resource ownership; verify that allocation and target-edge certificates reject missing or reordered stores.
- Compare emitted compiler behavior for closure placement and caching against the proposed scope, including optimized and unoptimized output.
- Run a controlled corpus comparison and inspect changed classifications. Keep one implementation change per delegate shape so each soundness boundary can be reviewed independently.

## Initial measurement

An isolated run on the existing Jellyfin and RestSharp dumps classified the same 9,236 method entries as the baseline; both had 3,333 exact entries and no audit compile errors. One RestSharp entry, `GenerateMethod`, lost its `AnonymousFunction` blocker but remained inexact on a separate string call. Its lambda invokes the static local `GetPropertyName`. No entry changed exactness. The baseline included the pre-existing conditional-attribute experiment, while the new run used the original validator. This is a two-repository sample, not a full-corpus measurement.
