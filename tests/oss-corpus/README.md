# External C# corpus submodules

`tests/oss-corpus/repos/` holds 500 popular C# repositories as git submodules. They are inputs for analyzer snapshot tests. Only the gitlinks are committed: the upstream source is never copied into this repository. All 500 build on Linux with their locked packages.

## What is pinned

The gitlinks identify the upstream commits. [sources.json](sources.json) records SDK images and build inputs for the recorded audit. The `locks/` directory contains the corresponding NuGet dependency graphs. The generated Compose services and build scripts have been retired.

## Selection

The starting list is the highest-starred C# repositories from a GitHub search (`language:csharp`, sorted by stars). Candidates were dropped for these reasons:

- **Prerelease SDK with no published image.** `dotnet/aspnetcore`, `dotnet/runtime`, `dotnet/efcore`, `dotnet/yarp` and `dotnet/machinelearning` pin a .NET 12 prerelease in `global.json`. MCR publishes no image for that version, so their builds cannot be pinned by digest.
- **Archived.** For example `dotnet-architecture/eShopOnWeb` and `dnSpy`.
- **Windows desktop or mobile only,** judged from each repository's description and project files: WPF, WinForms, WinUI and MAUI applications.
- **Failed to build on Linux with the pinned SDK,** found by building each candidate:
  - `PowerShell/PowerShell`: `git describe` runs during the build, and the copy has no git history or tags.
  - `bitwarden/server`: `RustSdk` runs `cargo`, which the SDK image does not provide.
  - `dotnet/roslyn`: restore reports packages with no versions in its feeds (NU1102), and its lock set drifts between runs (NU1004).
  - `monogame/MonoGame`: it compiles sources from `ThirdParty/StbImageSharp` and `ThirdParty/StbImageWriteSharp`, which are not in the checkout.
  - `TechnitiumSoftware/DnsServer`: it references `../../TechnitiumLibrary/bin/TechnitiumLibrary.Net.dll`, which is outside this repository.
  - `SixLabors/ImageSharp`: it needs the nested submodule `shared-infrastructure`.
  - `Humanizer/Humanizer`: two analyzer projects in `src/Humanizer.Analyzers` share one `packages.lock.json`, so their lock files overwrite each other.
  - `AvaloniaUI/Avalonia`: `Avalonia.Build.Tasks` fails to compile under the locked restore (`XamlX` does not resolve). The cause was not diagnosed further.
  - `terminal-gui/Terminal.Gui`: GitVersion needs git history during the build.

Build targets are the solutions or projects in `sources.json`. Where a solution includes a project that cannot build on Linux with the pinned SDK, the target names only the projects that do build. Those repositories are:

- `modular-monolith-with-ddd`: the API project. The solution includes a SQL project that MSBuild.Sdk.SqlProj does not support on SDK 11.
- `eshop`: the API, web, and unit-test projects. The MAUI client is excluded.
- `nswag`: the core and generation libraries and the console. The WiX installer and Windows studio are excluded.
- `serilog`: the library and its tests. The NativeAOT test app is excluded.
- `litedb`: the main library. Its .NET Framework test projects fail to compile here.
- `language-ext`: the core library. The WPF samples are excluded.
- `actions-runner`: the listener and worker. The .NET Framework Windows service is excluded.
- `jasontaylordev-cleanarchitecture`: the web project. The Aspire AppHost needs an Aspire CLI bundle that is not in the image.
- `btk-akademi-aspnet-core-web-api`: `basics/basics.sln` is not built. Its projects use absolute `E:\` paths, which the locked restore cannot resolve (MSB3202).
- `csconsoleformat`: only the NoXaml libraries are built, for `netstandard2.0` (set through `TargetFramework`). The .NET Framework 3.5 and netstandard1.x targets fail to compile (cause not diagnosed), and the NoXaml test project targets `netcoreapp2.0`, which is out of support.
- `kogel-dapper-extension`: the six projects are listed instead of the solution, which references `Kogel.Dapper.Extension.MsSql.csproj`. The folder is `Mssql`, and the case mismatch fails on Linux's case-sensitive file system.
- `meziantou-analyzer`: only the `roslyn5.9` variants. The other variants share `packages.lock.json` with them, so their lock files overwrite each other (NU1004).
- `ooplesfinance-stockindicators`: the benchmark projects are not built; they fail with extern alias errors.
- `protobuf-net`: `Build.csproj`, the repository's CI entry. Its `BuildToolsSmokeTests` project needs a packed local feed (NU1301).
- `redis-om-dotnet`: the `Redis.OM.Vectorizers.AllMiniLML6V2` and `Resnet18` projects are not built. They embed model files that the checkout does not contain (CS1566).
- `wasmersharp`: `DesktopSample` is not built. It is a .NET Framework 4.7 desktop sample.

## Adding or replacing a repository

1. `git submodule add --depth 1 https://github.com/<owner>/<repo>.git tests/oss-corpus/repos/<id>`, then set `shallow = true` in that section of `.gitmodules`.
2. Add an entry to `sources.json` with the commit, a stable `sdk` version and its digest, and the targets.
3. Record the dependency graph and verify the source and package pins.

## Limits

- Builds are compile-only. Tests are not run. The audit can [compare its results with an earlier report](../../docs/analyzer-audit.md#compare-with-an-earlier-run).
- Lock files pin NuGet content at the time the lock service ran. If nuget.org deletes a package, the locked restore fails rather than picking another version.
- The lock files total about 148 MB. `locks/elsa-core` (about 27 MB) and `locks/abp` (about 16 MB) account for most of it, because those solutions contain the most projects.
- Some repositories contain CRLF files that `.gitattributes` marks `eol=lf`. Git reports those checkouts as modified, but the bytes match the pinned commit.
