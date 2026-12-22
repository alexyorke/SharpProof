# Type-initializer effects

**Status:** design and measurement record. The counts and code references date from the measurement; several initializer admissions have landed since; [SEMANTICS.md](../../SEMANTICS.md) and the [changelog](../../CHANGELOG.md) describe them. Owner: analyzer audit (took over from the other session on the owner's confirmation, per `tests/SharpProof.Gates/Corpus/coverage-gaps.md`).

## Problem

Two sole-blocker families in the audit's current pass:

- `UnsupportedOperationKind: call source class static [type-initializer]` (4,163) and `... instance [type-initializer]` (2,885): a refused call into a type with initializer syntax. The suffix alone does not identify the cause of the refusal.
- `UnsupportedOperationKind: field source class static` (6,599): a refused static field read; the label alone does not identify why it was refused.

## What the code already does

- `TypeInitialization.Classify` (`src/SharpProof.Frontend/TypeInitialization.cs`) sorts a type's initializer into `None`, `FreshValues` or `Effectful`. `FreshValues` covers initializers that only construct fresh arrays, delegates, objects through admitted constructors, framework collections, `typeof` values, and constants, and that cannot throw except by running out of memory. `Effectful` is everything else.
- `TotalSourceCallSession.HasNoTypeInitialization` (lines 723-749) already admits a callee whose type is `None` or `FreshValues`, and it records allocation through `_allocatingInitialization`. So a call to a `FreshValues` type is not refused at the call site.
- `CSharpOperationSemantics.IsSupportedFieldRead` (`CSharpOperationSemantics.Fields.cs`, lines 216-222) admits a static read only when the containing type has no explicit static constructor. `IsStaticFieldReadAfterInitialization` covers the read of a type with an initializer, and it needs the caller to admit that initializer.

The census adds `[type-initializer]` when `HasTypeInitializer` finds initializer syntax on the callee's type or on a type that encloses it, unless the callee is in the caller's own type, which the verifier does not check either; it does not observe the reason the source-call session declined the call. The enclosing walk matters for a member of an extension block, whose class owns the initializer, and for a nested type. A `None` or `FreshValues` initializer can therefore have this suffix when some other call restriction caused the refusal. The initializer classifier also returns `Effectful` for work exhaustion, so that result alone does not distinguish a real effect from an analysis limit. Both distinctions require instrumentation at the actual decision points.

## Why this matters before any code

The current label can include other call refusals as well as genuinely effectful initializers and initializers the classifier could not evaluate. Classifier limitations may be fixable; actual effects must stay refused. Changing classification without identifying the cause risks admitting an effectful initializer, which would be unsound.

## Measurement (E5)

A temporary probe recorded actual initializer-related rejections in the source-call session and associated them with census labels by the callee's original symbol. A separate classifier replay checked whether its depth or work limit was observed, and the source-call session recorded its own work limit. Associations are at method and symbol level, not individual call sites. One row can contain both a matched rejection and an unmatched call to the same callee.

The probe ran over all 50 baseline dumps: 2,572 project entries, 468,975 method entries, 216,649 exact, and 729 audit compilation errors. It had two timeouts, versus one in the baseline; the extra timing-dependent timeout is a limitation when comparing individual rows. The baseline included the uncommitted contract-validator experiment, while this probe used the original strict validator.

| Observation | Suffixed row with an invocation site | Static sole blocker | Instance sole blocker |
| --- | ---: | ---: | ---: |
| Method entries | 23,652 | 4,163 | 2,885 |
| Matched classifier refusal | 16,177 | 4,009 | 2,760 |
| No matched initializer rejection | 8,267 | 163 | 136 |
| Classifier limit observed | 8 | 5 | 0 |

The columns are method-entry counts, including target-framework entries. Sole blockers are counted after removing the probe suffix and deduplicating labels. The first two observations overlap on 800, 14, and 11 entries respectively; a limit observation does not prove the limit was the only reason for refusal. No source-call-session limit was observed among these rows. A classifier refusal means the classifier returned its conservative `Effectful` result without a limit observed on the replay; it does **not** prove that the initializer has an actual effect. The result also covers unsupported constructs.

A second full run recorded the first structural classifier failure in the replay. It found 23,887 entries with an initializer-suffixed label; 23,652 had a reported invocation site to which the probe could attach a result. The other 235 had no such site, for example an operator label, and are not classified in this split. Method keys and the 216,649 exact entries matched the previous probe; one method changed from a timeout to the work-budget label. The second run had one timeout and the first had two.

| First structural failure | Any observed invocation row | Static sole blocker | Instance sole blocker |
| --- | ---: | ---: | ---: |
| Invocation | 5,870 | 779 | 1,828 |
| Metadata type | 4,415 | 1,256 | 439 |
| Collection expression | 1,787 | 978 | 46 |
| Object creation | 983 | 275 | 43 |

These categories overlap when a method has several callees. They name the first failure in the structural classifier, not necessarily the reason its closed-evaluator fallback failed, and they do not establish an actual effect. A metadata-type failure can arise in a dependency of the callee's initializer. Counts cannot be added to obtain unique methods.

A Semantic Kernel sample traced a collection-expression refusal to a `HashSet<string>` initialized from string literals in `Verify`. A separate narrow proposal checks the bound framework construction, literal elements and capacity method before admitting that form; it does not admit arbitrary collection expressions. A strict-baseline comparison of the same 35,758 Semantic Kernel entries found 981 exact gains and two losses, with no audit compilation errors or changed keys. The losses were variants of `ToChatMessageContent`: an unsupported helper expansion consumes work needed for a later call. A prototype recovery change did not remove the losses. Another sample refused a `typeof(...).Namespace` property read, which needs its own framework and runtime proof.

## Remaining investigation

1. Inspect representative failures in each large group and the closed evaluator's own refusal. An invocation or property can run arbitrary code; a metadata type can have an unknown initializer; and construction can throw or mutate state. These remain scope limits without a specific proof.
2. Split collection expressions by their actual target, elements, spread operations, and builder calls. Some array expressions are already supported; a collection builder or spread can run arbitrary code and must not be admitted by a blanket rule.
3. A group is a fix only if its reason is a construct the initializer model already handles in principle but classifies as `Effectful` by mistake, or a demonstrated budget artifact. A genuinely effectful initializer (I/O, a call that observes or mutates global state) stays refused and is reported as a scope limit.

## Candidate fixes (after E5)

- **Budget:** the probe observed a classifier limit on eight suffixed entries, not most of them. Investigate those cases before proposing a budget change; a limit observation does not prove it was the sole cause.
- **Admission gaps:** if the dominant reason is a framework call the initializer model could admit (with an explicit allow-list entry and a test), add it to `IsCallbackFreeCollectionCreation` or `FrameworkInitializerValue`.
- **Static reads:** `IsStaticFieldReadAfterInitialization` can admit a read once the initializer is admitted at the caller, so the field-read rows follow the same classification. No separate model is needed.

## Not proposed

- Modeling a type's initializer as code that runs at a chosen point in the program. The CLR runs it at a time the program does not control, and the existing model deliberately avoids choosing one. Any change must keep that.
- Admitting `Effectful` initializers on the grounds that their effects seem harmless. That is exactly the claim the classifier exists to refuse.

## Verification plan

- Unit tests in `src/SharpProof.Frontend.Tests` for each admitted reason, with a negative test for each refused reason (an I/O call and a mutating framework call stay `Effectful`).
- Census rerun and a gate rerun over the 50 dumps. Each change must trace to one E5 group.
