# Type-initializer effects

**Status:** design and measurement plan, not implemented. Owner: analyzer audit (took over from the other session on the owner's confirmation, per `tests/SharpProof.Gates/Corpus/coverage-gaps.md`).

## Problem

Two sole-blocker families in the audit's current pass:

- `UnsupportedOperationKind: call source class static [type-initializer]` (4,163) and `... instance [type-initializer]` (2,885): a call into a type whose static initializer the analyzer does not admit.
- `UnsupportedOperationKind: field source class static` (6,599): a static field read of a type whose initializer runs first.

## What the code already does

- `TypeInitialization.Classify` (`src/SharpProof.Frontend/TypeInitialization.cs`) sorts a type's initializer into `None`, `FreshValues` or `Effectful`. `FreshValues` covers initializers that only construct fresh arrays, delegates, objects through admitted constructors, framework collections, `typeof` values, and constants, and that cannot throw except by running out of memory. `Effectful` is everything else.
- `TotalSourceCallSession.HasNoTypeInitialization` (lines 723-749) already admits a callee whose type is `None` or `FreshValues`, and it records allocation through `_allocatingInitialization`. So a call to a `FreshValues` type is not refused at the call site.
- `CSharpOperationSemantics.IsSupportedFieldRead` (`CSharpOperationSemantics.Fields.cs`, lines 216-222) admits a static read only when the containing type has no explicit static constructor. `IsStaticFieldReadAfterInitialization` covers the read of a type with an initializer, and it needs the caller to admit that initializer.

Consequence: a remaining `[type-initializer]` label means one of two things. Either the initializer classified as `Effectful`, or the work budget (`Spend()`) ran out. The label does not say which, and the census cannot tell them apart today.

## Why this matters before any code

The current label lumps together genuinely effectful initializers, which must stay refused, and initializers the classifier could not evaluate, which might be admissible with a better model. Only the second group is a fix. Changing classification without knowing the split risks admitting an effectful initializer, which would be unsound.

## Measurement plan (E5)

1. Add a census-only record of the `InitializationEffect` result and its first reason (the first disqualifying construct the classifier found) for every type a `[type-initializer]` label names. Record budget exhaustion separately.
2. Run the gate over the corpus and group the reasons. Expected groups: calls to framework APIs outside the admitted set; object construction through unadmitted constructors; reads of statics of effectful types; budget exhaustion.
3. Decide per group. A group is a fix only if its reason is a construct the initializer model already handles in principle but classifies as `Effectful` by mistake, or a budget artifact. A group that is genuinely effectful (I/O, a call that observes or mutates global state) stays refused and is reported as a scope limit.

## Candidate fixes (after E5)

- **Budget:** if most `[type-initializer]` rows are budget exhaustion, raise or restructure the budget. The budget is a documented analysis limit, so this needs a stated reason.
- **Admission gaps:** if the dominant reason is a framework call the initializer model could admit (with an explicit allow-list entry and a test), add it to `IsCallbackFreeCollectionCreation` or `FrameworkInitializerValue`.
- **Static reads:** `IsStaticFieldReadAfterInitialization` can admit a read once the initializer is admitted at the caller, so the field-read rows follow the same classification. No separate model is needed.

## Not proposed

- Modeling a type's initializer as code that runs at a chosen point in the program. The CLR runs it at a time the program does not control, and the existing model deliberately avoids choosing one. Any change must keep that.
- Admitting `Effectful` initializers on the grounds that their effects seem harmless. That is exactly the claim the classifier exists to refuse.

## Verification plan

- Unit tests in `src/SharpProof.Frontend.Tests` for each admitted reason, with a negative test for each refused reason (an I/O call and a mutating framework call stay `Effectful`).
- Census rerun and a gate rerun over the 50 dumps. Each change must trace to one E5 group.
