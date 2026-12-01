# External C# corpus submodules

`tests/oss-corpus/repos/` holds 50 popular C# repositories as git submodules. They are inputs for analyzer snapshot tests. Only the gitlinks are committed: the upstream source is never copied into this repository.

## What is pinned

| Pin | Where | How it is checked |
| --- | --- | --- |
| Source commit | Full SHA in the parent index (gitlink) and in [sources.json](sources.json) | `Update-OssCorpus.ps1` compares both with the checkout's `HEAD` |
| No moving branch | `.gitmodules` has no `branch` setting | `Update-OssCorpus.ps1` fails if one is added |
| Submodule clone | `.gitmodules` entry with `shallow = true` | `Update-OssCorpus.ps1` requires the flag and the URL |
| SDK image | `sdk` and `sdkDigest` in `sources.json`, written into each compose file as `image: ...@sha256:...` | `Update-OssCorpus.ps1` fails on a stale compose file |
| NuGet packages | `tests/oss-corpus/locks/<id>/**/packages.lock.json`, which record a content hash for each package | The build service restores with `--locked-mode` |
| NuGet audit | Disabled for every restore (`-p:NuGetAudit=false`) | Audit compares packages with the live advisory database, which changes over time, so it cannot be pinned |

Each repository has its own `builds/<id>/compose.yaml` with two services:

- `lock` restores with `--use-lock-file` and writes the lock files into `locks/<id>`. It needs network access and runs only when a pin changes.
- `build` copies the submodule into a private `/work` directory, restores with `--locked-mode` against the stored locks, and builds the targets in `sources.json`. It never writes into the submodule.

Compose files use `network_mode: bridge`, which matches the repository's root compose file. Each repository's NuGet cache is a separate named volume (`sp-oss-nuget-<id>`), so one repository's cache cannot change another's restore.

## Commands

```powershell
# Fetch the sources (shallow).
git submodule update --init --depth 1 tests/oss-corpus/repos/<id>

# Check the pins and the generated compose files.
pwsh tests/oss-corpus/Update-OssCorpus.ps1

# Regenerate the compose files after editing sources.json.
pwsh tests/oss-corpus/Update-OssCorpus.ps1 -Write

# Regenerate lock files (network), then build with the locks.
docker compose -f tests/oss-corpus/builds/<id>/compose.yaml run --rm lock
docker compose -f tests/oss-corpus/builds/<id>/compose.yaml run --rm build
```

## Verified builds

All 50 `build` services pass against the checked-in lock files, with `--locked-mode` and `Release` configuration. Each row names the solution or project files built. Full commit SHAs are in [sources.json](sources.json).

