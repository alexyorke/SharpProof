# By-reference struct parameters

**Status:** implemented; full-corpus measurement pending. Owner: analyzer audit (Phase 4 item 3 in the audit plan). The user approved implementation on 2026-11-30.

## Problem

The audit labels 8,872 methods as `ContractBinding: UnsupportedTarget: Ref parameter of struct` in the sole-blocker table (third-pass count: 3,878). Each has a `ref` or `out` parameter whose type is a non-scalar struct. In the same family are `in` parameters of struct type (848 in the third pass, and an admission gap of their own) and a further 547 combinations the binder does not admit.

## What the code does today

- `TotalLoweringContext.HasScalarSignature` (`src/SharpProof.Frontend/TotalLoweringContext.cs`, around lines 279-285) admits a by-reference parameter only when it is read-only (`IsReadOnlyReference`), a scalar or reference-domain `ref`/`out` under `WritesBackReferences`, a scalar `out` under `AdmitsOutParameters` as the only by-reference parameter, or a caller-storage reference (`IsCallerStorageReference`). A non-scalar struct matches none of these.
- `IsWritableRootReference` (lines 308-318) admits a root callable's `ref`/`out` only when the type is scalar, reference-domain, or a type parameter. A type parameter is already treated as opaque: any call through it forgets memory and every by-reference parameter.
- `CSharpOperationSemantics.IsOpaqueDomain` (`CSharpOperationSemantics.References.cs`, lines 126-130) already admits non-scalar structs as opaque values: they may be stored, passed, returned and given to opaque calls. No operator, conversion, or field read applies without a modeled struct (`IsModeledStruct`).

## Proposed model

Treat a `ref`/`out` parameter of an opaque struct type exactly as the existing type-parameter case:

1. Extend `IsWritableRootReference` to accept a struct for which `CSharpOperationSemantics.IsOpaqueDomain(parameter.Type)` is true, `IsModeledStruct(parameter.Type)` is false, and `ModeledNullableUnderlying(parameter.Type)` is null, next to the type-parameter branch. `IsOpaqueDomain` alone also includes modeled source structs and modeled nullable values, whose contents the IR can read; they need separate aliasing arguments and remain refused here.
2. `HasScalarSignature` already admits the result through `IsCallerStorageReference`, so no broader signature change is needed.
3. Leave field reads through the reference unmodeled. `IsSupportedFieldRead` already refuses a field of a non-modeled struct, so a read through the parameter abstains.

Soundness argument. A store through the reference is a write the caller can observe. The existing machinery already handles that for scalar and type-parameter references: a store counts as an argument write, forgets memory, and the final program pass forgets every other by-reference parameter. An opaque struct value has no internal structure the IR reads, so a whole-value store is an opaque store, and a field write through the reference cannot be modeled (it abstains). No new effect is introduced; the proposal only admits a shape the same machinery already covers for type parameters.

## Not in scope

- Modeled structs, modeled nullable values, and `in` parameters of struct type (848 in the third pass) need separate aliasing or read-only arguments.
- Reference returns (`ref` return) stay refused: `ref return` is its own label.
- Inlined frames keep their current rules. `WritesBackReferences` and `ShareReference` are unchanged.

## Verification plan

- Unit tests in `src/SharpProof.Frontend.Tests`: a `ref` struct parameter that is only stored, passed to an opaque call, and returned lowers; a field read through it abstains with the struct label; a callee that writes through it forgets memory (the same test shape as the type-parameter cases).
- Census: the `Ref parameter of struct` label should drop, and the new exact methods should be spot-checked against the corpus (Newtonsoft and Orleans first).
- Gate rerun over the 50 dumps. The denominator is unchanged, so the exact rate should rise by no more than the admitted methods.

## Initial measurement

An isolated run of the revised implementation over the existing Newtonsoft.Json dump classified the same 16,227 method entries as the prior one-repository run: both had 5,267 exact entries and no compile errors. Sixty entries remained inexact but received different labels after the signature was admitted; no entry changed exactness. The earlier run included the uncommitted conditional-attribute experiment, while the revised run used the original validator. `ContractApiUnavailable` stayed at 7,601. This is one repository, not a full-corpus measurement.

## Deferred decision

Whether an opaque struct behaves like a type parameter for a *return* of the reference. This design keeps returns refused, so no decision is needed now; it is recorded so it is not decided by accident later.
