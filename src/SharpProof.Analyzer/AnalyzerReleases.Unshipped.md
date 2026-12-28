### New Rules

Rule ID | Category | Severity | Notes
-------|--------|--------|-----
SP0002 | Purity | Info | Reports `[EnforcePure]` methods whose observable purity is not proven.
SP0013 | Allocation | Info | Reserved for known allocations in `[ZeroAllocations]` methods; currently not emitted.
SP0015 | Capabilities | Info | Reserved for known capabilities outside `[AllowedCapabilities]`; currently not emitted.
SP0016 | Capabilities | Info | Reports capability contracts whose rich effect summary remains unknown.
SP0024 | Usage | Error | Reports malformed contract clauses, intrinsics, closed attributes, capability flags, exception types, and suppression or trust arguments.
SP0025 | Configuration | Error | Reports invalid supported analyzer options.
SP0027 | Contracts | Warning | Reports only compiler-bound call-site `Requires` preconditions that concretely replay as false; unknown or throwing evaluation is silent.
SP0030 | ExceptionFlow | Info | Reserved for escaping-exception violations; currently not emitted by the portable analyzer.
SP0045 | Allocation | Info | Reports `[ZeroAllocations]` contracts that could not be verified.
SP0046 | ExceptionFlow | Info | Reports exception contracts that could not be verified.
SP0047 | Verification | Info | Reports selected methods outside the supported analyzer subset.
SP0049 | Infrastructure | Error | Reports failure to emit the selected final compiler manifest.
SP0050 | Infrastructure | Error | Reports a referenced contract API assembly that could not be read to verify its payload.
SP0052 | Contracts | Warning | Reports a complete body summary that exceeds its declared `[EffectContract]`.
SP0060 | Resources | Disabled | Opt-in proven loop/cumulative array bounds or explicit Unknown reasons.
SP0061 | Documentation | Warning | Reports an XML documentation `<param>` or `<returns>` validation sentence that the declarations and runtime checks on the same value do not establish, or that no declaration or runtime check backs.
SP0062 | Documentation | Warning | Reports an OpenAPI 3 parameter bound or nullability that disagrees with the handler's runtime validation or its XML documentation.
SP0063 | Documentation | Info | Reports a bound or non-null requirement enforced at runtime that the XML documentation does not state.
SP0064 | Documentation | Info | Reports a validation claim a local model proposed from documentation that a person has not accepted or rejected, or that the model could not read as a claim.
SP0065 | Safety | Error | Requires proof of non-nullness at null suppression and implicit dereferences in strict builds.
SP0066 | Safety | Error | Reports calls to external methods without a resolved API specification.
SP0067 | Safety | Error | Checks Visual Basic eager Boolean evaluation, nullable comparisons and value conversions.
SP0068 | Safety | Error | Checks ValueTask consumption and access to incomplete results.
SP0069 | Safety | Error | Checks ownership of disposable resources and pooled buffers.
SP0070 | Safety | Error | Checks dropped results and success payload reads without a success guard.
SP0071 | Safety | Error | Checks blocking waits on captured continuations and asynchronous execution paths.
SP0072 | Safety | Error | Requires evidence excluding NaN in floating-point ordering.
SP0073 | Safety | Error | Reports out-of-range array indices on direct allocations.
SP0074 | Safety | Error | Reports conflicting shared accesses across task and parallel callbacks.
SP0075 | Safety | Error | Requires explicit coverage of project enum cases.
SP0076 | Safety | Error | Checks union initialization and value-type case boxing.
SP0077 | Safety | Error | Reports overlapping operations on a DbContext.
SP0078 | Safety | Error | Checks ownership, synchronization, COM wrappers and thread affinity.
SP0079 | Safety | Error | Checks exact decimal scale and coefficient bounds.
SP0080 | Safety | Error | Requires closed descendants and explicit union and hierarchy cases.
SPCF0001 | SharpProof.ContractFor.Usage | Error | Invalid ContractFor target.
SPCF0002 | SharpProof.ContractFor.Usage | Error | Duplicate ContractFor companion.
SPCF0003 | SharpProof.ContractFor.Usage | Error | Invalid ContractFor companion type.
SPCF0004 | SharpProof.ContractFor.Usage | Error | Missing ContractFor member.
SPCF0005 | SharpProof.ContractFor.Usage | Error | ContractFor member signature mismatch.
SPCF0006 | SharpProof.ContractFor.Usage | Error | Ambiguous ContractFor member.
SPCF0007 | SharpProof.ContractFor.Usage | Error | ContractFor member body required.
SPCF0008 | SharpProof.ContractFor.Usage | Error | Invalid ContractFor clause placement.
SPCF0009 | SharpProof.ContractFor.Usage | Error | ContractFor companion targets itself.
SPCF0010 | SharpProof.ContractFor.Usage | Error | Cyclic ContractFor relationship.
SPCF0011 | SharpProof.ContractFor.Usage | Error | Unsupported attribute on a ContractFor member.
