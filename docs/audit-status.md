# Audit status

This snapshot records `tests/oss-corpus/audit-status.json` and `tests/oss-corpus/audit-backlog.json`. See [analyzer audit](analyzer-audit.md) for the measurement history.

## Completion

| Measure | Value |
| --- | ---: |
| Snapshot | 2026-12-21, code at `23936e593c8faa17d82b6a0ad818b7866f3bca7a` |
| Repositories | 100 |
| Methods that lower exactly | 615,135 of 854,932 (72.0%) |
| All entries that lower exactly | 1,452,217 of 1,980,015 (73.3%) |
| Methods that do not | 239,797 |
| Of those, blocked by one reason | 177,898 (74.2%) |
| Since 2026-12-21 (`eb74c9e013ed251eb68911309983504b645428da`), methods exact | +3,538 |
| Since 2026-12-21 (`eb74c9e013ed251eb68911309983504b645428da`), all entries exact | +4,087 |

| Entry kind | Entries | Exact | Share |
| --- | ---: | ---: | ---: |
| method | 854,932 | 615,135 | 72.0% |
| accessor | 682,421 | 648,742 | 95.1% |
| lambda | 193,109 | 70,675 | 36.6% |
| constructor | 133,684 | 33,340 | 24.9% |
| expression property | 97,213 | 77,192 | 79.4% |
| local function | 11,316 | 2,319 | 20.5% |
| operator | 4,418 | 2,845 | 64.4% |
| conversion | 2,175 | 1,520 | 69.9% |
| expression indexer | 458 | 440 | 96.1% |
| destructor | 246 | 0 | 0.0% |
| anonymous method | 43 | 9 | 20.9% |

## Remaining work

Methods blocked only by the item, most first. A method with several reasons is in no row, so the counts are a lower bound on what clearing an item gains.

