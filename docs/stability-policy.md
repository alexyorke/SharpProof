# Diagnostic and contract stability policy

This document defines the compatibility and stability commitments for SharpProof's diagnostic identifiers, public contract API, and verification evidence schemas as the project moves from preview (`1.0.0-preview.x`) to `1.0`.

## Diagnostic identifier stability

SharpProof partitions its diagnostic identifiers into three namespaces:

- **`SPxxxx`** (`SP0001`–`SP0099`): Portable analyzer diagnostics and verifier build diagnostics (for example, `SP0024` for malformed contract syntax, `SP0027` for call-site precondition violations, `SP0047` for incomplete selected analysis, `SP0048` for declared assumptions, and `SP0051` for refuted contracts).
- **`SPCFxxxx`** (`SPCF0001`–`SPCF0011`): `[ContractFor]` companion declaration diagnostics.
- **`SPBxxx`** (`SPB001`–`SPB099`): MSBuild integration, host eligibility, and configuration errors.

Stability guarantees starting at `1.0`:

1. **No identifier reuse:** Once a diagnostic ID is shipped, it is never reassigned to a different meaning. Retired IDs remain permanently reserved in [AnalyzerReleases.Shipped.md](../src/SharpProof.Analyzer/AnalyzerReleases.Shipped.md).
2. **Severity stability:** Default severities of shipped diagnostics do not become stricter in patch releases. Moving an advisory or disabled rule to warning/error occurs only in a minor or major release with release-note callouts.
3. **Rule metadata continuity:** Stable `helpUri` anchors and SARIF 2.1.0 `ruleId` values (`SP0051`, `SP0047`, `SP0053`) remain consistent so CI gates and GitHub Code Scanning suppressions stay valid across upgrades.

## `SharpProof.Attributes` compatibility

`SharpProof.Attributes` is the only package that appears in runtime or downstream library dependency graphs:

- **Zero external dependencies:** Targets `net35`, `net40`, `net45`, `netstandard2.0` (`IsTrimmable=True`), and trim/NativeAOT-compatible `net8.0` (`IsTrimmable`, `IsAotCompatible`) with no third-party package dependencies.
- **Strong-named public identity:** Uses a stable, deliberately public strong-name key for `.NET Framework` compatibility; see [release constants](release-constants.md).
- **Binary and source compatibility:** Starting at `1.0`, existing attributes (`[NonNull]`, `[Positive]`, `[InRange]`, `[EnforcePure]`, `[ZeroAllocations]`, `[DoesNotThrow]`, `[AllowedExceptions]`, `[AllowedCapabilities]`, `[EffectContract]`, `[ContractFor]`) and `Contract` static members follow semantic versioning—no breaking removals or signature changes within `1.x`.
- **Library-author isolation:** Libraries referencing `SharpProof.Attributes` directly and `SharpProof.Verifier` with `PrivateAssets="all"` expose only `SharpProof.Attributes` to downstream consumers.

## Verification semantics and evidence schemas

- **Soundness invariant:** A claim is reported as `Proven` only when the SMT solver proves the modeled obligation without unmodeled gaps. Upgrades may turn an `Unknown` into `Proven` or `Refuted` as modeling expands, or turn a previously unsound edge case into `Unknown`, but never silently convert an unproven obligation into `Proven`.
- **Versioned evidence:** Worker request/result JSON carries explicit `ProtocolVersion`, `ManifestSchemaVersion`, and `CacheSchemaVersion` fields alongside the pinned `ApiSpecVersion` and `ApiSpecContentSha256`. Cache entries and cross-version comparisons reject incompatible schema or specification digests automatically.
- **SARIF and baseline schemas:** `dotnet sharpproof` exports standard SARIF `2.1.0` and baseline ratchet files with an explicit `schemaVersion` (`1`).

For version ownership, migration steps, and rollback guidance, see [upgrading](upgrading.md) and [release constants](release-constants.md).
