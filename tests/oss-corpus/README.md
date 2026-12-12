# External C# corpus submodules

`tests/oss-corpus/repos/` holds 100 popular C# repositories as git submodules. They are inputs for analyzer snapshot tests. Only the gitlinks are committed: the upstream source is never copied into this repository. All 100 build on Linux with their locked packages.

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

100 `build` services pass against the checked-in lock files, with `--locked-mode` and `Release` configuration. All 100 were built with the final build scripts on 2026-12-09. Each row names the solution or project files built. Full commit SHAs are in [sources.json](sources.json).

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
- The lock files total about 96 MB. `locks/elsa-core` (about 27 MB) and `locks/abp` (about 16 MB) account for most of it, because those solutions contain the most projects.
- Some repositories contain CRLF files that `.gitattributes` marks `eol=lf`. Git reports those checkouts as modified, but the bytes match the pinned commit.
