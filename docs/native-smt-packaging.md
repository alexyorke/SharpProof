# Native SMT packaging

SharpProof ships an exact-version three-package graph:

`SharpProof -> SharpProof.Verifier -> SharpProof.Attributes`

Consumers install only `SharpProof`. NuGet restores the exact-version dependencies automatically, and the package enables strict full verification without SharpProof configuration properties. Keep this standard reference without `PrivateAssets="all"` so the transitive application contract dependency propagates. `SharpProof.Verifier` remains a compatibility entrypoint with the same defaults. Explicit advisory/off settings opt out of the default strict verifier.

Attributes supplies the application API. SharpProof is the standard entrypoint; Verifier owns the analyzer, compiler collector, managed implementation closure, build tooling, localized resources (13 standard .NET SDK / Visual Studio locales), and compressed worker/native payloads. The graph is cycle-free and supports Windows (x64, ARM64, x86), macOS (ARM64, x64), Linux (`glibc` 2.17+ and Alpine/`musl`, x64 and ARM64), and FreeBSD 14+ (x64, ARM64), as well as the canonical Linux container.

## Layout and isolation

The Verifier implementation package has analyzer and code-fix entry assemblies (plus 13-locale satellite resources) under `tools/analyzers/dotnet/cs`, shared managed implementations under `tools/shared/netstandard2.0`, shared worker dependencies (`Microsoft.Z3.dll` and `SharpProof.Smt.dll`) under `tools/shared/worker`, and the collector under `tools/collector`, alongside its native verification payload. Main SharpProof restores that complete implementation transitively. Advisory/off opt-outs change execution rather than installing a separate portable package graph.

The verifier package puts multi-targeted build tasks and worker assemblies under `tools/net6`, `tools/net8`, and `tools/net10`, plus the full-framework/Mono MSBuild out-of-process task bridge under `tools/net472`. It packages Brotli-11 compressed (`.br`) architecture-specific native Z3 4.12.2 libraries for all 11 RIDs under:

- `tools/native/linux-x64/libz3.so.br` and `tools/native/linux-arm64/libz3.so.br`
- `tools/native/linux-musl-x64/libz3.so.br` and `tools/native/linux-musl-arm64/libz3.so.br`
- `tools/native/freebsd-x64/libz3.so.br` and `tools/native/freebsd-arm64/libz3.so.br`
- `tools/native/win-x64/libz3.dll.br`, `tools/native/win-arm64/libz3.dll.br`, and `tools/native/win-x86/libz3.dll.br`
- `tools/native/osx-arm64/libz3.dylib.br` and `tools/native/osx-x64/libz3.dylib.br`

The authoritative layouts are [SharpProof.nuspec](../src/SharpProof.Package/SharpProof.nuspec) and [SharpProof.Verifier.nuspec](../src/SharpProof.Verifier/SharpProof.Verifier.nuspec). It does not duplicate application Attributes compile assets or portable analyzer discovery entries.

Implementation assemblies are tool payloads, not supported application compile APIs.

## Pinned Z3 closure

[eng/container/toolchain.json](../eng/container/toolchain.json) owns Z3 version 4.12.2, native build/archive provenance, managed/native hashes, and byte sizes. Linux `glibc` x64 and ARM64 use pinned `manylinux2014` wheel payloads; Windows x64/ARM64/x86, Alpine/`musl` x64/ARM64, and FreeBSD 14+ x64/ARM64 payloads are cross-built from pinned Z3 source and audited for architecture and imports (Windows and `musl` payloads link their C++ runtime statically, so consumers need no separate Visual C++ redistributable or external `libstdc++`). The Dockerfile verifies pinned inputs; binaries are not checked into source. Native ABI qualification runs against the exact packed artifacts; compilation and import audits alone do not establish that qualification.

Before a native context is created, the host resolves the architecture-matched payload and validates both exact byte length and SHA-256 digest against the pinned toolchain metadata. Compressed `.br` payloads decompress on demand with bounded streaming into a SHA-256-keyed local cache (atomic rename, full digest check on extraction and open) located under `SHARPPROOF_NATIVE_CACHE_DIR` / `<SharpProofNativeCacheDir>` when configured, or the platform user cache (`%LOCALAPPDATA%\SharpProof\native` on Windows, `$XDG_CACHE_HOME/sharpproof/native` or `~/.cache/sharpproof/native` on Unix, with temp fallback). Ambient system libraries never substitute for the pinned payload.

The archive pins, managed `Microsoft.Z3.dll` files, and native `libz3.so`/`libz3.dll`/`libz3.dylib` files are distinct checks. Keep them synchronized when changing the payload. The package uses the Linux archive's managed assembly under `tools/shared/worker` for its common worker closure; the release's native Windows and macOS smoke consumers exercise compatibility on those runners.

The worker is framework-dependent and ships for `net6.0`, `net8.0`, and `net10.0`, using the installed .NET runtime's framework libraries (including JSON serialization and encoding). Its dependency manifest and runtime configuration are packaged together under `tools/net6`, `tools/net8`, and `tools/net10`; preserve that complete managed/native closure when validating package layout and native consumers.

## Execution boundary

Full verification requires SDK 8.0.400+ (selecting `tools/net8` on .NET 8/9 and `tools/net10` on .NET 10+, with `tools/net6` available for .NET 6/7 runtimes) in the canonical Linux amd64 container or on native Windows (x64, ARM64, x86), macOS (ARM64, x64), Linux (`glibc` 2.17+ and Alpine/`musl`, x64 and ARM64), or FreeBSD 14+ (x64, ARM64). It uses Core MSBuild, Windows/Mono full-framework MSBuild 17.11+ via `tools/net472`, or SDK-style Windows MSBuild 18+ with the out-of-process `.NET` `TaskHostFactory` bridge (which requires SDK 10.0.100+). Full-host qualification requires successful completed actual `MSBuild.exe` CI runs against the exact source/artifacts. The bridge has package-registration and host-selection tests, but the current workflow does not run `MSBuild.exe` or separate native ARM64/musl/FreeBSD consumers. Those routes require separate exact-artifact qualification. See [legacy compatibility](legacy-compatibility.md) and the [support matrix](preview-support.md) for compiler, filesystem, `glibc`/`musl`, and native runtime restrictions. Build tasks and launcher bound execution and termination; Docker supplies the outer CPU/memory boundary only for container verification. Worker query, method, project, and construction budgets remain separate.

The worker consumes the sealed compiler artifact, not a source reparse. Current protocol/schema ownership is listed in [release constants](release-constants.md). See [SMT lifecycle](smt-lifecycle.md) for evidence, replay, and cancellation.

## Package validation and release

`tooling pack -Configuration Release` requires clean exact-commit source, builds the package graph, and validates packed layouts and metadata. The core set contains three main packages and two symbol packages (Attributes and Verifier) at one version; the facade has no symbols. The release also packs the three optional developer packages separately.

Package tests cover entrypoint/layout separation, dependency ranges, source/repository metadata, native closure, and actual analyzer/verifier behavior in the canonical container.

The tag workflow requires the exact-feed package tests and one native smoke job each on `windows-latest` and `macos-latest`, then publishes the package job's artifacts with `dotnet nuget push --skip-duplicate`. It does not define a native job for every packaged architecture or a native Linux ARM64 job. Duplicate skipping does not establish that an existing remote package has identical bytes. See [release process](../eng/release/README.md).
