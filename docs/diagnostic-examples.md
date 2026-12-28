# SharpProof diagnostics

Portable diagnostic descriptors are owned by [GeneratedDiagnosticDescriptors.cs](../src/SharpProof.Analyzer/GeneratedDiagnosticDescriptors.cs) and [ContractForDiagnosticDescriptors.cs](../src/SharpProof.Analyzer/ContractForValidation/ContractForDiagnosticDescriptors.cs). The files are hand-maintained.

The main package defaults to strict full verification with all features. For deliberate portable-only feedback, explicitly select `SharpProofProfile=advisory` and `SharpProofVerify=false`; all features remain enabled. Profiles are advisory, strict, or off; features are effects, contracts, or all. Normal Roslyn configuration can change effective severity.

```ini
dotnet_diagnostic.SP0002.severity = suggestion
dotnet_diagnostic.SP0027.severity = warning
dotnet_diagnostic.SP0052.severity = warning
```

These settings change reporting, not contract evidence. Diagnostic silence does not mean Proven.

Profile and feature selection are compilation-global. Use MSBuild properties or a global AnalyzerConfig; a conflicting per-file `sharpproof_profile` or `sharpproof_features` setting produces SP0025. See [configuration](configuration.md#analyzerconfig-and-ide-behavior) for supported aliases, conflict rules, and design-time behavior.

## Main analyzer summary

| ID | Default severity | Meaning |
| --- | --- | --- |
| SP0002 | Info | Observable purity was not proven |
| SP0013 | Info | Reserved allocation-violation descriptor; not currently emitted |
| SP0015 | Info | Reserved capability-violation descriptor; not currently emitted |
| SP0016 | Info | Capability contract could not be established |
| SP0024 | Error | Invalid contract/control argument or clause usage |
| SP0025 | Error | Invalid analyzer configuration |
| SP0027 | Warning | Compiler-bound precondition concretely replayed false |
| SP0030 | Info | Reserved exception-violation descriptor; not currently emitted |
| SP0045 | Info | Zero-allocation contract could not be established |
| SP0046 | Info | Exception contract could not be established |
| SP0047 | Info | Selected analysis is incomplete |
| SP0049 | Error | Final compiler manifest emission failed |
| SP0050 | Error | Referenced contract API payload could not be verified |
| SP0052 | Warning | Complete body summary exceeds declared effect contract |
| SP0061 | Warning | XML documentation validation claim disagrees with the declarations and runtime guards on the same value, or has none |
| SP0062 | Warning | OpenAPI parameter bound or nullability disagrees with the handler's validation or documentation |
| SP0063 | Info | Runtime validation enforced on a parameter is not stated in its XML documentation |
| SP0064 | Info | A model-proposed documentation claim awaits review, or could not be read |
| SP0065 | Error | A strict build requires evidence of a non-null value |
| SP0066 | Error | An external call lacks proof of receiver safety, normal completion or termination |
| SP0067 | Error | A Visual Basic expression requires a safety check |
| SP0068 | Error | A ValueTask may be consumed twice or read before completion |
| SP0069 | Error | Resource cleanup or ownership is unproved |
| SP0070 | Error | A result is discarded or its payload is read without a success check |
| SP0071 | Error | A wait may block an asynchronous path or a captured continuation |
| SP0072 | Error | A floating-point ordering operation has an operand that may be NaN |
| SP0073 | Error | An array index is out of bounds or its safety is unproved |
| SP0074 | Error | Concurrent callbacks may access a shared field without synchronization |
| SP0075 | Error | Project enum switches require explicit cases without wildcards |
| SP0076 | Error | Union switches require evidence of initialization or a null case |
| SP0077 | Error | A DbContext operation may overlap another operation |
| SP0078 | Error | Ownership, synchronization or thread affinity needs evidence |
| SP0079 | Error | Decimal scale or coefficient bound is unproved |
| SP0080 | Error | A closed hierarchy is reopened or switch cases are incomplete |

## SP0002

An `[EnforcePure]` method with observable state mutation or incomplete effects cannot obtain an analyzer purity success. Inspect the actual write/ambient-read/call boundary. Purity reporting is separate from a native worker claim verdict.

## SP0013

Reserved for a known allocation in a zero-allocation method. Current portable reporting uses SP0045 when allocation freedom is not established. Do not assume the reserved descriptor identifies every allocation site.

## SP0015

Reserved for disallowed capability use. Current portable incomplete capability reporting uses SP0016.

## SP0016

A method declares `[AllowedCapabilities]`, but analysis cannot establish that all effects stay within the declared capability set. Unknown external calls can cause this result. A trusted annotation without an accepted complete summary is insufficient.

## SP0024

Examples include unknown flag bits, invalid exception types, blank trust/suppression reasons, invalid closed attribute targets, misplaced contract clauses, and malformed intrinsic use. Fix the declaration or clause position; invalid data must not create proof facts.

## SP0025

Invalid profile/feature options, conflicting supported configuration, removed aliases, and the reserved `SHARPPROOF_CONTRACTS` symbol are configuration errors. Use the supported MSBuild properties and keep compiler-visible configuration consistent.

## SP0027

A modeled call violates a bound `Requires` predicate after concrete replay. For example, a literal negative argument can violate a positive-entry requirement. Merely lacking knowledge of an argument, or a predicate evaluation that may throw, does not justify this diagnostic.

The message identifies the callee and precondition. Constructor and reduced extension-method binding must preserve actual argument/receiver ordinals.

SP0027 is the advisory report of a definite violation. Under full verification the same call also has a `CallPrecondition` claim, which reports SP0051 for any replayed violating input. See [call preconditions](verification-results.md#call-preconditions).

## SP0030

Reserved for an exception-violation descriptor. The portable analyzer currently reports unestablished exception contracts through SP0046. Native worker exception claims have separate structured results.

## SP0045

A `[ZeroAllocations]` contract could not be established. Inspect managed creation, boxing, exception creation, string operations, and opaque calls within the admitted model. Unknown is not a confirmed allocation witness.

## SP0046

A `[DoesNotThrow]` or `[AllowedExceptions]` contract could not be established. Arithmetic, null receivers, array access, calls, and explicit throws can contribute exception behavior. Catch/filter order and runtime exception identity matter.

## SP0047

A selected callable is outside the portable analyzer's admitted subset or analysis is incomplete. Unannotated unsupported methods can remain quiet; silence must not be counted as proof. Worker callable coverage is a separate accountability record. A reason of `Advisory:EntryInitialization:TypeInitializer` means the body has no site that could violate a purity, allocation, capability or effect-contract claim, but the declaring type or an enclosing type has a static constructor or a static initializer outside the class [semantics](../SEMANTICS.md#effects) admits. The runtime may run that initializer on entry, so the worker has no complete effect summary. For purity and capability claims, the class covers initializers that store only constants or freshly constructed arrays, delegates and objects into the type's own readonly statics. For allocation and effect-contract claims, it covers constants only, because a fresh value allocates. To remove the gap, move the method to a type without such initializers, or make the initializers fit the class. `ModuleInitializer` names a `[ModuleInitializer]` in the assembly, and `CalleeTypeInitializer` names a type initializer that the body reaches and that writes mutable static state. When a callable's only gaps are call-precondition claims that ran out of time, SP0047 is a warning even under `require-proven`, and those calls count as unchecked.

## SP0048

The build depends on something SharpProof was told to assume: a `Contract.Assume` or a trusted boundary. A trusted boundary is a `[SharpProofTrusted]` declaration, or a runtime layout or metadata dependency that a [resource bound](resource-bounds.md) relies on. A claim that uses one is proven only if that assumption holds. Preconditions and built-in API specifications are recorded as evidence but do not raise SP0048. Under the default assumption policy (`error`) this fails the build. Either remove the assumption and prove the fact, or accept it deliberately by setting `SharpProofAssumptionPolicy` to `warn` or `allow`; see [configuration](configuration.md).

## SP0049

The collector failed to emit the final compiler manifest needed by verification. Treat this as an infrastructure failure. A missing artifact cannot be replaced by a successful ordinary build or guessed source reparse.

## SP0050

The referenced Attributes assembly could not be read/attested. Check exact package identity and payload compatibility. Source shadows and same-named types are not substitutes for the supported contract API.

## SP0051

The verifier found inputs for which a contract is false: a postcondition that does not hold on return, or a call that breaks its callee's `Requires`. The diagnostic is reported at the clause or the call, and its counterexample lists the input values. Fix the code or correct the contract. This is always an error, whatever the verifier policy. [Verification evidence](verification-results.md) explains the recorded result.

## SP0052

The complete modeled body summary exceeds an `[EffectContract]` declaration. Effect flags are independent: allowing exceptions does not allow allocation. Partial declarations and trusted external boundaries must be interpreted according to their accepted completeness evidence.

## SP0061

A validation a reviewer accepted from an XML documentation `<param>`, `<returns>`, `<summary>`, `<value>` or `<remarks>` text is not established by the SharpProof declaration on the same value. The reported sentence is the accepted claim; the message names the declaration that disagrees with it or says that none backs it.

```csharp
using SharpProof.Attributes;

public static class Handlers
{
    /// <param name="page">Must be between 1 and 100.</param>
    public static int Get([InRange(1, 50)] int page) => page; // SP0061: the declared range admits 1 through 50
}
```

The analyzer does not read documentation prose. A claim exists only when a reviewer accepted it in a review sidecar: an additional file whose name ends in `.sharpproof-claims.json`. An entry states the claim as a `nonNull` claim, or an `interval` claim with an optional lower and upper bound, and names the subject (a parameter, the return value, or a property) and the exact documentation text it was proposed from. Each entry is keyed by the SHA-256 of its subject and that text, so an entry whose text has changed no longer applies. A rejected entry is ignored, and a proposal awaiting review is reported as SP0064 rather than compared. An accepted claim is compared with the declarations on the same value:

- `[NonNull]`, `[Positive]`, `[InRange]` on the parameter or `[return: ...]`;
- valid `Contract.Requires` clauses on the parameter, or `Contract.Ensures` clauses on `Contract.Result<T>()`, whose conjuncts are `!= null`, `is not null`, or integral comparisons with a constant (either operand order). `==`, `>`, `<`, `>=` and `<=` against a constant are read as bounds.

The strict profile, the default, always runs the check. The advisory profile runs symbol analysis only in files that use SharpProof attributes, so there the check is silent in files whose only SharpProof use is `Contract.Requires`.

The check is silent when it cannot establish the declared side: a clause that mentions the value and uses another form, a companion-declared contract, an override, an interface member, a generated file, an invalid clause placement, or an unsupported type such as `ulong`, `double` or a nullable value type. It does not run on `ref` or `out` parameters.

SP0061 compares declarations with documentation. It does not prove the implementation rejects inputs outside the documented range, and it does not read ASP.NET Core routing, model binding, validation attributes, or OpenAPI output. Parsing doc comments requires them to be present in the compilation (for example with `GenerateDocumentationFile`).

## SP0062

An OpenAPI 3 document in the build's additional files declares a parameter bound or nullability for an HTTP entry route that disagrees with what the handler enforces at runtime, or with the parameter's XML documentation. The message names the route and the two values that differ. Hand-written or generated OpenAPI that describes a rule the handler does not enforce is reported here.

## SP0063

A runtime guard, `ArgumentException` ThrowIf call, or DataAnnotations `Range` enforces a bound or non-null requirement on a parameter whose XML documentation does not state it. The documentation counts as stating it only through an accepted review claim, so a documented bound that no reviewer has accepted is reported here too. This is informational. `Required` alone is not reported, because it restates non-nullability.

## SP0064

A validation claim a local or hosted model proposed from documentation is waiting for review, or the model could not read a claim. Nothing is checked until a person accepts the claim in the review sidecar. Only an accepted claim becomes a claim of its parameter. A rejected entry is ignored. An entry is used only when its key equals the SHA-256 of its own parameter name, a newline, and the normalized documentation text. The key is written in uppercase hexadecimal.

## SP0065

Strict analysis checks null suppression, foreach receivers, awaited values, thrown
exceptions and non-nullable unboxing. For example, `return value!;` requires a
proof. A preceding `if (value is null) return null;` establishes non-nullness
for an unchanged parameter. The diagnostic distinguishes a known null from an
unproved value. Advisory builds omit this check.

Direct event invocation requires a subscriber, and a null `params` array
triggers a diagnostic. Each read of `WeakReference.Target` can return a new
value. Use conditional access or save and check a single read. Direct calls
on deserialized objects also require a null check.

For a fresh array of non-nullable references, initialize each slot before
reading it. A write on just one branch leaves the slot unproved after the
branches join. An alias or a write through an unknown index can invalidate
the tracked contents. Reading a non-nullable reference field from a default
struct can also produce a null value.

## SP0066

Strict analysis checks external calls, constructors, property accessors, event
subscriptions and user-defined operators against SharpProof's API catalog.
Compound assignments can invoke both accessors. C# enumeration and await
patterns also invoke methods without spelling their names. A `using` scope
checks the selected cleanup method. Expressions in `nameof` execute no calls.
A missing model produces `MissingExternalSummary`. A model must establish
normal completion and termination. Instance calls also require a non-null
receiver. Unproved obligations produce `ExternalCompletionUnproved`,
`ExternalTerminationUnproved` or `ExternalReceiverUnproved`.
The diagnostic includes the member identity. A nullable annotation alone cannot
establish an API specification. SharpProof also checks its intrinsic models
directly. Array and string lengths require a proven receiver. Repeated-character
string construction requires a supported constant character and a count within
the runtime string length limit. A selected resource claim can delegate a
recognized task join to the required worker verification, which checks the child
operations and runtime premises.

For nullable value types, use `n.HasValue ? n.Value : 0` or
`n.GetValueOrDefault()`. A write to `n` can invalidate a preceding guard.

## SP0067

Strict Visual Basic builds require effective `Option Strict On`. A file
directive overrides the compilation setting. Array dimensions are handled
using Roslyn's bound element count, so `Dim a(10) As Integer` admits indices
zero through ten.

In strict Visual Basic builds, `If x IsNot Nothing And x.Length > 0 Then`
evaluates the right operand even for `Nothing`. Use `AndAlso` to guard the
dereference. The rule also checks lifted equality, conversions from Object
to value types, enum value membership and late binding. For a nullable
integer, use `n.HasValue AndAlso n.Value = 1` to guard the comparison.

A base constructor can dispatch to an override before the derived field
initializers run. `DerivedFieldBeforeInitialization` identifies the virtual
call and the field read in the override, even across files. Move the call
out of the constructor or use `MyClass` to invoke the base implementation
when dynamic dispatch is unnecessary.

## SP0068

Strict analysis tracks ValueTask parameters and local copies through branches
and loops. Awaiting a copy consumes the same source as awaiting the original.
`AsTask()` also consumes the value. Convert once and pass the resulting
task to `Task.WhenAll`. Check completion before reading
`Result`.

## SP0069

Strict analysis checks local disposable allocations, arrays rented from
`ArrayPool<T>`, owners rented from `MemoryPool<T>` and objects borrowed
from `ObjectPool<T>`. Return buffers and objects to the pool that supplied
them. Await borrowers before returning pooled storage. Use
`using` for disposable objects or release them in a `finally` block when work
can throw. The analyzer also checks repeated releases and reads or writes
through a local alias after release. Returning an owner or storing it in a
field can produce `OwnershipTransferUnproved` when release by the recipient
cannot be established.

A synchronous static factory can transfer a fresh disposable directly or
through a single local. The caller then owns it, including through chains of
forwarding factories. Use `using var stream = Open();` at the call site.
Returning a local declared with `using` releases it before the caller
receives it. In Visual Basic, each variable in `Dim a, b As New D()` has a
separate cleanup obligation.

## SP0070

When referencing `FSharp.Core`, check an option for null before reading
`Value` and use the result's `IsOk` or `IsError` discriminator before
reading `ResultValue` or `ErrorValue`.

For a `Result<T, E>` with a Boolean `IsOk` property and a `Value` of type
`T`, strict analysis checks discarded call results and direct payload reads.
Saving a result to an unused local still discards it. Check the discriminator
before reading either payload, or handle both paths with `Match`.
For example, `return result.IsOk ? result.Value : 0;` guards the read.

## SP0071

Strict analysis checks synchronous waits in asynchronous methods and static
constructors. On an STA entry point it follows direct source calls to find
awaits that may capture the blocked context. An outer `ConfigureAwait(false)`
does not prevent an inner method from capturing the context.
The rule also reports blocking under a lock, redundant scheduling of a
direct async call with `Task.Run`, and `async void` callbacks outside
recognized event subscriptions.

## SP0072

Strict analysis checks ordered floating-point comparisons, `Min` and `Max`
on `Math` and `MathF`, and floating-point arrays passed to `Array.Sort`.
For example, `if (double.IsNaN(x)) return false;` establishes that the
parameter is safe to compare in the next statement. A fresh zero-filled
array contains no NaNs. An array supplied by a caller requires evidence
about its elements.

## SP0073

The analyzer checks constant indices against direct allocations and tracks
integer intervals and strict length bounds for local and parameter arrays.
For example, `(new int[1])[1]` is out of range because the sole index is 0.
A loop starting at zero with `i < a.Length` proves the index in the body.
Assigning to the array or the index invalidates the corresponding relation.
For 32-bit indices, the analyzer propagates safe ranges through addition,
subtraction and division by a fixed nonzero integer. It distinguishes
integer division from Visual Basic's `CInt(i / 2)`, which rounds midpoint
ties to the even integer. Possible overflow loses the precise range.

## SP0074

Strict checks compare field accesses in direct `Task.Run` and `Parallel`
callbacks. A write can conflict with another read or write. The analyzer
recognizes access protected by the same readonly lock field.

## SP0075

Strict builds require an unguarded case for each declared value of a project
enum. A discard or default arm triggers the diagnostic even when all current
members are covered. Aliases share a case. Flags enums are excluded because
they can represent combinations of values. The diagnostic lists missing names.

## SP0076

Strict builds check C# 15 union declarations and structs marked with
`System.Runtime.CompilerServices.UnionAttribute` that expose a public object
`Value` property. Include an unguarded null case when the value may be empty.
In a `[ZeroAllocations]` method, wrapping an integer in a shorthand union boxes it.
For allocation-sensitive code, use a custom union with typed fields and
`bool TryGetValue(out int value)` for its integer case. Provide `HasValue` for
null patterns. Reading the object-valued property can still box the payload.
The audit tests compile C# 15 declarations with Roslyn 5.12. The portable analyzer
continues to load on Roslyn 4.11.

## SP0077

Strict builds track outstanding task-returning calls on EF Core DbContext
receivers. Await the operation before reusing the same context. Local copies,
branches, loops and direct `ConfigureAwait` calls participate in the check.

## SP0078

Strict analysis checks borrowed `[Local]` parameters for escapes and captures.
For `[Unique]` resources and local COM wrappers, use an unconditional
release in `finally`. Chained COM calls and COM enumeration can introduce
unnamed wrappers. The analyzer also checks mutable field access in `[Sync]`
methods and calls to `[ThreadAffine("STA")]` methods from background tasks.

## SP0079

`[DecimalScale(2, 10000)]` describes exact multiples of 0.01 with absolute
value at most 100. Apply it to parameters and return values. Strict analysis
checks arguments and return expressions using integer coefficients. It
supports addition, subtraction, multiplication and division by a terminating
constant when the resulting coefficient and scale fit the CLR decimal format.

## SP0080

Mark every direct descendant of a C# 15 closed class `sealed` or `closed`.
Use explicit type patterns for the direct descendants or the case types of a
shorthand union. Guarded cases cannot establish coverage by themselves.
A wildcard or default arm can hide a newly added case and fails this check.

## ContractFor diagnostics

All companion-validation descriptors default to Error. They validate compiler symbol relationships after generator output is available.

| ID | Condition |
| --- | --- |
| SPCF0001 | Invalid target or contract attribute identity |
| SPCF0002 | Duplicate companion |
| SPCF0003 | Invalid companion type |
| SPCF0004 | Missing target member |
| SPCF0005 | Member signature mismatch |
| SPCF0006 | Ambiguous member match |
| SPCF0007 | Required companion member body missing |
| SPCF0008 | Invalid clause placement |
| SPCF0009 | Companion targets itself |
| SPCF0010 | Cyclic companion relationship |
| SPCF0011 | Effect attribute a companion member cannot declare |

### SPCF0001

The attribute must identify one resolvable named target type using the supported contract API identity. Correct the `typeof` target or the referenced Attributes package; a same-named lookalike is not contract evidence.

### SPCF0002

Exactly one companion may map to the target. Remove or reconcile the duplicate declarations, including declarations contributed by generators.

### SPCF0003

The companion must be a static class with the target's generic arity and matching constraints. An instance class or mismatched generic companion is invalid.

### SPCF0004

The reported target method needs an exact ordinary companion member. Add that member with the matching name and signature.

### SPCF0005

The signature must match the target overload, including generic constraints, ref kinds, nullability, and return type. An instance target requires an explicit first receiver parameter of the target type; a static target does not. The receiver must not be ref, scoped, optional, or params.

### SPCF0006

The mapping has more than one possible member match. Make the companion signatures unambiguous rather than relying on textual overload-name matching.

### SPCF0007

The companion member needs a compiler-bound source body. A bodyless declaration cannot supply its prologue clauses.

### SPCF0008

Place companion clauses in the member's contiguous direct prologue and use expression intrinsics only in their allowed clause contexts. Moving a clause after executable code does not establish a contract.

### SPCF0009

A companion cannot target itself. Point it at the distinct interface or class whose contract it describes.

### SPCF0010

Companion relationships must be acyclic. Remove the reported cycle; otherwise the relationship cannot provide an effective contract source.

### SPCF0011

A companion member can declare `[EnforcePure]`, `[ZeroAllocations]`, `[AllowedCapabilities]`, `[DoesNotThrow]` and `[AllowedExceptions]` for its target. `[EffectContract]` and `[ResourceUpperBound]` resolve against the target's own declaration, so put them on the target, or drop them.

## SP0060

Disabled by default. When enabled, it reports a proven upper bound on loop body entries, primitive-array allocations and elements, or the reason a bound is Unknown. Bounds are conditional on the runtime model in [resource bounds](resource-bounds.md); an Unknown is not a failure.

## Optional editor diagnostics

### SPED0001

The matching optional `SharpProof.CodeFixes` package supplies SPED0001 at Info severity
by default: **Generate SharpProof contract companion**. It is authoring assistance,
not a failed proof or an inferred contract. Omitting that package omits the suggestion.

The suggestion admits eligible source class/interface/record declarations with
ordinary methods and no companion, while declining generated source and cross-file
partial candidates. The existing explicit refactoring can still handle compatible
cross-file partials. Applying the action previews ordinary attributed source with
reviewable signatures and throwing placeholders; no assumptions or clauses are guessed.
Companion generation/repair has no Fix All. See the
[editor guide](editor-workflows.md).

## Worker reporting

The launcher reports each claim's typed outcome, reason, and vacuity. The verifier policy decides whether incomplete selected analysis is allowed, warned, or rejected; assumption policy separately governs declared user assumptions and trusted boundaries. Infrastructure failures remain failures.

| Worker diagnostic | Meaning |
| --- | --- |
| SP0047 | Incomplete selected callable coverage, with policy-dependent level |
| SP0048 | Declared user assumption or trusted boundary, with assumption-policy-dependent level |
| SP0051 | Replayed refuted contract, or a call that violates its callee's `Requires`; reported as an error at the claim's location |

These codes are owned by [VerifierDiagnosticCodes.cs](../src/SharpProof.Host/VerifierDiagnosticCodes.cs). A Refuted claim remains an error even under advisory verifier policy.

Do not infer native effect refutations from a reserved portable diagnostic ID. Inspect structured worker results and optional SARIF, and use [Unknown reasons](unknown-reasons.md) to understand abstentions.

The [Diagnostics and Outcomes samples](../src/samples/README.md) exercise actual reporting and worker records. [Golden tests](../tests/golden/README.md) freeze stable analyzer output.
