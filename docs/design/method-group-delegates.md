# Method-group delegate conversions

**Status:** narrow static and non-virtual instance method-group implementations tested; full-corpus measurement pending.

## Existing boundary

The census label `MethodReference` describes an unsupported operation, not a count of interchangeable fixes. An explicit `new Action(receiver.M)` is already admitted in the narrow cases in `IsExplicitDelegateCreation`: an ordinary static method without type parameters or an instance method that is not virtual on a reference receiver. A bound instance delegate can carry an `IrDelegateCaptureSite` target edge when the source binding is certified. An implicit method-group conversion is not covered by that explicit-construction rule. Delegate invocation is a separate call and must retain the effects and possible exceptions of an unknown call unless its actual target is justified.

## Proposed first increment

The first increment admits a direct conversion of an ordinary **static** source method without type parameters to a delegate without type parameters when neither type is nested in a generic type and the existing source-binding and type-initialization checks succeed. It models the compiler's possible reuse of a cached delegate without asserting that each conversion produces a fresh object or that two evaluations have equal identity. The model preserves a possible allocation and uses an unknown delegate reference. The method body does not run when the delegate is created. Invocation continues through the existing unknown-call path unless a separate proof establishes its target and effects.

The static method's type initializer and the compiler-generated cache are distinct. The binding check admits only initializers already classified as harmless or fresh-value initialization, and reports the latter's possible allocation. Tests execute emitted debug and release conversions and verify that the target body runs only when the delegate is invoked. Effectful or unclassified target initialization remains refused.

### Closed generic delegate types

Extend the static conversion to a closed constructed delegate type, including a delegate nested in a closed generic type. The conversion has already been bound by the compiler; it still creates or reuses a delegate without executing the target body, and invocation remains opaque. Its result remains an unknown reference with a possible allocation, so no equality, freshness, target, or non-null fact depends on the compiler's cache being shared between generic instantiations. Inspect the delegate's original definition with the existing source or metadata construction check, and retain the source target and target-initialization checks. Constructed type arguments do not justify executing their initializers or the target body at conversion. Reject type parameters and unbound generic types anywhere in the delegate type, including nested type arguments and containing types. Generic target methods and target containers remain outside this increment.

For source delegates, the type must come from a delegate declaration. For metadata delegates, the bound metadata must be readable, describe a sealed delegate with one managed runtime-provided `Invoke`, contain no type initializer, and specify a single public managed runtime-provided constructor with the standard instance delegate signature and without synchronization or native invocation flags. Roslyn's delegate symbols can hide nonconforming members, so the symbol list alone is insufficient for this check. [ECMA-335 II.14.6](https://www.ecma-international.org/wp-content/uploads/ECMA-335_6th_edition_june_2012.pdf#page=198) describes the members of a conforming delegate. A runtime probe did not observe the synthetic initializer running at construction on the tested runtime; rejecting it is a conservative boundary, not a claim that it ran there.

## Instance and other method groups

An instance conversion evaluates its receiver exactly once and in source order, may fail on a null receiver, and retains that receiver. For virtual methods, the binding must preserve runtime dispatch. A struct receiver may require boxing or copying; a reduced extension method can capture an argument. These cases need their own admission proof and must not be treated as static methods. In particular, Roslyn's flow graph can represent a bound extension group as a static method reference with no instance, so this increment rejects extension methods on both paths. Generic or open targets, dynamic binding, local functions, expression trees, and multicast construction remain refused until their respective binding and storage semantics are modeled.

### Non-virtual reference-receiver increment

For an implicit conversion to a delegate, the implementation admits an ordinary, non-virtual, non-generic source method on a non-generic class with a reference-type receiver only when the existing delegate-binding and type-initialization checks succeed. It excludes extension methods, virtual dispatch, struct receivers, generic target methods, and generic target containers. The delegate type itself may be a closed generic type: the compiler has already resolved the conversion, and this increment does not inspect or call the delegate's target. Delegate-type metadata is checked separately; an initializer cannot be treated as harmless merely because the target is trusted.

Evaluate the receiver exactly once. A directly returned conversion takes the same null-receiver exception path as an explicit bound instance delegate. For other contexts, retain both null-check and erasure possibilities. Treat the result as an unknown reference and its creation as possibly allocating: do not claim it is fresh, cacheable, non-null, or bound to a particular target. Calling that unknown delegate retains the existing opaque-call effects and exceptions. No certified delegate-to-receiver edge is emitted, because this model has not established freshness. Effects from evaluating the receiver and from an admitted initializer remain visible.

Emitted-code tests for a non-virtual reference receiver observed an `ArgumentException` for an escaping null receiver in both debug and release, and observed that release erased the unused conversion's null check while still evaluating the receiver. Admission and worker tests also cover null receivers, receiver effects, invocation, generic delegate types, and excluded targets.

For a certified reference receiver, any fresh delegate carrying a target must use the existing target-edge protocol: the allocation and its immediately following target store are one certified pair. If compiler optimization can erase a discarded conversion or reuse a value, the model must include those possibilities without incorrectly erasing receiver evaluation or exception behavior. Delegate equality, escape, invocation, and identity comparisons must not infer a target or freshness the creation site did not establish.

## Validation

- Inspect representative emitted IL for explicit and implicit static and instance conversions in the configurations the analyzer models, including discarded values and repeated evaluations.
- Add frontend admission and abstention tests for each supported and excluded shape.
- Add worker counterexamples for null receivers, receiver side effects, cached identity, target initialization, delegate escape, unknown invocation effects, and virtual dispatch. A no-throw or purity claim must fail when the counterexample can violate it.
- Measure the change on the same corpus dumps as the baseline, report newly exact and lost-exact entries separately, and inspect examples before expanding the admitted shape.

## Initial measurement

On the existing Polly dump, the same 8,300 method entries produced 3,111 exact entries in the baseline and 3,115 with this increment. Four target-framework entries for `CircuitBreaker`, which passes the static `EmptyCallback` method group, became exact; no previously exact entry was lost. The baseline included the pre-existing conditional-attribute experiment and the new run used the original validator. Both runs had zero audit compile errors. This is one repository, not a full-corpus measurement.

With both increments and the later extension-method and metadata guards, the same Polly inputs produced 3,119 exact entries: eight gains and no losses relative to that baseline. The four additional entries are target-framework variants of `BuildPipelineComponent`. Both runs had zero audit compilation errors.

On the existing Jellyfin dump, a matched comparison with extension methods excluded on both sides found 13 new exact entries, from 2,582 to 2,595 of 6,160. No exact entry was lost, and both runs had zero audit compilation errors. The `MethodReference` label appeared on 79 entries before and 45 afterward. These are method entries, not a corpus-wide estimate.

With closed generic delegate types also admitted for static conversions, matched strict-validator Polly replays found 176 additional exact entries, from 3,119 to 3,295 of 8,300, with no exact losses or changed keys. Jellyfin gained three exact entries, from 2,595 to 2,598 of 6,160, again with no losses or changed keys. A separate replay of Garnet's storage core project targeting net10.0 retained 689 exact entries of 2,990, with no label or key changes. These comparisons used identical existing inputs on each side and had zero audit compilation errors. They compare this extension with the prior method-group implementation; they do not remove its previously recorded Garnet loss against master.
