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

### Primary-constructor captures in class members

A lambda in an instance member can refer to a parameter of that class's primary constructor. A compiler probe reports this as a captured constructor parameter rather than the member's `this`; the current owner check therefore refuses it. The [C# class specification](https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/language-specification/classes) says a primary-constructor parameter referenced by an instance member is captured in the enclosing instance's state. Treat this case as a receiver capture, not as a new local or as an immutable copy of the parameter.

Admit it only when the captured symbol is an ordinary, non-ref-like parameter of the primary constructor declared on the same class as the non-static owning member, and the lambda itself is not static. Retain the existing constructor receiver-escape restriction, nested/local-function checks, and checks for any other captured locals or parameters. A record's synthesized property and an explicit receiver capture already follow the receiver path; malformed or foreign constructor parameters and struct cases remain unsupported. The lambda body is still deferred. Calls of the resulting delegate remain unknown, including their writes, exceptions, and retention; no fact about the stored parameter's value is introduced. A lambda that also captures member-local storage still uses the existing frame-allocation accounting and mutable-local checks.

For this new admission, a source delegate must come from a C# delegate declaration. A metadata delegate must be sealed, have readable metadata, no type initializer, one managed runtime-provided `Invoke`, and one managed runtime-provided instance constructor with the standard delegate constructor signature. Roslyn's symbols can omit nonconforming delegate members, so inspect the original definition's metadata instead of assuming the constructor and initializer are harmless. Refuse malformed or unreadable metadata. The existing lambda cases are unchanged by this guard.

Test the compiler's capture symbols and emitted debug/release behavior, receiver and mixed-local captures, mutation and escaped invocation counterexamples, and allocation claims. A `nameof` reference does not capture the parameter or establish a definite delegate allocation. Compare the same corpus project inputs before and after, and retain any unrelated refusals.

## Validation

- Test owner writes before and after conversion, lambda writes, multiple delegates sharing a capture, nested and loop scopes, escaped delegates, and unknown calls that invoke or retain them.
- Include proof counterexamples for no-throw, purity, value assertions, and resource ownership; verify that allocation and target-edge certificates reject missing or reordered stores.
- Compare emitted compiler behavior for closure placement and caching against the proposed scope, including optimized and unoptimized output.
- Run a controlled corpus comparison and inspect changed classifications. Keep one implementation change per delegate shape so each soundness boundary can be reviewed independently.

## Initial measurement

An isolated run on the existing Jellyfin and RestSharp dumps classified the same 9,236 method entries as the baseline; both had 3,333 exact entries and no audit compile errors. One RestSharp entry, `GenerateMethod`, lost its `AnonymousFunction` blocker but remained inexact on a separate string call. Its lambda invokes the static local `GetPropertyName`. No entry changed exactness. The baseline included the pre-existing conditional-attribute experiment, while the new run used the original validator. This is a two-repository sample, not a full-corpus measurement.

For the primary-constructor increment, a strict matched replay of four Elsa projects retained all 578 method entries and gained four exact entries, from 227 to 231, with no losses or audit compilation errors. The gains are the sample endpoint and three target-framework entries for the AI tool registry. This is a selected-project sample, not a repository-wide estimate.

A subsequent replay of all 795 Elsa project entries retained 46,566 method entries and gained 100 exact entries, from 20,427 to 20,527, with no exact losses or changed keys. Both sides used the same extraction and had eight audit compilation errors, no missing references, and no failed builds; the compilation errors remain a limitation of this measurement. Another 177 entries changed their blocker labels without becoming exact.