| Id | Repository | Pinned commit | SDK | Build targets |
| --- | --- | --- | --- | --- |
| jellyfin | [jellyfin/jellyfin](https://github.com/jellyfin/jellyfin) | 51a3e2d462f9 | 10.0.404 | `Jellyfin.slnx` |
| semantic-kernel | [microsoft/semantic-kernel](https://github.com/microsoft/semantic-kernel) | e370432d6881 | 11.0.100 | `dotnet/SK-dotnet.slnx` |
| ilspy | [icsharpcode/ILSpy](https://github.com/icsharpcode/ILSpy) | 3168da6b8f5d | 11.0.100 | `ILSpy.slnx` |
| lean | [QuantConnect/Lean](https://github.com/QuantConnect/Lean) | c1c7ef32ed2c | 11.0.100 | `QuantConnect.Lean.sln` |
| jasontaylordev-cleanarchitecture | [jasontaylordev/CleanArchitecture](https://github.com/jasontaylordev/CleanArchitecture) | f7f977156ccf | 10.0.100 | `src/Web/Web.csproj` |
| ardalis-cleanarchitecture | [ardalis/CleanArchitecture](https://github.com/ardalis/CleanArchitecture) | 7aa766ab5d66 | 11.0.100 | `Clean.Architecture.slnx` |
| dapper | [DapperLib/Dapper](https://github.com/DapperLib/Dapper) | b5e17f95e19a | 10.0.102 | `Dapper.slnx` |
| sonarr | [Sonarr/Sonarr](https://github.com/Sonarr/Sonarr) | 03f822c78293 | 10.0.404 | `src/Sonarr.sln` |
| openra | [OpenRA/OpenRA](https://github.com/OpenRA/OpenRA) | b70cab2b43d8 | 11.0.100 | `OpenRA.slnx` |
| jackett | [Jackett/Jackett](https://github.com/Jackett/Jackett) | 4ff11ca6dc23 | 11.0.100 | `src/Jackett.sln` |
| radarr | [Radarr/Radarr](https://github.com/Radarr/Radarr) | 401f1afbf47a | 10.0.404 | `src/Radarr.sln` |
| abp | [abpframework/abp](https://github.com/abpframework/abp) | 4c9fce62628d | 11.0.100 | `framework/Volo.Abp.slnx` |
| polly | [App-vNext/Polly](https://github.com/App-vNext/Polly) | b00fab782b80 | 11.0.100 | `Polly.slnx` |
| questpdf | [QuestPDF/QuestPDF](https://github.com/QuestPDF/QuestPDF) | ab87299addea | 11.0.100 | `src/dotnet/library/QuestPDF.slnx` |
| modular-monolith-with-ddd | [kgrzybek/modular-monolith-with-ddd](https://github.com/kgrzybek/modular-monolith-with-ddd) | 91c8ef24b4cb | 11.0.100 | `src/API/CompanyName.MyMeetings.API/CompanyName.MyMeetings.API.csproj` |
| archisteamfarm | [JustArchiNET/ArchiSteamFarm](https://github.com/JustArchiNET/ArchiSteamFarm) | ec8b1b7933bc | 11.0.100 | `ArchiSteamFarm.slnx` |
| discordchatexporter | [Tyrrrz/DiscordChatExporter](https://github.com/Tyrrrz/DiscordChatExporter) | 399a28806dd2 | 11.0.100 | `DiscordChatExporter.slnx` |
| kavita | [Kareadita/Kavita](https://github.com/Kareadita/Kavita) | 7fcf1085a535 | 10.0.404 | `Kavita.sln` |
| garnet | [microsoft/garnet](https://github.com/microsoft/garnet) | ff769f86e0ca | 10.0.404 | `Garnet.slnx` |
| mediatr | [LuckyPennySoftware/MediatR](https://github.com/LuckyPennySoftware/MediatR) | 1fad4c7a35c8 | 11.0.100 | `MediatR.slnx` |
| spectre-console | [spectreconsole/spectre.console](https://github.com/spectreconsole/spectre.console) | 04b5dac6398d | 11.0.100 | `src/Spectre.Console.slnx` |
| benchmarkdotnet | [dotnet/BenchmarkDotNet](https://github.com/dotnet/BenchmarkDotNet) | 9c8632c6eaf0 | 11.0.100 | `BenchmarkDotNet.slnx` |
| newtonsoft-json | [JamesNK/Newtonsoft.Json](https://github.com/JamesNK/Newtonsoft.Json) | 52fa3aef1f2c | 11.0.100 | `Src/Newtonsoft.Json.slnx` |
| eshop | [dotnet/eShop](https://github.com/dotnet/eShop) | 3c6e531a6063 | 11.0.100 | `src/Basket.API/Basket.API.csproj`, `src/Catalog.API/Catalog.API.csproj`, `src/Ordering.API/Ordering.API.csproj`, `src/Identity.API/Identity.API.csproj`, `src/WebApp/WebApp.csproj`, `src/Webhooks.API/Webhooks.API.csproj`, `src/OrderProcessor/OrderProcessor.csproj`, `src/PaymentProcessor/PaymentProcessor.csproj`, `tests/Basket.UnitTests/Basket.UnitTests.csproj`, `tests/Ordering.UnitTests/Ordering.UnitTests.csproj`, `tests/Application.UnitTests/Application.UnitTests.csproj` |
| orleans | [dotnet/orleans](https://github.com/dotnet/orleans) | 4e887e9c914a | 11.0.100 | `Orleans.slnx` |
| mudblazor | [MudBlazor/MudBlazor](https://github.com/MudBlazor/MudBlazor) | 2698fe74f41a | 11.0.100 | `src/MudBlazor.slnx` |
| nopcommerce | [nopSolutions/nopCommerce](https://github.com/nopSolutions/nopCommerce) | bd289c4feab9 | 10.0.401 | `src/NopCommerce.sln` |
| automapper | [LuckyPennySoftware/AutoMapper](https://github.com/LuckyPennySoftware/AutoMapper) | 79d10deec588 | 11.0.100 | `AutoMapper.slnx` |
| hangfire | [HangfireIO/Hangfire](https://github.com/HangfireIO/Hangfire) | 8bedc72533ad | 11.0.100 | `Hangfire.sln` |
| restsharp | [restsharp/RestSharp](https://github.com/restsharp/RestSharp) | 6da3160c6a20 | 11.0.100 | `RestSharp.slnx` |
| fluentvalidation | [FluentValidation/FluentValidation](https://github.com/FluentValidation/FluentValidation) | 5903fa65863e | 10.0.404 | `FluentValidation.sln` |
| bogus | [bchavez/Bogus](https://github.com/bchavez/Bogus) | 6ece18c5c226 | 10.0.404 | `Source/Bogus.sln` |
| refit | [reactiveui/refit](https://github.com/reactiveui/refit) | 2139901d7e42 | 11.0.100 | `src/Refit.slnx` |
| litedb | [litedb-org/LiteDB](https://github.com/litedb-org/LiteDB) | b3c440623190 | 11.0.100 | `LiteDB/LiteDB.csproj` |
| n-m3u8dl-re | [nilaoda/N_m3u8DL-RE](https://github.com/nilaoda/N_m3u8DL-RE) | 739eb8572d8a | 11.0.100 | `src/N_m3u8DL-RE.sln` |
| ocelot | [ThreeMammals/Ocelot](https://github.com/ThreeMammals/Ocelot) | 5f4e9b5091ca | 11.0.100 | `Ocelot.slnx` |
| serilog | [serilog/serilog](https://github.com/serilog/serilog) | 43105b350953 | 10.0.404 | `src/Serilog/Serilog.csproj`, `test/Serilog.Tests/Serilog.Tests.csproj` |
| elsa-core | [elsa-workflows/elsa-core](https://github.com/elsa-workflows/elsa-core) | 73db83b9c465 | 10.0.404 | `Elsa.sln` |
| btcpayserver | [btcpayserver/btcpayserver](https://github.com/btcpayserver/btcpayserver) | 53fa0baf24b6 | 11.0.100 | `btcpayserver.sln` |
| masstransit | [MassTransit/MassTransit](https://github.com/MassTransit/MassTransit) | d9f61f764c80 | 11.0.100 | `MassTransit.sln` |
| nswag | [RicoSuter/NSwag](https://github.com/RicoSuter/NSwag) | 9fa77c87ad26 | 11.0.100 | `src/NSwag.Core/NSwag.Core.csproj`, `src/NSwag.Generation/NSwag.Generation.csproj`, `src/NSwag.Generation.AspNetCore/NSwag.Generation.AspNetCore.csproj`, `src/NSwag.CodeGeneration.CSharp/NSwag.CodeGeneration.CSharp.csproj`, `src/NSwag.CodeGeneration.TypeScript/NSwag.CodeGeneration.TypeScript.csproj`, `src/NSwag.ConsoleCore/NSwag.ConsoleCore.csproj` |
| prowlarr | [Prowlarr/Prowlarr](https://github.com/Prowlarr/Prowlarr) | 67d2bfd4e7dc | 10.0.404 | `src/Prowlarr.sln` |
| reactive | [dotnet/reactive](https://github.com/dotnet/reactive) | d257d1b58fe3 | 11.0.100 | `AsyncRx.NET/AsyncRx.NET.slnx` |
| cap | [dotnetcore/CAP](https://github.com/dotnetcore/CAP) | a4f8cd3605a5 | 11.0.100 | `CAP.sln` |
| quartznet | [quartznet/quartznet](https://github.com/quartznet/quartznet) | e5f68a92bccc | 11.0.100 | `Quartz.slnx` |
| language-ext | [louthy/language-ext](https://github.com/louthy/language-ext) | 54d27a2d76cf | 11.0.100 | `LanguageExt.Core/LanguageExt.Core.csproj` |
| messagepack | [MessagePack-CSharp/MessagePack-CSharp](https://github.com/MessagePack-CSharp/MessagePack-CSharp) | c633b45a2274 | 10.0.300 | `MessagePack.sln` |
| faster | [microsoft/FASTER](https://github.com/microsoft/FASTER) | 332ea7da532a | 11.0.100 | `cs/FASTER.sln` |
| actions-runner | [actions/runner](https://github.com/actions/runner) | 4812b901a6bf | 11.0.100 | `src/Runner.Listener/Runner.Listener.csproj`, `src/Runner.Worker/Runner.Worker.csproj` |
| stateless | [dotnet-state-machine/stateless](https://github.com/dotnet-state-machine/stateless) | 56bc787b89bc | 11.0.100 | `Stateless.sln` |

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

## Adding or replacing a repository

1. `git submodule add --depth 1 https://github.com/<owner>/<repo>.git tests/oss-corpus/repos/<id>`, then set `shallow = true` in that section of `.gitmodules`.
2. Add an entry to `sources.json` with the commit, a stable `sdk` version and its digest, and the targets.
3. Run `Update-OssCorpus.ps1 -Write`, then the lock service, then the build service.
4. Run `Update-OssCorpus.ps1` (without `-Write`) to confirm the pins.

## Limits

- Builds are compile-only. Tests are not run, and the snapshot comparison is future work.
- Lock files pin NuGet content at the time the lock service ran. If nuget.org deletes a package, the locked restore fails rather than picking another version.
- The lock files total about 76 MB. `locks/elsa-core` (about 29 MB) and `locks/abp` (about 17 MB) account for most of it, because those solutions contain the most projects.
- Some repositories contain CRLF files that `.gitattributes` marks `eol=lf`. Git reports those checkouts as modified, but the bytes match the pinned commit.
