# External C# corpus submodules

`tests/oss-corpus/repos/` holds 500 popular C# repositories as git submodules. They are inputs for analyzer snapshot tests. Only the gitlinks are committed: the upstream source is never copied into this repository. All 500 build on Linux with their locked packages.

## What is pinned

| Pin | Where | How it is checked |
| --- | --- | --- |
| Source commit | Full SHA in the parent index (gitlink) and in [sources.json](sources.json) | `Update-OssCorpus.ps1` compares both with the checkout's `HEAD` |
| No moving branch | `.gitmodules` has no `branch` setting | `Update-OssCorpus.ps1` fails if one is added |
| Submodule clone | `.gitmodules` entry with `shallow = true` | `Update-OssCorpus.ps1` requires the flag and the URL |
| SDK image | `sdk` and `sdkDigest` in `sources.json`, written into each compose file as `image: ...@sha256:...` | `Update-OssCorpus.ps1` fails on a stale compose file |
| NuGet packages | `tests/oss-corpus/locks/<id>/**/packages.lock.json`, which record a content hash for each package | The build service restores with `--locked-mode` |
| NuGet audit | Disabled for every restore (`-p:NuGetAudit=false`) | Audit compares packages with the live advisory database, which changes over time, so it cannot be pinned |
| Build hooks | `msbuildProperties`, `prepare` and `sdk` tags in `sources.json`, with the scripts under `build/` | `Update-OssCorpus.ps1` checks each hook name and property syntax |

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

## Build hooks

Each repository can set these optional fields in `sources.json`. `Update-OssCorpus.ps1 -Write` copies them into the compose file, and `build/build-project.sh` applies them in both the lock and build services.

