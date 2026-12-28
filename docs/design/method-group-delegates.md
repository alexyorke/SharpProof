# Method-group delegate conversions

**Status:** the static source increment is implemented on master (`IsStaticSourceMethodGroupConversion`) and measured on the full corpus (see the analyzer audit, G7). Instance, virtual, extension, generic and framework method groups remain refused.

The proposed next shape is [a method group bound to `this`](method-group-this-receiver.md).

## Existing boundary

The census label `MethodReference` describes an unsupported operation, not a count of interchangeable fixes. An explicit `new Action(receiver.M)` is already admitted in the narrow cases in `IsExplicitDelegateCreation`: an ordinary static method without type parameters or an instance method that is not virtual on a reference receiver. A bound instance delegate can carry an `IrDelegateCaptureSite` target edge when the source binding is certified. An implicit method-group conversion is not covered by that explicit-construction rule. Delegate invocation is a separate call and must retain the effects and possible exceptions of an unknown call unless its actual target is justified.

## Proposed first increment

The first increment admits a direct conversion of an ordinary **static** source method, generic or not, to a delegate without type parameters when neither type is nested in a generic type and the existing source-binding and type-initialization checks succeed. It models the compiler's possible reuse of a cached delegate without asserting that each conversion produces a fresh object or that two evaluations have equal identity. The model preserves a possible allocation and uses an unknown delegate reference. The method body does not run when the delegate is created. Invocation continues through the existing unknown-call path unless a separate proof establishes its target and effects.

The static method's type initializer and the compiler-generated cache are distinct. The binding check admits only initializers already classified as harmless or fresh-value initialization, and reports the latter's possible allocation. Tests execute emitted debug and release conversions and verify that the target body runs only when the delegate is invoked. Effectful or unclassified target initialization remains refused.

## Instance and other method groups

An instance conversion evaluates its receiver exactly once and in source order, may fail on a null receiver, and retains that receiver. For virtual methods, the binding must preserve runtime dispatch. A struct receiver may require boxing or copying; a reduced extension method can capture an argument. These cases need their own admission proof and must not be treated as static methods. Generic delegate types and generic containing types, dynamic binding, local functions, expression trees, and multicast construction remain refused until their respective binding and storage semantics are modeled.

For a certified reference receiver, any fresh delegate carrying a target must use the existing target-edge protocol: the allocation and its immediately following target store are one certified pair. If compiler optimization can erase a discarded conversion or reuse a value, the model must include those possibilities without incorrectly erasing receiver evaluation or exception behavior. Delegate equality, escape, invocation, and identity comparisons must not infer a target or freshness the creation site did not establish.

## Validation

- Inspect representative emitted IL for explicit and implicit static and instance conversions in the configurations the analyzer models, including discarded values and repeated evaluations.
- Add frontend admission and abstention tests for each supported and excluded shape.
- Add worker counterexamples for null receivers, receiver side effects, cached identity, target initialization, delegate escape, unknown invocation effects, and virtual dispatch. A no-throw or purity claim must fail when the counterexample can violate it.
- Measure the change on the same corpus dumps as the baseline, report newly exact and lost-exact entries separately, and inspect examples before expanding the admitted shape.

## Initial measurement

On the existing Polly dump, the same 8,300 method entries produced 3,111 exact entries in the baseline and 3,115 with this increment. Four target-framework entries for `CircuitBreaker`, which passes the static `EmptyCallback` method group, became exact; no previously exact entry was lost. The baseline included the pre-existing conditional-attribute experiment and the new run used the original validator. Both runs had zero audit compile errors. This is one repository, not a full-corpus measurement.

## Groups bound to a receiver

`M`, `this.M` and `value.M` lower as `new D(value.M)` does: a new delegate over the receiver on each evaluation. This covers an ordinary, non-generic method of the compilation that is not virtual, abstract or an override, in a class with no type parameters, converted to a delegate type that mentions none. A receiver other than `this` must be of a class with no type parameters in its chain. Running the delegate is an unknown call.

The receiver is evaluated once, at the conversion. A null receiver throws `ArgumentException` from the delegate constructor, not `NullReferenceException`, in Debug and Release builds. A build may discard an unused delegate together with that check, so the failure is certain only for a returned delegate; elsewhere the check is approximate, which cannot refute a claim.

## Dispatched methods

A virtual, abstract, override or interface method converts as above, explicit or not, whether it is declared in the compilation or not. The emitted code is `dup; ldvirtftn; newobj`, so a null receiver throws `NullReferenceException`. A method that only implements an interface implicitly, in the compilation or in another assembly, is still converted with `ldftn` and throws `ArgumentException`, although its metadata says virtual. An interface method read from an `IDynamicInterfaceCastable` object calls `GetInterfaceImplementation`, so it is an unknown call unless the compiler drops the whole conversion (a discard). A default interface method does not run the interface's static constructor at the conversion. `VirtualMethodGroupRuntimeTests` runs each of these.
