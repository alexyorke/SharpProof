# Supported public API

SharpProof's supported application API is supplied by `SharpProof.Attributes`.
Install the main `SharpProof` package as the single standard reference; it enables
strict verification automatically and restores its API/analyzer dependencies
through `SharpProof -> SharpProof.Verifier -> SharpProof.Attributes`.
`SharpProof.Verifier` is a compatibility entrypoint and owns the analyzer,
compiler collector, direct-consumer build configuration, and worker payloads.
Its worker supports the canonical Linux container and native Windows (x64, ARM64,
x86), macOS (ARM64, x64), Linux (`glibc` 2.17+ and Alpine/`musl`, x64 and ARM64),
and FreeBSD 14+ (x64, ARM64) within the [support matrix](preview-support.md).
Implementation assemblies add no supported application API.

Verification and analyzers apply to C# projects that reference SharpProof directly.
Downstream projects (including VB.NET `.vbproj` consumers) receive the Attributes
application dependency without inheriting the verifier's build configuration or native
solver assets. `SharpProof.Attributes` ships `net35`, `net40`, `net45`, `netstandard2.0`
(`IsTrimmable=True`), and `net8.0` (`IsTrimmable` and `IsAotCompatible`
trim/AOT analysis enabled) targets with zero runtime dependencies.

## Attribute targets and arguments