- `msbuildProperties`: a list of `Name=Value` pairs, passed to every restore and build as `-p:Name=Value`.
  - steeltoe sets `ConfigurationSchemaGeneratorEnabled=false`. The schema generator runs on .NET 10 and needs the ASP.NET Core 10 runtime, which the image lacks.
  - aelf sets `BuildInParallel=false`. Its two target frameworks of `AElf.Types` both regenerate `Protobuf/Generated`, and building them in parallel deletes files the other still compiles.
  - csconsoleformat sets `TargetFramework=netstandard2.0`. See [Selection](#selection).
- `prepare`: the name of a script in [build/prepare](build/prepare). The build copy (`/work/src`) sources it before restore, so it can change `PATH` and create files. The submodule is never modified.
  - `git-snapshot` gives the build copy a one-commit git repository. TurnerSoftware.BuildVersioning (quickenshtein) and GitVersion (mockaco) read version information from git and fail without it.
  - `aelf` installs `unzip` and downloads protoc 3.19.4 and `contract_csharp_plugin` v1.0.3 from their GitHub releases. Each archive must match a SHA-256 pinned in the script before it is unpacked. The plugin goes into `scripts/`, where the repository's `download_binary.sh` finds it and skips its own unverified download.
- `sdk` may carry a distribution tag, such as `6.0.428-1-jammy-amd64`. quickenshtein uses the SDK 6 image because its BuildVersioning tool refuses to run without a .NET 5 or 6 runtime.

The .NET Framework rule is not a per-repository setting. It applies to every repository. Projects that target `.NETFramework` need reference assemblies, which the Linux SDK does not ship (MSB3644). [build/netfx-reference-assemblies.targets](build/netfx-reference-assemblies.targets) adds the NuGet package `Microsoft.NETFramework.ReferenceAssemblies` 1.0.3 to each such project that does not already reference it. Legacy projects that use `packages.config` or a non-SDK project file are not covered; they cannot produce a lock file.

## Verified builds

500 `build` services pass against the checked-in lock files, with `--locked-mode` and `Release` configuration. The initial 100 were built on 2026-12-09 and the remaining 400 were verified on 2026-12-26. Each row names the solution or project files built. Full commit SHAs are in [sources.json](sources.json).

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
| nhapi | [nHapiNET/nHapi](https://github.com/nHapiNET/nHapi) | 5b3865a5aaf7 | 10.0.404 | `nHapi.sln` |
| emailvalidation | [jstedfast/EmailValidation](https://github.com/jstedfast/EmailValidation) | e8671e2d8526 | 11.0.100 | `EmailValidation.sln` |
| unicode-net | [neosmart/unicode.net](https://github.com/neosmart/unicode.net) | 56a5729dd1ba | 11.0.100 | `Unicode.sln` |
| dnstube | [drittich/DnsTube](https://github.com/drittich/DnsTube) | 37a37c8131e6 | 10.0.100 | `DnsTubeService.sln` |
| blazor-diagrams | [Blazor-Diagrams/Blazor.Diagrams](https://github.com/Blazor-Diagrams/Blazor.Diagrams) | 9088b9a11759 | 11.0.100 | `Blazor.Diagrams.sln` |
| retina | [m-ender/retina](https://github.com/m-ender/retina) | 6a7231c5b3d1 | 11.0.100 | `Retina/Retina.sln` |
| smidge | [Shazwazza/Smidge](https://github.com/Shazwazza/Smidge) | d129e4c61233 | 11.0.100 | `Smidge.slnx` |
| mongodb-generic-repository | [alexandre-spieser/mongodb-generic-repository](https://github.com/alexandre-spieser/mongodb-generic-repository) | 0c20dfca3894 | 11.0.100 | `MongoDbGenericRepository/MongoDbGenericRepository.csproj` |
| jellyfin-plugin-localrecs | [rdpharr/jellyfin-plugin-localrecs](https://github.com/rdpharr/jellyfin-plugin-localrecs) | 89190f20f5c8 | 11.0.100 | `Jellyfin.Plugin.LocalRecs.sln` |
| dsharpplus | [DSharpPlus/DSharpPlus](https://github.com/DSharpPlus/DSharpPlus) | 95ac2634b072 | 11.0.100 | `DSharpPlus.slnx` |
| bencodenet | [Krusen/BencodeNET](https://github.com/Krusen/BencodeNET) | 161e817295b6 | 11.0.100 | `BencodeNET.sln` |
| mqttmultimeter | [chkr1011/mqttMultimeter](https://github.com/chkr1011/mqttMultimeter) | 6e41884b28d5 | 11.0.100 | `Source/mqttMultimeter.sln` |
| animatedgif | [mrousavy/AnimatedGif](https://github.com/mrousavy/AnimatedGif) | 6e8b404f2e70 | 11.0.100 | `AnimatedGif/AnimatedGif.csproj`, `AnimatedGif.ImageSharp/AnimatedGif.ImageSharp.csproj` |
| made-net | [MADE-Apps/MADE.NET](https://github.com/MADE-Apps/MADE.NET) | d126139743f4 | 10.0.200 | `MADE.NET.sln` |
| blazorbootstrap | [vikramlearning/blazorbootstrap](https://github.com/vikramlearning/blazorbootstrap) | 070c56f4065e | 11.0.100 | `blazorbootstrap.sln` |
| pdfsharpcore | [ststeiger/PdfSharpCore](https://github.com/ststeiger/PdfSharpCore) | d6ac8b092129 | 11.0.100 | `PdfSharpCore.sln` |
| ha-kafka-net | [leosperry/ha-kafka-net](https://github.com/leosperry/ha-kafka-net) | 872b93716684 | 11.0.100 | `HaKafkaNet.sln` |
| ooplesfinance-stockindicators | [Ooples-Finance-LLC/OoplesFinance.StockIndicators](https://github.com/Ooples-Finance-LLC/OoplesFinance.StockIndicators) | fe5bbe0c4f60 | 11.0.100 | `src/OoplesFinance.StockIndicators.csproj`, `tests/OoplesFinance.StockIndicators.Tests.Unit.csproj` |
| redis-om-dotnet | [redis/redis-om-dotnet](https://github.com/redis/redis-om-dotnet) | 4c70110a1239 | 11.0.100 | `src/Redis.OM/Redis.OM.csproj`, `src/Redis.OM.Vectorizers/Redis.OM.Vectorizers.csproj`, `test/Redis.OM.Unit.Tests/Redis.OM.Unit.Tests.csproj` |
| snapx | [SnapXL/SnapX](https://github.com/SnapXL/SnapX) | 5d6277cf8111 | 10.0.100 | `SnapX.slnx` |
| redlock-net | [samcook/RedLock.net](https://github.com/samcook/RedLock.net) | dcfe373b3e28 | 11.0.100 | `RedLock.net.sln` |
| wasmersharp | [migueldeicaza/WasmerSharp](https://github.com/migueldeicaza/WasmerSharp) | 19f64d409202 | 11.0.100 | `WasmerSharp/WasmerSharp.csproj`, `Tests/CoreSample/CoreSample.csproj`, `StandaloneSample/StandaloneSample.csproj` |
| mockaco | [natenho/Mockaco](https://github.com/natenho/Mockaco) | 168cbbe5663d | 11.0.100 | `Mockaco.sln` |
| saunter | [asyncapi/saunter](https://github.com/asyncapi/saunter) | e5b9d7b7cbb4 | 11.0.100 | `Saunter.sln` |
| aelf | [AElfProject/AElf](https://github.com/AElfProject/AElf) | 9f729e24210c | 8.0.403 | `AElf.sln` |
| docusign-esign-csharp-client | [docusign/docusign-esign-csharp-client](https://github.com/docusign/docusign-esign-csharp-client) | 04a3645e6b3f | 11.0.100 | `sdk/src/DocuSign.eSign/DocuSign.eSign.csproj` |
| theresa3rd-bot | [GardenHamster/Theresa3rd-Bot](https://github.com/GardenHamster/Theresa3rd-Bot) | 07aff6b5ef48 | 11.0.100 | `Theresa3rd-Bot/Theresa3rd-Bot.sln` |
| n-tier-architecture | [nuyonu/N-Tier-Architecture](https://github.com/nuyonu/N-Tier-Architecture) | c80d9aba51d0 | 11.0.100 | `N-Tier.sln` |
| conductor | [danielgerlag/conductor](https://github.com/danielgerlag/conductor) | 2424672666a7 | 11.0.100 | `Conductor.sln` |
| modernuo | [modernuo/ModernUO](https://github.com/modernuo/ModernUO) | 61fb517b0c00 | 11.0.100 | `Projects/BuildTool/BuildTool.csproj`, `ModernUO.slnx` |
| consoleframework | [igor-kostromin/consoleframework](https://github.com/igor-kostromin/consoleframework) | b8349c7cac44 | 11.0.100 | `ConsoleFramework.sln` |
| security-identity | [NetDevPack/Security.Identity](https://github.com/NetDevPack/Security.Identity) | c3a8391a6756 | 10.0.100 | `NetDevPack.Identity.sln` |
| quickenshtein | [Turnerj/Quickenshtein](https://github.com/Turnerj/Quickenshtein) | b9aed9f85112 | 6.0.428-1-jammy-amd64 | `src/Quickenshtein/Quickenshtein.csproj`, `tests/Quickenshtein.Tests/Quickenshtein.Tests.csproj` |
| opendirectorydownloader | [KoalaBear84/OpenDirectoryDownloader](https://github.com/KoalaBear84/OpenDirectoryDownloader) | f6a7709eb433 | 11.0.100 | `src/OpenDirectoryDownloader.Core/OpenDirectoryDownloader.Core.csproj`, `src/OpenDirectoryDownloader.Parsing/OpenDirectoryDownloader.Parsing.csproj`, `src/OpenDirectoryDownloader.Storage/OpenDirectoryDownloader.Storage.csproj`, `src/OpenDirectoryDownloader.GoogleDrive/OpenDirectoryDownloader.GoogleDrive.csproj`, `src/OpenDirectoryDownloader.Server/OpenDirectoryDownloader.Server.csproj`, `src/OpenDirectoryDownloader/OpenDirectoryDownloader.csproj`, `src/OpenDirectoryDownloader.Tests/OpenDirectoryDownloader.Tests.csproj` |
| minecraft-mod-language-package | [CFPAOrg/Minecraft-Mod-Language-Package](https://github.com/CFPAOrg/Minecraft-Mod-Language-Package) | 80ab947d2d58 | 11.0.100 | `Minecraft-Mod-Language-Package.sln` |
| rabbitmq-stream-dotnet-client | [rabbitmq/rabbitmq-stream-dotnet-client](https://github.com/rabbitmq/rabbitmq-stream-dotnet-client) | be64391df781 | 11.0.100 | `Build.csproj` |
| fastgenericnew | [Nyrest/FastGenericNew](https://github.com/Nyrest/FastGenericNew) | 7ef6200a92d0 | 11.0.100 | `FastGenericNew.sln` |
| eveneum | [Eveneum/Eveneum](https://github.com/Eveneum/Eveneum) | 70b52d44ee08 | 11.0.100 | `Eveneum.slnx` |
| xmtool | [softwaiter/Xmtool](https://github.com/softwaiter/Xmtool) | cb51c674f0ae | 11.0.100 | `Xmtool.sln` |
| kogel-dapper-extension | [kogel-net/Kogel.Dapper.Extension](https://github.com/kogel-net/Kogel.Dapper.Extension) | 6c8d64ce7f82 | 11.0.100 | `Kogel.Dapper.Extension/Kogel.Dapper.Extension.csproj`, `Kogel.Repository/Kogel.Repository.csproj`, `Kogel.Dapper.Extension.Mssql/Kogel.Dapper.Extension.Mssql.csproj`, `Kogel.Dapper.Extension.MySql/Kogel.Dapper.Extension.MySql.csproj`, `Kogel.Dapper.Extension.Oracle/Kogel.Dapper.Extension.Oracle.csproj`, `Kogel.Dapper.Extension.SQLite/Kogel.Dapper.Extension.SQLite.csproj` |
| protobuf-net | [protobuf-net/protobuf-net](https://github.com/protobuf-net/protobuf-net) | d3112d3a3f8e | 10.0.201 | `Build.csproj` |
| csconsoleformat | [Athari/CsConsoleFormat](https://github.com/Athari/CsConsoleFormat) | 44c47d51f4d7 | 11.0.100 | `Alba.CsConsoleFormat/Alba.CsConsoleFormat-NoXaml.csproj`, `Alba.CsConsoleFormat.ColorfulConsole/Alba.CsConsoleFormat.ColorfulConsole-NoXaml.csproj` |
| meziantou-analyzer | [meziantou/Meziantou.Analyzer](https://github.com/meziantou/Meziantou.Analyzer) | b4eea6aa369f | 11.0.100 | `src/Meziantou.Analyzer/Meziantou.Analyzer.roslyn5.9.csproj`, `src/Meziantou.Analyzer.CodeFixers/Meziantou.Analyzer.CodeFixers.roslyn5.9.csproj`, `tests/Meziantou.Analyzer.Test/Meziantou.Analyzer.Test.roslyn5.9.csproj` |
| websocketlistener | [vtortola/WebSocketListener](https://github.com/vtortola/WebSocketListener) | 3464f80bf6f7 | 11.0.100 | `vtortola.WebSockets/vtortola.WebSockets.csproj` |
| grandnode2 | [grandnode/grandnode2](https://github.com/grandnode/grandnode2) | a73bf77f6aa6 | 10.0.301 | `GrandNode.slnx` |
| steeltoe | [SteeltoeOSS/Steeltoe](https://github.com/SteeltoeOSS/Steeltoe) | 5587925863dd | 11.0.100 | `src/Steeltoe.All.slnx` |
| btk-akademi-aspnet-core-web-api | [zcomert/btk-akademi-aspnet-core-web-api](https://github.com/zcomert/btk-akademi-aspnet-core-web-api) | 813e33b764f2 | 11.0.100 | `bsStoreApp/bsStoreApp.sln`, `bookDemo/bookDemo.sln`, `basics/HelloWebAPi/HelloWebAPi.csproj`, `basics/ProductApp/ProductApp.csproj` |
| iotgateway | [iioter/iotgateway](https://github.com/iioter/iotgateway) | 8de442a7dec5 | 11.0.100 | `IoTGateway.slnx` |
| sharding-core | [dotnetcore/sharding-core](https://github.com/dotnetcore/sharding-core) | 732a25dca22b | 11.0.100 | `ShardingCore.sln` |
| aws-sdk-net-extensions-cognito | [aws/aws-sdk-net-extensions-cognito](https://github.com/aws/aws-sdk-net-extensions-cognito) | 2811871aadfd | 11.0.100 | `Amazon.Extensions.CognitoAuthentication.sln` |
| filee | [KnifeLemon/Filee](https://github.com/KnifeLemon/Filee) | 9b9653ccd1a8 | 10.0.100 | `Filee.slnx` |
| wavefunctioncollapse | [mxgmn/WaveFunctionCollapse](https://github.com/mxgmn/WaveFunctionCollapse) | de7d22e705e8 | 11.0.100 | `WaveFunctionCollapse.csproj` |
| youtubedownloader | [Tyrrrz/YoutubeDownloader](https://github.com/Tyrrrz/YoutubeDownloader) | 559fcce201f3 | 11.0.100 | `YoutubeDownloader.slnx` |
| duplicati | [duplicati/duplicati](https://github.com/duplicati/duplicati) | d840c3eae7d8 | 11.0.100 | `ReleaseBuilder/ReleaseBuilder.csproj`, `WebserverCore.Client.UsageExample/WebserverCore.Client.UsageExample.csproj`, `Duplicati/Agent/Duplicati.Agent.csproj`, `Duplicati/Server/Duplicati.Server.csproj`, `Duplicati/Service/Duplicati.Service.csproj`, `Duplicati/License/Duplicati.License.csproj` |
| discimagestudio | [JiaFeiMiao-K-Cat/DiscImageStudio](https://github.com/JiaFeiMiao-K-Cat/DiscImageStudio) | 37c7ec824903 | 10.0.100 | `src/DiscImageStudio.BluRay/DiscImageStudio.BluRay.csproj`, `src/DiscImageStudio.Cd/DiscImageStudio.Cd.csproj`, `src/DiscImageStudio.Cli/DiscImageStudio.Cli.csproj`, `src/DiscImageStudio.Core/DiscImageStudio.Core.csproj`, `src/DiscImageStudio.Dvd/DiscImageStudio.Dvd.csproj`, `src/DiscImageStudio.ImageIO/DiscImageStudio.ImageIO.csproj`, `src/DiscImageStudio.Iso/DiscImageStudio.Iso.csproj` |
| imewlconverter | [studyzy/imewlconverter](https://github.com/studyzy/imewlconverter) | fcb36a267810 | 11.0.100 | `src/ImeWlConverter.Abstractions/ImeWlConverter.Abstractions.csproj`, `src/ImeWlConverter.Application/ImeWlConverter.Application.csproj`, `src/ImeWlConverter.CodeData/ImeWlConverter.CodeData.csproj`, `src/ImeWlConverter.Core/ImeWlConverter.Core.csproj`, `src/ImeWlConverter.Formats/ImeWlConverter.Formats.csproj`, `src/ImeWlConverter.SourceGenerators/ImeWlConverter.SourceGenerators.csproj`, `src/ImeWlConverterCmd/ImeWlConverterCmd.csproj`, `src/ImeWlConverterCoreTest/ImeWlConverterCoreTest.csproj`, `src/ImeWlConverterMac/ImeWlConverterMac.csproj` |
| bilibilitoolpro | [RayWangQvQ/BiliBiliToolPro](https://github.com/RayWangQvQ/BiliBiliToolPro) | b7fa477e547f | 10.0.300 | `src/BlazingQuartz.Core/BlazingQuartz.Core.csproj`, `src/BlazingQuartz.Jobs/BlazingQuartz.Jobs.csproj`, `src/Ray.BiliBiliTool.Web/Ray.BiliBiliTool.Web.csproj`, `src/Ray.BiliBiliTool.Agent/Ray.BiliBiliTool.Agent.csproj`, `src/Ray.BiliBiliTool.Config/Ray.BiliBiliTool.Config.csproj`, `src/Ray.BiliBiliTool.Domain/Ray.BiliBiliTool.Domain.csproj` |
| markovjunior | [mxgmn/MarkovJunior](https://github.com/mxgmn/MarkovJunior) | 42aaf24bcf54 | 11.0.100 | `MarkovJunior.csproj` |
| aspnetcorediagnosticscenarios | [davidfowl/AspNetCoreDiagnosticScenarios](https://github.com/davidfowl/AspNetCoreDiagnosticScenarios) | bcc7ca394eeb | 11.0.100 | `AspNetCoreDiagnosticScenarios.sln` |
| electron-net | [ElectronNET/Electron.NET](https://github.com/ElectronNET/Electron.NET) | 33846107c8f4 | 10.0.100 | `src/ElectronNET.Lean.sln` |
| gezi-downloader | [huaotem-bot/GeZi-downloader](https://github.com/huaotem-bot/GeZi-downloader) | 3fbdc862637c | 11.0.100 | `src/GeZi.Application/GeZi.Application.csproj`, `src/GeZi.Core/GeZi.Core.csproj`, `src/GeZi.DownloadEngine/GeZi.DownloadEngine.csproj`, `src/GeZi.Providers/GeZi.Providers.csproj` |
| dotnet-starter-kit | [fullstackhero/dotnet-starter-kit](https://github.com/fullstackhero/dotnet-starter-kit) | 7d4ba8fb6d86 | 10.0.404 | `templates/FullStackHero.NET.StarterKit.csproj`, `src/BuildingBlocks/Web/Web.csproj`, `src/BuildingBlocks/Core/Core.csproj`, `src/BuildingBlocks/Jobs/Jobs.csproj`, `src/BuildingBlocks/Quota/Quota.csproj`, `src/BuildingBlocks/Shared/Shared.csproj` |
| scottplot | [ScottPlot/ScottPlot](https://github.com/ScottPlot/ScottPlot) | fb3f5aae90db | 11.0.100 | `dev/BlazorTweaker/BlazorTweaker.csproj`, `dev/BuildTimeTester/BuildTimeTester.csproj`, `dev/BumpVersion/BumpVersion.csproj`, `dev/ChangelogAnalyzer/ChangelogAnalyzer.csproj`, `dev/CodeAnalysis/CodeAnalysis.csproj`, `src/ScottPlot5/ScottPlot5/ScottPlot.csproj` |
| equinoxproject | [EduardoPires/EquinoxProject](https://github.com/EduardoPires/EquinoxProject) | fde9a953eb31 | 11.0.100 | `Equinox.sln` |
| libation | [LibationOrg/Libation](https://github.com/LibationOrg/Libation) | b3946e9c4f8c | 11.0.100 | `Source/DataLayer/DataLayer.csproj`, `Source/LibationCli/LibationCli.csproj`, `Source/FileManager/FileManager.csproj`, `Source/AaxDecrypter/AaxDecrypter.csproj`, `Source/HangoverBase/HangoverBase.csproj`, `Source/FileLiberator/FileLiberator.csproj` |
| moq | [devlooped/moq](https://github.com/devlooped/moq) | c54ca72575f6 | 11.0.100 | `src/Moq/Moq.csproj`, `src/Moq.Sdk/Moq.Sdk.csproj`, `src/Moq.CodeFixes/Moq.CodeFixes.csproj`, `src/Moq.Extensions/Moq.Extensions.csproj`, `src/Moq.CodeAnalysis/Moq.CodeAnalysis.csproj`, `src/Moq.DynamicProxy/Moq.DynamicProxy.csproj` |
| naudio | [naudio/NAudio](https://github.com/naudio/NAudio) | 8c93d47f5821 | 11.0.100 | `src/NAudio/NAudio.csproj`, `src/NAudio.Dmo/NAudio.Dmo.csproj`, `src/NAudio.Nam/NAudio.Nam.csproj`, `src/NAudio.Alsa/NAudio.Alsa.csproj`, `src/NAudio.Asio/NAudio.Asio.csproj`, `src/NAudio.Core/NAudio.Core.csproj` |
| masuit-tools | [ldqk/Masuit.Tools](https://github.com/ldqk/Masuit.Tools) | 4831a0e78963 | 11.0.100 | `NetCoreTest/NetCoreTest.csproj`, `BenchmarkTest/BenchmarkTest.csproj`, `Masuit.Tools/Masuit.Tools.Net.csproj`, `Masuit.Tools.Core/Masuit.Tools.Core.csproj`, `Masuit.Tools.Excel/Masuit.Tools.Excel.csproj`, `Masuit.Tools.Net45/Masuit.Tools.Net45.csproj` |
| c-sharp-algorithms | [aalhour/C-Sharp-Algorithms](https://github.com/aalhour/C-Sharp-Algorithms) | 8f9dee298a79 | 10.0.102 | `C-Sharp-Algorithms.sln` |
| workflow-core | [danielgerlag/workflow-core](https://github.com/danielgerlag/workflow-core) | 73cd7980b90a | 11.0.100 | `src/WorkflowCore/WorkflowCore.csproj`, `src/WorkflowCore.DSL/WorkflowCore.DSL.csproj`, `src/WorkflowCore.Testing/WorkflowCore.Testing.csproj`, `src/extensions/WorkflowCore.AI/WorkflowCore.AI.csproj`, `src/extensions/WorkflowCore.Users/WorkflowCore.Users.csproj`, `src/extensions/WorkflowCore.WebAPI/WorkflowCore.WebAPI.csproj` |
| example-voting-app | [dockersamples/example-voting-app](https://github.com/dockersamples/example-voting-app) | 63e9150ca17a | 11.0.100 | `worker/Worker.csproj` |
| closedxml | [ClosedXML/ClosedXML](https://github.com/ClosedXML/ClosedXML) | 057f5976c788 | 11.0.100 | `ClosedXML.slnx` |
| pythonnet | [pythonnet/pythonnet](https://github.com/pythonnet/pythonnet) | 89170a4aedc9 | 11.0.100 | `pythonnet.slnx` |
| anglesharp | [AngleSharp/AngleSharp](https://github.com/AngleSharp/AngleSharp) | b1842dd0f88c | 11.0.100 | `src/AngleSharp.Core.sln` |
| galaxybudsclient | [timschneeb/GalaxyBudsClient](https://github.com/timschneeb/GalaxyBudsClient) | b5906c4f0346 | 11.0.100 | `GalaxyBudsClient.Generators/GalaxyBudsClient.Generators.csproj`, `GalaxyBudsClient.Platform/GalaxyBudsClient.Platform.csproj`, `GalaxyBudsClient.Platform.Linux/GalaxyBudsClient.Platform.Linux.csproj`, `GalaxyBudsClient.Platform.OSX/GalaxyBudsClient.Platform.OSX.csproj`, `GalaxyBudsClient.Platform.Windows/GalaxyBudsClient.Platform.Windows.csproj`, `InTheHand.Net.Personal.Core/InTheHand.Net.Personal.Core.csproj`, `ThePBone.BlueZNet/ThePBone.BlueZNet.csproj`, `ThePBone.MprisClient/ThePBone.MprisClient.csproj` |
| markdig | [xoofx/markdig](https://github.com/xoofx/markdig) | cb5bff386939 | 11.0.100 | `src/mdtoc/mdtoc.csproj`, `src/Markdig/Markdig.csproj`, `src/SpecFileGen/SpecFileGen.csproj`, `src/Markdig.Signed/Markdig.Signed.csproj`, `src/Markdig.WebApp/Markdig.WebApp.csproj`, `src/Markdig.Fuzzing/Markdig.Fuzzing.csproj` |
| blog-core | [anjoy8/Blog.Core](https://github.com/anjoy8/Blog.Core) | fc01216bcd69 | 11.0.100 | `Blog.Core.sln` |
| csvhelper | [JoshClose/CsvHelper](https://github.com/JoshClose/CsvHelper) | 85f60c5ea6c1 | 11.0.100 | `CsvHelper.sln` |
| mapster | [MapsterMapper/Mapster](https://github.com/MapsterMapper/Mapster) | cbc1e5f04e6e | 11.0.100 | `src/ExpressionDebugger.sln` |
| qrcoder | [Shane32/QRCoder](https://github.com/Shane32/QRCoder) | 4425d0e352e7 | 11.0.100 | `QRCoder/QRCoder.csproj`, `QRCoderTrimAnalysis/QRCoderTrimAnalysis.csproj` |
| ink | [inkle/ink](https://github.com/inkle/ink) | 4011b8c0a018 | 11.0.100 | `ink.sln` |
| googletranslateipcheck | [Ponderfly/GoogleTranslateIpCheck](https://github.com/Ponderfly/GoogleTranslateIpCheck) | cecc7dbd90e3 | 11.0.100 | `src/GoogleTranslateIpCheck/GoogleTranslateIpCheck.sln` |
| akka-net | [akkadotnet/akka.net](https://github.com/akkadotnet/akka.net) | af7c96117b50 | 11.0.100 | `src/core/Akka/Akka.csproj`, `src/core/Akka.Remote/Akka.Remote.csproj`, `src/core/Akka.Streams/Akka.Streams.csproj`, `src/core/Akka.Cluster/Akka.Cluster.csproj`, `src/core/Akka.TestKit/Akka.TestKit.csproj`, `src/core/Akka.Discovery/Akka.Discovery.csproj` |
| cliwrap | [Tyrrrz/CliWrap](https://github.com/Tyrrrz/CliWrap) | a4788fcee811 | 11.0.100 | `CliWrap.slnx` |
| nattypetester | [HMBSbige/NatTypeTester](https://github.com/HMBSbige/NatTypeTester) | 1cf012a42d6b | 11.0.100 | `src/STUN/STUN.csproj`, `src/STUN.Protocol/STUN.Protocol.csproj`, `src/NatTypeTester.Views/NatTypeTester.Views.csproj`, `src/NatTypeTester.Domain/NatTypeTester.Domain.csproj`, `src/NatTypeTester.Console/NatTypeTester.Console.csproj`, `src/NatTypeTester.Desktop/NatTypeTester.Desktop.csproj` |
| stableswarmui | [Stability-AI/StableSwarmUI](https://github.com/Stability-AI/StableSwarmUI) | 6071f8f685df | 11.0.100 | `StableSwarmUI.sln` |
| exhyperv | [Justsenger/ExHyperV](https://github.com/Justsenger/ExHyperV) | f7a541be44ed | 11.0.100 | `.github/build/winui-publish/WinUI.Publish.csproj` |
| swarmui | [mcmonkeyprojects/SwarmUI](https://github.com/mcmonkeyprojects/SwarmUI) | 2ee59f985046 | 11.0.100 | `SwarmUI.sln` |
| distributedlock | [madelson/DistributedLock](https://github.com/madelson/DistributedLock) | 7dc378abe612 | 11.0.100 | `src/DistributedLock/DistributedLock.csproj`, `src/DistributedLock.Core/DistributedLock.Core.csproj`, `src/DistributedLockTaker/DistributedLockTaker.csproj`, `src/DistributedLock.Azure/DistributedLock.Azure.csproj`, `src/DistributedLock.MySql/DistributedLock.MySql.csproj`, `src/DistributedLock.Redis/DistributedLock.Redis.csproj` |
| peachpie | [peachpiecompiler/peachpie](https://github.com/peachpiecompiler/peachpie) | a545d44ac9dc | 10.0.404 | `src/Peachpie.App/Peachpie.App.csproj`, `src/Peachpie.Runtime/Peachpie.Runtime.csproj`, `src/Peachpie.NET.Sdk/Peachpie.NET.Sdk.csproj`, `src/Peachpie.Library/Peachpie.Library.csproj`, `src/Peachpie.CodeAnalysis/Peachpie.CodeAnalysis.csproj`, `src/Peachpie.Library.MySql/Peachpie.Library.MySql.csproj` |
| sprache | [sprache/Sprache](https://github.com/sprache/Sprache) | 9d1721bb0dea | 11.0.100 | `Sprache.sln` |
| scriptcs | [scriptcs/scriptcs](https://github.com/scriptcs/scriptcs) | fc0f0280fe9c | 11.0.100 | `ScriptCs.sln` |
| carter | [CarterCommunity/Carter](https://github.com/CarterCommunity/Carter) | c1b450226d95 | 11.0.100 | `src/Carter/Carter.csproj`, `src/Carter.Analyzers/Carter.Analyzers.csproj`, `src/Carter.ResponseNegotiators.Newtonsoft/Carter.ResponseNegotiators.Newtonsoft.csproj`, `template/Template.csproj`, `template/content/CarterTemplate.csproj` |
| tesseract | [charlesw/tesseract](https://github.com/charlesw/tesseract) | b5329d5be92f | 11.0.100 | `src/Tesseract.sln` |
| smartenum | [ardalis/SmartEnum](https://github.com/ardalis/SmartEnum) | 3a33e77dc269 | 11.0.100 | `SmartEnum.slnx` |
| fleck | [statianzo/Fleck](https://github.com/statianzo/Fleck) | 45672e078197 | 11.0.100 | `src/Fleck/Fleck.csproj` |
| design-patterns-explained-with-food | [wesdoyle/design-patterns-explained-with-food](https://github.com/wesdoyle/design-patterns-explained-with-food) | f5d99ec6b446 | 11.0.100 | `DesignPatterns.sln` |
| cachemanager | [MichaCo/CacheManager](https://github.com/MichaCo/CacheManager) | 7015a6bbf29e | 11.0.100 | `src/CacheManager.Core/CacheManager.Core.csproj`, `src/CacheManager.Serialization.Bond/CacheManager.Serialization.Bond.csproj`, `src/CacheManager.Serialization.Json/CacheManager.Serialization.Json.csproj`, `src/CacheManager.StackExchange.Redis/CacheManager.StackExchange.Redis.csproj`, `src/CacheManager.SystemRuntimeCaching/CacheManager.SystemRuntimeCaching.csproj`, `src/CacheManager.Serialization.ProtoBuf/CacheManager.Serialization.ProtoBuf.csproj` |
| docker-dotnet | [dotnet/Docker.DotNet](https://github.com/dotnet/Docker.DotNet) | c0f44a700022 | 11.0.100 | `Docker.DotNet.sln` |
| impostor | [Impostor/Impostor](https://github.com/Impostor/Impostor) | 0f828121cb69 | 11.0.100 | `src/Impostor.sln` |
| csharpier | [belav/csharpier](https://github.com/belav/csharpier) | f228d9aa2713 | 11.0.100 | `Shell/Shell.csproj`, `.github/Github.csproj`, `Src/Website/Website.csproj`, `Src/CSharpier.MsBuild/MsBuild.csproj`, `Src/SyntaxFinder/SyntaxFinder.csproj`, `Src/CSharpier.Cli/CSharpier.Cli.csproj` |
| mail-archiver | [s1t5/mail-archiver](https://github.com/s1t5/mail-archiver) | d4d97322e521 | 11.0.100 | `MailArchiver.sln` |
| energystar | [imbushuo/EnergyStar](https://github.com/imbushuo/EnergyStar) | 18872289ac4d | 11.0.100 | `EnergyStar.sln` |
| abot | [sjdirect/abot](https://github.com/sjdirect/abot) | 0363d0195d73 | 11.0.100 | `Abot.sln` |
| core | [castleproject/Core](https://github.com/castleproject/Core) | 963107421f7c | 11.0.100 | `Castle.Core.slnx` |
| specification | [ardalis/Specification](https://github.com/ardalis/Specification) | 85d009af21e0 | 11.0.100 | `Ardalis.Specification.slnx` |
| netpad | [tareqimbasher/NetPad](https://github.com/tareqimbasher/NetPad) | d55f4331a40e | 10.0.100 | `src/NetPad.sln` |
| imgui-net | [ImGuiNET/ImGui.NET](https://github.com/ImGuiNET/ImGui.NET) | 6c558f4a3b61 | 11.0.100 | `src/ImGui.NET.sln` |
| commandlineutils | [natemcmaster/CommandLineUtils](https://github.com/natemcmaster/CommandLineUtils) | 00c331e7359c | 11.0.100 | `CommandLineUtils.sln` |
| ipban | [DigitalRuby/IPBan](https://github.com/DigitalRuby/IPBan) | 566b75100f13 | 11.0.100 | `IPBan.sln` |
| dynamicexpresso | [dynamicexpresso/DynamicExpresso](https://github.com/dynamicexpresso/DynamicExpresso) | e99f8b1f04de | 11.0.100 | `DynamicExpresso.sln` |
| consoleappframework | [Cysharp/ConsoleAppFramework](https://github.com/Cysharp/ConsoleAppFramework) | 6733eea20660 | 11.0.100 | `ConsoleAppFramework.slnx` |
| kernel-memory | [dluc/kernel-memory](https://github.com/dluc/kernel-memory) | 8fc4e16f3125 | 11.0.100 | `service/Core/Core.csproj`, `service/Service/Service.csproj`, `extensions/Anthropic/Anthropic.csproj`, `extensions/AzureBlobs/AzureBlobs.csproj`, `service/Abstractions/Abstractions.csproj`, `applications/evaluation/Evaluation.csproj` |
| magicodes-ie | [dotnetcore/Magicodes.IE](https://github.com/dotnetcore/Magicodes.IE) | 2f3f19a17691 | 10.0.404 | `Magicodes.IE.sln` |
| recyclarr | [recyclarr/recyclarr](https://github.com/recyclarr/recyclarr) | ad8e7088bcc7 | 11.0.100 | `Recyclarr.slnx` |
| piranha-core | [PiranhaCMS/piranha.core](https://github.com/PiranhaCMS/piranha.core) | 90f9636b10f9 | 11.0.100 | `Piranha.sln` |
| jwt | [jwt-dotnet/jwt](https://github.com/jwt-dotnet/jwt) | ee1e3c8a50b1 | 11.0.100 | `src/JWT/JWT.csproj`, `src/JWT.Extensions.AspNetCore/JWT.Extensions.AspNetCore.csproj`, `src/JWT.Extensions.DependencyInjection/JWT.Extensions.DependencyInjection.csproj` |
| m-r | [gregoryyoung/m-r](https://github.com/gregoryyoung/m-r) | b6a7b67961f3 | 11.0.100 | `SimplestPossibleThing.sln` |
| stryker-net | [stryker-mutator/stryker-net](https://github.com/stryker-mutator/stryker-net) | ce3b7be580aa | 11.0.100 | `src/Stryker.Utilities/Stryker.Utilities.csproj`, `src/Stryker.Solutions/Stryker.Solutions.csproj`, `src/Stryker.TestRunner/Stryker.TestRunner.csproj`, `src/Stryker.Abstractions/Stryker.Abstractions.csproj`, `src/Stryker.DataCollector/Stryker.DataCollector.csproj`, `src/Stryker.Configuration/Stryker.Configuration.csproj` |
| razorengine | [Antaris/RazorEngine](https://github.com/Antaris/RazorEngine) | 4eec5655538b | 8.0.403 | `RazorEngine.Core.sln` |
| petapoco | [CollaboratingPlatypus/PetaPoco](https://github.com/CollaboratingPlatypus/PetaPoco) | 86b10d9ec36e | 11.0.100 | `PetaPoco/PetaPoco.csproj` |
| designpatternslibrary | [nemanjarogic/DesignPatternsLibrary](https://github.com/nemanjarogic/DesignPatternsLibrary) | aae9bbd5d72b | 11.0.100 | `src/DesignPatternsLibrary.sln` |
| webapiclient | [dotnetcore/WebApiClient](https://github.com/dotnetcore/WebApiClient) | 54623ed1593d | 11.0.100 | `WebApiClientCore.sln` |
| jil | [kevin-montrose/Jil](https://github.com/kevin-montrose/Jil) | 9276eaa6a0aa | 11.0.100 | `Jil.sln` |
| ffmpegcore | [rosenbjerg/FFMpegCore](https://github.com/rosenbjerg/FFMpegCore) | 510b77985ae3 | 11.0.100 | `FFMpegCore.sln` |
| error-or | [error-or/error-or](https://github.com/error-or/error-or) | 96aacd41d557 | 11.0.100 | `ErrorOr.slnx` |
| easycaching | [dotnetcore/EasyCaching](https://github.com/dotnetcore/EasyCaching) | 0ce6bd0628e4 | 11.0.100 | `EasyCaching.sln` |
| omnisharp-roslyn | [OmniSharp/omnisharp-roslyn](https://github.com/OmniSharp/omnisharp-roslyn) | adae9f3117ce | 11.0.100 | `src/OmniSharp.Cake/OmniSharp.Cake.csproj`, `src/OmniSharp.Host/OmniSharp.Host.csproj`, `src/OmniSharp.Http/OmniSharp.Http.csproj`, `src/OmniSharp.Stdio/OmniSharp.Stdio.csproj`, `src/OmniSharp.Script/OmniSharp.Script.csproj`, `src/OmniSharp.Roslyn/OmniSharp.Roslyn.csproj` |
| celeste64 | [EXOK/Celeste64](https://github.com/EXOK/Celeste64) | 6edfe1ebd2a2 | 11.0.100 | `Celeste64.sln` |
| transub-player | [dlsandy/Transub-Player](https://github.com/dlsandy/Transub-Player) | 50efeb8cd9cb | 11.0.100 | `src/TransubPlayer.Core/TransubPlayer.Core.csproj`, `src/TransubPlayer.Engine/TransubPlayer.Engine.csproj` |
| propertychanged | [Fody/PropertyChanged](https://github.com/Fody/PropertyChanged) | 2b0cfcd11a8e | 10.0.404 | `PropertyChanged.sln` |
| meltype | [meltype/Meltype](https://github.com/meltype/Meltype) | 6e7b1ec4561b | 11.0.100 | `src/Meltype.Core/Meltype.Core.csproj`, `src/Meltype.Core.CApi/Meltype.Core.CApi.csproj`, `src/Meltype.Core.DevTools/Meltype.Core.DevTools.csproj`, `src/Meltype.Settings/Meltype.Settings.csproj`, `src/Meltype.Setup.Core/Meltype.Setup.Core.csproj` |
| clean-architecture | [amantinband/clean-architecture](https://github.com/amantinband/clean-architecture) | 582281115489 | 8.0.403 | `CleanArchitecture.sln` |
| geometry3sharp | [gradientspace/geometry3Sharp](https://github.com/gradientspace/geometry3Sharp) | ece336493111 | 11.0.100 | `geometry3Sharp_netstandard.csproj` |
| rackpeek | [Timmoth/RackPeek](https://github.com/Timmoth/RackPeek) | 6e1c97601c91 | 11.0.100 | `RackPeek/RackPeek.csproj`, `RackPeek.Domain/RackPeek.Domain.csproj`, `RackPeek.Mcp/RackPeek.Mcp.csproj`, `RackPeek.Web/RackPeek.Web.csproj`, `Shared.Rcl/Shared.Rcl.csproj` |
| standard-webhooks | [standard-webhooks/standard-webhooks](https://github.com/standard-webhooks/standard-webhooks) | 0b7180a233ee | 11.0.100 | `libraries/csharp/standardwebhooks.sln` |
| paylinks | [essensoft/paylinks](https://github.com/essensoft/paylinks) | e6b8a0ffd423 | 10.0.100 | `Paylinks.sln` |
| efcore-pg | [npgsql/efcore.pg](https://github.com/npgsql/efcore.pg) | 047bc51c1526 | 11.0.100 | `EFCore.PG.slnx` |
| asyncawaitbestpractices | [TheCodeTraveler/AsyncAwaitBestPractices](https://github.com/TheCodeTraveler/AsyncAwaitBestPractices) | d4eeca1ce995 | 11.0.100 | `AsyncAwaitBestPractices.slnx` |
| linqkit | [scottksmith95/LINQKit](https://github.com/scottksmith95/LINQKit) | 195cd7d723c3 | 11.0.100 | `src/LinqKit/LinqKit.csproj`, `src/LinqKit.Core/LinqKit.Core.csproj`, `src/LinqKit.EntityFramework/LinqKit.EntityFramework.csproj`, `src/LinqKit.Z.EntityFramework.Classic/LinqKit.Z.EntityFramework.Classic.csproj`, `src/LinqKit.Microsoft.EntityFrameworkCore8/LinqKit.Microsoft.EntityFrameworkCore8.csproj`, `src/LinqKit.Microsoft.EntityFrameworkCore9/LinqKit.Microsoft.EntityFrameworkCore9.csproj` |
| optiscaler-client | [Optiscaler-Client/Optiscaler-Client](https://github.com/Optiscaler-Client/Optiscaler-Client) | 4e60dc566a57 | 11.0.100 | `OptiscalerClient.csproj` |
| dotnetcoreplugins | [natemcmaster/DotNetCorePlugins](https://github.com/natemcmaster/DotNetCorePlugins) | bcf9c8bd6d50 | 11.0.100 | `src/Plugins/McMaster.NETCore.Plugins.csproj`, `src/Plugins.Mvc/McMaster.NETCore.Plugins.Mvc.csproj` |
| contosouniversitydotnetcore-pages | [jbogard/ContosoUniversityDotNetCore-Pages](https://github.com/jbogard/ContosoUniversityDotNetCore-Pages) | abb4c08bd4fb | 11.0.100 | `ContosoUniversity.sln` |
| fastgithub | [creazyboyone/FastGithub](https://github.com/creazyboyone/FastGithub) | f5425ec67504 | 11.0.100 | `FastGithub/FastGithub.csproj`, `FastGithub.Http/FastGithub.Http.csproj`, `FastGithub.HttpServer/FastGithub.HttpServer.csproj`, `FastGithub.FlowAnalyze/FastGithub.FlowAnalyze.csproj`, `FastGithub.Configuration/FastGithub.Configuration.csproj`, `FastGithub.DomainResolve/FastGithub.DomainResolve.csproj` |
| netarchtest | [BenMorris/NetArchTest](https://github.com/BenMorris/NetArchTest) | a761f63b694a | 11.0.100 | `src/NetArchTest.Rules/NetArchTest.Rules.csproj` |
| zonylrctoolsx | [real-zony/ZonyLrcToolsX](https://github.com/real-zony/ZonyLrcToolsX) | e498464ef061 | 11.0.100 | `ZonyLrcTools.sln` |
| redox | [CAPCOM-TD-OSS/REDox](https://github.com/CAPCOM-TD-OSS/REDox) | 8b4cfb27db29 | 11.0.100 | `REDox.slnx` |
| enode | [tangxuehua/enode](https://github.com/tangxuehua/enode) | d882070710a7 | 11.0.100 | `ENode.sln` |
| zlogger | [Cysharp/ZLogger](https://github.com/Cysharp/ZLogger) | 1b10e3d529e5 | 11.0.100 | `ZLogger.sln` |
| crystal | [Suprcode/Crystal](https://github.com/Suprcode/Crystal) | 82ddafd57ca7 | 11.0.100 | `Server/Server.Library.csproj`, `Shared/Shared.csproj` |
| mockhttp | [richardszalay/mockhttp](https://github.com/richardszalay/mockhttp) | 459a661fc483 | 11.0.100 | `RichardSzalay.MockHttp.sln` |
| entityframework-exceptions | [Giorgi/EntityFramework.Exceptions](https://github.com/Giorgi/EntityFramework.Exceptions) | 60f16de45bae | 11.0.100 | `EntityFramework.Exceptions.slnx` |
| downloader | [bezzad/Downloader](https://github.com/bezzad/Downloader) | 3cf03408a950 | 11.0.100 | `src/Downloader.sln` |
| powerup | [badamczewski/PowerUp](https://github.com/badamczewski/PowerUp) | cd197e3c4acc | 11.0.100 | `PowerUp.sln` |
| agileconfig | [dotnetcore/AgileConfig](https://github.com/dotnetcore/AgileConfig) | 53089a1cda76 | 11.0.100 | `AgileConfig.sln` |
| clifx | [Tyrrrz/CliFx](https://github.com/Tyrrrz/CliFx) | f8b19255d4c9 | 11.0.100 | `CliFx.slnx` |
| spotifyapi-net | [JohnnyCrazy/SpotifyAPI-NET](https://github.com/JohnnyCrazy/SpotifyAPI-NET) | 8648117e852e | 11.0.100 | `SpotifyAPI.Web/SpotifyAPI.Web.csproj`, `SpotifyAPI.Web.Auth/SpotifyAPI.Web.Auth.csproj` |
| openapi-net | [microsoft/OpenAPI.NET](https://github.com/microsoft/OpenAPI.NET) | 8115f015c162 | 10.0.404 | `Microsoft.OpenApi.slnx` |
| natasha | [dotnetcore/Natasha](https://github.com/dotnetcore/Natasha) | 19e662d0216f | 11.0.100 | `src/Natasha.CSharp/Natasha.CSharp.Compiler/Natasha.CSharp.Compiler.csproj`, `src/Natasha.CSharp/Natasha.DynamicLoad.Base/Natasha.DynamicLoad.Base.csproj`, `src/Natasha.CSharp/Extension/Natasha.CSharp.Extension.Codecov/Natasha.CSharp.Extension.Codecov.csproj`, `src/Natasha.CSharp/Extension/Natasha.CSharp.Extension.Ambiguity/Natasha.CSharp.Extension.Ambiguity.csproj`, `src/Natasha.CSharp/Extension/Natasha.CSharp.Extension.MethodCreator/Natasha.CSharp.Extension.MethodCreator.csproj`, `src/Natasha.CSharp/Extension/Natasha.CSharp.Extension.CompileDirector/Natasha.CSharp.Extension.CompileDirector.csproj` |
| dnczeus | [lampo1024/DncZeus](https://github.com/lampo1024/DncZeus) | 4063bea7fec3 | 11.0.100 | `DncZeus.sln` |
| aspnetcorespa | [fullstackproltd/AspNetCoreSpa](https://github.com/fullstackproltd/AspNetCoreSpa) | e98a1494686e | 11.0.100 | `AspNetCoreSpa.sln` |
| cleanarchitecture-webapi | [iammukeshm/CleanArchitecture.WebApi](https://github.com/iammukeshm/CleanArchitecture.WebApi) | a0e6abafde5b | 11.0.100 | `CleanArchitecture.WebApi.sln` |
| sep | [nietras/Sep](https://github.com/nietras/Sep) | ccee22bd9a81 | 11.0.100 | `Sep.slnx` |
| adnc | [AlphaYu/adnc](https://github.com/AlphaYu/adnc) | ff9ca702f1db | 10.0.100 | `src/ServiceShared/Shared/Adnc.Shared.csproj`, `src/Gateways/Ocelot/Adnc.Gateway.Ocelot.csproj`, `src/Infrastructures/Core/Adnc.Infra.Core.csproj`, `src/Infrastructures/Redis/Adnc.Infra.Redis.csproj`, `src/ServiceShared/Remote/Adnc.Shared.Remote.csproj`, `src/ServiceShared/Domain/Adnc.Shared.Domain.csproj` |
| fluxor | [mrpmorris/Fluxor](https://github.com/mrpmorris/Fluxor) | c406e72f5c57 | 11.0.100 | `Source/Lib/Fluxor/Fluxor.csproj`, `Source/Lib/Fluxor.UnitTests/Fluxor.UnitTests.csproj`, `Source/Lib/Fluxor.Blazor.Web/Fluxor.Blazor.Web.csproj`, `Source/Lib/Fluxor.Blazor.Web.Analyzers/Fluxor.Blazor.Web.Analyzers.csproj`, `Source/Lib/Fluxor.Blazor.Web.UnitTests/Fluxor.Blazor.Web.UnitTests.csproj`, `Source/Lib/Fluxor.Blazor.Web.ReduxDevTools/Fluxor.Blazor.Web.ReduxDevTools.csproj` |
| handlebars-net | [Handlebars-Net/Handlebars.Net](https://github.com/Handlebars-Net/Handlebars.Net) | 0981f716d8d5 | 11.0.100 | `source/Handlebars.sln` |
| imgbot | [imgbot/Imgbot](https://github.com/imgbot/Imgbot) | ee5aaac3ba8b | 11.0.100 | `ImgBot.sln` |
| wtelegramclient | [wiz0u/WTelegramClient](https://github.com/wiz0u/WTelegramClient) | 347dc687f61d | 11.0.100 | `src/WTelegramClient.sln` |
| subrenamer | [qwqcode/SubRenamer](https://github.com/qwqcode/SubRenamer) | 72c8024c8516 | 11.0.100 | `SubRenamer.sln` |
| idgen | [RobThree/IdGen](https://github.com/RobThree/IdGen) | e084d23b1ec6 | 11.0.100 | `IdGen.sln` |
| sieve | [Biarity/Sieve](https://github.com/Biarity/Sieve) | b73f748dba76 | 11.0.100 | `Sieve.sln` |
| csharp-lua | [yanghuan/CSharp.lua](https://github.com/yanghuan/CSharp.lua) | e8837f889ab4 | 11.0.100 | `CSharp.lua/CSharp.lua.csproj`, `CSharp.lua.Launcher/CSharp.lua.Launcher.csproj` |
| beetlex | [beetlex-io/BeetleX](https://github.com/beetlex-io/BeetleX) | 52681f2656db | 11.0.100 | `BeetleX.sln` |
| nzbdav | [nzbdav-dev/nzbdav](https://github.com/nzbdav-dev/nzbdav) | 0c7d8e215e06 | 11.0.100 | `backend/NzbWebDAV.csproj` |
| asp-net-core-template | [NikolayIT/ASP.NET-Core-Template](https://github.com/NikolayIT/ASP.NET-Core-Template) | e83d95d18470 | 11.0.100 | `src/AspNetCoreTemplate.slnx` |
| cronos | [HangfireIO/Cronos](https://github.com/HangfireIO/Cronos) | 335fd4268765 | 11.0.100 | `Cronos.sln` |
| benchmarks | [aspnet/Benchmarks](https://github.com/aspnet/Benchmarks) | c5290153acf9 | 11.0.100 | `src/TcpClient/TcpClient.csproj`, `src/Downstream/Downstream.csproj`, `src/SignalRClient/SignalRClient.csproj`, `src/WebsocketClient/WebsocketClient.csproj`, `src/BenchmarksApps/Mvc/Mvc.csproj`, `src/BenchmarksApps/Json/Json.csproj` |
| featuremanagement-dotnet | [microsoft/FeatureManagement-Dotnet](https://github.com/microsoft/FeatureManagement-Dotnet) | 85398c6ec8d1 | 11.0.100 | `Microsoft.FeatureManagement.sln` |
| regiontoshare | [tom-englert/RegionToShare](https://github.com/tom-englert/RegionToShare) | 5f0074fdae65 | 11.0.100 | `src/ImagePadding/ImagePadding.csproj` |
| acmebot | [polymind-inc/acmebot](https://github.com/polymind-inc/acmebot) | 0f09f5cb6d3a | 11.0.100 | `Acmebot.slnx` |
| dumpify | [MoaidHathot/Dumpify](https://github.com/MoaidHathot/Dumpify) | ee8639a7b505 | 11.0.100 | `src/Dumpify.sln` |
| clrmd | [microsoft/clrmd](https://github.com/microsoft/clrmd) | d325a5c87473 | 11.0.100 | `src/Microsoft.Diagnostics.Runtime/Microsoft.Diagnostics.Runtime.csproj`, `src/Microsoft.Diagnostics.Runtime.Utilities/Microsoft.Diagnostics.Runtime.Utilities.csproj`, `src/TestTargets/Types/Types.csproj`, `src/TestTargets/Arrays/Arrays.csproj`, `src/TestTargets/GCRoot/GCRoot.csproj`, `src/TestTargets/GCRoot2/GCRoot2.csproj` |
| ps3-disc-dumper | [13xforever/ps3-disc-dumper](https://github.com/13xforever/ps3-disc-dumper) | ca1aefcc9133 | 11.0.100 | `IrdLibraryClient/IrdLibraryClient.csproj`, `Ps3DiscDumper/Ps3DiscDumper.csproj` |
| csharpverbalexpressions | [VerbalExpressions/CSharpVerbalExpressions](https://github.com/VerbalExpressions/CSharpVerbalExpressions) | c3ee246eb339 | 10.0.100 | `VerbalExpressions.sln` |
| booklibconnect | [audiamus/BookLibConnect](https://github.com/audiamus/BookLibConnect) | ed240bca2d47 | 11.0.100 | `src/AuxLib.core/AuxLib.core.csproj`, `src/SystemMgmt.core/SystemMgmt.core.csproj`, `src/AuxWin32Lib.core/AuxWin32Lib.core.csproj`, `src/Connect.lib.core/Connect.lib.core.csproj`, `src/Audible.json.core/Audible.json.core.csproj`, `src/BooksDatabase.core/BooksDatabase.core.csproj` |
| sharpblock | [CCob/SharpBlock](https://github.com/CCob/SharpBlock) | c7f6fcb9ca9f | 11.0.100 | `SharpSploit/SharpSploit.csproj` |
| sqids-dotnet | [sqids/sqids-dotnet](https://github.com/sqids/sqids-dotnet) | 7ac1fe8bfad6 | 11.0.100 | `Sqids.sln` |
| pitstop | [EdwinVW/pitstop](https://github.com/EdwinVW/pitstop) | 1e85cd318f25 | 11.0.100 | `src/pitstop.sln` |
| craftsman | [pdevito3/craftsman](https://github.com/pdevito3/craftsman) | 018b2218483d | 11.0.100 | `Craftsman.sln` |
| dapper-simplecrud | [ericdc1/Dapper.SimpleCRUD](https://github.com/ericdc1/Dapper.SimpleCRUD) | 62a543134328 | 11.0.100 | `Dapper.SimpleCRUD.sln` |
| filehelpers | [MarcosMeli/FileHelpers](https://github.com/MarcosMeli/FileHelpers) | ecc07e9e7942 | 11.0.100 | `FileHelpers/FileHelpers.csproj`, `FileHelpers.Examples/FileHelpers.Examples.csproj`, `FileHelpers.ExcelNPOIStorage/FileHelpers.ExcelNPOIStorage.csproj` |
| jieba-net | [anderscui/jieba.NET](https://github.com/anderscui/jieba.NET) | c12ce4414493 | 11.0.100 | `jieba.NET.sln` |
| easymodbustcp-net | [rossmann-engineering/EasyModbusTCP.NET](https://github.com/rossmann-engineering/EasyModbusTCP.NET) | 7223e60af3ec | 11.0.100 | `ConsoleAppStd/ConsoleAppStd.csproj`, `EasyModbus_NET5/EasyModbus_V5.0.csproj`, `EasyModbus_Net60/EasyModbus_Net60.csproj` |
| file-tunnel | [fiddyschmitt/File-Tunnel](https://github.com/fiddyschmitt/File-Tunnel) | 74365f4485f8 | 11.0.100 | `ft.sln` |
| xenia-manager | [xenia-manager/xenia-manager](https://github.com/xenia-manager/xenia-manager) | 2462a2be5191 | 11.0.100 | `source/XeniaManager/XeniaManager.csproj`, `source/XeniaManager.BigScreen/XeniaManager.BigScreen.csproj`, `source/XeniaManager.Core/XeniaManager.Core.csproj`, `source/XeniaManager.Database/XeniaManager.Database.csproj`, `source/XeniaManager.Files/XeniaManager.Files.csproj`, `source/XeniaManager.Logging/XeniaManager.Logging.csproj` |
| errorprone-net | [SergeyTeplyakov/ErrorProne.NET](https://github.com/SergeyTeplyakov/ErrorProne.NET) | 4d34d95e4e5b | 11.0.100 | `src/ErrorProne.NET.sln` |
| smartsql | [dotnetcore/SmartSql](https://github.com/dotnetcore/SmartSql) | 8234b0a9408f | 11.0.100 | `SmartSql.sln` |
| sharpmake | [ubisoft/Sharpmake](https://github.com/ubisoft/Sharpmake) | c28b2d629c3a | 11.0.100 | `Sharpmake/Sharpmake.csproj`, `Sharpmake.UnitTests/Sharpmake.UnitTests.csproj`, `Sharpmake.Generators/Sharpmake.Generators.csproj`, `Sharpmake.Application/Sharpmake.Application.csproj`, `Sharpmake.PublicApiTests/Sharpmake.PublicApiTests.csproj`, `Sharpmake.FunctionalTests/Sharpmake.FunctionalTests.csproj` |
| audioswitch | [sirWest/AudioSwitch](https://github.com/sirWest/AudioSwitch) | b11089d48df8 | 11.0.100 | `AudioSwitch.Cli/AudioSwitch.Cli.csproj`, `AudioSwitch.Core/AudioSwitch.Core.csproj` |
| azure-cost-cli | [mivano/azure-cost-cli](https://github.com/mivano/azure-cost-cli) | eadf7abda232 | 11.0.100 | `src/azure-cost-cli.sln` |
| sendgrid-csharp | [sendgrid/sendgrid-csharp](https://github.com/sendgrid/sendgrid-csharp) | 4a315350e910 | 11.0.100 | `ExampleCoreProject/ExampleCoreProject.csproj`, `ExampleNet45Project/ExampleNet45.csproj`, `src/SendGrid/SendGrid.csproj`, `src/SendGrid.Extensions.DependencyInjection/SendGrid.Extensions.DependencyInjection.csproj` |
| cqrslite | [gautema/CQRSlite](https://github.com/gautema/CQRSlite) | 4cb124cca303 | 10.0.100 | `CQRSlite.sln` |
| cron-expression-descriptor | [bradymholt/cron-expression-descriptor](https://github.com/bradymholt/cron-expression-descriptor) | 3a42fa9a2df1 | 10.0.100 | `lib/CronExpressionDescriptor.csproj` |
| fast-member | [mgravell/fast-member](https://github.com/mgravell/fast-member) | e7423b71d98f | 11.0.100 | `FastMember.Core.sln` |
| sqlquerystress | [ErikEJ/SqlQueryStress](https://github.com/ErikEJ/SqlQueryStress) | a0e5a4557e1f | 11.0.100 | `src/SqlQueryStressCLI/sqlstresscmd.csproj` |
| nmodbus | [NModbus/NModbus](https://github.com/NModbus/NModbus) | baddfca14e28 | 11.0.100 | `NModbus.sln` |
| chansort | [PredatH0r/ChanSort](https://github.com/PredatH0r/ChanSort) | 460b1c57f0bc | 11.0.100 | `source/Spike.LgWebOs5/Spikes.csproj`, `source/ChanSort.Api/ChanSort.Api.csproj`, `source/ChanSort.Loader.LG/ChanSort.Loader.LG.csproj`, `source/ChanSort.Loader.VDR/ChanSort.Loader.VDR.csproj`, `source/ChanSort.Loader.DBM/ChanSort.Loader.DBM.csproj`, `source/ChanSort.Loader.TCL/ChanSort.Loader.TCL.csproj` |
| restease | [canton7/RestEase](https://github.com/canton7/RestEase) | 00dfdfba00e1 | 11.0.100 | `src/RestEase.sln` |
| 5d-diplomacy-with-multiverse-time-travel | [Oliveriver/5d-diplomacy-with-multiverse-time-travel](https://github.com/Oliveriver/5d-diplomacy-with-multiverse-time-travel) | ffc45592e30a | 11.0.100 | `server/5dDiplomacyWithMultiverseTimeTravel.sln` |
| c-sharp-console-gui-framework | [TomaszRewak/C-sharp-console-gui-framework](https://github.com/TomaszRewak/C-sharp-console-gui-framework) | 474c8c4601c2 | 11.0.100 | `ConsoleGUI/ConsoleGUI.csproj`, `ConsoleGUI.Example/ConsoleGUI.Example.csproj` |
| pose | [tonerdo/pose](https://github.com/tonerdo/pose) | c68ec6c120c4 | 11.0.100 | `Pose.sln` |
| roslynquoter | [KirillOsenkov/RoslynQuoter](https://github.com/KirillOsenkov/RoslynQuoter) | 32feecb5c4e5 | 11.0.100 | `Quoter.sln` |
| dotliquid | [dotliquid/dotliquid](https://github.com/dotliquid/dotliquid) | e1e721aa5587 | 11.0.100 | `src/DotLiquid.sln` |
| csprojtovs2017 | [hvanbakel/CsprojToVs2017](https://github.com/hvanbakel/CsprojToVs2017) | 13ad1c043913 | 11.0.100 | `Project2015To2017/Project2015To2017.csproj`, `Project2015To2017.Core/Project2015To2017.Core.csproj`, `Project2015To2017.Migrate2017.Library/Project2015To2017.Migrate2017.Library.csproj`, `Project2015To2017.Migrate2017.Tool/Project2015To2017.Migrate2017.Tool.csproj`, `Project2015To2017.Migrate2019.Library/Project2015To2017.Migrate2019.Library.csproj`, `Project2015To2017.Migrate2019.Tool/Project2015To2017.Migrate2019.Tool.csproj` |
| ape-volo-admin | [xianhc/ape-volo-admin](https://github.com/xianhc/ape-volo-admin) | a2cca50220be | 11.0.100 | `server/Ape.Volo.Admin.slnx` |
| ps5normodifier | [TheCod3rYouTube/PS5NorModifier](https://github.com/TheCod3rYouTube/PS5NorModifier) | 5f6fb4c32aa5 | 11.0.100 | `src/PS5NorModifier.App/PS5NorModifier.App.csproj`, `src/PS5NorModifier.Core/PS5NorModifier.Core.csproj` |
| metadata-extractor-dotnet | [drewnoakes/metadata-extractor-dotnet](https://github.com/drewnoakes/metadata-extractor-dotnet) | 8e0a6cbb1c16 | 11.0.100 | `MetadataExtractor.slnx` |
| projectpsx | [BluestormDNA/ProjectPSX](https://github.com/BluestormDNA/ProjectPSX) | f4dc13aea42d | 11.0.100 | `ProjectPSX/ProjectPSX.csproj`, `ProjectPSX.OpenTK/ProjectPSX.OpenTK.csproj` |
| crank | [dotnet/crank](https://github.com/dotnet/crank) | 111878bceae9 | 10.0.401 | `Microsoft.Crank.sln` |
| reloaded-ii | [Reloaded-Project/Reloaded-II](https://github.com/Reloaded-Project/Reloaded-II) | e519a1ed2cdc | 11.0.100 | `source/Reloaded.Mod.Loader.IO/Reloaded.Mod.Loader.IO.csproj`, `source/Reloaded.Mod.Interfaces/Reloaded.Mod.Interfaces.csproj`, `source/Reloaded.Mod.Template/Reloaded.Mod.Template.NuGet.csproj`, `source/Reloaded.Mod.Loader.Server/Reloaded.Mod.Loader.Server.csproj`, `source/Reloaded.Mod.Loader.Update/Reloaded.Mod.Loader.Update.csproj`, `source/Reloaded.Mod.Loader.Community/Reloaded.Mod.Loader.Community.csproj` |
| c5 | [sestoft/C5](https://github.com/sestoft/C5) | 224386389d83 | 11.0.100 | `C5.sln` |
| soapcore | [DigDes/SoapCore](https://github.com/DigDes/SoapCore) | 4eb088b3eccc | 11.0.100 | `samples/Sample.sln` |
| soundfingerprinting | [AddictedCS/soundfingerprinting](https://github.com/AddictedCS/soundfingerprinting) | 882cc030f391 | 11.0.100 | `src/SoundFingerprinting.sln` |
| minver | [adamralph/minver](https://github.com/adamralph/minver) | ea505762c655 | 11.0.100 | `MinVer.slnx` |
| cruciblec2 | [DragoQCC/CrucibleC2](https://github.com/DragoQCC/CrucibleC2) | 74a86e668030 | 11.0.100 | `ApiModels/ApiModels.csproj`, `HardHatC2Client/HardHatC2Client.csproj`, `TeamServer/TeamServer.csproj` |
| octo-fiesta | [V1ck3s/octo-fiesta](https://github.com/V1ck3s/octo-fiesta) | abef519dcddc | 11.0.100 | `octo-fiesta.sln` |
| saml2 | [Sustainsys/Saml2](https://github.com/Sustainsys/Saml2) | c975a434c023 | 11.0.100 | `Sustainsys.Saml2.slnx` |
| workflowengine-net | [optimajet/WorkflowEngine.NET](https://github.com/optimajet/WorkflowEngine.NET) | 722f31b010da | 11.0.100 | `Providers/OptimaJet.Workflow.DbPersistence/Source/OptimaJet.Workflow.MSSQL.csproj`, `Providers/OptimaJet.Workflow.MongoDB/Source/OptimaJet.Workflow.MongoDB.csproj`, `Providers/OptimaJet.Workflow.MySQL/Source/OptimaJet.Workflow.MySQL.csproj`, `Providers/OptimaJet.Workflow.Oracle/Source/OptimaJet.Workflow.Oracle.csproj`, `Providers/OptimaJet.Workflow.PostgreSQL/Source/OptimaJet.Workflow.PostgreSQL.csproj`, `Providers/OptimaJet.Workflow.SQLite/Source/OptimaJet.Workflow.SQLite.csproj` |
| consoletables | [khalidabuhakmeh/ConsoleTables](https://github.com/khalidabuhakmeh/ConsoleTables) | 7a8a153a06ba | 11.0.100 | `ConsoleTables.sln` |
| english-for-programmers | [EngTW/English-for-Programmers](https://github.com/EngTW/English-for-Programmers) | d79834fa4a35 | 11.0.100 | `lists/Taiwan-high-school-6K-108-edition/Code/CleanData/CleanData.csproj`, `lists/Taiwan-high-school-6K-108-edition/Code/Common/Common.csproj`, `lists/Taiwan-high-school-6K-108-edition/Code/CompileData/CompileData.csproj` |
| texturesynthesis | [mxgmn/TextureSynthesis](https://github.com/mxgmn/TextureSynthesis) | 6888cf8a7afb | 11.0.100 | `TextureSynthesis.csproj` |
| freeredis | [2881099/FreeRedis](https://github.com/2881099/FreeRedis) | b685beb08c4e | 11.0.100 | `src/FreeRedis/FreeRedis.csproj`, `src/FreeRedis.DistributedCache/FreeRedis.DistributedCache.csproj`, `src/FreeRedis.OpenTelemetry/FreeRedis.OpenTelemetry.csproj` |
| design-patterns-csharp | [RefactoringGuru/design-patterns-csharp](https://github.com/RefactoringGuru/design-patterns-csharp) | 2d84707f4b1c | 11.0.100 | `RefactoringGuru.DesignPatterns.sln` |
| memory-dll | [erfg12/memory.dll](https://github.com/erfg12/memory.dll) | 6f0b21756a60 | 11.0.100 | `Memory/Memory.csproj` |
| jurassic | [paulbartrum/jurassic](https://github.com/paulbartrum/jurassic) | 17f728271501 | 11.0.100 | `Benchmarker/Benchmarker.csproj`, `Jurassic/Jurassic.csproj`, `REPL/REPL.csproj` |
| zio | [xoofx/zio](https://github.com/xoofx/zio) | 1736bf85c1ab | 11.0.100 | `src/Zio.slnx` |
| bing-netcore | [bing-framework/Bing.NetCore](https://github.com/bing-framework/Bing.NetCore) | 561336642ca7 | 11.0.100 | `framework/src/Bing.Uow/Bing.Uow.csproj`, `components/src/Bing.Biz/Bing.Biz.csproj`, `framework/src/Bing.Core/Bing.Core.csproj`, `framework/src/Bing.Data/Bing.Data.csproj`, `framework/src/Bing.Events/Bing.Events.csproj`, `framework/src/Bing.Logging/Bing.Logging.csproj` |
| onion-architecture-asp-net-core | [Amitpnk/Onion-architecture-ASP.NET-Core](https://github.com/Amitpnk/Onion-architecture-ASP.NET-Core) | 61b2157943b8 | 11.0.100 | `src/OA/OA.csproj`, `src/OA.Domain/OA.Domain.csproj`, `src/OA.Infrastructure/OA.Infrastructure.csproj`, `src/OA.Persistence/OA.Persistence.csproj`, `src/OA.Service/OA.Service.csproj` |
| fracturedjson | [j-brooke/FracturedJson](https://github.com/j-brooke/FracturedJson) | 7b72a86d0e05 | 11.0.100 | `Cli/Cli.csproj`, `FracturedJson/FracturedJson.csproj`, `OldCli/OldCli.csproj` |
| codeconverter | [icsharpcode/CodeConverter](https://github.com/icsharpcode/CodeConverter) | 032366624cea | 11.0.100 | `CodeConverter/CodeConverter.csproj`, `Func/Func.csproj` |
| evolve | [lecaillon/Evolve](https://github.com/lecaillon/Evolve) | 82c4ddffaa36 | 11.0.100 | `Evolve.sln` |
| mikusb | [MikuLeaks/MikuSB](https://github.com/MikuLeaks/MikuSB) | 6eaf5fad7409 | 11.0.100 | `MikuSB.sln` |
| watchdog | [IzyPro/WatchDog](https://github.com/IzyPro/WatchDog) | 26977f908d83 | 11.0.100 | `WatchDog.sln` |
| excelmapper | [mganss/ExcelMapper](https://github.com/mganss/ExcelMapper) | f04f1d7a261a | 11.0.100 | `ExcelMapper.sln` |
| aspnetcore-ddd | [ntxinh/AspNetCore-DDD](https://github.com/ntxinh/AspNetCore-DDD) | 29ca85df639c | 10.0.100 | `DDD.slnx` |
| dotnet-serve | [natemcmaster/dotnet-serve](https://github.com/natemcmaster/dotnet-serve) | cc054687d63d | 11.0.100 | `dotnet-serve.sln` |
| npoco | [schotime/NPoco](https://github.com/schotime/NPoco) | bdb4f9080e4b | 11.0.100 | `NPoco.sln` |
| authpermissions-aspnetcore | [JonPSmith/AuthPermissions.AspNetCore](https://github.com/JonPSmith/AuthPermissions.AspNetCore) | a1e45739f39a | 11.0.100 | `AuthPermissions/AuthPermissions.csproj`, `Example4.ShopCode/Example4.ShopCode.csproj`, `ExamplesCommonCode/ExamplesCommonCode.csproj`, `Example3.InvoiceCode/Example3.InvoiceCode.csproj`, `AuthPermissions.BaseCode/AuthPermissions.BaseCode.csproj`, `AuthPermissions.SqlServer/AuthPermissions.SqlServer.csproj` |
| mockqueryable | [ramantsitou/MockQueryable](https://github.com/ramantsitou/MockQueryable) | 0e6f18e9db14 | 11.0.100 | `src/MockQueryable/MockQueryable.sln` |
| readline | [tonerdo/readline](https://github.com/tonerdo/readline) | 9665e3149b8b | 11.0.100 | `ReadLine.sln` |
| newlife-redis | [NewLifeX/NewLife.Redis](https://github.com/NewLifeX/NewLife.Redis) | 8fdbc7025cfe | 11.0.100 | `AotSmoke/AotSmoke.csproj`, `NewLife.Extensions.Caching.Redis/NewLife.Extensions.Caching.Redis.csproj`, `NewLife.Redis/NewLife.Redis.csproj`, `NewLife.Redis.Extensions/NewLife.Redis.Extensions.csproj`, `XUnitTest/XUnitTest.csproj` |
| sharprompt | [shibayan/Sharprompt](https://github.com/shibayan/Sharprompt) | 48fe6689bc49 | 11.0.100 | `Sharprompt.slnx` |
| cli | [xbox/cli](https://github.com/xbox/cli) | 8ff1833ee532 | 10.0.404 | `XboxDevCLI.sln` |
| weboptimizer | [ligershark/WebOptimizer](https://github.com/ligershark/WebOptimizer) | 8651c1bca1e5 | 11.0.100 | `WebOptimizer.sln` |
| aspect-injector | [pamidur/aspect-injector](https://github.com/pamidur/aspect-injector) | 7c28f2c6e3b1 | 10.0.100 | `src/FluentIL/FluentIL.csproj`, `aspects/Lazy/Aspects.Lazy.csproj`, `aspects/Cache/Aspects.Cache.csproj`, `aspects/Notify/Aspects.Notify.csproj`, `aspects/Logging/Aspects.Logging.csproj`, `src/AspectInjector/AspectInjector.csproj` |
| netdevpack | [NetDevPack/NetDevPack](https://github.com/NetDevPack/NetDevPack) | 86fd2b0db834 | 10.0.100 | `NetDevPack.sln` |
| etl-net | [paillave/Etl.Net](https://github.com/paillave/Etl.Net) | 84579ce12d38 | 11.0.100 | `src/Paillave.Etl.sln` |
| barcodelib | [barnhill/barcodelib](https://github.com/barnhill/barcodelib) | a40c02228189 | 8.0.403 | `BarcodeStandard/BarcodeStandard.csproj`, `BarcodeStandardTests/BarcodeStandardTests.csproj` |
| meiam-system | [91270/Meiam.System](https://github.com/91270/Meiam.System) | 994b870ba1f1 | 11.0.100 | `Meiam.System.sln` |
| cs12dotnet8 | [markjprice/cs12dotnet8](https://github.com/markjprice/cs12dotnet8) | 30729c9fea77 | 11.0.100 | `code/Chapter03/Arrays/Arrays.csproj`, `code/Chapter02/Numbers/Numbers.csproj`, `code/Chapter01/HelloCS/HelloCS.csproj`, `code/Chapter04/Debugging/Debugging.csproj`, `code/Chapter02/Variables/Variables.csproj`, `code/Chapter06/PeopleApp/PeopleApp.csproj` |
| extcore | [ExtCore/ExtCore](https://github.com/ExtCore/ExtCore) | 3d10fcb358e3 | 11.0.100 | `ExtCore.sln` |
| kafkaflow | [Farfetch/kafkaflow](https://github.com/Farfetch/kafkaflow) | 45d4498eb4ff | 11.0.100 | `KafkaFlow.sln` |
| tusdotnet | [tusdotnet/tusdotnet](https://github.com/tusdotnet/tusdotnet) | bb8295d94fc0 | 11.0.100 | `Source/tusdotnet/tusdotnet.csproj`, `Source/tusdotnet.benchmark/tusdotnet.benchmark.csproj`, `Source/tusdotnet.performance/tusdotnet.performance.csproj`, `Source/tusdotnet.integrationtests/tusdotnet.integrationtests.csproj`, `Source/TestSites/AspNetCore_net462_TestApp/AspNetCore_net462_TestApp.csproj`, `Source/TestSites/AspNetCore_net6.0_TestApp/AspNetCore_net6.0_TestApp.csproj` |
| linqfaster | [jackmott/LinqFaster](https://github.com/jackmott/LinqFaster) | f11c809573f0 | 11.0.100 | `BenchmarksCore/BenchmarksCore.csproj`, `LinqFaster/LinqFaster.csproj`, `LinqFasterParallel/LinqFasterParallel.csproj`, `LinqFasterParallelSIMD/LinqFasterParallelSIMD.csproj`, `LinqFasterSIMD/LinqFasterSIMD.csproj` |
| websocket-client | [Marfusios/websocket-client](https://github.com/Marfusios/websocket-client) | 9c3d42b6301a | 11.0.100 | `src/Websocket.Client/Websocket.Client.csproj`, `test_integration/Websocket.Client.Sample/Websocket.Client.Sample.csproj`, `test_integration/Websocket.Client.Sample.NetFramework/Websocket.Client.Sample.NetFramework.csproj` |
| cleanarchitecture | [iayti/CleanArchitecture](https://github.com/iayti/CleanArchitecture) | 199363fa5d45 | 11.0.100 | `CleanArchitecture.sln` |
| narchitecture | [kodlamaio-projects/nArchitecture](https://github.com/kodlamaio-projects/nArchitecture) | a0cc8d5546fc | 11.0.100 | `NArchitecture.sln` |
| rawrabbit | [pardahlman/RawRabbit](https://github.com/pardahlman/RawRabbit) | 664763d7cdea | 11.0.100 | `src/RawRabbit/RawRabbit.csproj`, `src/RawRabbit.Operations.Get/RawRabbit.Operations.Get.csproj`, `src/RawRabbit.Enrichers.Polly/RawRabbit.Enrichers.Polly.csproj`, `src/RawRabbit.Operations.Tools/RawRabbit.Operations.Tools.csproj`, `src/RawRabbit.Operations.Respond/RawRabbit.Operations.Respond.csproj`, `src/RawRabbit.Operations.Request/RawRabbit.Operations.Request.csproj` |
| core-admin | [edandersen/core-admin](https://github.com/edandersen/core-admin) | 13380dfb1947 | 11.0.100 | `DotNetEd.CoreAdmin.sln` |
| fixie | [fixie/fixie](https://github.com/fixie/fixie) | 82220419e9a8 | 11.0.100 | `src/Fixie.sln` |
| familybucket | [q315523275/FamilyBucket](https://github.com/q315523275/FamilyBucket) | a2c53a5ac0ce | 11.0.100 | `src/Bucket.Core/Bucket.Core.csproj`, `src/Utility/Bucket.Rsa/Bucket.Rsa.csproj`, `src/Utility/Bucket.Redis/Bucket.Redis.csproj`, `src/Config/Bucket.Config/Bucket.Config.csproj`, `src/Utility/Bucket.Pinyin/Bucket.Pinyin.csproj`, `src/Cache/Bucket.Caching/Bucket.Caching.csproj` |
| revo | [revoframework/Revo](https://github.com/revoframework/Revo) | 99e4ced4b137 | 11.0.100 | `Revo.sln` |
| taskomask | [hamed-shirbandi/TaskoMask](https://github.com/hamed-shirbandi/TaskoMask) | 32c1697f3b3c | 11.0.100 | `src/6-Build/Build.csproj`, `src/1-BuildingBlocks/Web/Web.csproj`, `src/4-Clients/Website/Website.csproj`, `src/1-BuildingBlocks/Domain/Domain.csproj`, `src/1-BuildingBlocks/Web.MVC/Web.MVC.csproj`, `src/1-BuildingBlocks/Contracts/Contracts.csproj` |
| entityframework-reverse-poco-code-first-generator | [ReversePOCO/EntityFramework-Reverse-POCO-Code-First-Generator](https://github.com/ReversePOCO/EntityFramework-Reverse-POCO-Code-First-Generator) | b0210908fc45 | 11.0.100 | `Generator/Generator.csproj`, `Tester.BusinessLogic.EfCore/Tester.BusinessLogic.csproj`, `Tester.Integration.EFCore8/Tester.Integration.EFCore8.csproj`, `Tester.Integration.EFCore9/Tester.Integration.EFCore9.csproj`, `Tester.Integration.EFCore10/Tester.Integration.EFCore10.csproj`, `Tester.Integration.EFCore11/Tester.Integration.EFCore11.csproj` |
| aspnetcore-webapi-sample | [FabianGosebrink/ASPNETCore-WebAPI-Sample](https://github.com/FabianGosebrink/ASPNETCore-WebAPI-Sample) | b48185a8f156 | 11.0.100 | `SampleWebApiAspNetCore.sln` |
| wtrace | [lowleveldesign/wtrace](https://github.com/lowleveldesign/wtrace) | 6722278142b1 | 11.0.100 | `wtrace.sln` |
| christddd | [anjoy8/ChristDDD](https://github.com/anjoy8/ChristDDD) | e45025425725 | 11.0.100 | `Christ3D.sln` |
| netcoremicroservicessample | [madslundt/NetCoreMicroservicesSample](https://github.com/madslundt/NetCoreMicroservicesSample) | 1a8e7618343d | 11.0.100 | `Infrastructure/Infrastructure.sln` |
| fluentdatetime | [FluentDateTime/FluentDateTime](https://github.com/FluentDateTime/FluentDateTime) | 94314d831f96 | 10.0.404 | `src/FluentDateTime.slnx` |
| dommel | [henkmollema/Dommel](https://github.com/henkmollema/Dommel) | fc21e654dfea | 11.0.100 | `Dommel.sln` |
| pkhex-plugins | [architdate/PKHeX-Plugins](https://github.com/architdate/PKHeX-Plugins) | c8e23a43dc48 | 11.0.100 | `AutoModTests/AutoModTests.csproj`, `PKHeX.Core.AutoMod/PKHeX.Core.AutoMod.csproj`, `PKHeX.Core.Enhancements/PKHeX.Core.Enhancements.csproj`, `PKHeX.Core.Injection/PKHeX.Core.Injection.csproj` |
| dotless | [dotless/dotless](https://github.com/dotless/dotless) | 0b45075bde46 | 11.0.100 | `src/dotless.Benchmark/dotless.Benchmark.csproj`, `src/dotless.Compiler/dotless.Compiler.csproj`, `src/dotless.Core/dotless.Core.csproj` |
| regextract | [sblom/RegExtract](https://github.com/sblom/RegExtract) | 1db802128e29 | 11.0.100 | `RegExtract.sln` |
| premailer-net | [milkshakesoftware/PreMailer.Net](https://github.com/milkshakesoftware/PreMailer.Net) | 19437aee89e3 | 11.0.100 | `PreMailer.Net/PreMailer.Net.sln` |
| element-blazor | [Element-Blazor/Element-Blazor](https://github.com/Element-Blazor/Element-Blazor) | dbd8d7c3a3b2 | 11.0.100 | `src/Components/Element.csproj`, `src/Markdown/Element.Markdown.csproj`, `src/X/Element.X.csproj` |
| buildalyzer | [Buildalyzer/Buildalyzer](https://github.com/Buildalyzer/Buildalyzer) | 2da6e4e0aac4 | 11.0.100 | `.net.csproj`, `src/Buildalyzer/Buildalyzer.csproj`, `src/Buildalyzer.Logger/Buildalyzer.Logger.csproj`, `src/Buildalyzer.Workspaces/Buildalyzer.Workspaces.csproj` |
| ffmpeg-net | [cmxl/FFmpeg.NET](https://github.com/cmxl/FFmpeg.NET) | feba0b314ae1 | 11.0.100 | `FFmpeg.NET.sln` |
| fugetgallery | [praeclarum/FuGetGallery](https://github.com/praeclarum/FuGetGallery) | 76f142196bf4 | 11.0.100 | `FuGetGallery.csproj` |
| flee | [mparlak/Flee](https://github.com/mparlak/Flee) | f3b4fe20653f | 11.0.100 | `Flee.sln` |
| kurukuru | [mayuki/Kurukuru](https://github.com/mayuki/Kurukuru) | a9406aa39b6f | 11.0.100 | `Kurukuru.sln` |
| impromptu-interface | [ekonbenefits/impromptu-interface](https://github.com/ekonbenefits/impromptu-interface) | d3b840ba38dc | 11.0.100 | `ImpromptuInterface/ImpromptuInterface.csproj` |
| newid | [phatboyg/NewId](https://github.com/phatboyg/NewId) | 683e2c0ccb02 | 11.0.100 | `NewId.sln` |
| watsontcp | [dotnet/WatsonTcp](https://github.com/dotnet/WatsonTcp) | 0e3466d7dafd | 11.0.100 | `src/WatsonTcp/WatsonTcp.csproj` |
| esc-pos-net | [lukevp/ESC-POS-.NET](https://github.com/lukevp/ESC-POS-.NET) | ac185fc58bf9 | 11.0.100 | `ESCPOS_NET.sln` |
| keycloak-authorization-services-dotnet | [NikiforovAll/keycloak-authorization-services-dotnet](https://github.com/NikiforovAll/keycloak-authorization-services-dotnet) | ebcda6dbdf19 | 11.0.100 | `src/Keycloak.AuthServices.Sdk/Keycloak.AuthServices.Sdk.csproj`, `src/Keycloak.AuthServices.Common/Keycloak.AuthServices.Common.csproj`, `src/Keycloak.AuthServices.Sdk.Kiota/Keycloak.AuthServices.Sdk.Kiota.csproj`, `src/Keycloak.AuthServices.Templates/Keycloak.AuthServices.Templates.csproj`, `src/Keycloak.AuthServices.Authorization/Keycloak.AuthServices.Authorization.csproj`, `src/Keycloak.AuthServices.OpenTelemetry/Keycloak.AuthServices.OpenTelemetry.csproj` |
| pororoca | [alexandrehtrb/Pororoca](https://github.com/alexandrehtrb/Pororoca) | 3c3404d4484b | 11.0.100 | `Pororoca.slnx` |
| autowrapper | [proudmonkey/AutoWrapper](https://github.com/proudmonkey/AutoWrapper) | 529db8d18a1b | 11.0.100 | `src/AutoWrapper.sln` |
| csharp-driver | [datastax/csharp-driver](https://github.com/datastax/csharp-driver) | d0f2e4bcdc4a | 11.0.100 | `src/Cassandra.sln` |
| firebase-database-dotnet | [step-up-labs/firebase-database-dotnet](https://github.com/step-up-labs/firebase-database-dotnet) | 0e2730a04ca4 | 11.0.100 | `src/Firebase/Firebase.csproj` |
| libusbdotnet | [LibUsbDotNet/LibUsbDotNet](https://github.com/LibUsbDotNet/LibUsbDotNet) | 27452eeadc5b | 11.0.100 | `src/LibUsbDotNet.sln` |
| jellyfin-plugin-douban | [Libitum/jellyfin-plugin-douban](https://github.com/Libitum/jellyfin-plugin-douban) | f52fe11308fd | 11.0.100 | `jellyfin-plugin-douban.sln` |
| slimmessagebus | [zarusz/SlimMessageBus](https://github.com/zarusz/SlimMessageBus) | ed840503ac76 | 11.0.100 | `src/SlimMessageBus/SlimMessageBus.csproj`, `src/SlimMessageBus.Host/SlimMessageBus.Host.csproj`, `src/SlimMessageBus.Host.Sql/SlimMessageBus.Host.Sql.csproj`, `src/SlimMessageBus.Host.Nats/SlimMessageBus.Host.Nats.csproj`, `src/SlimMessageBus.Host.Mqtt/SlimMessageBus.Host.Mqtt.csproj`, `src/SlimMessageBus.Host.Redis/SlimMessageBus.Host.Redis.csproj` |
| eshoponweb | [NimblePros/eShopOnWeb](https://github.com/NimblePros/eShopOnWeb) | 8a1b25fbb6d1 | 11.0.100 | `src/Web/Web.csproj`, `src/PublicApi/PublicApi.csproj`, `src/BlazorShared/BlazorShared.csproj`, `src/Infrastructure/Infrastructure.csproj`, `src/ApplicationCore/ApplicationCore.csproj`, `src/eShopWeb.AppHost/eShopWeb.AppHost.csproj` |
| clean-minimal-api | [Elfocrash/clean-minimal-api](https://github.com/Elfocrash/clean-minimal-api) | 6b73c8f69cac | 11.0.100 | `CleanMinimalApi.sln` |
| lottieviewconvert | [SwaggyMacro/LottieViewConvert](https://github.com/SwaggyMacro/LottieViewConvert) | 2f55eb8c98ef | 11.0.100 | `LottieViewConvert.sln` |
| sfp | [PhantomGamers/SFP](https://github.com/PhantomGamers/SFP) | c21ed3510fe7 | 11.0.100 | `SFP.slnx` |
| gsharp | [DavidObando/gsharp](https://github.com/DavidObando/gsharp) | b58314ab207b | 11.0.100 | `bench/concurrency/clr/ClrBaseline.csproj`, `src/Sdk/Gsharp.Extensions/Gsharp.Extensions.csproj`, `src/vs-gsharp/src/VsGsharp.CodeLens/VsGsharp.CodeLens.csproj` |
| nats-net-v1 | [nats-io/nats.net.v1](https://github.com/nats-io/nats.net.v1) | 175317849bed | 11.0.100 | `src/NATS.Client/NATS.Client.csproj` |
| hangfire-httpjob | [yuzd/Hangfire.HttpJob](https://github.com/yuzd/Hangfire.HttpJob) | 34c2888858a3 | 11.0.100 | `Agent/Template/Template.csproj`, `Server/Hangfire.HttpJob/Hangfire.HttpJob.csproj`, `Agent/Hangfire.HttpJob.Agent/Hangfire.HttpJob.Agent.csproj`, `Client/Hangfire.HttpJob.Client/Hangfire.HttpJob.Client.csproj`, `Agent/Hangfire.HttpJob.Agent.MysqlLog/Hangfire.HttpJob.Agent.MysqlConsole.csproj`, `Agent/Hangfire.HttpJob.Agent.MssqlConsole/Hangfire.HttpJob.Agent.MssqlConsole.csproj` |
| keepass-password-dumper | [vdohney/keepass-password-dumper](https://github.com/vdohney/keepass-password-dumper) | dc13d44fae7f | 11.0.100 | `keepass_password_dumper.csproj` |
| closedxml-report | [ClosedXML/ClosedXML.Report](https://github.com/ClosedXML/ClosedXML.Report) | b2963d4bea2e | 11.0.100 | `ClosedXML.Report.sln` |
| omensuperhub | [breadeding/OmenSuperHub](https://github.com/breadeding/OmenSuperHub) | 46909484960a | 11.0.100 | `LibreHardwareMonitor/LibreHardwareMonitorLib/LibreHardwareMonitorLib.csproj` |
| sharprepository | [SharpRepository/SharpRepository](https://github.com/SharpRepository/SharpRepository) | 464d0a8fe12c | 11.0.100 | `SharpRepository.Logging/SharpRepository.Logging.csproj`, `SharpRepository.Ioc.Mvc/SharpRepository.Ioc.Mvc.csproj`, `SharpRepository.Samples/SharpRepository.Samples.csproj`, `SharpRepository.Ioc.Unity/SharpRepository.Ioc.Unity.csproj`, `SharpRepository.Repository/SharpRepository.Repository.csproj`, `SharpRepository.Ioc.Windsor/SharpRepository.Ioc.Windsor.csproj` |
| graphql-client | [graphql-dotnet/graphql-client](https://github.com/graphql-dotnet/graphql-client) | 6236c9b2c6f3 | 11.0.100 | `GraphQL.Client.sln` |
| recompone | [BlackLabelHQ/RecompOne](https://github.com/BlackLabelHQ/RecompOne) | 23ba391b3535 | 11.0.100 | `RecompOne.sln` |
| depends | [bjorkstromm/depends](https://github.com/bjorkstromm/depends) | 24382581c311 | 8.0.403 | `depends.sln` |
| samples | [SteeltoeOSS/Samples](https://github.com/SteeltoeOSS/Samples) | 057ce363a0eb | 11.0.100 | `Configuration/src/Steeltoe.Samples.Configuration.slnx` |
| razorenginecore | [adoconnection/RazorEngineCore](https://github.com/adoconnection/RazorEngineCore) | b659f9cbb5ac | 11.0.100 | `RazorEngineCore.sln` |
| arrow-adbc | [apache/arrow-adbc](https://github.com/apache/arrow-adbc) | 09c991e450f3 | 11.0.100 | `csharp/Apache.Arrow.Adbc.sln` |
| aspire | [CommunityToolkit/Aspire](https://github.com/CommunityToolkit/Aspire) | 149ce44a0668 | 11.0.100 | `tests-app-hosts/VLLM.AppHost/VLLM.AppHost.csproj`, `tests-app-hosts/Ollama.AppHost/Ollama.AppHost.csproj`, `src/CommunityToolkit.Aspire.Sftp/CommunityToolkit.Aspire.Sftp.csproj`, `src/CommunityToolkit.Aspire.VLLM/CommunityToolkit.Aspire.VLLM.csproj`, `src/CommunityToolkit.Aspire.Posta/CommunityToolkit.Aspire.Posta.csproj`, `src/CommunityToolkit.Aspire.Chroma/CommunityToolkit.Aspire.Chroma.csproj` |
| azurenamingtool | [Azure/AzureNamingTool](https://github.com/Azure/AzureNamingTool) | 99353c223cdf | 11.0.100 | `src/AzureNamingTool.sln` |
| mimetypemap | [samuelneff/MimeTypeMap](https://github.com/samuelneff/MimeTypeMap) | ba8286e081af | 11.0.100 | `MimeTypes.csproj` |
| netcore-encrypt | [myloveCc/NETCore.Encrypt](https://github.com/myloveCc/NETCore.Encrypt) | 78bb55260460 | 11.0.100 | `src/NETCore.Encrypt/NETCore.Encrypt.csproj` |
| roguesharp | [FaronBracy/RogueSharp](https://github.com/FaronBracy/RogueSharp) | 22181573e2fc | 11.0.100 | `RogueSharp.sln` |
| gb28181-solution | [GB28181/GB28181.Solution](https://github.com/GB28181/GB28181.Solution) | 6cfa537c0232 | 11.0.100 | `Common/Common.csproj`, `WebAdmin/WebAdmin.csproj`, `Logger4Net/Logger4Net.csproj`, `VideoVision/VideoVision.csproj`, `BuiltInMedia/BuiltInMedia.csproj`, `StreamingKit/StreamingKit.csproj` |
| lightinject | [seesharper/LightInject](https://github.com/seesharper/LightInject) | b943de2168be | 8.0.403 | `LightInject.sln` |
| blogger | [thisisnabi/Blogger](https://github.com/thisisnabi/Blogger) | 21e54874c55d | 8.0.403 | `Thisisnabi.Blogger.sln` |
| efcore-genericrepository | [tanvirarjel/EFCore.GenericRepository](https://github.com/tanvirarjel/EFCore.GenericRepository) | 9b9077d33228 | 11.0.100 | `EFCore.GenericRepository.sln` |
| expressionevaluator | [codingseb/ExpressionEvaluator](https://github.com/codingseb/ExpressionEvaluator) | 6c79144bc439 | 11.0.100 | `CodingSeb.ExpressionEvaluator/CodingSeb.ExpressionEvaluator.csproj` |
| opendbdiff | [OpenDBDiff/OpenDBDiff](https://github.com/OpenDBDiff/OpenDBDiff) | 9053eaba990e | 11.0.100 | `OpenDBDiff.Abstractions.Schema/OpenDBDiff.Abstractions.Schema.csproj`, `OpenDBDiff.CLI/OpenDBDiff.CLI.csproj`, `OpenDBDiff.SqlServer.Schema/OpenDBDiff.SqlServer.Schema.csproj` |
| cppast-net | [xoofx/CppAst.NET](https://github.com/xoofx/CppAst.NET) | 4d13cebfa14c | 11.0.100 | `src/CppAst.slnx` |
| npoi-mapper | [donnytian/Npoi.Mapper](https://github.com/donnytian/Npoi.Mapper) | 2c9215adef53 | 11.0.100 | `Npoi.Mapper/Npoi.Mapper.sln` |
| sharprtsp | [ngraziano/SharpRTSP](https://github.com/ngraziano/SharpRTSP) | 84cc5f37c229 | 11.0.100 | `RTSP/RTSP.csproj`, `RtspCameraExample/RtspCameraExample.csproj`, `RtspClientExample/RtspClientExample.csproj`, `RtspMultiplexer/RtspMultiplexer.csproj` |
| chats | [sdcb/chats](https://github.com/sdcb/chats) | f747b64eafa2 | 11.0.100 | `Chats.slnx` |
| excelreport | [hanzhaoxin/ExcelReport](https://github.com/hanzhaoxin/ExcelReport) | 06557b9b69cc | 11.0.100 | `ExcelReport.sln` |
| applicationinsights-dotnet | [microsoft/ApplicationInsights-dotnet](https://github.com/microsoft/ApplicationInsights-dotnet) | d5bf38d55575 | 11.0.100 | `BASE/src/Microsoft.ApplicationInsights/Microsoft.ApplicationInsights.csproj`, `LOGGING/src/NLogTarget/NLogTarget.csproj`, `NETCORE/src/Microsoft.ApplicationInsights.AspNetCore/Microsoft.ApplicationInsights.AspNetCore.csproj`, `NETCORE/src/Microsoft.ApplicationInsights.WorkerService/Microsoft.ApplicationInsights.WorkerService.csproj`, `WEB/Src/Web/Web/Web.csproj` |
| commanddotnet | [bilal-fazlani/commanddotnet](https://github.com/bilal-fazlani/commanddotnet) | 0a413721d270 | 11.0.100 | `CommandDotNet.sln` |
| timewarp-state | [TimeWarpEngineering/timewarp-state](https://github.com/TimeWarpEngineering/timewarp-state) | 3bfc2b780bab | 11.0.100 | `source/timewarp-state/timewarp-state.csproj`, `source/timewarp-state-plus/timewarp-state-plus.csproj`, `source/timewarp-state-blazor/timewarp-state-blazor.csproj`, `source/timewarp-state-analyzer/timewarp-state-analyzer.csproj`, `source/timewarp-state-devtools/timewarp-state-devtools.csproj`, `source/timewarp-state-policies/timewarp-state-policies.csproj` |
| verticalslicearchitecture | [nadirbad/VerticalSliceArchitecture](https://github.com/nadirbad/VerticalSliceArchitecture) | d2eb667e6c85 | 10.0.100 | `VerticalSliceArchitecture.slnx` |
| tomlyn | [xoofx/Tomlyn](https://github.com/xoofx/Tomlyn) | 8448b33fb413 | 11.0.100 | `src/Tomlyn.slnx` |
| server | [graphql-dotnet/server](https://github.com/graphql-dotnet/server) | b289523507f7 | 8.0.403 | `src/All/All.csproj`, `src/Transports.AspNetCore/Transports.AspNetCore.csproj`, `src/Ui.Altair/Ui.Altair.csproj`, `src/Ui.GraphiQL/Ui.GraphiQL.csproj`, `src/Ui.Playground/Ui.Playground.csproj`, `src/Ui.Voyager/Ui.Voyager.csproj` |
| dotnet-api-boilerplate | [yanpitangui/dotnet-api-boilerplate](https://github.com/yanpitangui/dotnet-api-boilerplate) | 74b153c390df | 11.0.100 | `WebApiBoilerplate.sln` |
| blazormonaco | [serdarciplak/BlazorMonaco](https://github.com/serdarciplak/BlazorMonaco) | 8a02d23d3b20 | 11.0.100 | `BlazorMonaco/BlazorMonaco.csproj`, `SampleWebApp/SampleWebApp.csproj` |
| run-aspnetcore | [aspnetrun/run-aspnetcore](https://github.com/aspnetrun/run-aspnetcore) | 4b02c651fb10 | 11.0.100 | `AspnetRun.sln` |
| atldotnet | [Zeugma440/atldotnet](https://github.com/Zeugma440/atldotnet) | 72886cb74b38 | 11.0.100 | `ATL/ATL.csproj`, `ATL.benchmark/ATL.benchmark.csproj`, `ATL.unit-test/ATL.unit-test.csproj` |
| supersafebank | [mizrael/SuperSafeBank](https://github.com/mizrael/SuperSafeBank) | 7f24123b211d | 11.0.100 | `src/SuperSafeBank.sln` |
| htmx-net | [khalidabuhakmeh/Htmx.Net](https://github.com/khalidabuhakmeh/Htmx.Net) | fffa124f38d3 | 10.0.100 | `Htmx.sln` |
| cv4pve-autosnap | [Corsinvest/cv4pve-autosnap](https://github.com/Corsinvest/cv4pve-autosnap) | 96cb3e912d52 | 11.0.100 | `Corsinvest.ProxmoxVE.AutoSnap.slnx` |
| asp-net-core-clean-architecture-cqrs-event-sourcing | [jeangatto/ASP.NET-Core-Clean-Architecture-CQRS-Event-Sourcing](https://github.com/jeangatto/ASP.NET-Core-Clean-Architecture-CQRS-Event-Sourcing) | e3d7d7b12a98 | 10.0.404 | `Shop.slnx` |
| dotnet-microservices-boilerplate | [fullstackhero/dotnet-microservices-boilerplate](https://github.com/fullstackhero/dotnet-microservices-boilerplate) | 3f506d7ebf02 | 11.0.100 | `fluentpos/FluentPos.sln` |
| run-aspnetcore-cqrs | [aspnetrun/run-aspnetcore-cqrs](https://github.com/aspnetrun/run-aspnetcore-cqrs) | 338911bd298c | 11.0.100 | `AspnetRunAngularRealWorld.sln` |
| aspnetcore-proxy | [twitchax/AspNetCore.Proxy](https://github.com/twitchax/AspNetCore.Proxy) | ef2bf59719c1 | 11.0.100 | `AspNetCore.Proxy.sln` |
| serialize-linq | [esskar/Serialize.Linq](https://github.com/esskar/Serialize.Linq) | 44b715ffbea5 | 11.0.100 | `src/Serialize.Linq.sln` |
| alba | [JasperFx/alba](https://github.com/JasperFx/alba) | 49e58f3defe0 | 11.0.100 | `src/Alba.sln` |
| kryptor | [samuel-lucas6/Kryptor](https://github.com/samuel-lucas6/Kryptor) | 2c466965e1a8 | 11.0.100 | `src/Kryptor.sln` |
| netcorebbs | [linezero/NETCoreBBS](https://github.com/linezero/NETCoreBBS) | 71ac2c572f8d | 11.0.100 | `NetCoreBBS.sln` |
| autofilterer | [enisn/AutoFilterer](https://github.com/enisn/AutoFilterer) | b502530b0749 | 11.0.100 | `AutoFilterer.sln` |
| sharpfuzz | [Metalnem/sharpfuzz](https://github.com/Metalnem/sharpfuzz) | 7dde242459c5 | 11.0.100 | `SharpFuzz.sln` |
| anno-core | [duyanming/Anno.Core](https://github.com/duyanming/Anno.Core) | 85bec1f79bc9 | 11.0.100 | `Anno.Core.sln` |
| liquid-application-framework | [Avanade/Liquid-Application-Framework](https://github.com/Avanade/Liquid-Application-Framework) | 6476e1704477 | 11.0.100 | `src/Liquid.Core/Liquid.Core.csproj`, `src/Liquid.Dataverse/Liquid.Dataverse.csproj`, `src/Liquid.Cache.Redis/Liquid.Cache.Redis.csproj`, `src/Liquid.WebApi.Http/Liquid.WebApi.Http.csproj`, `src/Liquid.Cache.Memory/Liquid.Cache.Memory.csproj`, `src/Liquid.Cache.NCache/Liquid.Cache.NCache.csproj` |
| json-flatfile-datastore | [ttu/json-flatfile-datastore](https://github.com/ttu/json-flatfile-datastore) | 7933a993b306 | 11.0.100 | `JsonFlatFileDataStore.sln` |
| cqrs-clean-eventual-consistency | [fals/cqrs-clean-eventual-consistency](https://github.com/fals/cqrs-clean-eventual-consistency) | e4e1be8e737f | 11.0.100 | `src/Ametista.sln` |
| idunno-authentication | [blowdart/idunno.Authentication](https://github.com/blowdart/idunno.Authentication) | 44503fd2ac15 | 11.0.100 | `idunno.Authentication.sln` |
| hangfire-console | [pieceofsummer/Hangfire.Console](https://github.com/pieceofsummer/Hangfire.Console) | 17f9fe550efc | 11.0.100 | `Hangfire.Console.sln` |
| dotnetcore | [rafaelfgx/DotNetCore](https://github.com/rafaelfgx/DotNetCore) | 6fc46a73c2cb | 11.0.100 | `source/DotNetCore.slnx` |
| dapper-fluentmap | [rodri-oliveira-dev/Dapper-FluentMap](https://github.com/rodri-oliveira-dev/Dapper-FluentMap) | 68cfa0a06ee4 | 10.0.404 | `Dapper.FluentMap.slnx` |
| monofoxe | [Martenfur/Monofoxe](https://github.com/Martenfur/Monofoxe) | 628aead1a328 | 11.0.100 | `Monofoxe/Monofoxe.Engine/Monofoxe.Engine.csproj`, `Monofoxe/Monofoxe.Pipeline/Monofoxe.Pipeline.csproj`, `Monofoxe/Monofoxe.Tiled/Monofoxe.Tiled.csproj`, `Templates/template.csproj`, `Templates/src/Monofoxe.Template/Monofoxe.Template.csproj`, `Templates/src/Monofoxe.Template.Content/Monofoxe.Template.Content.csproj` |
| nupdate | [dominic-beger/nUpdate](https://github.com/dominic-beger/nUpdate) | 0fdb26b2138a | 10.0.100 | `nUpdate/nUpdate.csproj`, `nUpdate.UI.Avalonia/nUpdate.UI.Avalonia.csproj`, `nUpdate.Administration/nUpdate.Administration.csproj`, `nUpdate.UpdateInstaller/nUpdate.UpdateInstaller.csproj`, `nUpdate.Administration.Core/nUpdate.Administration.Core.csproj`, `nUpdate.UpdateInstaller.UI.Avalonia/nUpdate.UpdateInstaller.UI.Avalonia.csproj` |
| platformplatform | [platformplatform/PlatformPlatform](https://github.com/platformplatform/PlatformPlatform) | 269de1c18702 | 11.0.100 | `developer-cli/DeveloperCli.slnx` |
| socks5 | [zacbre/Socks5](https://github.com/zacbre/Socks5) | e42806f2c942 | 11.0.100 | `socks5.sln` |
| nacos-sdk-csharp | [nacos-group/nacos-sdk-csharp](https://github.com/nacos-group/nacos-sdk-csharp) | 7afd0d287029 | 11.0.100 | `src/Nacos/Nacos.csproj`, `src/Nacos.AspNetCore/Nacos.AspNetCore.csproj`, `parsers/Nacos.IniParser/Nacos.IniParser.csproj`, `parsers/Nacos.YamlParser/Nacos.YamlParser.csproj`, `src/Nacos.System.Configuration/Nacos.System.Configuration.csproj`, `src/Nacos.Microsoft.Extensions.Configuration/Nacos.Microsoft.Extensions.Configuration.csproj` |
| aggregates-net | [charlessolar/Aggregates.NET](https://github.com/charlessolar/Aggregates.NET) | 3e8efc9ae55d | 11.0.100 | `cake/Build.csproj`, `src/Aggregates.NET/Aggregates.NET.csproj`, `src/Aggregates.NET.Testing/Aggregates.NET.Testing.csproj`, `src/Aggregates.NET.UnitTests/Aggregates.NET.UnitTests.csproj`, `src/Aggregates.NET.EventStore/Aggregates.NET.EventStore.csproj`, `src/Aggregates.NET.NServiceBus/Aggregates.NET.NServiceBus.csproj` |
| birdsitelive | [NicolasConstant/BirdsiteLive](https://github.com/NicolasConstant/BirdsiteLive) | cf0797aed825 | 11.0.100 | `src/BirdsiteLive.sln` |
| pipiclaw | [anan1213095357/PiPiClaw](https://github.com/anan1213095357/PiPiClaw) | aef68c514c8f | 11.0.100 | `PiPiClaw.csproj` |
| dba-dash | [trimble-oss/dba-dash](https://github.com/trimble-oss/dba-dash) | 76cfb5244b87 | 11.0.100 | `DBADash/DBADash.csproj`, `DBADashAI/DBADashAI.csproj`, `DBADashCommon/DBADashCommon.csproj`, `DBADashConfig/DBADashConfig.csproj`, `DBADashService/DBADashService.csproj`, `DBADashAI.Tools/DBADashAI.Tools.csproj` |
| presencelight | [isaacrlevin/presencelight](https://github.com/isaacrlevin/presencelight) | 5603889a898e | 11.0.100 | `src/PresenceLight.Core/PresenceLight.Core.csproj`, `src/PresenceLight.Razor/PresenceLight.Razor.csproj`, `src/PresenceLight.Web/PresenceLight.Web.csproj` |
| volumiser | [CCob/Volumiser](https://github.com/CCob/Volumiser) | 4cc2824ed9ed | 11.0.100 | `Volumiser.sln` |
| messagex | [EvotecIT/MessageX](https://github.com/EvotecIT/MessageX) | 7906758eb8cd | 10.0.100 | `Sources/MessageX.slnx` |
| efcoreinaction-secondedition | [JonPSmith/EfCoreinAction-SecondEdition](https://github.com/JonPSmith/EfCoreinAction-SecondEdition) | 45da60c2f7d7 | 11.0.100 | `EfCoreInAction.Part1.sln` |
| swashbuckle-aspnetcore-filters | [mattfrear/Swashbuckle.AspNetCore.Filters](https://github.com/mattfrear/Swashbuckle.AspNetCore.Filters) | 1b1126a01645 | 11.0.100 | `Swashbuckle.AspNetCore.Filters.slnx` |
| t4 | [mono/t4](https://github.com/mono/t4) | e128cfc9c86f | 11.0.100 | `Mono.TextTemplating.sln` |
| beatmapexporter | [kabiiQ/BeatmapExporter](https://github.com/kabiiQ/BeatmapExporter) | 56f75ffefe2d | 11.0.100 | `BeatmapExporter.sln` |
| csharp | [exercism/csharp](https://github.com/exercism/csharp) | 0a471896f2f1 | 11.0.100 | `generators/Generators.csproj`, `exercises/practice/etl/Etl.csproj`, `exercises/practice/bob/Bob.csproj`, `exercises/practice/pov/Pov.csproj`, `exercises/practice/say/Say.csproj`, `exercises/practice/grep/Grep.csproj` |
| buber-breakfast | [amantinband/buber-breakfast](https://github.com/amantinband/buber-breakfast) | 362a233dba47 | 11.0.100 | `BuberBreakfast.sln` |
| eventcloud | [aspnetboilerplate/eventcloud](https://github.com/aspnetboilerplate/eventcloud) | f18da077b429 | 11.0.100 | `angular/EventCloud.AngularUI.sln` |
| jsonsubtypes | [manuc66/JsonSubTypes](https://github.com/manuc66/JsonSubTypes) | 3586e7d72372 | 11.0.100 | `JsonSubTypes.sln` |
| ratiomaster-net | [NikolayIT/RatioMaster.NET](https://github.com/NikolayIT/RatioMaster.NET) | 9ecae1be85e2 | 11.0.100 | `src/RatioMaster.slnx` |
| bepuphysics1 | [bepu/bepuphysics1](https://github.com/bepu/bepuphysics1) | 88243f8a688b | 11.0.100 | `BEPUik/BEPUik.csproj`, `BEPUphysics/BEPUphysics.csproj`, `BEPUutilities/BEPUutilities.csproj` |
| blog | [linkdotnet/Blog](https://github.com/linkdotnet/Blog) | f709d5bf64af | 11.0.100 | `LinkDotNet.Blog.slnx` |
| statiq-framework | [statiqdev/Statiq.Framework](https://github.com/statiqdev/Statiq.Framework) | 51a3136b387f | 11.0.100 | `src/core/Statiq.App/Statiq.App.csproj`, `src/core/Statiq.Core/Statiq.Core.csproj`, `src/core/Statiq.Common/Statiq.Common.csproj`, `src/extensions/Statiq.Xmp/Statiq.Xmp.csproj`, `src/extensions/Statiq.Sass/Statiq.Sass.csproj`, `src/extensions/Statiq.Lunr/Statiq.Lunr.csproj` |
| botw-save-manager | [DeltaJordan/BotW-Save-Manager](https://github.com/DeltaJordan/BotW-Save-Manager) | 1d97a32361c5 | 11.0.100 | `BotWSaveManager.sln` |
| finderouter | [Coding-Enthusiast/FinderOuter](https://github.com/Coding-Enthusiast/FinderOuter) | f75cc4ddfb4f | 11.0.100 | `Src/FinderOuter.sln` |
| netcorepal-cloud-framework | [netcorepal/netcorepal-cloud-framework](https://github.com/netcorepal/netcorepal-cloud-framework) | 61a509ed3a0a | 11.0.100 | `src/NetCorePal.Attributes/NetCorePal.Attributes.csproj`, `src/NetCorePal.Context.CAP/NetCorePal.Context.CAP.csproj`, `src/NetCorePal.Extensions.Jwt/NetCorePal.Extensions.Jwt.csproj`, `src/NetCorePal.Context.Shared/NetCorePal.Context.Shared.csproj`, `src/NetCorePal.Extensions.Dto/NetCorePal.Extensions.Dto.csproj`, `src/NetCorePal.SkyApm.Diagnostics/NetCorePal.SkyApm.Diagnostics.csproj` |
| teddy | [toniebox-reverse-engineering/teddy](https://github.com/toniebox-reverse-engineering/teddy) | 03e1d6efffbf | 11.0.100 | `Concentus/Concentus.csproj`, `Concentus.Oggfile/Concentus.Oggfile.csproj`, `ID3/ID3.csproj`, `TonieAudio/TonieAudio.csproj` |
| antjob | [NewLifeX/AntJob](https://github.com/NewLifeX/AntJob) | 83a205fb355d | 11.0.100 | `蚂蚁.slnx` |
| ffmediatoolkit | [radek-k/FFMediaToolkit](https://github.com/radek-k/FFMediaToolkit) | 935d411aa9de | 11.0.100 | `FFMediaToolkit.sln` |
| pastel | [silkfire/Pastel](https://github.com/silkfire/Pastel) | 42649113ab34 | 11.0.100 | `Pastel.sln` |
| yuniql | [rdagumampan/yuniql](https://github.com/rdagumampan/yuniql) | aacc4fed322c | 11.0.100 | `yuniql.sln` |
| dora | [jiangjinnan/Dora](https://github.com/jiangjinnan/Dora) | ea5ece8563fa | 11.0.100 | `src/Interception/Interception/Interception.csproj`, `src/OpenTelemetry/OpenTelemetry/OpenTelemetry.csproj`, `src/OpenTelemetry/OpenTelemetry.Http/OpenTelemetry.Http.csproj`, `src/OpenTelemetry/OpenTelemetry.Zipkin/OpenTelemetry.Zipkin.csproj`, `src/Interception/Interception.AspNetCore/Interception.AspNetCore.csproj`, `src/OpenTelemetry/OpenTelemetry.AspNetCore/OpenTelemetry.AspNetCore.csproj` |
| qlnet | [amaggiulli/QLNet](https://github.com/amaggiulli/QLNet) | f715d2fc2100 | 11.0.100 | `QLNet.sln` |
| sharpneat | [colgreen/sharpneat](https://github.com/colgreen/sharpneat) | ce70e51fead0 | 11.0.100 | `src/EfficacySampler/EfficacySampler.csproj`, `src/SharpNeat/SharpNeat.csproj`, `src/SharpNeat.Tasks/SharpNeat.Tasks.csproj` |
| tmdblib | [jellyfin/TMDbLib](https://github.com/jellyfin/TMDbLib) | 34010763ca91 | 11.0.100 | `TMDbLib.slnx` |
| dns | [kapetan/dns](https://github.com/kapetan/dns) | d8f973cb3104 | 11.0.100 | `DNS.sln` |
| idisposableanalyzers | [DotNetAnalyzers/IDisposableAnalyzers](https://github.com/DotNetAnalyzers/IDisposableAnalyzers) | 57fe587704e4 | 11.0.100 | `IDisposableAnalyzers/IDisposableAnalyzers.csproj`, `IDisposableAnalyzers.Benchmarks/IDisposableAnalyzers.Benchmarks.csproj`, `ValidCode.Web/ValidCode.Web.csproj` |
| neo4jclient | [DotNet4Neo4j/Neo4jClient](https://github.com/DotNet4Neo4j/Neo4jClient) | a18f7a74d1b4 | 11.0.100 | `Neo4jClient.sln` |
| rusttext | [Illson/RustText](https://github.com/Illson/RustText) | 8cf932e8d5e9 | 11.0.100 | `src/AvaloniaEdit/AvaloniaEdit.csproj`, `src/RustText/RustText.csproj` |
| saea | [yswenli/SAEA](https://github.com/yswenli/SAEA) | 3580514c587c | 11.0.100 | `Src/SAEA.DNS/SAEA.DNS.csproj`, `Src/SAEA.FTP/SAEA.FTP.csproj`, `Src/SAEA.RPC/SAEA.RPC.csproj`, `Src/SAEA.P2P/SAEA.P2P.csproj`, `Src/SAEA.MVC/SAEA.MVC.csproj`, `Src/SAEA.Http/SAEA.Http.csproj` |
| sharpyaml | [xoofx/SharpYaml](https://github.com/xoofx/SharpYaml) | bd85db33ceb4 | 11.0.100 | `src/SharpYaml.slnx` |
| starblog | [Deali-Axy/StarBlog](https://github.com/Deali-Axy/StarBlog) | dc5c30204b95 | 11.0.100 | `StarBlog.Demo.sln` |
| objectdumper | [thomasgalliker/ObjectDumper](https://github.com/thomasgalliker/ObjectDumper) | e1c986f87676 | 11.0.100 | `ObjectDumper.sln` |
| eventualshop | [AntonioFalcaoJr/EventualShop](https://github.com/AntonioFalcaoJr/EventualShop) | d63e424fb770 | 11.0.100 | `src/Contracts/Contracts.csproj`, `src/Web/WebAPI/WebAPI.csproj`, `src/Services/Order/Command/Domain/Domain.csproj`, `src/Services/Account/Command/Domain/Domain.csproj`, `src/Services/Payment/Command/Domain/Domain.csproj`, `src/Services/Catalog/Command/Domain/Domain.csproj` |
| fytsoacms | [feiyit/FytSoaCms](https://github.com/feiyit/FytSoaCms) | 472458eb1c6c | 11.0.100 | `FytSoa.sln` |
| jellyfin-smartlists-plugin | [jyourstone/jellyfin-smartlists-plugin](https://github.com/jyourstone/jellyfin-smartlists-plugin) | 313890c8ae85 | 11.0.100 | `Jellyfin.Plugin.SmartLists.sln` |
| markdown-avalonia | [whistyun/Markdown.Avalonia](https://github.com/whistyun/Markdown.Avalonia) | 19a16f7f6cb8 | 11.0.100 | `Markdown.Avalonia.sln` |
| powerbi-powershell | [microsoft/powerbi-powershell](https://github.com/microsoft/powerbi-powershell) | 43f631743c79 | 8.0.403 | `src/Common/Common.Api/Common.Api.csproj`, `src/Common/Common.Client/Common.Client.csproj`, `src/Common/Commands.Common/Commands.Common.csproj`, `src/Common/Common.Abstractions/Common.Abstractions.csproj`, `src/Common/Common.Dependencies/Common.Dependencies.csproj`, `src/Common/Common.Authentication/Common.Authentication.csproj` |
| rd | [JetBrains/rd](https://github.com/JetBrains/rd) | b9f125cdefee | 11.0.100 | `rd-net/Rd.sln` |
| rhino-inside | [mcneel/rhino.inside](https://github.com/mcneel/rhino.inside) | a67f39d4e204 | 11.0.100 | `src/RhinoInside.sln` |
| mutateful | [carrierdown/mutateful](https://github.com/carrierdown/mutateful) | 15f52eb0598c | 11.0.100 | `src/mutate4l.sln` |
| pixelviewer | [carina-studio/PixelViewer](https://github.com/carina-studio/PixelViewer) | 1b75f4f6629d | 11.0.100 | `PixelViewer.sln` |
| rgb-net | [DarthAffe/RGB.NET](https://github.com/DarthAffe/RGB.NET) | 3c5af72b25c7 | 11.0.100 | `RGB.NET.sln` |
| sleet | [emgarten/Sleet](https://github.com/emgarten/Sleet) | 135556137fba | 11.0.100 | `Sleet.slnx` |
| ssw-verticalslicearchitecture | [SSWConsulting/SSW.VerticalSliceArchitecture](https://github.com/SSWConsulting/SSW.VerticalSliceArchitecture) | d56280f76258 | 11.0.100 | `SSW.VerticalSliceArchitecture.slnx` |
| jsondiffpatch-net | [wbish/jsondiffpatch.net](https://github.com/wbish/jsondiffpatch.net) | 9ecc72c9a45c | 11.0.100 | `Src/JsonDiffPatchDotNet.sln` |
| orchardcore-samples | [OrchardCMS/OrchardCore.Samples](https://github.com/OrchardCMS/OrchardCore.Samples) | 9b89800c6dcb | 11.0.100 | `OrchardCore.Samples.slnx` |
| parbad | [Sina-Soltani/Parbad](https://github.com/Sina-Soltani/Parbad) | 92fea84ab903 | 11.0.100 | `Parbad.sln` |
| sikiro | [SkyChenSky/Sikiro](https://github.com/SkyChenSky/Sikiro) | a66e221293db | 11.0.100 | `Sikiro.sln` |
| csly | [b3b00/csly](https://github.com/b3b00/csly) | 43868f3fac8f | 11.0.100 | `sly.sln` |
| dispatchr | [hasanxdev/DispatchR](https://github.com/hasanxdev/DispatchR) | 69be51282eda | 11.0.100 | `DispatchR.slnx` |
| etpro | [526077247/ETPro](https://github.com/526077247/ETPro) | 6a19e7f02938 | 11.0.100 | `Robot/App/Robot.App.csproj`, `Robot/Hotfix/Robot.Hotfix.csproj`, `Server/App/Server.App.csproj`, `Server/Hotfix/Server.Hotfix.csproj`, `ThirdParty/ETTask/ETTask.csproj`, `ThirdParty/UnityEngine/UnityEngine.csproj` |
| moeloaderp | [xplusky/MoeLoaderP](https://github.com/xplusky/MoeLoaderP) | 0025dd999306 | 11.0.100 | `MoeLoaderP.Core/MoeLoaderP.Core.csproj` |
| aspnetsaml | [jitbit/AspNetSaml](https://github.com/jitbit/AspNetSaml) | 85115d0d7d36 | 11.0.100 | `AspNetSaml.sln` |
| binarykits-zpl | [BinaryKits/BinaryKits.Zpl](https://github.com/BinaryKits/BinaryKits.Zpl) | 25edadaa8674 | 11.0.100 | `src/BinaryKits.Zpl.sln` |
| visitormanagement | [neozhu/visitormanagement](https://github.com/neozhu/visitormanagement) | deb558921010 | 11.0.100 | `CleanArchitecture.Blazor.sln` |
| dotnet-fake-json-server | [ttu/dotnet-fake-json-server](https://github.com/ttu/dotnet-fake-json-server) | b8c23e04503e | 11.0.100 | `FakeServer.sln` |
| jwtauthdemo | [dotnet-labs/JwtAuthDemo](https://github.com/dotnet-labs/JwtAuthDemo) | 956f092d61eb | 11.0.100 | `webapi/JwtAuthDemo.sln` |
| nlog-extensions-logging | [NLog/NLog.Extensions.Logging](https://github.com/NLog/NLog.Extensions.Logging) | 6cb51eb77730 | 11.0.100 | `NLog.Extensions.Logging.slnx` |
| sapphiredb | [SapphireDb/SapphireDb](https://github.com/SapphireDb/SapphireDb) | efa1bbee8633 | 11.0.100 | `WebUI.sln` |
| mond | [Rohansi/Mond](https://github.com/Rohansi/Mond) | 7a32062ec257 | 11.0.100 | `Mond/Mond.csproj`, `Mond.Benchmarks/Mond.Benchmarks.csproj`, `Mond.RemoteDebugger/Mond.RemoteDebugger.csproj`, `Mond.Repl/Mond.Repl.csproj`, `Mond.SourceGenerator/Mond.SourceGenerator.csproj` |
| quic-net | [Vect0rZ/Quic.NET](https://github.com/Vect0rZ/Quic.NET) | 112e3043cdd1 | 11.0.100 | `QuickNet.Utilities/QuicNet.Utilities.csproj`, `QuicNet/QuicNet.csproj`, `QuicNet.Infrastructure/QuicNet.Infrastructure.csproj` |
| aspnetcoreopeniddict | [damienbod/AspNetCoreOpenIddict](https://github.com/damienbod/AspNetCoreOpenIddict) | 3e61e4d43fc6 | 11.0.100 | `ResourceServer/ResourceServer.csproj`, `IdentityProvider/IdentityProvider.csproj`, `ClientCredentialsFlow/GrpcApi/GrpcApi.csproj`, `Blazor.BFF.OpenIddict/Server/Blazor.BFF.OpenIddict.Server.csproj`, `Blazor.BFF.OpenIddict/Shared/Blazor.BFF.OpenIddict.Shared.csproj`, `ClientCredentialsFlow/GrpcAppClientConsole/GrpcAppClientConsole.csproj` |
| blazor-ui | [telerik/blazor-ui](https://github.com/telerik/blazor-ui) | 3a354fa154f4 | 11.0.100 | `grid/print/PrintGrid.csproj`, `drawer/sidenav/sidenav.csproj`, `agentic-ui-generator/elyra/elyra.csproj`, `chart/label-template/FormatLabel.csproj`, `grid/merge-cells-rows/MergeCells.csproj`, `calendar/allowed-dates/allowed_dates.csproj` |
| domain-driven-design-sample | [henriquelourente/Domain-Driven-Design-Sample](https://github.com/henriquelourente/Domain-Driven-Design-Sample) | 33003f2cffba | 11.0.100 | `SampleLibrary.sln` |
| fluxzy-core | [haga-rak/fluxzy.core](https://github.com/haga-rak/fluxzy.core) | e4658b501bbe | 11.0.100 | `src/Fluxzy/fluxzy.csproj`, `src/Fluxzy.Core/Fluxzy.Core.csproj`, `build/Fluxzy.Build/Fluxzy.Build.csproj`, `src/Fluxzy.Core.Pcap/Fluxzy.Core.Pcap.csproj`, `src/Fluxzy.Extensions/Fluxzy.Extensions.csproj`, `src/Fluxzy.Tools.DocGen/Fluxzy.Tools.DocGen.csproj` |
| fastcloner | [lofcz/FastCloner](https://github.com/lofcz/FastCloner) | c3fc2eb89272 | 11.0.100 | `src/FastCloner.slnx` |
| codai | [meysamhadeli/codai](https://github.com/meysamhadeli/codai) | 5e9af6710530 | 10.0.100 | `Codai.slnx` |
| blazor-filesystemaccess | [KristofferStrube/Blazor.FileSystemAccess](https://github.com/KristofferStrube/Blazor.FileSystemAccess) | a318303142cb | 11.0.100 | `src/KristofferStrube.Blazor.FileSystemAccess/KristofferStrube.Blazor.FileSystemAccess.csproj` |
| astar | [roy-t/AStar](https://github.com/roy-t/AStar) | 3d57efaa83c8 | 11.0.100 | `Roy-T.AStar/Roy-T.AStar.csproj`, `Roy-T.AStar.Benchmark/Roy-T.AStar.Benchmark.csproj` |
| dug | [unfrl/dug](https://github.com/unfrl/dug) | 0277813d9e55 | 11.0.100 | `cli/dug.csproj` |
| rapidcms | [ThomasBleijendaal/RapidCMS](https://github.com/ThomasBleijendaal/RapidCMS) | 42605fdbce5d | 11.0.100 | `src/RapidCMS.Api.Core/RapidCMS.Api.Core.csproj`, `src/RapidCMS.Api.WebApi/RapidCMS.Api.WebApi.csproj`, `src/RapidCMS.Core/RapidCMS.Core.csproj`, `src/RapidCMS.Repositories/RapidCMS.Repositories.csproj`, `src/RapidCMS.UI/RapidCMS.UI.csproj` |
| restairline | [twzhangyang/RestAirline](https://github.com/twzhangyang/RestAirline) | a81fa88230cf | 11.0.100 | `docker-compose/docker-compose.csproj`, `src/Shared/RestAirline.Web/RestAirline.Web.csproj`, `src/Shared/RestAirline.Shared/RestAirline.Shared.csproj`, `src/Booking/RestAirline.Booking.Api/RestAirline.Booking.Api.csproj`, `src/Booking/RestAirline.Booking.Domain/RestAirline.Booking.Domain.csproj`, `src/Booking/RestAirline.Booking.Commands/RestAirline.Booking.Commands.csproj` |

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
3. Run `Update-OssCorpus.ps1 -Write`, then the lock service, then the build service.
4. Run `Update-OssCorpus.ps1` (without `-Write`) to confirm the pins.

## Limits

- Builds are compile-only. Tests are not run. The audit can [compare its results with an earlier report](../../docs/analyzer-audit.md#compare-with-an-earlier-run).
- The SDK image bundles `FSharp.Core`, and a repository's own feeds can serve a different build of the same version. The build script installs the bundled copy before restoring, so the lock files match on a cold package cache.
- Lock files pin NuGet content at the time the lock service ran. If nuget.org deletes a package, the locked restore fails rather than picking another version.
- The lock files total about 148 MB. `locks/elsa-core` (about 27 MB) and `locks/abp` (about 16 MB) account for most of it, because those solutions contain the most projects.
- Some repositories contain CRLF files that `.gitattributes` marks `eol=lf`. Git reports those checkouts as modified, but the bytes match the pinned commit.