| Item | Status | Methods | Share of methods that do not lower | Where it stands |
| --- | --- | ---: | ---: | --- |
| Static fields and type initializers (`static-state`) | design | 27,443 | 11.4% | docs/design/type-initializer-effects.md. A call into a source type whose initializer does real work lowers as an unknown call when the type declares a static constructor. A type with only static field initializers is refused, and with it the whole body: it may be initialized before the call, so admitting it needs the assumption that the initializer changes nothing the method relies on. Reading such a static is refused too. Framework values are admitted (#638, #641, #642, #644). |
| Lambdas and anonymous methods (`anonymous-functions`) | design | 14,019 | 5.8% | Needs the captured-storage design. Earlier attempts (#554) lost entries and had false proofs. |
| Method groups converted to delegates (`method-references`) | design | 6,535 | 2.7% | Same captured-storage design as lambdas. An earlier attempt (#553) had six false proofs. |
| Struct values: assignment, tuples, defaults and member reads (`struct-values`) | open | 6,219 | 2.6% | Defaults, omitted optional arguments and framework tuples of two through seven elements lower as unknown values. The retry for readonly methods and getters on unmodeled source structs recovered 1,415 methods in this group. A deconstruction of a framework tuple into locals and discards lowers as unknown values; one into a parameter, a field, a property, an element or through a `Deconstruct` method, mutating calls and writes inside a struct still need work. See docs/analyzer-audit.md. |
| Collection expressions and array creation (`collections-and-arrays`) | open | 4,215 | 1.8% | Array initializers and array collection expressions of class, interface, string and object elements lower in the verified body, but not as a call argument, in a callee or in the field initializers of a constructed class (docs/analyzer-audit.md). An empty `[]` of an array, `IEnumerable<T>`, `IReadOnlyCollection<T>` or `IReadOnlyList<T>` lowers as the cached empty array. What remains: a callee or a field initializer that holds an array initializer, a collection expression with elements or a spread, the empty `[]` of `ICollection<T>`, `IList<T>` or a class (`List<T>`), struct and type-parameter elements outside the verified body, multidimensional and jagged arrays. |
| Assignments, compound assignments and increments of storage the IR does not model (`assignments`) | open | 4,007 | 1.7% | Plain assignments to nullable and unmodeled struct fields of classes record a write and leave reads unknown. Compound assignments and increments on those fields still abstain. A branching value stored to a property or field of this, or of an object of a reference type, lowers after the branches, and so does `??=` on such a property or field. A compound assignment or increment of an integer or boolean property with accessors, of `this` or of an object of a reference type, lowers in the body being verified. A store to an `init` accessor of a compiler-implemented auto-property of a class lowers like a store to a plain one. A compound assignment of an integer, enum or boolean to a local or a parameter lowers when its value branches. A plain or compound assignment of a branching value to a `ref` or `out` parameter of the claimed method lowers when the root treats that parameter as writable. Labels name the store target. |
| Creating an instance of a source type (`new-source-types`) | open | 3,483 | 1.5% | A declared constructor of a source struct that the lowerer does not model runs as an unknown call. A source class is now the largest group of refused constructors (docs/analyzer-audit.md). A target-typed `new(arguments) { ... }` of a class lowers as the explicit form does. A declared constructor of a class with a base class from another project lowers as an unknown call, with its `in` arguments, including a struct passed by `in`. A plain constructor with an `in` struct parameter is still refused, as are arguments that are not places the lowerer admits for `in`. |
| Parameters and returns the contract binding refuses (`contract-targets`) | open | 3,304 | 1.4% | The census separates declarations without bodies from unsupported signatures. The largest remaining groups are pointer parameters (819), out parameters of a struct (483), array parameters (356) and returns (300) and ref returns (291); the creation of an async iterator and an async method returning the extensions package's ValueTask now lower. See docs/analyzer-audit.md. |
| Floating-point arithmetic and comparison (`floating-point`) | open | 3,143 | 1.3% | Needs a decision on how NaN, infinities and rounding are modeled. |
| Property and field reads of source classes (`class-members`) | open | 2,687 | 1.1% | Reads that did not lower and are not static state. Capture the refusing case before choosing a fix. |
| Calls to framework and package methods without a model (`framework-calls`) | open | 2,578 | 1.1% | Each API needs an effect or specification model; rank by count. Calls with an expanded `params` array, `ILogger.Log...` among them, lower now. |
| Event references and assignments (`events`) | open | 2,101 | 0.9% |  |
| Type, declaration, property and switch patterns (`patterns`) | open | 2,095 | 0.9% | Type and null tests joined by `and`, `or` and `not` over a reference input lower when none binds a variable (docs/analyzer-audit.md). A pattern over a nullable (`[null]`, `[not,null]`, `{ }` with or without a variable, a type or declaration test) lowers over the modeled nullables and over an opaque nullable struct, whose has-value fact is unknown. A property pattern over a reference (a class, an interface, a string or an array) lowers when each subpattern is a constant, `null`, a relational pattern or `and`, `or` and `not` of those: the type and null test, then each member read in order and the first failing subpattern ends the test. What remains: a nested property or declaration subpattern, a `var` subpattern, a member of a nullable or a struct, a declaration of a string or array from an object, a declaration under `not` of a string or array, a type pattern on a string, an array or a type parameter, and list and relational patterns outside scalars. |
| Conversions and defaults of a type parameter (`type-parameters`) | open | 1,785 | 0.7% |  |
| Locals and parameters of types the IR does not hold (`unmodeled-locals`) | open | 1,707 | 0.7% | Pointers, arrays, dynamic, ref locals and structs. |
| String operations the IR does not model (`strings`) | open | 1,550 | 0.6% | Compound assignment, indexers from the end, as and downcast tests, and literals the lowering refuses. |
| Downcasts, unboxing and conversions (`conversions`) | open | 1,487 | 0.6% | A `foreach` over a one-dimensional array of strings, classes or interfaces lowers: the compiler's cast of each enumerator element to the loop variable's type cannot fail for an array, so the element is an unknown value of the element type (docs/analyzer-audit.md). What remains: an explicit `(string)value` or `(T)value` from an `object`, conversions to a type parameter, an array or a delegate, a loop over a collection that is not an array, a loop variable of another type than the element type, and a multidimensional array. |
| Calls to source methods that did not expand (`source-calls`) | open | 1,448 | 0.6% | The verifier handles selected extension methods with by-value receivers, local functions with scalar captures, async local functions returned directly after plain statements, including value tasks from the extensions package, generated native imports, omitted null arrays outside the value domain and atomic framework calls on the root's own fields. Investigate ref-like arguments, dispatch and the local observers in Reactive. Preserve the initialization rule. |
| Spans and from-end indexers (`spans`) | open | 1,423 | 0.6% |  |
| Interpolated strings and string concatenation (`interpolated-strings`) | open | 1,400 | 0.6% | Capture the refusing stack first (RoslynTotalExpressionLowerer.Interpolation.cs), then fix the dominant case. |
| Operators on nullable, object and decimal values (`operators`) | open | 1,311 | 0.5% |  |
| Lowering work budget exhausted (`work-budget`) | open | 1,257 | 0.5% | The census also reports the first refusal known to precede exhaustion. The source-call retry recovered 689 methods that previously exhausted work. See docs/analyzer-audit.md. Separate fixed block and instruction limits from shared work in the remaining cases, starting with OoplesFinance (391). |
| Reads of a primary constructor's parameter in a member (`captured-parameters`) | open | 1,150 | 0.5% | PR #620. Supported references, including arrays, scalars, floating-point, decimal and nullable values lower as unconstrained reads. This also applies to type parameters that disallow ref-like arguments. Why some class and interface reads are still refused has not been investigated. |
| Field initializers run while constructing a source object (`field-initializers`) | open | 1,075 | 0.4% | A constructor call runs the field initializers; one that does not lower, or a store the IR does not model, refuses the body. |
| Unspecified control flow and statements (`control-flow`) | open | 998 | 0.4% | Each label names its throw site; fix the largest first. |
| Await expressions that do not lower (`await-values`) | open | 594 | 0.2% | `await using` and `await foreach` lower since #645; `await foreach` over `ConfigureAwait(...)` still abstains on its struct enumerator. |
| Creating framework types and types from other assemblies (`framework-value-types`) | open | 590 | 0.2% | A constructor of a struct from metadata (ValueTask, DateTime, KeyValuePair, DateTimeOffset, Guid, TimeSpan and structs of referenced projects) now runs as an unknown call that builds an unknown value. What is left is String constructors, ref structs (Span and ReadOnlySpan), and classes of the framework or of referenced projects whose constructor is refused for another reason. |
| LINQ query syntax (`queries`) | open | 423 | 0.2% |  |

## Settled

| Item | Status | Methods still blocked | Note |
| --- | --- | ---: | --- |
| Declarations without a body (extern, abstract, partial) (`no-body`) | not-a-gap | 70,931 | There is no body to lower. |
| A handler's exception variable (`caught-exception`) | done | 0 | PR #618. Lowers as an unconstrained reference. |
| Anonymous object creation (`anonymous-objects`) | done | 0 | PR #730. An anonymous object creation lowers as its values, one allocation and an unknown call that may write (docs/analyzer-audit.md). |

## Not yet triaged

2,725 methods are blocked only by a reason no backlog item claims, and 4,215 more by reasons below the snapshot's cutoff. The largest, to claim with a pattern in the backlog:

| Reason | Methods |
| --- | ---: |
| `UnsupportedOperationKind: InstanceReference of struct` | 264 |
| `UnsupportedType: Literal of System_Int32` | 169 |
| `UnsupportedType: Conditional of nullable` | 149 |
| `UnsupportedOperationKind: SizeOf of System_Int32` | 118 |
| `UnsupportedMutation: CompoundAssignment of struct to local` | 97 |
| `UnsupportedType: call System.Text.Json.JsonElement instance` | 87 |
| `UnsupportedType: Unary of struct` | 85 |
| `UnsupportedType: call Microsoft.CodeAnalysis.ISymbol interface` | 68 |
| `UnsupportedType: Conditional of struct` | 68 |
| `UnsupportedOperationKind: field source interface static` | 67 |
| `UnsupportedType: call System.Threading.Tasks.TaskAsyncEnumerableExtensions static generic` | 58 |
| `UnsupportedType: SimpleAssignment of dynamic to DynamicMemberReference` | 58 |
| `UnsupportedMutation: CompoundAssignment of System_Double to local` | 56 |
| `UnsupportedOperationKind: DynamicInvocation of dynamic` | 56 |
| `UnsupportedOperationKind: conversion to System_Object` | 53 |
| `UnsupportedOperationKind: as array` | 51 |
| `UnsupportedType: call Microsoft.CodeAnalysis.INamespaceOrTypeSymbol interface` | 48 |
| `UnsupportedType: Tuple of struct` | 43 |
| `UnsupportedType: Unary of System_Double` | 42 |
| `UnsupportedOperationKind: With of class` | 38 |
| `UnsupportedType: property Microsoft.CodeAnalysis.ITypeSymbol` | 38 |
| `UnsupportedMutation: CompoundAssignment of delegate to field of this` | 35 |
| `InvalidOperation: None of struct` | 33 |
| `UnsupportedOperationKind: RecursivePattern` | 31 |
| `UnsupportedType: property Microsoft.CodeAnalysis.ISymbol` | 31 |

## The loop

1. Take the first row of "Remaining work" whose status is `open`. If it is `design`, write or measure the design first.
   Set its status to `in-progress` in `tests/oss-corpus/audit-backlog.json`.
2. Fix it on a branch, with frontend and worker tests that show what is proven, what stays unknown, and what still abstains.
   A false proof is the worst outcome, so a lowering of an unmodeled value is an unconstrained one, never an assumed one.
3. Audit the corpus against the previous report and require no entry that stopped being exact. The comparison is described in [analyzer-audit.md](analyzer-audit.md).