| API | Declared CLR targets | Constructor or principal data |
| --- | --- | --- |
| `ContractForAttribute` | Class | Target `Type`; companion must be a static class |
| `NonNullAttribute`, `PositiveAttribute` | Parameter, return value | No arguments |
| `InRangeAttribute` | Parameter, return value | Inclusive `long minimum, long maximum`; exposes `Minimum`, `Maximum` |
| `EnforcePureAttribute`, `ZeroAllocationsAttribute`, `DoesNotThrowAttribute` | Constructor, method, property | No arguments |
| `AllowedCapabilitiesAttribute` | Constructor, method, property | `SharpProofCapability capabilities`; exposes `Capabilities` |
| `AllowedExceptionsAttribute` | Constructor, method, property | `params Type[] exceptionTypes`; exposes `ExceptionTypes`; repeatable |
| `EffectContractAttribute` | Constructor, method, property | `SharpProofEffect effects` plus named properties below; repeatable |
| `ResourceUpperBoundAttribute` | Method | `ResourceMetric metric, long constant, string? sizeParameter = null, long coefficient = 0`; repeatable native cumulative bounds; see [resource bounds](resource-bounds.md#native-resource-contracts) |
| `ResourceBooleanInputAttribute` | Parameter | `int trueWeight, int falseWeight`; a conditional probability model for a Boolean entry parameter; see [resource bounds](resource-bounds.md) |
| `ResourceTaskDeploymentAttribute` | Method | `ResourceTaskDeploymentProfile profile, string deploymentManifestSha256, string evidence`; declares the deployment premise for task resource proofs; see [task runtime premises](resource-task-runtime-premises.md) |
| `ResourceTaskRuntimeUpperBoundAttribute` | Method | `ResourceTaskRuntimeQuantity quantity, long upperBound, string evidence`; repeatable caller-supplied runtime bound for task resource proofs |
| `SharpProofSuppressAttribute` | Assembly, class, struct, interface, constructor, method, property | Nonempty `string reason`; exposes `Reason`; repeatable |
| `SharpProofTrustedAttribute` | Assembly, class, struct, interface, constructor, method, property | Nonempty `string reason`; exposes `Reason` |

These attributes are declared with `Inherited=false`. CLR attribute placement
is separate from whether a callable body or claim is supported by the analyzer
and worker. Property contracts are interpreted through their callable accessors;
an accepted attribute target does not establish universal accessor support.
See [selection and configuration](configuration.md#activation-and-claim-selection).

## Contract clauses and expressions

`Contract.Requires`, `Contract.Ensures`, and `Contract.Assume` are direct,
contiguous prologue clauses. They are compiler-elided unless
`SHARPPROOF_CONTRACTS` is defined. That symbol is reserved and unsupported in
every SharpProof profile: it emits calls to clause methods whose bodies do not
check conditions, while direct `Contract.Result<T>()`, `Contract.Old<T>(T)` and
`Contract.ValueAtReturn<T>(out T)` calls throw. SharpProof provides no runtime contract-checking mode. Package
builds reject the symbol in project constants even when
`SharpProofProfile=off`; active analyzer builds also report SP0025 for an
effective source-local or generated definition.

Separately from `Contract.Requires` (which states a static caller obligation), core
.NET BCL runtime guards—`ArgumentNullException.ThrowIfNull`,
`ArgumentOutOfRangeException.ThrowIf*`, `ArgumentException.ThrowIfNullOrEmpty` /
`ThrowIfNullOrWhiteSpace`, and `ObjectDisposedException.ThrowIf`—are modeled
automatically inside C# bodies to establish normal-path invariants and faithful
throw-path effects and exception types.

The analyzer embeds the signed contract assemblies for each supported target
framework. It checks the referenced assembly's name and version, compares
SHA-256 hashes for files, and checks module IDs for in-memory references.
Attributes is fully strong-named with a stable, deliberately public
open-source identity key. The strong name enables signed Framework consumers;
it is not publisher authentication and does not replace exact payload admission.
See the [identity-key policy](../eng/signing/README.md). Package signatures and
release attestations are separate from this assembly identity.
The `Contract` type must have the exact supported signatures, and each clause
method must carry exactly one real
`Conditional("SHARPPROOF_CONTRACTS")` attribute. Source/project shadows,
mismatched assemblies, and malformed lookalikes are not compatibility
substitutes: they contribute no evidence, including compiler-bound ghost API
specifications, and can produce SP0047 for selected incomplete analysis. A rejected `ContractForAttribute`
lookalike produces SPCF0001.

`ContractForAttribute` associates a static companion class with a target
interface or class. The analyzer validates the association and member matching
at compilation end, after all generators have contributed their syntax trees,
using compiler symbol identity. SharpProof ships no source generator. The companion must be distinct from its target (SPCF0009), and
companion-to-target relationships must be acyclic (SPCF0010).
A companion member can also declare the effect claims `EnforcePureAttribute`,
`ZeroAllocationsAttribute`, `AllowedCapabilitiesAttribute`,
`DoesNotThrowAttribute` and `AllowedExceptionsAttribute` for its target;
`EffectContractAttribute` and `ResourceUpperBoundAttribute` there produce
SPCF0011.

A postcondition names an out parameter's final value with
`Contract.ValueAtReturn(out name)`, because C# does not allow a prologue clause
to read an out parameter before the body assigns it. It is valid only inside
`Contract.Ensures`, outside `Contract.Old`, and only for an out parameter of
the enclosing callable (SP0024 otherwise). A method with out parameters can
have its postconditions verified. The caller may pass a field or array element
as an out argument, so a write to it may change memory: when the method has
clauses, the body is verified only when it reads and writes no field, array or
object and makes no call, and each clause reads only parameters and the result.
Two out parameters may be one variable in the caller, so a store to one forgets
what was known about the others. Effect claims on a method with `ref` or `out` parameters treat each store
to one as a write to argument state, so `EnforcePure` is refuted by it.

Instance target members use a static companion member with an explicit first
receiver parameter of the target type. Static target members have no added
receiver. Remaining parameter types/ref kinds, generic constraints,
nullability, and return type must match the target overload exactly.

```csharp
using SharpProof.Attributes;

public interface IAmount
{
    int Normalize(int value);
}

[ContractFor(typeof(IAmount))]
public static class AmountContracts
{
    public static int Normalize(IAmount receiver, int value)
    {
        Contract.Requires(receiver != null);
        Contract.Requires(value >= 0);
        Contract.Ensures(Contract.Result<int>() == value);
        return value;
    }
}
```

The companion declares the target's contract; this example does not prove
that an arbitrary implementation of `IAmount` satisfies it. See the
[ContractFor sample](../src/samples/ContractFor/ServiceContracts.cs) for a consumer
call and [diagnostics](diagnostic-examples.md#contractfor-diagnostics) for
validation failures.

Direct and companion clauses are alternative sources, not additive ones. Any
valid direct clause on a target member makes that member the source for all of
its clauses; companion clauses are used only when the target has no valid
direct clause. Misplaced direct clauses still produce SP0024. They do not
displace a valid companion, and their complete compiler-elided invocation,
including argument evaluation, is omitted from verifier body execution.

## Closed parameter and return contracts

`NonNullAttribute`, `PositiveAttribute`, and `InRangeAttribute` apply only to
parameters and return values. Their constructors and properties are part of
the supported API. Invalid target or argument shapes produce diagnostics
instead of being treated as evidence.

Incoming parameter conditions become preconditions; return-value conditions
become normal-return postconditions. `out` parameters are rejected because
they have no incoming value. `Positive` and `InRange` require supported
integral types; enums, floating-point, decimal, native-sized integers, and
nullable integral wrappers are not accepted as integral closed-contract
targets. `InRange` uses inclusive signed `long` bounds with minimum no larger
than maximum; it does not require the declared bounds to fill the target
type's entire range.

The portable validator accepts `sbyte`, `byte`, `short`, `ushort`, `char`,
`int`, `uint`, and `long`. Total worker binding also admits `ulong`; that
does not remove the portable analyzer's SP0024 for an unsupported `ulong`
closed attribute. See [ClosedContractAttributeValidator.cs](../src/SharpProof.Compiler.Semantics/Contracts/ClosedContractAttributeValidator.cs)
and [coverage and limits](coverage-and-limits.md) for the separate boundaries.

`NonNullAttribute` is a SharpProof contract, not the nullable-analysis
`System.Diagnostics.CodeAnalysis.NotNullAttribute`. The distinct name lets a
file import both namespaces without an ambiguous reference (CS0104). The
nullable-analysis attribute selects no SharpProof obligation.

`NonNullAttribute` accepts reference types, `Nullable<T>`, and type parameters
that are not constrained to non-nullable value types. For `Nullable<T>`, the
condition means that the value has a value (`HasValue`). A definitely
non-nullable value such as `int`, or a type parameter constrained with
`where T : struct`, is rejected because it cannot represent null.

## Effect contracts

The supported effect attributes are:

- `EnforcePureAttribute`
- `ZeroAllocationsAttribute`
- `DoesNotThrowAttribute`
- `AllowedCapabilitiesAttribute`
- `AllowedExceptionsAttribute`
- `EffectContractAttribute`

`SharpProofEffect` and `SharpProofCapability` are closed flag enums. Unknown
bits are invalid contract data, and each declared effect flag is independent:
for example, `Throws` does not imply `Allocates`. A complete
`EffectContractAttribute` can describe a reviewed external boundary;
`SharpProofTrustedAttribute` alone does not supply an effect fact. The
attribute defaults are conservative:
`Capabilities=None`, `ThrownExceptions=[]`, `IsDeterministic=false`,
`Complete=false`, and `PreconditionFree=false`. Metadata consumers accept a
complete external summary only when `PreconditionFree=true` explicitly
certifies that no source-only precondition envelope was erased during emit.
Every stronger boundary fact must be written explicitly.

The complete public flag vocabulary is:

| `SharpProofEffect` member | Meaning |
| --- | --- |
| `ReadsReceiverState` | Reads state reachable from the receiver |
| `ReadsArgumentState` | Reads state reachable from an argument |
| `ReadsCapturedState` | Reads captured state |
| `ReadsStaticState` | Reads static managed state |
| `ReadsAmbientState` | Reads ambient state |
| `WritesReceiverState` | Writes state reachable from the receiver |
| `WritesArgumentState` | Writes state reachable from an argument |
| `WritesCapturedState` | Writes captured state |
| `WritesStaticState` | Writes static managed state |
| `WritesAmbientState` | Writes ambient state |
| `Allocates` | Allocates managed storage |
| `Throws` | May let an exception escape |
| `Synchronizes` | Uses synchronization |
| `UsesNondeterminism` | Uses nondeterministic behavior |
| `UsesNativeCode` | Uses native code |
| `UsesReflection` | Uses reflection |

| `SharpProofCapability` member | Meaning |
| --- | --- |
| `IO` | General input or output |
| `FileRead` | File-system reads |
| `FileWrite` | File-system writes |
| `Network` | Network resources |
| `Console` | Process console |
| `Process` | Process-management facilities |
| `Environment` | Process environment reads or writes |
| `Registry` | Windows registry |
| `Clock` | Time or timer state |
| `Randomness` | Randomness sources |
| `Reflection` | Reflection facilities |
| `Synchronization` | Synchronization facilities |
| `NativeInterop` | Crossing a native-code boundary |

Combine flags with bitwise OR. `None` is zero. The public enums expose no
`All`/`AllKnown` member; internal protocol masks are not application APIs.
`AllowedExceptions.ExceptionTypes` and `EffectContract.ThrownExceptions`
name exception types, rather than allowing arbitrary `Type` values. Invalid
types and unknown flag bits produce SP0024.

`EnforcePure`, `ZeroAllocations`, exception allowances, and capability
allowances express distinct obligations. A postcondition or purity result
does not automatically establish all of them. [Lesson 3](tutorials/03-effects.md)
shows four separately selected effect claims.

## Reporting and trust controls

`SharpProofSuppressAttribute` changes diagnostic reporting only.
`SharpProofTrustedAttribute` records reviewed evidence and is visible to the
worker's assumption policy. Both require a nonempty reason.

The worker's assumption policy checks declared user assumptions and trusted
boundaries, not just evidence marked `Used` in one claim. Explicit
preconditions and resolved API specifications remain recorded evidence but
are not rejected by that declaration policy.

## Documentation guarantee

`SharpProof.Attributes.xml` ships beside the package DLL for IntelliSense.
The Attributes test suite reflects the assembly and requires an exact XML
member-set match, a nonempty summary for every exported type and declared
public member, and parameter, type-parameter, return, and property-value text
where applicable. This makes an undocumented addition or stale entry a test
failure.

Analyzer, collector, protocol, and worker implementation assemblies are
package payloads rather than supported compile assets. Their public CLR
visibility is not a compatibility promise for consumers.
