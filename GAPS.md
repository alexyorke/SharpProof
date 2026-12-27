# OSS audit coverage gaps

The [500 pinned repositories](tests/oss-corpus/README.md) are part of SharpProof through [#845](https://github.com/alexyorke/SharpProof/pull/845). Every submodule commit matches the manifest. The audit checks C# product code once per target framework. A declaration lowers exactly when the frontend accounts for the whole body. Purity requires a separate verdict.

## Scope and changes reviewed

The first 100 repositories used `master` at `33e27b5bc` with #862 at `ace9cacc9` and #863 at `4d0f46e7e`. The additional repositories used `master` at `19691c17e`, which includes #862, with #863 at `5ae4ebbaa`. The resulting source tree matches #863 at `752a7b410`. The [audit status](docs/audit-status.md) describes an earlier run.

- [#862](https://github.com/alexyorke/SharpProof/pull/862) fixes two analyzer crashes and handles selected expressions. Remaining boundaries include lifted source operators, lifted metadata conversions through non-nullable parameters, jagged array casts, combined generic type patterns, and record clones outside the supported sealed cases. Opaque handling of `new T()`, `sizeof`, ranges, indices and UTF-8 literals still leaves precision gaps.
- [#863](https://github.com/alexyorke/SharpProof/pull/863) admits selected instance calls on `beforefieldinit` types and explicit static constructors. Cross-type static access, unsafe initializer chains and calls that may access static state still require analysis. An opaque static constructor can affect all state, so a caller may still lack a purity verdict.

## Remaining frontend work

- **Callables and storage.** Model shared captured variables, nested functions, expression trees, and constructors with base calls, initializers or chained constructors. Direct analysis of a constructor or lambda has its own admission rules.
- **Signatures and control flow.** Handle pointer and function pointer parameters, by-reference returns, array and dynamic signatures, async builders, async struct members, and async anonymous functions. Distinguish unsupported signatures from declarations without bodies.
- **Effects and mutation.** Track compound updates on delegates, nullable and struct storage, field and property writes through aliases, and source calls through dispatch or by-reference arguments. Model array initializers and element writes by element type.
- **Expressions.** Resolve the individual conversions, patterns, framework calls, operators, and string operations in the inventory. A generic label can hide the specific operand or callee, so use the original entry to reproduce that case.
- **Analysis limits.** Trace work exhaustion separately from the audit timer. Replaying an entry in isolation can distinguish a slow analysis from a refusal that persists across runs.

## Audit failures

- **Legacy framework references.** `RegExtract [net40]` and `Masuit.Tools.Net45 [net45]` build with their locked dependencies. The audit compiler reports `CS0012` for `ValueType` from retargetable `mscorlib 2.0.5.0` and `CS8130` for deconstruction in RegExtract. Check the reference set before using these results to prioritize lowering.
- **Interface registration.** Both targets also throw `ArgumentException` in `IrFactory.RegisterImplementedReferenceInterface` through `RoslynTypeMapper.Map`. Reproduce with `RegExtract/ExtractionPlan.cs:33` (`CreatePlan`) and check how the mapper handles an interface lacking a certified nominal view. Replay after correcting references to determine whether the fault persists. The crash sites handled in #862 are separate.

## Selected methods

The [500-method gate](tests/SharpProof.Gates/Corpus/README.md) samples four libraries. Its combined snapshot has 52 proven methods, 51 refuted methods and 397 unknowns. The two tuple conversions in #862 (`OSS0230` and `OSS0263`) now reach effect analysis and remain unknown. #863 leaves the snapshot counts unchanged.

| Remaining diagnostic | Methods | Work to investigate |
| --- | ---: | --- |
| `SP0002` | 317 | Resolve observable effects, including mutations of fresh arrays, escape, disposal, locks, and cached state. Inspect `OSS0308`, `OSS0229` and `OSS0326`. |
| `SP0047 UnsupportedOperationKind` | 69 | Trace the first refusing operation. The examples below identify constructs present in the affected bodies. |
| `SP0047 UnsupportedTarget` | 9 | Support by-reference signatures for generic graph and collection references (`OSS0008`, `OSS0009`, `OSS0012`, `OSS0095`, `OSS0096`, `OSS0104`), generic `out TValue` (`OSS0212`) and `ref long` overrides (`OSS0470`, `OSS0471`). |
| `SP0047 UnsupportedControlFlow` | 1 | Reproduce the nested graph enumeration, `continue` and early returns in `OSS0171` (`BellmanFordShortestPaths._checkOptimalityConditions`). |
| `SP0047 EntryInitialization` | 1 | Account for the declaring type's dictionary initializer in `OSS0479` (`IcelandicNumberToWordsConverter.IsAndSplitNeeded`). |

The operation diagnostic names a broad category. These cases give starting points for smaller reproductions.

- Generic null checks and comparisons (`OSS0018`, `OSS0019`), multidimensional array elements (`OSS0035`), class construction into array slots (`OSS0082`, `OSS0163`) and generic spreads (`OSS0201`).
- Source calls with `out` arguments (`OSS0083`, `OSS0164`), `Array.Resize` on a field inside exception handling (`OSS0145`) and calls with reference arguments (`OSS0475`, `OSS0485`).
- Property and declaration patterns in switches (`OSS0203`, `OSS0283`), nullable equality and construction (`OSS0226`), and switch defaults returning cached interfaces or throwing (`OSS0360`, `OSS0397`).
- Delegate invocation and closure capture (`OSS0234`, `OSS0235`, `OSS0237`, `OSS0272`, `OSS0293`), method groups (`OSS0405`), reflection and callbacks (`OSS0422`).
- Static caches, interface dispatch and struct calls (`OSS0301`, `OSS0313`, `OSS0328`, `OSS0358`, `OSS0392`, `OSS0406`, `OSS0420`, `OSS0434`).
- Culture-sensitive formatting, interpolation and `StringBuilder` (`OSS0385`, `OSS0403`, `OSS0447`, `OSS0449`, `OSS0455`), floating-point arithmetic and casts (`OSS0426`, `OSS0461`), struct iteration and concatenation in loops (`OSS0466`, `OSS0499`).

## Repository audit

**Partial run.** The inventory covers 168 of 500 repositories. The remaining 332 have no results in this run.

The audit classified 3,585 project targets and 2,290,350 declarations. It skipped 30,222 generated files. The 2,691 distinct labels below include every reported reason, even a single occurrence or a reason that appeared alongside others.

| Declaration | Total | Exact | Incomplete |
| --- | ---: | ---: | ---: |
| Method | 994,389 | 810,098 | 184,291 |
| Accessor | 778,814 | 738,704 | 40,110 |
| Anonymous method | 138 | 43 | 95 |
| Constructor | 148,953 | 37,351 | 111,602 |
| Conversion | 3,038 | 2,503 | 535 |
| Destructor | 389 | 0 | 389 |
| Expression indexer | 645 | 635 | 10 |
| Expression property | 121,746 | 103,460 | 18,286 |
| Lambda | 223,548 | 90,263 | 133,285 |
| Local function | 13,030 | 3,243 | 9,787 |
| Operator | 5,660 | 4,903 | 757 |
| Total | 2,290,350 | 1,791,203 | 499,147 |

### Missing or incomplete inputs

The following targets or build errors limit the findings.

```text
masuit-tools / CompileErrors 93
propertychanged / AssemblyFSharp [netstandard2.0]: not a C# project (.fsproj)
rabbitmq-stream-dotnet-client / RabbitMQ.Stream.Client.PerfTest [net8.0]: not a C# project (.fsproj)
rabbitmq-stream-dotnet-client / RabbitMQ.Stream.Client.PerfTest [net9.0]: not a C# project (.fsproj)
regextract / CompileErrors 65
wtrace / wtrace.cmd [net48]: not a C# project (.fsproj)
```

### Repositories awaiting results

```text
5d-diplomacy-with-multiverse-time-travel
abot
acmebot
aggregates-net
agileconfig
akka-net
alba
anno-core
antjob
ape-volo-admin
applicationinsights-dotnet
arrow-adbc
asp-net-core-clean-architecture-cqrs-event-sourcing
asp-net-core-template
aspect-injector
aspire
aspnetcore-ddd
aspnetcore-proxy
aspnetcoreopeniddict
aspnetcorespa
aspnetsaml
astar
asyncawaitbestpractices
atldotnet
audioswitch
authpermissions-aspnetcore
autofilterer
autowrapper
azure-cost-cli
azurenamingtool
beatmapexporter
beetlex
benchmarks
bepuphysics1
binarykits-zpl
bing-netcore
birdsitelive
blazor-filesystemaccess
blazor-ui
blazormonaco
blog
blog-core
blogger
booklibconnect
botw-save-manager
buber-breakfast
buildalyzer
c-sharp-console-gui-framework
c5
carter
celeste64
chansort
chats
clean-minimal-api
cleanarchitecture
cleanarchitecture-webapi
clifx
closedxml
closedxml-report
clrmd
codai
codeconverter
commanddotnet
commandlineutils
consoleappframework
consoletables
contosouniversitydotnetcore-pages
core
core-admin
cppast-net
cqrs-clean-eventual-consistency
craftsman
cron-expression-descriptor
cronos
cruciblec2
crystal
cs12dotnet8
csharp
csharp-driver
csharp-lua
csharpier
csly
csprojtovs2017
csvhelper
cv4pve-autosnap
dapper-fluentmap
dapper-simplecrud
dba-dash
design-patterns-csharp
design-patterns-explained-with-food
designpatternslibrary
dispatchr
dnczeus
dns
domain-driven-design-sample
dora
dotliquid
dotnet-api-boilerplate
dotnet-fake-json-server
dotnet-microservices-boilerplate
dotnet-serve
dotnetcore
dotnetcoreplugins
downloader
dug
dumpify
duplicati
dynamicexpresso
easycaching
easymodbustcp-net
efcore-genericrepository
efcore-pg
efcoreinaction-secondedition
english-for-programmers
enode
entityframework-exceptions
entityframework-reverse-poco-code-first-generator
error-or
errorprone-net
esc-pos-net
eshoponweb
etl-net
etpro
eventcloud
eventualshop
evolve
excelmapper
excelreport
exhyperv
expressionevaluator
extcore
familybucket
fast-member
fastcloner
fastgithub
featuremanagement-dotnet
ffmediatoolkit
ffmpegcore
file-tunnel
filehelpers
finderouter
firebase-database-dotnet
fixie
fleck
fluxor
fluxzy-core
fracturedjson
freeredis
fytsoacms
gb28181-solution
geometry3sharp
graphql-client
gsharp
handlebars-net
hangfire-console
hangfire-httpjob
htmx-net
idgen
idisposableanalyzers
idunno-authentication
imgbot
impostor
ipban
jellyfin-plugin-douban
jellyfin-smartlists-plugin
jieba-net
jil
json-flatfile-datastore
jsondiffpatch-net
jsonsubtypes
jurassic
jwt
jwtauthdemo
kafkaflow
keepass-password-dumper
kernel-memory
keycloak-authorization-services-dotnet
kryptor
kurukuru
libation
libusbdotnet
lightinject
linqfaster
linqkit
liquid-application-framework
lottieviewconvert
m-r
magicodes-ie
mail-archiver
markdown-avalonia
meiam-system
meltype
memory-dll
messagex
metadata-extractor-dotnet
mikusb
mimetypemap
minver
mockhttp
mockqueryable
moeloaderp
mond
monofoxe
mutateful
nacos-sdk-csharp
narchitecture
natasha
nats-net-v1
nattypetester
neo4jclient
netarchtest
netcore-encrypt
netcorebbs
netcorepal-cloud-framework
netdevpack
newlife-redis
nlog-extensions-logging
nmodbus
npoco
npoi-mapper
nupdate
nzbdav
objectdumper
octo-fiesta
omensuperhub
omnisharp-roslyn
onion-architecture-asp-net-core
opendbdiff
optiscaler-client
orchardcore-samples
parbad
pastel
petapoco
pipiclaw
piranha-core
pitstop
pixelviewer
platformplatform
pororoca
pose
powerbi-powershell
powerup
presencelight
projectpsx
ps3-disc-dumper
ps5normodifier
qlnet
quic-net
rackpeek
rapidcms
ratiomaster-net
rawrabbit
razorenginecore
rd
readline
recompone
recyclarr
redox
regiontoshare
reloaded-ii
restairline
restease
revo
rgb-net
rhino-inside
roguesharp
roslynquoter
run-aspnetcore
run-aspnetcore-cqrs
rusttext
saea
saml2
samples
sapphiredb
scriptcs
sendgrid-csharp
sep
serialize-linq
server
sfp
sharpblock
sharpfuzz
sharpmake
sharpneat
sharprepository
sharprompt
sharprtsp
sharpyaml
sieve
sikiro
sleet
slimmessagebus
smartsql
soapcore
socks5
soundfingerprinting
specification
spotifyapi-net
sqids-dotnet
sqlquerystress
ssw-verticalslicearchitecture
standard-webhooks
starblog
statiq-framework
stryker-net
subrenamer
supersafebank
swashbuckle-aspnetcore-filters
t4
taskomask
teddy
texturesynthesis
timewarp-state
tmdblib
tomlyn
transub-player
tusdotnet
verticalslicearchitecture
visitormanagement
volumiser
watchdog
watsontcp
webapiclient
weboptimizer
websocket-client
workflowengine-net
wtelegramclient
xenia-manager
yuniql
zio
zlogger
zonylrctoolsx
```

## All reported reasons

Each row gives the number of methods reporting the label, the number of methods where it was the sole reason, and the number of other declarations reporting it. Multiple labels may apply to one declaration. A refusal can hide later operations. A bodyless declaration is a scope limit. A timeout or exception requires a replay to distinguish a slow or failed analysis from an unsupported construct.

### `(lowering work budget exhausted)`

```text
  Methods      Sole     Other  Reason
    2,326       425       100  (lowering work budget exhausted)
```

### `AnalyzerException`

```text
  Methods      Sole     Other  Reason
       61        61         8  AnalyzerException: ArgumentException
```

### `AuditTimeout`

```text
  Methods      Sole     Other  Reason
       16        16         4  AuditTimeout: 10s
```

### `ContractBinding`

```text
  Methods      Sole     Other  Reason
        9         9         5  ContractBinding: UnsupportedTarget: In parameter of nullable
        8         8        34  ContractBinding: UnsupportedTarget: In parameter of struct
        2         2         0  ContractBinding: UnsupportedTarget: Out parameter of array
        2         2         0  ContractBinding: UnsupportedTarget: Out parameter of dynamic
      159       159         2  ContractBinding: UnsupportedTarget: Out parameter of nullable
       24        24         0  ContractBinding: UnsupportedTarget: Out parameter of pointer
       10        10         5  ContractBinding: UnsupportedTarget: Ref parameter of nullable
      155       155         4  ContractBinding: UnsupportedTarget: Ref parameter of pointer
        0         0       132  ContractBinding: UnsupportedTarget: Ref parameter of struct
        4         4         4  ContractBinding: UnsupportedTarget: RefReadOnlyParameter parameter of struct
        0         0     7,740  ContractBinding: UnsupportedTarget: async anonymous function
        6         6         0  ContractBinding: UnsupportedTarget: async method builder
       20        20         0  ContractBinding: UnsupportedTarget: async result of array
        4         4         0  ContractBinding: UnsupportedTarget: async result of dynamic
       27        27         3  ContractBinding: UnsupportedTarget: async return of class
      113       113         0  ContractBinding: UnsupportedTarget: async struct member
      391       391        21  ContractBinding: UnsupportedTarget: async void
        0         0        31  ContractBinding: UnsupportedTarget: by-reference parameters in a combination not admitted
        0         0     3,089  ContractBinding: UnsupportedTarget: callable shape
   83,215    83,215    30,390  ContractBinding: UnsupportedTarget: declaration has no body
      419       419        39  ContractBinding: UnsupportedTarget: parameter of array
      180       180        90  ContractBinding: UnsupportedTarget: parameter of dynamic
       19        19         7  ContractBinding: UnsupportedTarget: parameter of function pointer
      920       920       331  ContractBinding: UnsupportedTarget: parameter of pointer
      460       460     1,319  ContractBinding: UnsupportedTarget: ref return
      339       339        59  ContractBinding: UnsupportedTarget: return of array
      215       215        99  ContractBinding: UnsupportedTarget: return of dynamic
        0         0       243  ContractBinding: UnsupportedTarget: return of function pointer
      112       112       309  ContractBinding: UnsupportedTarget: return of pointer
```

### `ConversionMayChangeValue`

```text
  Methods      Sole     Other  Reason
        1         0         0  ConversionMayChangeValue: ArrayElementReference of System_IntPtr
        7         0         0  ConversionMayChangeValue: LocalReference of System_IntPtr
        1         0         0  ConversionMayChangeValue: LocalReference of System_UIntPtr
        1         1         0  ConversionMayChangeValue: call source class instance [throws] [same-type]
        1         0         0  ConversionMayChangeValue: conversion to System_Byte
        1         0         0  ConversionMayChangeValue: conversion to System_Char
        1         0         0  ConversionMayChangeValue: conversion to System_Int16
       77         6         1  ConversionMayChangeValue: conversion to System_Int32
       46        14        21  ConversionMayChangeValue: conversion to System_Int64
        1         0         0  ConversionMayChangeValue: conversion to System_SByte
        1         0         0  ConversionMayChangeValue: conversion to System_UInt16
       55         0         0  ConversionMayChangeValue: conversion to System_UInt32
       47        12         1  ConversionMayChangeValue: conversion to System_UInt64
        2         0         0  ConversionMayChangeValue: field source struct
```

### `InvalidOperation`

```text
  Methods      Sole     Other  Reason
        1         0         0  InvalidOperation: Invalid of System_Object
        2         1         0  InvalidOperation: Invalid of class
        1         0         0  InvalidOperation: LocalReference of class
        8         0         0  InvalidOperation: LocalReference of pointer
        3         0         6  InvalidOperation: None of System_Boolean
       58         7        13  InvalidOperation: None of System_Byte
        6         0         0  InvalidOperation: None of System_Char
       28        13         0  InvalidOperation: None of System_Double
        3         0         2  InvalidOperation: None of System_Int16
      269        17        10  InvalidOperation: None of System_Int32
       79        31         7  InvalidOperation: None of System_Int64
        1         0         0  InvalidOperation: None of System_IntPtr
        2         0         0  InvalidOperation: None of System_SByte
       32        17         0  InvalidOperation: None of System_Single
        6         0         0  InvalidOperation: None of System_UInt16
       16         3         0  InvalidOperation: None of System_UInt32
       18         3         2  InvalidOperation: None of System_UInt64
    1,463       658       168  InvalidOperation: None of struct
       24        24         0  InvalidOperation: None of type parameter
        4         0         0  InvalidOperation: ParenthesizedExpression
        1         1         0  InvalidOperation: call source class instance ref/out
        1         1         0  InvalidOperation: call source class instance ref/out [type-initializer]
        8         0         0  InvalidOperation: call source class static ref/out [same-type]
        2         0         0  InvalidOperation: call source struct instance ref/out [same-type]
       14        14         0  InvalidOperation: call source struct static [throws] [same-type]
        4         4         0  InvalidOperation: call source struct static ref/out [same-type]
        0         0        75  InvalidOperation: property source struct
```

### `UnsupportedCallable`

```text
  Methods      Sole     Other  Reason
        0         0       395  UnsupportedCallable
        0         0   103,907  UnsupportedCallable: captures state or nests a function
        0         0       289  UnsupportedCallable: constructor beside a primary constructor
        0         0    82,666  UnsupportedCallable: constructor of a derived class
        0         0     1,098  UnsupportedCallable: constructor of a record
        0         0    12,147  UnsupportedCallable: constructor of a type with member initializers
        0         0     3,524  UnsupportedCallable: constructor of an unmodeled struct
        0         0     4,706  UnsupportedCallable: constructor that calls this(...)
        0         0    24,870  UnsupportedCallable: expression tree
        0         0     1,397  UnsupportedCallable: static constructor
```

### `UnsupportedControlFlow`

```text
  Methods      Sole     Other  Reason
        1         0         0  UnsupportedControlFlow: ArrayElementReference of class
        2         2         0  UnsupportedControlFlow: ArrayElementReference of enum
        4         2         0  UnsupportedControlFlow: CompoundAssignment of System_String to local
       87         0         0  UnsupportedControlFlow: Condition
        2         2         0  UnsupportedControlFlow: ConditionalAccess of nullable
       29        22         7  UnsupportedControlFlow: InlineSourceConstructionCore
      596       476        56  UnsupportedControlFlow: InterpolatedString of System_String
        1         0         0  UnsupportedControlFlow: IsPattern of System_Boolean on array [declaration,list,property,recursive,slice]
        1         0         0  UnsupportedControlFlow: IsPattern of System_Boolean on array [not,null]
        5         1         0  UnsupportedControlFlow: Literal of System_Char
       21        16         1  UnsupportedControlFlow: LocalReference of class
        3         3         0  UnsupportedControlFlow: LocalReference of enum
        2         2         0  UnsupportedControlFlow: LocalReference of interface
        2         0         0  UnsupportedControlFlow: LocalReference of type parameter
       20        20         0  UnsupportedControlFlow: LowerCore
      329       329         0  UnsupportedControlFlow: LowerRegions
        2         2         0  UnsupportedControlFlow: ParameterReference of System_DateTime
       18        12         0  UnsupportedControlFlow: ParameterReference of class
        7         7         0  UnsupportedControlFlow: ParameterReference of enum
        1         1         0  UnsupportedControlFlow: ParameterReference of struct
        1         0         0  UnsupportedControlFlow: ParameterReference of type parameter
       96        96         0  UnsupportedControlFlow: PropertyPatternClause
       49        34         0  UnsupportedControlFlow: RecursivePattern
        0         0         5  UnsupportedControlFlow: SimpleAssignment of enum to local
       12         7         0  UnsupportedControlFlow: Spend
       89        63         7  UnsupportedControlFlow: SwitchExpressionArm
       21        11         0  UnsupportedControlFlow: binary Add on System_String
        1         0         0  UnsupportedControlFlow: call QuantConnect.Extensions static
        2         2         0  UnsupportedControlFlow: call QuantConnect.Securities.SecurityTransactionManager instance
        9         9         0  UnsupportedControlFlow: call System.Char static
        1         1         0  UnsupportedControlFlow: call System.Exception instance
        1         0         0  UnsupportedControlFlow: call System.Nullable virtual
        2         2         0  UnsupportedControlFlow: call System.Object instance
        1         0         0  UnsupportedControlFlow: call source class instance ref/out [same-type]
        1         1         0  UnsupportedControlFlow: call source class instance ref/out [throws]
        5         0         0  UnsupportedControlFlow: call source class static [type-initializer]
        1         0         0  UnsupportedControlFlow: call source class static [type-initializer] [throws]
        1         0         0  UnsupportedControlFlow: call source struct static ref/out generic [throws] [same-type]
       64        46         0  UnsupportedControlFlow: callee frame abstained
        0         0         3  UnsupportedControlFlow: field initializer UnsupportedOperationKind
        8         6         2  UnsupportedControlFlow: field source class
        3         0         0  UnsupportedControlFlow: field source class static
        2         2         0  UnsupportedControlFlow: field source struct
      217       217         0  UnsupportedControlFlow: local of <no-assembly>::/ArrayType:
      143       143         3  UnsupportedControlFlow: local of <no-assembly>::/DynamicType:dynamic
        5         5         0  UnsupportedControlFlow: local of <no-assembly>::/FunctionPointerType:
      289       289         6  UnsupportedControlFlow: local of <no-assembly>::/PointerType:
        1         0         0  UnsupportedControlFlow: property DataStructures.Graphs.WeightedEdge
        1         1         0  UnsupportedControlFlow: property MediaBrowser.Controller.Entities.BaseItem
        3         3         0  UnsupportedControlFlow: property Microsoft.AspNetCore.Http.HttpRequest
        0         0         1  UnsupportedControlFlow: property Mono.Cecil.MethodDefinition
        7         7         0  UnsupportedControlFlow: property QuantConnect.Algorithm.QCAlgorithm
        1         1         0  UnsupportedControlFlow: property QuantConnect.Data.BaseData
        2         2         0  UnsupportedControlFlow: property QuantConnect.Orders.Order
        1         1         0  UnsupportedControlFlow: property QuantConnect.Orders.OrderEvent
        2         2         0  UnsupportedControlFlow: property System.Collections.Generic.Dictionary
        1         1         0  UnsupportedControlFlow: property System.Collections.IDictionaryEnumerator
        0         0         4  UnsupportedControlFlow: property System.Net.IPNetwork
        1         1         0  UnsupportedControlFlow: property System.Reflection.Metadata.EntityHandle
        1         0         0  UnsupportedControlFlow: property System.Text.RegularExpressions.GroupCollection
       13        13         0  UnsupportedControlFlow: property System.Xml.Linq.XDocument
       42        29         2  UnsupportedControlFlow: property source class
        2         2         1  UnsupportedControlFlow: property source struct
      235       235         0  UnsupportedControlFlow: ref local
        1         1         0  UnsupportedControlFlow: type pattern on class [constant,declaration,list,property,recursive]
        2         2         0  UnsupportedControlFlow: type pattern on interface [constant,or,property,recursive]
       20        18         0  UnsupportedControlFlow: type pattern on interface [constant,property,recursive]
```

### `UnsupportedInvocationShape`

```text
  Methods      Sole     Other  Reason
       11         7         2  UnsupportedInvocationShape: InterpolatedString of System_String
        3         0         0  UnsupportedInvocationShape: SimpleAssignment of class to local
        6         6         0  UnsupportedInvocationShape: SimpleAssignment of class to property source auto
        1         0         0  UnsupportedInvocationShape: SimpleAssignment of interface to property source auto
        6         1         2  UnsupportedInvocationShape: call Dapper.SqlMapper static
        6         3         0  UnsupportedInvocationShape: call Dapper.SqlMapper static generic
        3         3         0  UnsupportedInvocationShape: call Microsoft.Extensions.Configuration.ConfigurationBinder static
        2         2         0  UnsupportedInvocationShape: call Microsoft.Extensions.Configuration.ConfigurationBinder static generic
        6         4         0  UnsupportedInvocationShape: call Microsoft.Extensions.DependencyInjection.OpenApiServiceCollectionExtensions static
        1         1         0  UnsupportedInvocationShape: call Microsoft.Extensions.DependencyInjection.OptionsBuilderConfigurationExtensions static generic
        3         1         0  UnsupportedInvocationShape: call Microsoft.Extensions.DependencyInjection.OptionsConfigurationServiceCollectionExtensions static generic
        1         1         0  UnsupportedInvocationShape: call System.Collections.Generic.ICollection interface
        1         1         0  UnsupportedInvocationShape: call System.Linq.Enumerable static generic
        9         7         0  UnsupportedInvocationShape: call source class instance
        0         0         2  UnsupportedInvocationShape: call source class instance [same-type]
        2         2         0  UnsupportedInvocationShape: call source class instance [throws]
       19        17         0  UnsupportedInvocationShape: call source class instance [throws] [same-type]
        4         4         0  UnsupportedInvocationShape: call source class instance generic [same-type]
        1         1         0  UnsupportedInvocationShape: call source class instance ref/out [same-type]
       10         4         0  UnsupportedInvocationShape: call source class static
        4         0         2  UnsupportedInvocationShape: call source class static [same-type]
       36        32         0  UnsupportedInvocationShape: call source class static [throws]
        5         5         0  UnsupportedInvocationShape: call source class static [throws] [same-type]
        1         1         0  UnsupportedInvocationShape: call source class static generic
        1         1         0  UnsupportedInvocationShape: call source class static generic [type-initializer]
        4         4         0  UnsupportedInvocationShape: new source class
        1         0         0  UnsupportedInvocationShape: property source class static
```

### `UnsupportedMutation`

```text
  Methods      Sole     Other  Reason
        3         0         0  UnsupportedMutation: ArrayCreation of array [initializer,struct elements]
       26        26         0  UnsupportedMutation: CompoundAssignment of System_DateTime to local
       10        10         1  UnsupportedMutation: CompoundAssignment of System_DateTime to parameter
        4         0         0  UnsupportedMutation: CompoundAssignment of System_IntPtr to local
       39         0         0  UnsupportedMutation: CompoundAssignment of System_UIntPtr to local
        1         0         0  UnsupportedMutation: CompoundAssignment of class to field of another object
        3         3         0  UnsupportedMutation: CompoundAssignment of class to field of this
       23        14         3  UnsupportedMutation: CompoundAssignment of class to local
        2         2         0  UnsupportedMutation: CompoundAssignment of class to property source auto
       47        47         0  UnsupportedMutation: CompoundAssignment of delegate to field of this
       13        12         0  UnsupportedMutation: CompoundAssignment of delegate to local
       28        27         0  UnsupportedMutation: CompoundAssignment of delegate to parameter
       33        33         0  UnsupportedMutation: CompoundAssignment of delegate to property source auto
        3         1         3  UnsupportedMutation: CompoundAssignment of delegate to static field
        1         1         0  UnsupportedMutation: CompoundAssignment of enum to local
        2         0         0  UnsupportedMutation: CompoundAssignment of interface to local
       12         8         0  UnsupportedMutation: CompoundAssignment of nullable to local
       42         6         0  UnsupportedMutation: CompoundAssignment of struct to array element
        3         0         0  UnsupportedMutation: CompoundAssignment of struct to indexer
    1,493       714        76  UnsupportedMutation: CompoundAssignment of struct to local
      132        67         9  UnsupportedMutation: CompoundAssignment of struct to parameter
        8         4         0  UnsupportedMutation: CompoundAssignment of type parameter to array element
       10         4         0  UnsupportedMutation: CompoundAssignment of type parameter to local
       24        20         0  UnsupportedMutation: CompoundAssignment of type parameter to parameter
        6         0         0  UnsupportedMutation: Decrement of struct to local
        2         0         0  UnsupportedMutation: Decrement of struct to parameter
       11         0         0  UnsupportedMutation: Increment of System_IntPtr to local
       61         0         1  UnsupportedMutation: Increment of System_UIntPtr to local
       71        17         0  UnsupportedMutation: Increment of struct to local
        4         0         0  UnsupportedMutation: Increment of struct to parameter
        6         0         0  UnsupportedMutation: Unary of struct
```

### `UnsupportedOperationKind`

```text
  Methods      Sole     Other  Reason
       25        19         0  UnsupportedOperationKind: AddressOf of function pointer
        9         6         4  UnsupportedOperationKind: AddressOf of pointer
    5,323     3,707       280  UnsupportedOperationKind: AnonymousFunction
        1         1         0  UnsupportedOperationKind: AnonymousObjectCreation of class
        0         0         1  UnsupportedOperationKind: ArrayCreation of array [initializer,System_Byte elements]
        4         4         0  UnsupportedOperationKind: ArrayCreation of array [initializer,System_DateTime elements]
        9         6        18  UnsupportedOperationKind: ArrayCreation of array [initializer,System_Decimal elements]
       35        32         0  UnsupportedOperationKind: ArrayCreation of array [initializer,System_Double elements,multi-dimensional]
      147        81        14  UnsupportedOperationKind: ArrayCreation of array [initializer,System_Double elements]
       84        84         0  UnsupportedOperationKind: ArrayCreation of array [initializer,System_IDisposable elements]
        4         2         0  UnsupportedOperationKind: ArrayCreation of array [initializer,System_Int32 elements,multi-dimensional]
        0         0         5  UnsupportedOperationKind: ArrayCreation of array [initializer,System_Int32 elements]
        2         0         0  UnsupportedOperationKind: ArrayCreation of array [initializer,System_Int64 elements,multi-dimensional]
        3         0         0  UnsupportedOperationKind: ArrayCreation of array [initializer,System_IntPtr elements]
       75        75         1  UnsupportedOperationKind: ArrayCreation of array [initializer,System_Object elements]
        2         0         5  UnsupportedOperationKind: ArrayCreation of array [initializer,System_Single elements,multi-dimensional]
       34        18         9  UnsupportedOperationKind: ArrayCreation of array [initializer,System_Single elements]
       49        28        21  UnsupportedOperationKind: ArrayCreation of array [initializer,System_String elements]
       39        28         0  UnsupportedOperationKind: ArrayCreation of array [initializer,array elements]
      148       113        38  UnsupportedOperationKind: ArrayCreation of array [initializer,class elements]
        7         4         4  UnsupportedOperationKind: ArrayCreation of array [initializer,interface elements]
       16        16         0  UnsupportedOperationKind: ArrayCreation of array [initializer,nullable elements]
      462       283        66  UnsupportedOperationKind: ArrayCreation of array [initializer,struct elements]
       51        50         6  UnsupportedOperationKind: ArrayCreation of array [initializer,type parameter elements]
        9         7         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Boolean elements,multi-dimensional]
       18        12         5  UnsupportedOperationKind: ArrayCreation of array [sized,System_Byte elements,multi-dimensional]
      157       113         1  UnsupportedOperationKind: ArrayCreation of array [sized,System_Byte elements]
        3         0         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Char elements,multi-dimensional]
        8         2         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Char elements]
        3         3         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Decimal elements,multi-dimensional]
       62        47         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Double elements,multi-dimensional]
        7         5         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Double elements]
        3         0         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Int16 elements]
       14         8         3  UnsupportedOperationKind: ArrayCreation of array [sized,System_Int32 elements,multi-dimensional]
        3         2         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Int32 elements]
        4         4         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Int64 elements,multi-dimensional]
        6         1         1  UnsupportedOperationKind: ArrayCreation of array [sized,System_Int64 elements]
        3         1         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_IntPtr elements]
        1         1         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Object elements,multi-dimensional]
        2         0         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Object elements]
        8         7         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Single elements,multi-dimensional]
        5         3         1  UnsupportedOperationKind: ArrayCreation of array [sized,System_Single elements]
        2         2         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_String elements,multi-dimensional]
        1         1         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_String elements]
        1         0         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_UInt16 elements,multi-dimensional]
        3         1         1  UnsupportedOperationKind: ArrayCreation of array [sized,System_UInt32 elements]
        7         3         0  UnsupportedOperationKind: ArrayCreation of array [sized,class elements,multi-dimensional]
       20        18         1  UnsupportedOperationKind: ArrayCreation of array [sized,class elements]
        1         0         0  UnsupportedOperationKind: ArrayCreation of array [sized,enum elements,multi-dimensional]
        0         0         2  UnsupportedOperationKind: ArrayCreation of array [sized,enum elements]
        6         6         0  UnsupportedOperationKind: ArrayCreation of array [sized,interface elements]
        8         3         0  UnsupportedOperationKind: ArrayCreation of array [sized,nullable elements,multi-dimensional]
        1         1         0  UnsupportedOperationKind: ArrayCreation of array [sized,nullable elements]
        6         0         6  UnsupportedOperationKind: ArrayCreation of array [sized,struct elements,multi-dimensional]
        6         1         5  UnsupportedOperationKind: ArrayCreation of array [sized,struct elements]
       15         0         0  UnsupportedOperationKind: ArrayCreation of array [sized,type parameter elements,multi-dimensional]
        9         1         0  UnsupportedOperationKind: ArrayCreation of array [sized,type parameter elements]
       11         7         9  UnsupportedOperationKind: ArrayElementReference of System_Byte
        4         2         6  UnsupportedOperationKind: ArrayElementReference of System_Char
        8         3         0  UnsupportedOperationKind: ArrayElementReference of System_Int32
       42        26         0  UnsupportedOperationKind: ArrayElementReference of System_Int64
        5         5         0  UnsupportedOperationKind: ArrayElementReference of System_IntPtr
       12         1         0  UnsupportedOperationKind: ArrayElementReference of System_Object
        2         0         0  UnsupportedOperationKind: ArrayElementReference of System_Single
        5         4         0  UnsupportedOperationKind: ArrayElementReference of System_String
        2         0         0  UnsupportedOperationKind: ArrayElementReference of System_UInt32
        8         7         0  UnsupportedOperationKind: ArrayElementReference of System_UInt64
        2         0         1  UnsupportedOperationKind: ArrayElementReference of array
       33        11         0  UnsupportedOperationKind: ArrayElementReference of class
        3         3         0  UnsupportedOperationKind: ArrayElementReference of nullable
      218        16         4  UnsupportedOperationKind: ArrayElementReference of struct
       10         1         1  UnsupportedOperationKind: ArrayElementReference of type parameter
       54        50         0  UnsupportedOperationKind: ArrayInitializer
      110        48         0  UnsupportedOperationKind: Await of System_Boolean
       28        24         0  UnsupportedOperationKind: Await of System_IDisposable
       50        38         0  UnsupportedOperationKind: Await of System_Int32
        1         1         0  UnsupportedOperationKind: Await of System_Int64
      101        43         0  UnsupportedOperationKind: Await of System_String
        1         0         0  UnsupportedOperationKind: Await of System_UInt32
        2         2         0  UnsupportedOperationKind: Await of System_UInt64
      462       257         0  UnsupportedOperationKind: Await of System_Void
       87        61         0  UnsupportedOperationKind: Await of array
      349       250         0  UnsupportedOperationKind: Await of class
       10         5         0  UnsupportedOperationKind: Await of dynamic
        6         3         0  UnsupportedOperationKind: Await of enum
      103        83         0  UnsupportedOperationKind: Await of interface
       14        13         0  UnsupportedOperationKind: Await of nullable
       42        25         5  UnsupportedOperationKind: Await of struct
       35        30         0  UnsupportedOperationKind: Await of type parameter
        4         0         0  UnsupportedOperationKind: BinaryPattern
        4         0         0  UnsupportedOperationKind: Coalesce of System_String
        0         0        15  UnsupportedOperationKind: Coalesce of array
        1         1         0  UnsupportedOperationKind: CoalesceAssignment of System_Double to array element
        1         1         0  UnsupportedOperationKind: CoalesceAssignment of System_Int32 to array element
        2         2         0  UnsupportedOperationKind: CoalesceAssignment of System_String to array element
        2         0         0  UnsupportedOperationKind: CoalesceAssignment of System_String to field of a struct value
        1         0         0  UnsupportedOperationKind: CoalesceAssignment of System_String to field of this struct
        7         0         0  UnsupportedOperationKind: CoalesceAssignment of array to field of this struct
        0         0         1  UnsupportedOperationKind: CoalesceAssignment of array to static field
        7         0         0  UnsupportedOperationKind: CoalesceAssignment of class to array element
        8         7         0  UnsupportedOperationKind: CoalesceAssignment of class to field of a struct value
       27        17        14  UnsupportedOperationKind: CoalesceAssignment of class to field of this
       20         8        13  UnsupportedOperationKind: CoalesceAssignment of class to field of this struct
       13         7         0  UnsupportedOperationKind: CoalesceAssignment of class to indexer
        2         2         0  UnsupportedOperationKind: CoalesceAssignment of class to property source explicit
        3         0         0  UnsupportedOperationKind: CoalesceAssignment of class to property source struct auto
        0         0         6  UnsupportedOperationKind: CoalesceAssignment of class to static field
        7         7         3  UnsupportedOperationKind: CoalesceAssignment of class to static property
        7         0         0  UnsupportedOperationKind: CoalesceAssignment of delegate to static property
        3         3         0  UnsupportedOperationKind: CoalesceAssignment of enum to array element
        1         0         0  UnsupportedOperationKind: CoalesceAssignment of enum to field of a struct value
        1         1         0  UnsupportedOperationKind: CoalesceAssignment of enum to indexer
        1         1         0  UnsupportedOperationKind: CoalesceAssignment of interface to array element
        0         0         6  UnsupportedOperationKind: CoalesceAssignment of interface to field of this
        2         2         0  UnsupportedOperationKind: CoalesceAssignment of interface to property source interface virtual auto
        6         0        12  UnsupportedOperationKind: CoalesceAssignment of interface to static field
       16         8         0  UnsupportedOperationKind: CoalesceAssignment of interface to static property
        0         0        10  UnsupportedOperationKind: CoalesceAssignment of type parameter to array element
        1         1         6  UnsupportedOperationKind: CoalesceAssignment of type parameter to field of this
      335       278       143  UnsupportedOperationKind: CollectionExpression of array [elements]
      115        94        23  UnsupportedOperationKind: CollectionExpression of array [empty]
      192       111        13  UnsupportedOperationKind: CollectionExpression of array [spread]
      101        46        12  UnsupportedOperationKind: CollectionExpression of class [elements]
      536       470        26  UnsupportedOperationKind: CollectionExpression of class [empty]
      169       150         7  UnsupportedOperationKind: CollectionExpression of class [spread]
       29        18        29  UnsupportedOperationKind: CollectionExpression of interface [empty]
       34        21         3  UnsupportedOperationKind: CollectionExpression of interface [spread]
      427       246       156  UnsupportedOperationKind: CollectionExpression of struct [elements]
       39        28         3  UnsupportedOperationKind: CollectionExpression of struct [empty]
       71        55         1  UnsupportedOperationKind: CollectionExpression of struct [spread]
        1         0         0  UnsupportedOperationKind: CompoundAssignment of System_Boolean to array element
        9         7         2  UnsupportedOperationKind: CompoundAssignment of System_Boolean to field of another object
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_Boolean to field of this struct
       10         9         0  UnsupportedOperationKind: CompoundAssignment of System_Boolean to indexer
        5         5         0  UnsupportedOperationKind: CompoundAssignment of System_Boolean to property source auto
        0         0         3  UnsupportedOperationKind: CompoundAssignment of System_Boolean to property source explicit
        2         0         0  UnsupportedOperationKind: CompoundAssignment of System_Boolean to static field
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_Byte to ImplicitIndexerReference
        1         0         0  UnsupportedOperationKind: CompoundAssignment of System_Byte to field of a struct value
        0         0         1  UnsupportedOperationKind: CompoundAssignment of System_Byte to field of this struct
        6         6         0  UnsupportedOperationKind: CompoundAssignment of System_Byte to indexer
        0         0        16  UnsupportedOperationKind: CompoundAssignment of System_Byte to local
       33        19         0  UnsupportedOperationKind: CompoundAssignment of System_Byte to property metadata struct
        3         2         0  UnsupportedOperationKind: CompoundAssignment of System_DateTime to field of this
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_DateTime to static field
        4         3         0  UnsupportedOperationKind: CompoundAssignment of System_Decimal to indexer
        2         2         0  UnsupportedOperationKind: CompoundAssignment of System_Decimal to property metadata
        2         1         0  UnsupportedOperationKind: CompoundAssignment of System_Decimal to property metadata virtual
       12         9         0  UnsupportedOperationKind: CompoundAssignment of System_Decimal to property source auto
        9         0         0  UnsupportedOperationKind: CompoundAssignment of System_Decimal to property source explicit
        8         8         0  UnsupportedOperationKind: CompoundAssignment of System_Decimal to property source virtual auto
        3         3         0  UnsupportedOperationKind: CompoundAssignment of System_Decimal to property source virtual explicit
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_Double to InlineArrayAccess
        9         3         0  UnsupportedOperationKind: CompoundAssignment of System_Double to array element
       16         0         0  UnsupportedOperationKind: CompoundAssignment of System_Double to field of a struct value
        2         1         0  UnsupportedOperationKind: CompoundAssignment of System_Double to field of another object
        3         1         0  UnsupportedOperationKind: CompoundAssignment of System_Double to field of this
       74         6         0  UnsupportedOperationKind: CompoundAssignment of System_Double to field of this struct
        5         5         0  UnsupportedOperationKind: CompoundAssignment of System_Double to indexer
       16        13         0  UnsupportedOperationKind: CompoundAssignment of System_Double to property metadata
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_Double to property metadata interface virtual
       96        78         0  UnsupportedOperationKind: CompoundAssignment of System_Double to property metadata struct
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_Double to property source auto
       31        29         5  UnsupportedOperationKind: CompoundAssignment of System_Double to property source explicit
        5         0         0  UnsupportedOperationKind: CompoundAssignment of System_Double to property source struct auto
       48        18         0  UnsupportedOperationKind: CompoundAssignment of System_Double to property source struct explicit
       24        24         0  UnsupportedOperationKind: CompoundAssignment of System_Double to property source virtual explicit
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_Int16 to indexer
        5         3         0  UnsupportedOperationKind: CompoundAssignment of System_Int32 to array element
       53         7         0  UnsupportedOperationKind: CompoundAssignment of System_Int32 to field of a struct value
       33        22         0  UnsupportedOperationKind: CompoundAssignment of System_Int32 to field of another object
        8         2        11  UnsupportedOperationKind: CompoundAssignment of System_Int32 to field of this
      277       179         8  UnsupportedOperationKind: CompoundAssignment of System_Int32 to field of this struct
       25        19         0  UnsupportedOperationKind: CompoundAssignment of System_Int32 to indexer
        1         0         0  UnsupportedOperationKind: CompoundAssignment of System_Int32 to local
        3         3         0  UnsupportedOperationKind: CompoundAssignment of System_Int32 to property metadata
       14        10         0  UnsupportedOperationKind: CompoundAssignment of System_Int32 to property metadata struct
       23        16        12  UnsupportedOperationKind: CompoundAssignment of System_Int32 to property source auto
        2         0         2  UnsupportedOperationKind: CompoundAssignment of System_Int32 to property source explicit
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_Int32 to property source interface virtual auto
      218        58        10  UnsupportedOperationKind: CompoundAssignment of System_Int32 to property source struct auto
       24        18         2  UnsupportedOperationKind: CompoundAssignment of System_Int32 to property source struct explicit
       13        12         0  UnsupportedOperationKind: CompoundAssignment of System_Int32 to static field
        3         3         0  UnsupportedOperationKind: CompoundAssignment of System_Int32 to static property
        5         0         0  UnsupportedOperationKind: CompoundAssignment of System_Int64 to None
       15         1         0  UnsupportedOperationKind: CompoundAssignment of System_Int64 to field of a struct value
        5         1         0  UnsupportedOperationKind: CompoundAssignment of System_Int64 to field of another object
        0         0         2  UnsupportedOperationKind: CompoundAssignment of System_Int64 to field of this
       55        48        64  UnsupportedOperationKind: CompoundAssignment of System_Int64 to field of this struct
        4         2         0  UnsupportedOperationKind: CompoundAssignment of System_Int64 to indexer
        1         0         0  UnsupportedOperationKind: CompoundAssignment of System_Int64 to property metadata
        9         3         0  UnsupportedOperationKind: CompoundAssignment of System_Int64 to property source auto
       35         0         0  UnsupportedOperationKind: CompoundAssignment of System_Int64 to property source struct auto
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_Object to indexer
        1         0         0  UnsupportedOperationKind: CompoundAssignment of System_Object to property metadata
        1         0         0  UnsupportedOperationKind: CompoundAssignment of System_Single to array element
        6         5         0  UnsupportedOperationKind: CompoundAssignment of System_Single to field of a struct value
        5         5         0  UnsupportedOperationKind: CompoundAssignment of System_Single to field of this struct
        2         0         0  UnsupportedOperationKind: CompoundAssignment of System_Single to indexer
        1         0         0  UnsupportedOperationKind: CompoundAssignment of System_Single to local
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_Single to property metadata struct
        3         1         0  UnsupportedOperationKind: CompoundAssignment of System_String to ImplicitIndexerReference
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_String to array element
        1         1         6  UnsupportedOperationKind: CompoundAssignment of System_String to field of this
        3         2         0  UnsupportedOperationKind: CompoundAssignment of System_String to property metadata
       12         6         0  UnsupportedOperationKind: CompoundAssignment of System_String to property source auto
        2         2         0  UnsupportedOperationKind: CompoundAssignment of System_UInt16 to field of this struct
        7         0         0  UnsupportedOperationKind: CompoundAssignment of System_UInt32 to field of a struct value
        1         1         2  UnsupportedOperationKind: CompoundAssignment of System_UInt32 to field of this
        3         3         0  UnsupportedOperationKind: CompoundAssignment of System_UInt32 to field of this struct
        6         1         0  UnsupportedOperationKind: CompoundAssignment of System_UInt64 to field of a struct value
        3         0         0  UnsupportedOperationKind: CompoundAssignment of System_UInt64 to field of another object
       35        20         2  UnsupportedOperationKind: CompoundAssignment of System_UInt64 to field of this struct
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_UInt64 to property source struct auto
        6         3         0  UnsupportedOperationKind: CompoundAssignment of System_UInt64 to property source struct explicit
        3         0         0  UnsupportedOperationKind: CompoundAssignment of class to array element
        4         0         0  UnsupportedOperationKind: CompoundAssignment of class to property metadata
      144       144         8  UnsupportedOperationKind: CompoundAssignment of class to property source explicit
        6         6         0  UnsupportedOperationKind: CompoundAssignment of delegate to indexer
       17        17         0  UnsupportedOperationKind: CompoundAssignment of delegate to property metadata
       30        30         0  UnsupportedOperationKind: CompoundAssignment of delegate to property source auto
       13         8         0  UnsupportedOperationKind: CompoundAssignment of delegate to static field
        3         3         0  UnsupportedOperationKind: CompoundAssignment of delegate to static property
       46         9         0  UnsupportedOperationKind: CompoundAssignment of enum to field of a struct value
        4         4         0  UnsupportedOperationKind: CompoundAssignment of enum to field of this
       22         4        24  UnsupportedOperationKind: CompoundAssignment of enum to field of this struct
        5         4         0  UnsupportedOperationKind: CompoundAssignment of enum to property metadata struct
       12        10         0  UnsupportedOperationKind: CompoundAssignment of enum to property source auto
        0         0         1  UnsupportedOperationKind: CompoundAssignment of enum to property source struct auto
        4         4         0  UnsupportedOperationKind: CompoundAssignment of enum to property source struct explicit
        1         0         1  UnsupportedOperationKind: CompoundAssignment of nullable to field of this
        4         3         0  UnsupportedOperationKind: CompoundAssignment of nullable to property metadata
       16         3         6  UnsupportedOperationKind: CompoundAssignment of nullable to property source auto
        3         2         0  UnsupportedOperationKind: CompoundAssignment of nullable to property source explicit
       42        36         0  UnsupportedOperationKind: CompoundAssignment of struct to InstanceReference
        1         1         0  UnsupportedOperationKind: CompoundAssignment of struct to Invocation
        3         2         0  UnsupportedOperationKind: CompoundAssignment of struct to array element
        3         0         0  UnsupportedOperationKind: CompoundAssignment of struct to field of a struct value
        2         0         2  UnsupportedOperationKind: CompoundAssignment of struct to field of another object
      174       114         4  UnsupportedOperationKind: CompoundAssignment of struct to field of this
       25         2         0  UnsupportedOperationKind: CompoundAssignment of struct to field of this struct
        3         1         0  UnsupportedOperationKind: CompoundAssignment of struct to property metadata
       28        26         1  UnsupportedOperationKind: CompoundAssignment of struct to property source auto
        4         4         1  UnsupportedOperationKind: CompoundAssignment of struct to property source explicit
       24        12         0  UnsupportedOperationKind: CompoundAssignment of struct to property source virtual auto
        1         1         0  UnsupportedOperationKind: CompoundAssignment of struct to static field
       13         6         5  UnsupportedOperationKind: Conditional of System_String
        1         1         7  UnsupportedOperationKind: Conditional of array
        2         0         0  UnsupportedOperationKind: Conditional of class
        5         5         0  UnsupportedOperationKind: ConditionalAccess of nullable
       53        19         0  UnsupportedOperationKind: DeclarationExpression of struct
       27         7         0  UnsupportedOperationKind: DeclarationPattern
        1         0         0  UnsupportedOperationKind: DeconstructionAssignment of struct from long tuple to discard,local
        3         1         0  UnsupportedOperationKind: DeconstructionAssignment of struct from long tuple to local
       26        13         1  UnsupportedOperationKind: DeconstructionAssignment of struct from source Deconstruct to discard,local
        6         0         0  UnsupportedOperationKind: DeconstructionAssignment of struct from source Deconstruct to field of this,local,property source auto
        4         0         0  UnsupportedOperationKind: DeconstructionAssignment of struct from source Deconstruct to field of this,parameter
       64        49         0  UnsupportedOperationKind: DeconstructionAssignment of struct from source Deconstruct to local
       17        17         0  UnsupportedOperationKind: DeconstructionAssignment of struct from source Deconstruct to local,parameter
       93        43         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to array element
        3         0         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to array element,discard
        3         0         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to array element,local
        2         0         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to discard,field of this,local
      856        65         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to discard,local
        1         1         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to discard,parameter
        7         5         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to discard,property source auto
        2         1         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of a struct value
        3         0         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of a struct value,parameter
        6         1         5  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of another object
       47        30         6  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of this
        0         0         2  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of this struct
        3         0         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of this,local
        1         1         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of this,parameter
        1         1         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of this,property source explicit
       40        37         2  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to indexer
      180        68         4  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to local
       36        22         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to local,parameter
       11         7         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to local,property source auto
        2         0         9  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to local,property source explicit
       35        25         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to parameter
       45        36         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to property metadata
        1         1         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to property metadata struct
        1         1         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to property metadata virtual,property source explicit
        3         3         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to property metadata,property metadata virtual
       18        11         6  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to property source auto
        6         6         4  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to property source explicit
        0         0         4  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to property source struct explicit
        2         2         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to static field
        1         0         0  UnsupportedOperationKind: Decrement of System_Double to field of this struct
        1         0         0  UnsupportedOperationKind: Decrement of System_Int16 to field of a struct value
        1         1         0  UnsupportedOperationKind: Decrement of System_Int16 to indexer
        7         1         0  UnsupportedOperationKind: Decrement of System_Int32 to field of a struct value
        8         4         0  UnsupportedOperationKind: Decrement of System_Int32 to field of another object
        6         4         0  UnsupportedOperationKind: Decrement of System_Int32 to field of this
       40        12         0  UnsupportedOperationKind: Decrement of System_Int32 to field of this struct
       35        29         0  UnsupportedOperationKind: Decrement of System_Int32 to indexer
        2         0         0  UnsupportedOperationKind: Decrement of System_Int32 to local
       11         0         0  UnsupportedOperationKind: Decrement of System_Int32 to property metadata struct
        6         2         2  UnsupportedOperationKind: Decrement of System_Int32 to property source auto
      285        45         3  UnsupportedOperationKind: Decrement of System_Int32 to property source struct auto
       17         0         0  UnsupportedOperationKind: Decrement of System_Int32 to property source struct explicit
        6         6         0  UnsupportedOperationKind: Decrement of System_Int32 to static field
        1         0         0  UnsupportedOperationKind: Decrement of System_Int64 to field of a struct value
        4         0         0  UnsupportedOperationKind: Decrement of System_Int64 to field of another object
        1         0         0  UnsupportedOperationKind: Decrement of System_UInt16 to None
        1         0         0  UnsupportedOperationKind: Decrement of System_UInt16 to field of a struct value
        3         3         0  UnsupportedOperationKind: Decrement of nullable to property source explicit
      109       101         9  UnsupportedOperationKind: DelegateCreation of delegate
        2         1         0  UnsupportedOperationKind: DynamicIndexerAccess of dynamic
      200        90         0  UnsupportedOperationKind: DynamicInvocation of dynamic
       72        13         3  UnsupportedOperationKind: DynamicMemberReference of dynamic
        2         2         0  UnsupportedOperationKind: DynamicObjectCreation of class
       69        23         0  UnsupportedOperationKind: EventAssignment of System_Void
        0         0         6  UnsupportedOperationKind: FromClause
        4         3         0  UnsupportedOperationKind: FunctionPointerInvocation of System_Boolean
        1         1         0  UnsupportedOperationKind: FunctionPointerInvocation of System_Double
       63        58         0  UnsupportedOperationKind: FunctionPointerInvocation of System_Int32
        1         1         0  UnsupportedOperationKind: FunctionPointerInvocation of System_Int64
       31        29         0  UnsupportedOperationKind: FunctionPointerInvocation of System_IntPtr
        1         1         0  UnsupportedOperationKind: FunctionPointerInvocation of System_UInt32
        1         1         0  UnsupportedOperationKind: FunctionPointerInvocation of System_UInt64
        1         1         0  UnsupportedOperationKind: FunctionPointerInvocation of System_UIntPtr
       41        30         0  UnsupportedOperationKind: FunctionPointerInvocation of System_Void
       17        15         0  UnsupportedOperationKind: FunctionPointerInvocation of enum
        1         1         0  UnsupportedOperationKind: FunctionPointerInvocation of interface
      100        97         0  UnsupportedOperationKind: FunctionPointerInvocation of struct
       12         0         0  UnsupportedOperationKind: GenericName
      151       121         0  UnsupportedOperationKind: IdentifierName
        0         0         6  UnsupportedOperationKind: ImplicitIndexerReference of System_Char
        2         1         0  UnsupportedOperationKind: ImplicitIndexerReference of System_String
        1         0         0  UnsupportedOperationKind: Increment of System_Int16 to field of a struct value
        2         0         0  UnsupportedOperationKind: Increment of System_Int16 to field of this struct
        1         1         0  UnsupportedOperationKind: Increment of System_Int16 to indexer
        1         1         1  UnsupportedOperationKind: Increment of System_Int32 to Invocation
       42        20         1  UnsupportedOperationKind: Increment of System_Int32 to field of a struct value
       12         2         0  UnsupportedOperationKind: Increment of System_Int32 to field of another object
       21        17         4  UnsupportedOperationKind: Increment of System_Int32 to field of this
      316        99         1  UnsupportedOperationKind: Increment of System_Int32 to field of this struct
       45        39         0  UnsupportedOperationKind: Increment of System_Int32 to indexer
        5         0         0  UnsupportedOperationKind: Increment of System_Int32 to local
       87        65         6  UnsupportedOperationKind: Increment of System_Int32 to property source auto
        3         0         3  UnsupportedOperationKind: Increment of System_Int32 to property source explicit
       94        28         0  UnsupportedOperationKind: Increment of System_Int32 to property source struct auto
        3         3         0  UnsupportedOperationKind: Increment of System_Int32 to property source struct explicit
       10        10         0  UnsupportedOperationKind: Increment of System_Int32 to static field
        2         0         0  UnsupportedOperationKind: Increment of System_Int64 to array element
       13         3         0  UnsupportedOperationKind: Increment of System_Int64 to field of a struct value
        2         1         0  UnsupportedOperationKind: Increment of System_Int64 to field of another object
       18         0         0  UnsupportedOperationKind: Increment of System_Int64 to field of this struct
       20        20         6  UnsupportedOperationKind: Increment of System_Int64 to indexer
        4         3         0  UnsupportedOperationKind: Increment of System_Int64 to property source auto
        9         0         0  UnsupportedOperationKind: Increment of System_Int64 to property source struct auto
        1         0         0  UnsupportedOperationKind: Increment of System_UInt16 to field of a struct value
        3         3         0  UnsupportedOperationKind: Increment of System_UInt32 to property source auto
        2         2         0  UnsupportedOperationKind: Increment of System_UInt32 to static field
        3         3         0  UnsupportedOperationKind: Increment of System_UInt64 to field of a struct value
        2         0         0  UnsupportedOperationKind: Increment of System_UInt64 to field of another object
        7         0         0  UnsupportedOperationKind: Increment of System_UInt64 to field of this struct
        3         3         0  UnsupportedOperationKind: Increment of nullable to property source auto
       18         7         0  UnsupportedOperationKind: Increment of struct to field of this
        0         0         2  UnsupportedOperationKind: Increment of struct to static field
        0         0         1  UnsupportedOperationKind: InlineArrayAccess of System_Double
        2         2         0  UnsupportedOperationKind: InlineArrayAccess of System_UInt16
        3         1         0  UnsupportedOperationKind: InlineArrayAccess of System_UInt32
       14        14         0  UnsupportedOperationKind: InstanceReference of System_ValueType
        0         0       442  UnsupportedOperationKind: InstanceReference of class
      626       472       139  UnsupportedOperationKind: InstanceReference of struct
      111         3         1  UnsupportedOperationKind: InterpolatedString of System_String
      135        11         1  UnsupportedOperationKind: Interpolation
        3         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Double [and,declaration,relational]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Int32 [and,constant,declaration,not]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Int32 [and,constant,declaration,or]
        2         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Int32 [and,declaration,not,relational]
       38        17         2  UnsupportedOperationKind: IsPattern of System_Boolean on System_Int32 [and,declaration,relational]
       12         2         2  UnsupportedOperationKind: IsPattern of System_Boolean on System_Int32 [declaration]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Int64 [and,constant,declaration,not]
        5         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Int64 [and,declaration,relational]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_IntPtr [constant,or]
       35        32         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [and,declaration,not,type]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [and,declaration,not]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [and,declaration,relational]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [and,declaration]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [and,not,null,type]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [and,not,or,recursive,type]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [constant,or,property,recursive,type]
        3         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [constant,or,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [not,property,recursive,relational]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_String [and,constant,not,or,property,recursive,relational]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_String [constant,declaration,list,slice]
        4         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_String [constant,discard,list,slice]
        5         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_String [constant,list,not,slice]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_String [constant,list,or,slice]
        4         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_String [constant,list,slice]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_UInt16 [and,declaration,relational]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,declaration,list]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,discard,list,not,slice]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,discard,list,or]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,discard,list]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,list,not,or]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,list,null,property,recursive]
        6         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,list,or,slice]
        6         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,list,property,recursive]
       10         6         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,list,slice]
        3         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,list]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,not,null,or,property,recursive]
        3         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,null,or,property,recursive]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [declaration,discard,list,slice]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [declaration,discard,list]
       28        17         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [declaration,list,not]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [declaration,list,property,recursive,slice]
        4         4         1  UnsupportedOperationKind: IsPattern of System_Boolean on array [declaration,list,slice]
       15         7         2  UnsupportedOperationKind: IsPattern of System_Boolean on array [declaration,list]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [list,not,null,property,recursive]
        4         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [list,or,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [list,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [list,recursive,slice]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [list,recursive]
        4         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [list]
        8         0         1  UnsupportedOperationKind: IsPattern of System_Boolean on array [not,null]
        3         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [null]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,constant,list,recursive,relational,slice]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,constant,not,null,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,constant,not,or,property,recursive,type]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,constant,not,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,constant,or,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,declaration,not,or,type]
        3         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,declaration,not,type]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,not,or,recursive,type]
        4         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,not,recursive,type]
        3         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,list,not,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,list,null,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,list,or]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,list,property,recursive,slice]
        6         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,list,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,list,recursive,slice]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,list,slice]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,list]
        7         4         1  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,not,null,or,property,recursive]
        4         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,not,null,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,not,or,property,recursive]
        3         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,not,property,recursive]
       14        13         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,null,or,property,recursive]
        7         5         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,or,property,recursive,type]
        9         9         8  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,or,property,recursive]
        5         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [declaration,list,not,property,recursive]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [declaration,list,not]
       10         8         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [declaration,list,slice]
        6         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [declaration,list]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [discard,list,property,recursive,slice]
        6         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [list,not,null,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [list,not,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [list,null,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [list,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [not,null,or,property,recursive,type]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [not,null,or,property,recursive]
        4         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [not,or,property,recursive,type]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [not,property,recursive,relational]
        3         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [not,property,recursive]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [null,or,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [or,property,recursive,relational]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [or,property,recursive,type]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [or,type]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on function pointer [null]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [and,constant,declaration,not,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [and,constant,declaration,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [and,constant,not,null,property,recursive]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [and,constant,null,or,property,recursive,relational,type]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [and,declaration,not,null,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [and,declaration,not,type]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [and,null,or,property,recursive,relational,type]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,declaration,discard,list,not,property,recursive]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,declaration,list,not,property,recursive,slice]
        7         5         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,declaration,list,not,property,recursive]
        3         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,list,not,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,list,null,or,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,list,property,recursive,slice]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,list]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,not,or,property,recursive,relational,type]
        6         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,not,or,property,recursive,type]
        3         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,not,or,property,recursive]
       24        24         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,null,or,property,recursive]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,or,property,recursive,relational,type]
       11         7         2  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,or,property,recursive,type]
        6         6         2  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,or,property,recursive]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [declaration,discard,list,not,property,recursive]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [declaration,list,not,property,recursive,slice]
        3         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [declaration,list,not,property,recursive]
        5         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [declaration,list,not]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [declaration,list,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [declaration,list,slice]
        5         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [declaration,list]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [discard,list,slice]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [list,not,null,or]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [list,not]
        0         0         1  UnsupportedOperationKind: IsPattern of System_Boolean on interface [list,null,or]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [list,null,property,recursive]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [list,slice]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [list,type]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [not,null,property,recursive]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [null,or,property,recursive,type]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [null,or,property,recursive]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [or,property,recursive,relational,type]
        4         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [or,property,recursive,relational]
        6         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [or,type]
        4         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [and,constant,not,recursive]
       17         9         2  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [and,declaration,relational]
        1         0         1  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [and,property,recursive,relational]
        7         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [and,recursive,relational]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [and,relational,type]
        4         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [and,relational]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,declaration,discard,not,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,declaration,not,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,declaration,recursive]
        3         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,not,or,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,not,property,recursive,relational]
       29        15         4  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,not,property,recursive]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,not]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,null,or]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,or]
       48        46         6  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,property,recursive]
        6         6         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant]
        3         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [declaration,discard,not,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [declaration,discard,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [declaration,not,property,recursive]
        9         5         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [declaration,not,recursive]
        5         2         1  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [declaration,recursive]
        3         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [discard,not,recursive]
        3         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [not,null,property,recursive]
        6         6         1  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [not,property,recursive,relational]
        2         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [not,recursive]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [not,relational]
        5         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [null,or,relational]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [or,relational]
       11         6         2  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [property,recursive,relational]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [property,recursive]
        3         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [recursive]
       18        11         1  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [relational]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [and,constant,declaration,not,null,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [and,declaration,property,recursive,relational]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,declaration,list,not,property,recursive]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,declaration,list,property,recursive,slice]
        4         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,declaration,list,property,recursive]
        4         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,list,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,list,slice]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,list]
        4         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,not,null,property,recursive]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,not,or,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,not,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,not]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,or,property,recursive]
        3         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,or,recursive]
        0         0         2  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,property,recursive,relational]
        6         5         2  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,property,recursive]
        3         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant]
        8         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [declaration,list,not,property,recursive]
       14        12         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [declaration,list,not]
        6         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [declaration,list,property,recursive,slice]
        6         6         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [declaration,list,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [declaration,not,property,recursive]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [declaration,property,recursive]
        6         6         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [declaration]
        4         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [list,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [not,null,recursive]
        2         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [not,type]
        0         0         1  UnsupportedOperationKind: IsPattern of System_Boolean on struct [null,property,recursive]
        9         8         1  UnsupportedOperationKind: IsPattern of System_Boolean on struct [property,recursive,relational]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [property,recursive,type]
        4         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [recursive]
        5         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [type]
        7         7         0  UnsupportedOperationKind: IsPattern of System_Boolean on type parameter [and,declaration,not,type]
       11        11         0  UnsupportedOperationKind: IsPattern of System_Boolean on type parameter [and,not,null,type]
        4         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on type parameter [constant,not,property,recursive]
        7         7         0  UnsupportedOperationKind: IsPattern of System_Boolean on type parameter [constant,null,or,property,recursive]
        4         2        54  UnsupportedOperationKind: IsPattern of System_Boolean on type parameter [constant]
        7         7         0  UnsupportedOperationKind: IsPattern of System_Boolean on type parameter [null,or,type]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on type parameter [or,type]
        6         6         0  UnsupportedOperationKind: ListPattern
        3         0         0  UnsupportedOperationKind: Literal
        0         0         6  UnsupportedOperationKind: Literal of System_Int32
      181        14        11  UnsupportedOperationKind: Literal of System_String
        7         0         0  UnsupportedOperationKind: LocalReference of System_Int32
        1         0         0  UnsupportedOperationKind: LocalReference of System_Int64
       15         0         0  UnsupportedOperationKind: LocalReference of System_Object
        1         0         0  UnsupportedOperationKind: LocalReference of System_Single
       18         6         1  UnsupportedOperationKind: LocalReference of System_String
        4         0         0  UnsupportedOperationKind: LocalReference of System_UInt32
       30        10        14  UnsupportedOperationKind: LocalReference of array
       27         4         2  UnsupportedOperationKind: LocalReference of class
       34        30         0  UnsupportedOperationKind: LocalReference of delegate
        6         0         0  UnsupportedOperationKind: LocalReference of dynamic
        7         0         0  UnsupportedOperationKind: LocalReference of interface
        1         1         0  UnsupportedOperationKind: LocalReference of nullable
        1         0         0  UnsupportedOperationKind: LocalReference of pointer
      410        21        17  UnsupportedOperationKind: LocalReference of struct
       16         0         2  UnsupportedOperationKind: LocalReference of type parameter
    1,913     1,379       429  UnsupportedOperationKind: MethodReference
        3         0         0  UnsupportedOperationKind: None of System_Byte
        3         0         0  UnsupportedOperationKind: None of System_Int32
       11         2         0  UnsupportedOperationKind: None of struct
       10        10         0  UnsupportedOperationKind: ParameterReference of System_DateTime
       88        52         0  UnsupportedOperationKind: ParameterReference of System_Double
        2         1         0  UnsupportedOperationKind: ParameterReference of System_Int32
        1         1         0  UnsupportedOperationKind: ParameterReference of System_IntPtr
       56        46         3  UnsupportedOperationKind: ParameterReference of System_String
      147       102        70  UnsupportedOperationKind: ParameterReference of array
      209       197        19  UnsupportedOperationKind: ParameterReference of class
      232       232         0  UnsupportedOperationKind: ParameterReference of delegate
    1,122       947        11  UnsupportedOperationKind: ParameterReference of interface
       47        24         6  UnsupportedOperationKind: ParameterReference of nullable
      237       130        99  UnsupportedOperationKind: ParameterReference of struct
       23        21         8  UnsupportedOperationKind: ParameterReference of type parameter
       10         4         0  UnsupportedOperationKind: RecursivePattern
        2         1         0  UnsupportedOperationKind: RelationalPattern
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_AsyncCallback to field of this struct
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_Boolean to Discard
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_Boolean to Invocation
        6         6         0  UnsupportedOperationKind: SimpleAssignment of System_Boolean to None
       18         5         0  UnsupportedOperationKind: SimpleAssignment of System_Boolean to array element
      104        13         0  UnsupportedOperationKind: SimpleAssignment of System_Boolean to field of a struct value
      100        54         4  UnsupportedOperationKind: SimpleAssignment of System_Boolean to field of another object
      480       286       102  UnsupportedOperationKind: SimpleAssignment of System_Boolean to field of this
      335        29        58  UnsupportedOperationKind: SimpleAssignment of System_Boolean to field of this struct
        9         8        11  UnsupportedOperationKind: SimpleAssignment of System_Boolean to indexer
        0         0         1  UnsupportedOperationKind: SimpleAssignment of System_Boolean to local
        2         0         0  UnsupportedOperationKind: SimpleAssignment of System_Boolean to parameter
       17         0        13  UnsupportedOperationKind: SimpleAssignment of System_Boolean to property source auto
       18         7        48  UnsupportedOperationKind: SimpleAssignment of System_Boolean to property source explicit
       59        11         2  UnsupportedOperationKind: SimpleAssignment of System_Boolean to property source struct auto
       85        21        19  UnsupportedOperationKind: SimpleAssignment of System_Boolean to property source struct auto init
       93        20       181  UnsupportedOperationKind: SimpleAssignment of System_Boolean to property source struct explicit
       37         9         2  UnsupportedOperationKind: SimpleAssignment of System_Boolean to property source struct explicit init
        0         0         5  UnsupportedOperationKind: SimpleAssignment of System_Boolean to property source virtual explicit
       59        35         3  UnsupportedOperationKind: SimpleAssignment of System_Boolean to static field
        8         5         0  UnsupportedOperationKind: SimpleAssignment of System_Boolean to static property
        2         1         0  UnsupportedOperationKind: SimpleAssignment of System_Byte to ImplicitIndexerReference
       54        15         0  UnsupportedOperationKind: SimpleAssignment of System_Byte to Invocation
    5,283         0         4  UnsupportedOperationKind: SimpleAssignment of System_Byte to None
       47        34         6  UnsupportedOperationKind: SimpleAssignment of System_Byte to array element
       34         2         0  UnsupportedOperationKind: SimpleAssignment of System_Byte to field of a struct value
       18        12         9  UnsupportedOperationKind: SimpleAssignment of System_Byte to field of this
       30         5        44  UnsupportedOperationKind: SimpleAssignment of System_Byte to field of this struct
       24        22         0  UnsupportedOperationKind: SimpleAssignment of System_Byte to indexer
        4         0         0  UnsupportedOperationKind: SimpleAssignment of System_Byte to local
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_Byte to property source struct auto
       10         4         0  UnsupportedOperationKind: SimpleAssignment of System_Byte to property source struct explicit
        4         1         0  UnsupportedOperationKind: SimpleAssignment of System_Byte to property source struct explicit init
        4         0         1  UnsupportedOperationKind: SimpleAssignment of System_Char to ImplicitIndexerReference
        6         0         0  UnsupportedOperationKind: SimpleAssignment of System_Char to None
       25        25         0  UnsupportedOperationKind: SimpleAssignment of System_Char to array element
       22         3         6  UnsupportedOperationKind: SimpleAssignment of System_Char to field of a struct value
       14         5         6  UnsupportedOperationKind: SimpleAssignment of System_Char to field of this
       28         0         0  UnsupportedOperationKind: SimpleAssignment of System_Char to field of this struct
        2         2         0  UnsupportedOperationKind: SimpleAssignment of System_Char to indexer
       54         0         0  UnsupportedOperationKind: SimpleAssignment of System_Char to property source struct auto
        8         0         0  UnsupportedOperationKind: SimpleAssignment of System_DateTime to field of a struct value
        3         2         0  UnsupportedOperationKind: SimpleAssignment of System_DateTime to field of this
       23         0         0  UnsupportedOperationKind: SimpleAssignment of System_DateTime to field of this struct
        1         1         0  UnsupportedOperationKind: SimpleAssignment of System_DateTime to indexer
        0         0        15  UnsupportedOperationKind: SimpleAssignment of System_DateTime to property source explicit
        7         5         0  UnsupportedOperationKind: SimpleAssignment of System_DateTime to property source struct auto
        4         0         0  UnsupportedOperationKind: SimpleAssignment of System_DateTime to property source struct auto init
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_DateTime to property source struct explicit init
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_DateTime to static property
        6         3         0  UnsupportedOperationKind: SimpleAssignment of System_Decimal to array element
        3         0         0  UnsupportedOperationKind: SimpleAssignment of System_Decimal to field of a struct value
        0         0         1  UnsupportedOperationKind: SimpleAssignment of System_Decimal to field of this
        0         0         3  UnsupportedOperationKind: SimpleAssignment of System_Decimal to property source explicit
      518       158         5  UnsupportedOperationKind: SimpleAssignment of System_Double to array element
       89        25        18  UnsupportedOperationKind: SimpleAssignment of System_Double to field of a struct value
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_Double to field of another object
       25         1        16  UnsupportedOperationKind: SimpleAssignment of System_Double to field of this
      279        29       147  UnsupportedOperationKind: SimpleAssignment of System_Double to field of this struct
       10         8         0  UnsupportedOperationKind: SimpleAssignment of System_Double to indexer
        2         1         0  UnsupportedOperationKind: SimpleAssignment of System_Double to property source explicit
       32        25         5  UnsupportedOperationKind: SimpleAssignment of System_Double to property source struct auto
       18         4         0  UnsupportedOperationKind: SimpleAssignment of System_Double to property source struct auto init
       78        35        66  UnsupportedOperationKind: SimpleAssignment of System_Double to property source struct explicit
        9         2         0  UnsupportedOperationKind: SimpleAssignment of System_Double to property source struct explicit init
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_IAsyncResult to field of this struct
        4         2         0  UnsupportedOperationKind: SimpleAssignment of System_IDisposable to field of this
       37         0         2  UnsupportedOperationKind: SimpleAssignment of System_Int16 to None
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_Int16 to array element
       19         7         0  UnsupportedOperationKind: SimpleAssignment of System_Int16 to field of a struct value
       14         5         0  UnsupportedOperationKind: SimpleAssignment of System_Int16 to field of this
        9         0         2  UnsupportedOperationKind: SimpleAssignment of System_Int16 to field of this struct
        1         1         0  UnsupportedOperationKind: SimpleAssignment of System_Int16 to indexer
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_Int16 to parameter
        0         0         3  UnsupportedOperationKind: SimpleAssignment of System_Int16 to property source struct auto
        5         3         0  UnsupportedOperationKind: SimpleAssignment of System_Int32 to Invocation
      450         2         7  UnsupportedOperationKind: SimpleAssignment of System_Int32 to None
       28        13         0  UnsupportedOperationKind: SimpleAssignment of System_Int32 to array element
      368        67        27  UnsupportedOperationKind: SimpleAssignment of System_Int32 to field of a struct value
       28         1         1  UnsupportedOperationKind: SimpleAssignment of System_Int32 to field of another object
      137        33        70  UnsupportedOperationKind: SimpleAssignment of System_Int32 to field of this
      791       190       215  UnsupportedOperationKind: SimpleAssignment of System_Int32 to field of this struct
       28        22         1  UnsupportedOperationKind: SimpleAssignment of System_Int32 to indexer
        7         0         0  UnsupportedOperationKind: SimpleAssignment of System_Int32 to local
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_Int32 to parameter
        1         1         0  UnsupportedOperationKind: SimpleAssignment of System_Int32 to property metadata struct
        1         0         2  UnsupportedOperationKind: SimpleAssignment of System_Int32 to property source auto
        9         0        16  UnsupportedOperationKind: SimpleAssignment of System_Int32 to property source explicit
      725       123        45  UnsupportedOperationKind: SimpleAssignment of System_Int32 to property source struct auto
       25         2         2  UnsupportedOperationKind: SimpleAssignment of System_Int32 to property source struct auto init
      110        23       344  UnsupportedOperationKind: SimpleAssignment of System_Int32 to property source struct explicit
       21         4         6  UnsupportedOperationKind: SimpleAssignment of System_Int32 to property source struct explicit init
        8         0        12  UnsupportedOperationKind: SimpleAssignment of System_Int32 to property source virtual auto
        6         2         0  UnsupportedOperationKind: SimpleAssignment of System_Int32 to static field
        3         1         5  UnsupportedOperationKind: SimpleAssignment of System_Int32 to static property
      182         8         5  UnsupportedOperationKind: SimpleAssignment of System_Int64 to None
       17         6         0  UnsupportedOperationKind: SimpleAssignment of System_Int64 to array element
      290        40         5  UnsupportedOperationKind: SimpleAssignment of System_Int64 to field of a struct value
        4         0         1  UnsupportedOperationKind: SimpleAssignment of System_Int64 to field of another object
       15         4         7  UnsupportedOperationKind: SimpleAssignment of System_Int64 to field of this
      286        90        47  UnsupportedOperationKind: SimpleAssignment of System_Int64 to field of this struct
       12         9         7  UnsupportedOperationKind: SimpleAssignment of System_Int64 to indexer
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_Int64 to local
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_Int64 to parameter
        5         0         1  UnsupportedOperationKind: SimpleAssignment of System_Int64 to property source explicit
       49         4         5  UnsupportedOperationKind: SimpleAssignment of System_Int64 to property source struct auto
       11         1         2  UnsupportedOperationKind: SimpleAssignment of System_Int64 to property source struct auto init
       77         7         8  UnsupportedOperationKind: SimpleAssignment of System_Int64 to property source struct explicit
        5         3         0  UnsupportedOperationKind: SimpleAssignment of System_Int64 to property source struct explicit init
        5         1         0  UnsupportedOperationKind: SimpleAssignment of System_Int64 to static field
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_Int64 to static property
       37         2         4  UnsupportedOperationKind: SimpleAssignment of System_IntPtr to field of a struct value
       16         8         0  UnsupportedOperationKind: SimpleAssignment of System_IntPtr to field of this
      126         5        13  UnsupportedOperationKind: SimpleAssignment of System_IntPtr to field of this struct
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_IntPtr to property source explicit
        4         1         1  UnsupportedOperationKind: SimpleAssignment of System_IntPtr to property source struct auto
        2         1         0  UnsupportedOperationKind: SimpleAssignment of System_Object to ImplicitIndexerReference
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_Object to Invocation
       20        15         1  UnsupportedOperationKind: SimpleAssignment of System_Object to array element
       16         0         0  UnsupportedOperationKind: SimpleAssignment of System_Object to field of a struct value
       10         5         9  UnsupportedOperationKind: SimpleAssignment of System_Object to field of this
       46         1        11  UnsupportedOperationKind: SimpleAssignment of System_Object to field of this struct
      138       115         5  UnsupportedOperationKind: SimpleAssignment of System_Object to indexer
       13         0         0  UnsupportedOperationKind: SimpleAssignment of System_Object to local
        0         0         5  UnsupportedOperationKind: SimpleAssignment of System_Object to property source explicit
        2         0         0  UnsupportedOperationKind: SimpleAssignment of System_Object to property source struct auto
        0         0         1  UnsupportedOperationKind: SimpleAssignment of System_Object to property source struct explicit
        0         0        48  UnsupportedOperationKind: SimpleAssignment of System_Object to property source virtual explicit
        3         2         0  UnsupportedOperationKind: SimpleAssignment of System_SByte to array element
        3         0         0  UnsupportedOperationKind: SimpleAssignment of System_SByte to field of a struct value
       10         5         0  UnsupportedOperationKind: SimpleAssignment of System_SByte to field of this
       15        12        14  UnsupportedOperationKind: SimpleAssignment of System_SByte to field of this struct
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_SByte to parameter
        3         0         0  UnsupportedOperationKind: SimpleAssignment of System_Single to None
        4         1         2  UnsupportedOperationKind: SimpleAssignment of System_Single to array element
       47        10        65  UnsupportedOperationKind: SimpleAssignment of System_Single to field of a struct value
        3         2         1  UnsupportedOperationKind: SimpleAssignment of System_Single to field of another object
       11         5        10  UnsupportedOperationKind: SimpleAssignment of System_Single to field of this
       68         6        81  UnsupportedOperationKind: SimpleAssignment of System_Single to field of this struct
        6         6         0  UnsupportedOperationKind: SimpleAssignment of System_Single to indexer
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_Single to local
        3         1         0  UnsupportedOperationKind: SimpleAssignment of System_Single to property metadata struct
       18        18         0  UnsupportedOperationKind: SimpleAssignment of System_Single to property source struct auto
        6         0         0  UnsupportedOperationKind: SimpleAssignment of System_Single to property source struct auto init
        4         0         4  UnsupportedOperationKind: SimpleAssignment of System_Single to property source virtual auto
        1         1         0  UnsupportedOperationKind: SimpleAssignment of System_String to ImplicitIndexerReference
       42        40         0  UnsupportedOperationKind: SimpleAssignment of System_String to array element
       71        26         2  UnsupportedOperationKind: SimpleAssignment of System_String to field of a struct value
       34        11         0  UnsupportedOperationKind: SimpleAssignment of System_String to field of another object
       71        15       124  UnsupportedOperationKind: SimpleAssignment of System_String to field of this
       96        34        25  UnsupportedOperationKind: SimpleAssignment of System_String to field of this struct
       82        77         0  UnsupportedOperationKind: SimpleAssignment of System_String to indexer
       16         6         7  UnsupportedOperationKind: SimpleAssignment of System_String to property source auto
       35        16       283  UnsupportedOperationKind: SimpleAssignment of System_String to property source explicit
       58         1         7  UnsupportedOperationKind: SimpleAssignment of System_String to property source struct auto
      240         0         0  UnsupportedOperationKind: SimpleAssignment of System_String to property source struct auto init
       19         6       294  UnsupportedOperationKind: SimpleAssignment of System_String to property source struct explicit
       54         8         0  UnsupportedOperationKind: SimpleAssignment of System_String to property source struct explicit init
        0         0         2  UnsupportedOperationKind: SimpleAssignment of System_String to property source virtual auto
        0         0         8  UnsupportedOperationKind: SimpleAssignment of System_String to property source virtual explicit
        4         1         0  UnsupportedOperationKind: SimpleAssignment of System_String to static field
       11         4         0  UnsupportedOperationKind: SimpleAssignment of System_String to static property
        4         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to InlineArrayAccess
        7         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to None
        4         2         0  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to array element
       23         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to field of a struct value
       10         5         0  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to field of this
      100         2        14  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to field of this struct
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to parameter
        0         0         3  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to property source struct auto
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to property source struct auto init
       14         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to property source struct explicit
        2         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to Invocation
        7         0         1  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to None
        4         3         0  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to array element
       81        14         1  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to field of a struct value
        2         2         0  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to field of another object
       21        12         0  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to field of this
      210         9        39  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to field of this struct
       14         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to local
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to parameter
        1         0         1  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to property source explicit
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to property source struct auto
        2         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to property source struct auto init
        0         0         3  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to property source struct explicit
        2         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to Invocation
       10         0         3  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to None
        1         1         0  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to array element
       29         4         0  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to field of a struct value
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to field of this
       48         8        11  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to field of this struct
       10         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to local
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to parameter
        7         2         0  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to property source struct auto
        2         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to property source struct auto init
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to property source struct explicit
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_UIntPtr to field of a struct value
        5         5         0  UnsupportedOperationKind: SimpleAssignment of System_UIntPtr to field of this
        2         0         0  UnsupportedOperationKind: SimpleAssignment of System_UIntPtr to field of this struct
        6         0         0  UnsupportedOperationKind: SimpleAssignment of array to array element
       45        13        10  UnsupportedOperationKind: SimpleAssignment of array to field of a struct value
        6         1         0  UnsupportedOperationKind: SimpleAssignment of array to field of another object
       72        46        91  UnsupportedOperationKind: SimpleAssignment of array to field of this
      158        35         8  UnsupportedOperationKind: SimpleAssignment of array to field of this struct
        3         3         2  UnsupportedOperationKind: SimpleAssignment of array to indexer
        1         0         0  UnsupportedOperationKind: SimpleAssignment of array to local
        7         6         0  UnsupportedOperationKind: SimpleAssignment of array to property source auto
        1         1        27  UnsupportedOperationKind: SimpleAssignment of array to property source explicit
       24        11        10  UnsupportedOperationKind: SimpleAssignment of array to property source struct auto
       25         0         6  UnsupportedOperationKind: SimpleAssignment of array to property source struct auto init
       19         5         0  UnsupportedOperationKind: SimpleAssignment of array to static field
       13         9         0  UnsupportedOperationKind: SimpleAssignment of class to ImplicitIndexerReference
      122        89         5  UnsupportedOperationKind: SimpleAssignment of class to array element
      130        32         7  UnsupportedOperationKind: SimpleAssignment of class to field of a struct value
       36        16        27  UnsupportedOperationKind: SimpleAssignment of class to field of another object
      298       182       688  UnsupportedOperationKind: SimpleAssignment of class to field of this
      368        97        32  UnsupportedOperationKind: SimpleAssignment of class to field of this struct
      372       270        20  UnsupportedOperationKind: SimpleAssignment of class to indexer
       15         1         0  UnsupportedOperationKind: SimpleAssignment of class to local
        2         0         0  UnsupportedOperationKind: SimpleAssignment of class to parameter
        1         0         0  UnsupportedOperationKind: SimpleAssignment of class to property metadata struct
       11        10         3  UnsupportedOperationKind: SimpleAssignment of class to property source auto
       15         1       373  UnsupportedOperationKind: SimpleAssignment of class to property source explicit
       85        21         6  UnsupportedOperationKind: SimpleAssignment of class to property source struct auto
      246         8         3  UnsupportedOperationKind: SimpleAssignment of class to property source struct auto init
       29        12         9  UnsupportedOperationKind: SimpleAssignment of class to property source struct explicit
        8         0         0  UnsupportedOperationKind: SimpleAssignment of class to property source struct explicit init
        4         4         4  UnsupportedOperationKind: SimpleAssignment of class to property source virtual auto
        0         0        12  UnsupportedOperationKind: SimpleAssignment of class to property source virtual explicit
      154        53        45  UnsupportedOperationKind: SimpleAssignment of class to static field
       28        12         4  UnsupportedOperationKind: SimpleAssignment of class to static property
       16        12         7  UnsupportedOperationKind: SimpleAssignment of delegate to EventReference
       12         0         0  UnsupportedOperationKind: SimpleAssignment of delegate to field of a struct value
       80        44         0  UnsupportedOperationKind: SimpleAssignment of delegate to field of another object
       28        11       131  UnsupportedOperationKind: SimpleAssignment of delegate to field of this
       52         7         2  UnsupportedOperationKind: SimpleAssignment of delegate to field of this struct
        0         0         8  UnsupportedOperationKind: SimpleAssignment of delegate to property source auto
        0         0        32  UnsupportedOperationKind: SimpleAssignment of delegate to property source explicit
        0         0         3  UnsupportedOperationKind: SimpleAssignment of delegate to property source struct auto
       10         0         0  UnsupportedOperationKind: SimpleAssignment of delegate to property source struct auto init
        3         0         0  UnsupportedOperationKind: SimpleAssignment of delegate to property source struct explicit
       31        27         0  UnsupportedOperationKind: SimpleAssignment of delegate to static field
       18        18         0  UnsupportedOperationKind: SimpleAssignment of delegate to static property
      344        15         0  UnsupportedOperationKind: SimpleAssignment of enum to array element
      175         7        50  UnsupportedOperationKind: SimpleAssignment of enum to field of a struct value
       23        10         0  UnsupportedOperationKind: SimpleAssignment of enum to field of another object
      152        87        83  UnsupportedOperationKind: SimpleAssignment of enum to field of this
      253        24        98  UnsupportedOperationKind: SimpleAssignment of enum to field of this struct
        4         3         0  UnsupportedOperationKind: SimpleAssignment of enum to indexer
        0         0        84  UnsupportedOperationKind: SimpleAssignment of enum to parameter
        3         2         0  UnsupportedOperationKind: SimpleAssignment of enum to property metadata struct
        1         1         7  UnsupportedOperationKind: SimpleAssignment of enum to property source auto
       11         4        34  UnsupportedOperationKind: SimpleAssignment of enum to property source explicit
       47         2        10  UnsupportedOperationKind: SimpleAssignment of enum to property source struct auto
       26         0         1  UnsupportedOperationKind: SimpleAssignment of enum to property source struct auto init
      170        20        13  UnsupportedOperationKind: SimpleAssignment of enum to property source struct explicit
        8         3         0  UnsupportedOperationKind: SimpleAssignment of enum to property source struct explicit init
        1         1         1  UnsupportedOperationKind: SimpleAssignment of enum to property source virtual auto
        1         1         0  UnsupportedOperationKind: SimpleAssignment of enum to property source virtual explicit
        3         0         0  UnsupportedOperationKind: SimpleAssignment of enum to static field
        7         4         0  UnsupportedOperationKind: SimpleAssignment of enum to static property
        3         3         0  UnsupportedOperationKind: SimpleAssignment of interface to Invocation
       15         9         1  UnsupportedOperationKind: SimpleAssignment of interface to array element
      103         8         0  UnsupportedOperationKind: SimpleAssignment of interface to field of a struct value
       18         9         0  UnsupportedOperationKind: SimpleAssignment of interface to field of another object
       42        26       580  UnsupportedOperationKind: SimpleAssignment of interface to field of this
      118        30        11  UnsupportedOperationKind: SimpleAssignment of interface to field of this struct
       16        15         3  UnsupportedOperationKind: SimpleAssignment of interface to indexer
        3         0         0  UnsupportedOperationKind: SimpleAssignment of interface to property metadata struct
        9         0         8  UnsupportedOperationKind: SimpleAssignment of interface to property source auto
        7         0       181  UnsupportedOperationKind: SimpleAssignment of interface to property source explicit
        4         0         0  UnsupportedOperationKind: SimpleAssignment of interface to property source struct auto
       75         2         0  UnsupportedOperationKind: SimpleAssignment of interface to property source struct auto init
        0         0         2  UnsupportedOperationKind: SimpleAssignment of interface to property source struct explicit
        6         6        14  UnsupportedOperationKind: SimpleAssignment of interface to property source virtual auto
        0         0        36  UnsupportedOperationKind: SimpleAssignment of interface to property source virtual explicit
       23        21         0  UnsupportedOperationKind: SimpleAssignment of interface to static field
       10         8         4  UnsupportedOperationKind: SimpleAssignment of interface to static property
       48        28         0  UnsupportedOperationKind: SimpleAssignment of nullable to array element
        4         0         0  UnsupportedOperationKind: SimpleAssignment of nullable to field of a struct value
       34         6       170  UnsupportedOperationKind: SimpleAssignment of nullable to field of this
        4         1         3  UnsupportedOperationKind: SimpleAssignment of nullable to field of this struct
        9         0         0  UnsupportedOperationKind: SimpleAssignment of nullable to property source auto
        1         0        10  UnsupportedOperationKind: SimpleAssignment of nullable to property source explicit
       16         2         5  UnsupportedOperationKind: SimpleAssignment of nullable to property source struct auto
       21         4         2  UnsupportedOperationKind: SimpleAssignment of nullable to property source struct auto init
       38        15         2  UnsupportedOperationKind: SimpleAssignment of nullable to property source struct explicit init
        4         4         0  UnsupportedOperationKind: SimpleAssignment of nullable to static field
        8         5         0  UnsupportedOperationKind: SimpleAssignment of struct to ImplicitIndexerReference
      234       126        15  UnsupportedOperationKind: SimpleAssignment of struct to InstanceReference
        2         2         0  UnsupportedOperationKind: SimpleAssignment of struct to Invocation
       12         9         0  UnsupportedOperationKind: SimpleAssignment of struct to None
      382        92         5  UnsupportedOperationKind: SimpleAssignment of struct to array element
      168        17         2  UnsupportedOperationKind: SimpleAssignment of struct to field of a struct value
      266        37       257  UnsupportedOperationKind: SimpleAssignment of struct to field of another object
      950       443       172  UnsupportedOperationKind: SimpleAssignment of struct to field of this
      441        63        23  UnsupportedOperationKind: SimpleAssignment of struct to field of this struct
       77        36         6  UnsupportedOperationKind: SimpleAssignment of struct to indexer
       62         3         2  UnsupportedOperationKind: SimpleAssignment of struct to local
        3         0         0  UnsupportedOperationKind: SimpleAssignment of struct to parameter
        3         1         0  UnsupportedOperationKind: SimpleAssignment of struct to property metadata struct
      603       402       520  UnsupportedOperationKind: SimpleAssignment of struct to property source auto
       10         9         4  UnsupportedOperationKind: SimpleAssignment of struct to property source auto init
       15         9        30  UnsupportedOperationKind: SimpleAssignment of struct to property source explicit
      218        18        10  UnsupportedOperationKind: SimpleAssignment of struct to property source struct auto
       68         5         5  UnsupportedOperationKind: SimpleAssignment of struct to property source struct auto init
       12         0         4  UnsupportedOperationKind: SimpleAssignment of struct to property source struct explicit
       15         5         0  UnsupportedOperationKind: SimpleAssignment of struct to property source struct explicit init
        1         1         0  UnsupportedOperationKind: SimpleAssignment of struct to property source virtual auto
        0         0        24  UnsupportedOperationKind: SimpleAssignment of struct to property source virtual explicit
        9         7         0  UnsupportedOperationKind: SimpleAssignment of struct to static field
        1         0         0  UnsupportedOperationKind: SimpleAssignment of struct to static property
       11        10         0  UnsupportedOperationKind: SimpleAssignment of type parameter to Invocation
       17         0         0  UnsupportedOperationKind: SimpleAssignment of type parameter to None
       13        12         1  UnsupportedOperationKind: SimpleAssignment of type parameter to array element
       68        49         0  UnsupportedOperationKind: SimpleAssignment of type parameter to field of a struct value
        2         0         1  UnsupportedOperationKind: SimpleAssignment of type parameter to field of another object
      300       243       377  UnsupportedOperationKind: SimpleAssignment of type parameter to field of this
       67         1         0  UnsupportedOperationKind: SimpleAssignment of type parameter to field of this struct
       15         8         1  UnsupportedOperationKind: SimpleAssignment of type parameter to indexer
        9         0         0  UnsupportedOperationKind: SimpleAssignment of type parameter to local
        4         0         0  UnsupportedOperationKind: SimpleAssignment of type parameter to parameter
      331       275       140  UnsupportedOperationKind: SimpleAssignment of type parameter to property source auto
        4         4        11  UnsupportedOperationKind: SimpleAssignment of type parameter to property source auto init
        0         0       339  UnsupportedOperationKind: SimpleAssignment of type parameter to property source explicit
        4         4         0  UnsupportedOperationKind: SimpleAssignment of type parameter to property source explicit init
        4         3         0  UnsupportedOperationKind: SimpleAssignment of type parameter to property source struct auto
        3         0         1  UnsupportedOperationKind: SimpleAssignment of type parameter to property source struct auto init
       12         0         1  UnsupportedOperationKind: SimpleAssignment of type parameter to static field
        2         2         0  UnsupportedOperationKind: SimpleAssignment of type parameter to static property
        3         0         0  UnsupportedOperationKind: SimpleMemberAccessExpression
        1         1         0  UnsupportedOperationKind: SwitchExpression of System_String
      100        73         6  UnsupportedOperationKind: SwitchExpressionArm
    1,149       665        35  UnsupportedOperationKind: Tuple of struct
       37        15         1  UnsupportedOperationKind: TupleBinaryOperator of System_Boolean
        0         0         1  UnsupportedOperationKind: TypeOf of class
        2         1         0  UnsupportedOperationKind: Unary of System_Boolean
        8         0         0  UnsupportedOperationKind: Unary of struct
        4         0         0  UnsupportedOperationKind: VariableDeclarator
       15        11         0  UnsupportedOperationKind: as interface
        0         0         2  UnsupportedOperationKind: binary Add on System_Decimal
        3         1         0  UnsupportedOperationKind: binary Add on System_IntPtr
       15        14         0  UnsupportedOperationKind: binary Add on System_String
        2         0         0  UnsupportedOperationKind: binary Add on System_UIntPtr
        1         0         0  UnsupportedOperationKind: binary Add on class (BidAsk: source class static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary Add on class (InsertedNode: source class static [type-initializer])
        0         0         2  UnsupportedOperationKind: binary Add on class (MapInternal: source class static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary Add on class (VariableAverageExpression: source class static [type-initializer])
       12        12         0  UnsupportedOperationKind: binary Add on delegate
        2         1         1  UnsupportedOperationKind: binary Add on enum
       65        34         6  UnsupportedOperationKind: binary Add on struct
        1         1         0  UnsupportedOperationKind: binary Add on struct (Arr: source struct static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary Add on struct (Ball: source struct static [type-initializer])
        0         0         3  UnsupportedOperationKind: binary Add on struct (DiscordPermissions: source struct static [type-initializer])
        5         2         0  UnsupportedOperationKind: binary Add on struct (Fraction: source struct static [type-initializer])
        2         2         0  UnsupportedOperationKind: binary Add on struct (HashMap: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Add on struct (HashSet: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Add on struct (Lst: source struct static [type-initializer])
        1         1         1  UnsupportedOperationKind: binary Add on struct (Map: source struct static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary Add on struct (ParabolicStopValue: source struct static [type-initializer])
        4         0         0  UnsupportedOperationKind: binary Add on struct (RationalTime: source struct static [type-initializer])
        5         3         0  UnsupportedOperationKind: binary Add on struct (Seq: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Add on struct (Set: source struct static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary Add on struct (TechnicalRatingValue: source struct static [type-initializer])
        0         0         1  UnsupportedOperationKind: binary Add on struct (WAngle: source struct static [type-initializer])
        5         3         1  UnsupportedOperationKind: binary Add on struct (WPos: source struct static ref/out [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Add on struct (WPos: source struct static ref/out)
        1         1         0  UnsupportedOperationKind: binary Add on struct (WVec: source struct static ref/out)
        2         2         0  UnsupportedOperationKind: binary Add on struct (bigint: source struct static [type-initializer])
        2         2        20  UnsupportedOperationKind: binary Add on type parameter
       11        11         1  UnsupportedOperationKind: binary Add on type parameter (Semigroup: source interface interface [type-initializer])
        1         1         0  UnsupportedOperationKind: binary And on struct (bigint: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary And on type parameter
       16         7         0  UnsupportedOperationKind: binary ConditionalAnd on System_Boolean
       11         1         0  UnsupportedOperationKind: binary ConditionalOr on System_Boolean
        0         0         1  UnsupportedOperationKind: binary Divide on System_Double (PhpNumber: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Divide on class (BidAsk: source class static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary Divide on class (VariableAverageExpression: source class static [type-initializer] [throws])
        2         1         0  UnsupportedOperationKind: binary Divide on struct
        1         0         0  UnsupportedOperationKind: binary Divide on struct (PhpNumber: source struct static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary Divide on struct (TechnicalRatingValue: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Divide on struct (WVec: source struct static ref/out)
        1         1         0  UnsupportedOperationKind: binary Divide on struct (bigint: source struct static [type-initializer])
        7         1         4  UnsupportedOperationKind: binary Divide on type parameter
        4         4         0  UnsupportedOperationKind: binary Equals on System_DateTime
        2         1         0  UnsupportedOperationKind: binary Equals on System_Delegate
        8         0         0  UnsupportedOperationKind: binary Equals on System_Int32
        5         3         0  UnsupportedOperationKind: binary Equals on System_String
        3         3         0  UnsupportedOperationKind: binary Equals on class (ActivityCompletionCallbackEntry: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (ActivityPathSegment: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (Address: source class static [type-initializer])
        2         1         0  UnsupportedOperationKind: binary Equals on class (AdvancedSearchFilter: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (AdvancedSearchResult: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (AlterationDescriptor: source class static)
        2         1         0  UnsupportedOperationKind: binary Equals on class (BidAsk: source class static [type-initializer])
        6         3         0  UnsupportedOperationKind: binary Equals on class (BindingTargetOption: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (BlogPostModel: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (BluRayDiscParameters: source class static [throws])
        6         0         0  UnsupportedOperationKind: binary Equals on class (BodyParameter: source class static [throws])
        3         0         0  UnsupportedOperationKind: binary Equals on class (BookmarkBinding: source class static)
        3         1         0  UnsupportedOperationKind: binary Equals on class (CalibrationParameters: source class static [throws])
        1         1         0  UnsupportedOperationKind: binary Equals on class (CategoryModel: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (CellStyle: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (CheckResultOrderingKey: source class static)
        3         2         1  UnsupportedOperationKind: binary Equals on class (ClientVersion: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (CommandInfo: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (CommandParameter: source class static)
        4         2         0  UnsupportedOperationKind: binary Equals on class (CompanionDocumentSnapshot: source class static)
        3         0         0  UnsupportedOperationKind: binary Equals on class (ConnectionLifecycleScope: source class static)
        9         9         3  UnsupportedOperationKind: binary Equals on class (ConnectionScope: source class static [type-initializer])
        2         2         0  UnsupportedOperationKind: binary Equals on class (ContractWithdrawalLink: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (CountryModel: source class static)
        6         3         0  UnsupportedOperationKind: binary Equals on class (CredentialEnvelope: source class static [type-initializer])
        0         0         6  UnsupportedOperationKind: binary Equals on class (DashboardSnapshot: source class static)
        2         0         0  UnsupportedOperationKind: binary Equals on class (DawnsMusicInfo: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (DeployDependencies: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on class (DeploymentDirectory: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (DeploymentInfo: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (DotNetSdkVersion: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (DownloadedImage: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (EstimateShippingModel: source class static)
        0         0         2  UnsupportedOperationKind: binary Equals on class (Exchange: source class static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary Equals on class (ExternalAuthenticationPkceTransaction: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (ExternalAuthenticationTokenSet: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ExternalRegistrationIdentity: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (FilterLevelValueModel: source class static)
        5         5         0  UnsupportedOperationKind: binary Equals on class (GetImageVersionRequest: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (GoogleProduct: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (HPage: source class static)
        6         4         0  UnsupportedOperationKind: binary Equals on class (Hash: source class static [type-initializer])
        6         0         0  UnsupportedOperationKind: binary Equals on class (HeaderParameter: source class static [type-initializer] [throws])
        1         1         0  UnsupportedOperationKind: binary Equals on class (Identity: source class static)
       12         3         0  UnsupportedOperationKind: binary Equals on class (IncludedMember: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (IndexedWorkflowTriggers: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (InterfaceMembersModel: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (KernelProcessStepState: source class static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary Equals on class (Language: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on class (LinuxGraphicsInfo: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (LogModel: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (MacOSGraphicsInfo: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ManualAllowlistSettings: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ManufacturerModel: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (MatchedItem: source class static)
        4         4         0  UnsupportedOperationKind: binary Equals on class (MeasuredLabels: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (MediaTiming: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (MemberSerializationInfo: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (MenuItemModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (MenuModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (NewsItemModel: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (NvidiaInfo: source class static)
        6         6         0  UnsupportedOperationKind: binary Equals on class (OAuth2TokenResponse: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ObjectSerializationInfo: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (OmniSharpRuntimeRequirement: source class static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary Equals on class (OpenTelemetryTraceDetail: source class static)
        3         0         0  UnsupportedOperationKind: binary Equals on class (OutputBindingDestination: source class static)
        3         0         0  UnsupportedOperationKind: binary Equals on class (OutputConverterConfiguration: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (OutputConverterDescriptor: source class static)
        2         1         0  UnsupportedOperationKind: binary Equals on class (PageMetadata: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (ParseAndCompileResult: source class static)
        9         9         0  UnsupportedOperationKind: binary Equals on class (ParticipantReference: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (PathReplaceResult: source class static)
        6         5         0  UnsupportedOperationKind: binary Equals on class (PaymentMethodId: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on class (PaymentMethodModel: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (PermissionReachResponse: source class static)
        3         0         0  UnsupportedOperationKind: binary Equals on class (PermissionResourceDescriptor: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (PersistenceStorageUnit: source class static)
        2         1         0  UnsupportedOperationKind: binary Equals on class (PixivRankingInfo: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (PixivUserProfileInfo: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (PluginCandidate: source class static)
        8         8         0  UnsupportedOperationKind: binary Equals on class (Point: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (PredefinedProductAttributeValueModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ProductEstimateShippingModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ProductModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ProductSpecificationAttributeModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ProductTagModel: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (ProviderOffer: source class static)
        0         0         1  UnsupportedOperationKind: binary Equals on class (Quality: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (RawEntry: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (RecurringPaymentModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ReleaseFile: source class static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary Equals on class (ResolvedTool: source class static)
        9         0         0  UnsupportedOperationKind: binary Equals on class (ResolvedUserTaskForm: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (ScanFolderJob: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (ScanFolderTarget: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (ScriptOutput: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (SearchFilterLevelValueModel: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (SearchModel: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (SecurityIdentifier: source class static [type-initializer])
        6         0         0  UnsupportedOperationKind: binary Equals on class (SerializerRecord: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (Shipment: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (ShipmentUnitInfo: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (ShippingMethodModel: source class static)
       20        20         4  UnsupportedOperationKind: binary Equals on class (Size: source class static [type-initializer])
        2         2         0  UnsupportedOperationKind: binary Equals on class (SourceCodePath: source class static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary Equals on class (SourceCodePath: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (SpecificationAttributeFilterModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (SpeedClassEntry: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (StoreRoleId: source class static [type-initializer] [throws])
        3         3         0  UnsupportedOperationKind: binary Equals on class (StructuredLogException: source class static)
       18         8         3  UnsupportedOperationKind: binary Equals on class (Symbol: source class static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary Equals on class (TelemetryResource: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (TelemetryTrace: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (TextResourceContent: source class static)
        5         5         0  UnsupportedOperationKind: binary Equals on class (TextStyle: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (TierPriceModel: source class static)
        3         2         0  UnsupportedOperationKind: binary Equals on class (TopicModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (TypeContainer: source class static)
        3         2         0  UnsupportedOperationKind: binary Equals on class (UnresolvedUri: source class static)
        3         0         0  UnsupportedOperationKind: binary Equals on class (UpdatedWorkflowDefinition: source class static)
        3         0         0  UnsupportedOperationKind: binary Equals on class (UserTaskAction: source class static)
       51        36         0  UnsupportedOperationKind: binary Equals on class (UserTaskActor: source class static)
        3         0         0  UnsupportedOperationKind: binary Equals on class (UserTaskCapabilities: source class static)
        6         3         0  UnsupportedOperationKind: binary Equals on class (UserTaskDetail: source class static)
        3         0         0  UnsupportedOperationKind: binary Equals on class (UserTaskEventsResult: source class static)
        3         0         0  UnsupportedOperationKind: binary Equals on class (UserTaskFormReference: source class static)
        3         0         0  UnsupportedOperationKind: binary Equals on class (UserTaskInvitation: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (UserTaskInvitationDefinition: source class static)
        3         0         0  UnsupportedOperationKind: binary Equals on class (UserTaskInvitationIssueResult: source class static)
        6         3         0  UnsupportedOperationKind: binary Equals on class (UserTaskOperation: source class static)
        3         0         0  UnsupportedOperationKind: binary Equals on class (UserTaskQueryResultDto: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (UserTaskQueryScope: source class static)
        2         0         0  UnsupportedOperationKind: binary Equals on class (VectorClock: source class static [throws])
        1         1         0  UnsupportedOperationKind: binary Equals on class (VendorModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (WarehouseModel: source class static)
        3         0         0  UnsupportedOperationKind: binary Equals on class (WeaverChatMessage: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (WebhookDelivery: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (Window: source class static)
        0         0         3  UnsupportedOperationKind: binary Equals on class (WorkflowImportFailure: source class static)
       10        10         3  UnsupportedOperationKind: binary Equals on delegate
        1         0         0  UnsupportedOperationKind: binary Equals on enum
        0         0         1  UnsupportedOperationKind: binary Equals on nullable (CPos: source struct static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary Equals on nullable (ConverterRequestKey: source struct static)
        1         0         0  UnsupportedOperationKind: binary Equals on nullable (HBorder: source struct static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary Equals on nullable (HBorders: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on nullable (HInsets: source struct static)
        1         0         0  UnsupportedOperationKind: binary Equals on nullable (HLineSpacing: source struct static)
        1         1         0  UnsupportedOperationKind: binary Equals on nullable (Hotkey: source struct static)
        4         4         0  UnsupportedOperationKind: binary Equals on nullable (MaskOption: source struct static)
        1         1         0  UnsupportedOperationKind: binary Equals on nullable (Point3D: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on nullable (Size: source struct static)
        8         2         1  UnsupportedOperationKind: binary Equals on struct
        3         0         0  UnsupportedOperationKind: binary Equals on struct (AnsiStyle: source struct static)
        1         0         0  UnsupportedOperationKind: binary Equals on struct (BluRayDiffractionChannelState: source struct static)
        1         1         0  UnsupportedOperationKind: binary Equals on struct (BoundItemsBag: source struct static)
        1         1         0  UnsupportedOperationKind: binary Equals on struct (CanaryPoint: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on struct (CellBorder: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on struct (Compositions: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on struct (Corner: source struct static)
        1         1         0  UnsupportedOperationKind: binary Equals on struct (CropQuad: source struct static [throws])
        1         1         0  UnsupportedOperationKind: binary Equals on struct (DurableTaskSubscriber: source struct static)
        1         0         0  UnsupportedOperationKind: binary Equals on struct (Edge: source struct static)
        3         3         0  UnsupportedOperationKind: binary Equals on struct (Generation: source struct static)
        1         0         0  UnsupportedOperationKind: binary Equals on struct (GerberPoint: source struct static)
        1         0         0  UnsupportedOperationKind: binary Equals on struct (HBorder: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on struct (HBorders: source struct static [type-initializer])
        2         1         0  UnsupportedOperationKind: binary Equals on struct (HCharFormat: source struct static)
        1         1         0  UnsupportedOperationKind: binary Equals on struct (HeaderProviderState: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on struct (InterfaceNamesModel: source struct static)
        1         0         0  UnsupportedOperationKind: binary Equals on struct (InterfaceOptionsModel: source struct static)
       15        15         0  UnsupportedOperationKind: binary Equals on struct (Key: source struct static)
        1         1         0  UnsupportedOperationKind: binary Equals on struct (LogDraftId: source struct static)
        1         0         0  UnsupportedOperationKind: binary Equals on struct (MTextFormat: source struct static)
        3         3         0  UnsupportedOperationKind: binary Equals on struct (MemberPath: source struct static [type-initializer])
       30         5         0  UnsupportedOperationKind: binary Equals on struct (MouseButton: source struct static)
        0         0         6  UnsupportedOperationKind: binary Equals on struct (NewId: source struct static ref/out)
        3         3         0  UnsupportedOperationKind: binary Equals on struct (Part: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on struct (Patch: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on struct (PhpValue: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on struct (PresetJudgement: source struct static)
        1         1         0  UnsupportedOperationKind: binary Equals on struct (PreviewScreen: source struct static)
        2         2         0  UnsupportedOperationKind: binary Equals on struct (ReminderTableEntryIdentity: source struct static)
        1         0         0  UnsupportedOperationKind: binary Equals on struct (Snowflake: source struct static [type-initializer])
        4         2         0  UnsupportedOperationKind: binary Equals on struct (SqlRowLimit: source struct static)
        3         1         0  UnsupportedOperationKind: binary Equals on struct (StolenReference: source struct static ref/out)
        0         0         1  UnsupportedOperationKind: binary Equals on struct (Target: source struct static ref/out)
        4         4         0  UnsupportedOperationKind: binary Equals on struct (Token: source struct static ref/out)
        3         3         3  UnsupportedOperationKind: binary Equals on struct (TypePair: source struct static)
        0         0         1  UnsupportedOperationKind: binary Equals on struct (WAngle: source struct static [type-initializer])
        1         0         1  UnsupportedOperationKind: binary Equals on struct (WPos: source struct static ref/out [type-initializer])
        2         2         1  UnsupportedOperationKind: binary Equals on struct (WPos: source struct static ref/out)
        2         2         1  UnsupportedOperationKind: binary Equals on struct (WRot: source struct static ref/out)
        2         2         1  UnsupportedOperationKind: binary Equals on struct (WVec: source struct static ref/out)
        1         1         0  UnsupportedOperationKind: binary Equals on struct (WalProviderState: source struct static [type-initializer])
        4         4         0  UnsupportedOperationKind: binary Equals on struct (bigint: source struct static [type-initializer])
        7         1         0  UnsupportedOperationKind: binary Equals on type parameter
        2         0         0  UnsupportedOperationKind: binary ExclusiveOr on System_IntPtr
        1         1         0  UnsupportedOperationKind: binary ExclusiveOr on struct (bigint: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary ExclusiveOr on type parameter
        1         0         0  UnsupportedOperationKind: binary GreaterThan on System_DateTime
        3         0         0  UnsupportedOperationKind: binary GreaterThan on System_IntPtr
       23         0         0  UnsupportedOperationKind: binary GreaterThan on System_UIntPtr
        4         1         0  UnsupportedOperationKind: binary GreaterThan on nullable
        2         2         0  UnsupportedOperationKind: binary GreaterThan on struct (DefunctSiloEntryPriority: source struct static [type-initializer])
       11         0         0  UnsupportedOperationKind: binary GreaterThan on struct (ParabolicStopValue: source struct static [type-initializer])
        6         0         0  UnsupportedOperationKind: binary GreaterThan on struct (Priority: source struct static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary GreaterThan on struct (RationalTime: source struct static [type-initializer])
        7         2         0  UnsupportedOperationKind: binary GreaterThan on type parameter
        2         0         0  UnsupportedOperationKind: binary GreaterThanOrEqual on System_IntPtr
       18         0         0  UnsupportedOperationKind: binary GreaterThanOrEqual on System_UIntPtr
        0         0         1  UnsupportedOperationKind: binary GreaterThanOrEqual on class (ClientVersion: source class static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary GreaterThanOrEqual on nullable
        3         0         0  UnsupportedOperationKind: binary GreaterThanOrEqual on struct (ParabolicStopValue: source struct static [type-initializer])
        7         0         4  UnsupportedOperationKind: binary GreaterThanOrEqual on type parameter
       21         0         2  UnsupportedOperationKind: binary LessThan on System_IntPtr
       24         0         0  UnsupportedOperationKind: binary LessThan on System_UIntPtr
        4         1         0  UnsupportedOperationKind: binary LessThan on nullable
        1         1         0  UnsupportedOperationKind: binary LessThan on nullable (Snowflake: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary LessThan on struct (Cost: source struct static [type-initializer])
        9         0         0  UnsupportedOperationKind: binary LessThan on struct (ParabolicStopValue: source struct static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary LessThan on struct (RationalTime: source struct static [type-initializer])
       17         1         0  UnsupportedOperationKind: binary LessThan on type parameter
        3         0         0  UnsupportedOperationKind: binary LessThanOrEqual on System_IntPtr
        3         0         0  UnsupportedOperationKind: binary LessThanOrEqual on nullable
        1         0         0  UnsupportedOperationKind: binary LessThanOrEqual on struct (Cost: source struct static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary LessThanOrEqual on struct (ParabolicStopValue: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary LessThanOrEqual on struct (RationalTime: source struct static [type-initializer])
        8         1         0  UnsupportedOperationKind: binary LessThanOrEqual on type parameter
        0         0         2  UnsupportedOperationKind: binary Multiply on System_Decimal
        0         0         3  UnsupportedOperationKind: binary Multiply on System_Int32
        1         0         0  UnsupportedOperationKind: binary Multiply on class (BidAsk: source class static [type-initializer])
       11         3         0  UnsupportedOperationKind: binary Multiply on class (VariableAverageExpression: source class static [type-initializer])
        0         0        17  UnsupportedOperationKind: binary Multiply on delegate (: source class static)
        9         0         2  UnsupportedOperationKind: binary Multiply on struct
        0         0         3  UnsupportedOperationKind: binary Multiply on struct (Ball: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Multiply on struct (WVec: source struct static ref/out)
        0         0         6  UnsupportedOperationKind: binary Multiply on struct (XMatrix: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Multiply on struct (bigint: source struct static [type-initializer])
       11        11         4  UnsupportedOperationKind: binary Multiply on type parameter
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (AddBlogCommentModel: source class static)
        0         0         3  UnsupportedOperationKind: binary NotEquals on class (AddNewsCommentModel: source class static)
        0         0         3  UnsupportedOperationKind: binary NotEquals on class (AddProductReviewModel: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (AnalyzerOptions: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (AssemblySnapshot: source class static [type-initializer])
        2         2         1  UnsupportedOperationKind: binary NotEquals on class (BidAsk: source class static [type-initializer])
        5         3         0  UnsupportedOperationKind: binary NotEquals on class (BluRayDiscParameters: source class static [throws])
        6         6         0  UnsupportedOperationKind: binary NotEquals on class (BodyParameter: source class static [throws])
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (BpmnDiagnosticLogPayload: source class static)
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (CallBridgedPayload: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (CanaryReport: source class static)
        4         4         0  UnsupportedOperationKind: binary NotEquals on class (ChartTooltipRoom: source class static)
        2         2         0  UnsupportedOperationKind: binary NotEquals on class (Choice: source class static)
        1         0         1  UnsupportedOperationKind: binary NotEquals on class (ClientVersion: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (CompilationCacheEntry: source class static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on class (ConnectionLifecycleResult: source class static)
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (ConnectionScope: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (ContractWithdrawalLink: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (ConverterDelegateFactory: source class static [type-initializer])
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (CurrencyPair: source class static [type-initializer])
        6         6         0  UnsupportedOperationKind: binary NotEquals on class (DashboardSnapshot: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (DeploymentDirectory: source class static)
        3         3         1  UnsupportedOperationKind: binary NotEquals on class (DirectoryPath: source class static)
        2         2         0  UnsupportedOperationKind: binary NotEquals on class (DiscoveryLookupResult: source class static [type-initializer])
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (DotNetRuntimeVersion: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (DowngradeMarker: source class static)
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (DueCandidateCursor: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (DvdTitleChoice: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (FileFormat: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (FolderAudit: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (ForwardRequest: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (GenericGraphicsInfo: source class static)
        2         2         0  UnsupportedOperationKind: binary NotEquals on class (HPage: source class static)
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (HttpWorkflowLookupResult: source class static)
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (IncludedMember: source class static)
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (InvitationReference: source class static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (JournalEntry: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (LabelFonts: source class static)
        5         1         1  UnsupportedOperationKind: binary NotEquals on class (Language: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (LoaderBlockCache: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (MatchedItem: source class static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on class (MetricPoint: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (MysUserSubscribeConfig: source class static)
        2         2         0  UnsupportedOperationKind: binary NotEquals on class (Namespace: source class static [throws])
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (OpenTelemetryDroppedItemSummary: source class static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on class (OtlpLogRecord: source class static)
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (Outcomes: source class static [type-initializer])
        6         6         0  UnsupportedOperationKind: binary NotEquals on class (OutputConverterConfiguration: source class static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on class (OutputConverterRegistration: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (PackageCheckResult: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (ParagraphBorderGroup: source class static [type-initializer])
        6         6         0  UnsupportedOperationKind: binary NotEquals on class (Parameter: source class static [throws])
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (ParseIssue: source class static)
        9         6         0  UnsupportedOperationKind: binary NotEquals on class (ParticipantReference: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (Payload: source class static [type-initializer])
        2         2         2  UnsupportedOperationKind: binary NotEquals on class (PaymentMethodId: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (PaymentMethodModel: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (PixivTagSubscribeConfig: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (PixivUserSubscribeConfig: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (PluginLoadProblem: source class static)
        2         1         0  UnsupportedOperationKind: binary NotEquals on class (PluginManifest: source class static)
        4         4         0  UnsupportedOperationKind: binary NotEquals on class (Point: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (PortMapping: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (ProcessModuleInfo: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (ProductAttributeValueModel: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (ProductReviewOverviewModel: source class static)
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (ReplacementInfo: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (RequestProfile: source class static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on class (ResolvedUserTaskForm: source class static)
        4         4         0  UnsupportedOperationKind: binary NotEquals on class (SankeyEdge: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (ScannedFile: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (ScriptDeployState: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (SecurityIdentifier: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (ShippingMethodModel: source class static)
        2         2         0  UnsupportedOperationKind: binary NotEquals on class (ShoppingCartItemModel: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (ShoppingCartModel: source class static)
        0         0         2  UnsupportedOperationKind: binary NotEquals on class (SiloAddress: source class static [type-initializer])
        2         2         0  UnsupportedOperationKind: binary NotEquals on class (SourceCodePath: source class static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (SourceCodePath: source class static)
        2         2         0  UnsupportedOperationKind: binary NotEquals on class (SpreadsheetRenderedRegion: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (StdioIpcEnvelope: source class static)
        6         3         0  UnsupportedOperationKind: binary NotEquals on class (StructuredLogDroppedEventSummary: source class static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on class (StructuredLogEvent: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (SubscribePO: source class static)
        5         5         0  UnsupportedOperationKind: binary NotEquals on class (SummaryStyle: source class static [type-initializer])
       20        15         4  UnsupportedOperationKind: binary NotEquals on class (Symbol: source class static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary NotEquals on class (TelemetryTrace: source class static)
        5         5         0  UnsupportedOperationKind: binary NotEquals on class (TextStyle: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (ThemePreset: source class static [type-initializer])
        0         0         3  UnsupportedOperationKind: binary NotEquals on class (ToolInfo: source class static)
        2         1         0  UnsupportedOperationKind: binary NotEquals on class (UnresolvedUri: source class static)
        9         0         0  UnsupportedOperationKind: binary NotEquals on class (UserTaskFormReference: source class static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on class (UserTaskInvitation: source class static)
        0         0         3  UnsupportedOperationKind: binary NotEquals on class (UserTaskInvitationDelivery: source class static)
        0         0         3  UnsupportedOperationKind: binary NotEquals on class (UserTaskMaterialization: source class static)
       18         9         0  UnsupportedOperationKind: binary NotEquals on class (UserTaskOperation: source class static)
        6         6         0  UnsupportedOperationKind: binary NotEquals on class (ValidationErrors: source class static)
        2         2         0  UnsupportedOperationKind: binary NotEquals on class (WalletId: source class static [type-initializer] [throws])
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (WalletObjectId: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (WebsitePO: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (Window: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on delegate
        1         1         0  UnsupportedOperationKind: binary NotEquals on enum
        5         5         0  UnsupportedOperationKind: binary NotEquals on nullable (Color: source struct static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on nullable (ConverterRequestKey: source struct static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on nullable (FileVersion: source struct static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on nullable (Size: source struct static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on nullable (TypePair: source struct static)
       13         7         0  UnsupportedOperationKind: binary NotEquals on struct
        4         4         0  UnsupportedOperationKind: binary NotEquals on struct (AutoSizingVisualState: source struct static)
        7         1         0  UnsupportedOperationKind: binary NotEquals on struct (Color: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary NotEquals on struct (FileSignature: source struct static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on struct (Generation: source struct static)
        2         1         0  UnsupportedOperationKind: binary NotEquals on struct (GerberPoint: source struct static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on struct (HCharFormat: source struct static)
        3         2         0  UnsupportedOperationKind: binary NotEquals on struct (HeaderProviderState: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on struct (KeySignature: source struct static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on struct (Snowflake: source struct static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary NotEquals on struct (SqlRowLimit: source struct static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on struct (TimeSignature: source struct static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on struct (TimelineEntityKey: source struct static)
        2         1         0  UnsupportedOperationKind: binary NotEquals on struct (WalProviderState: source struct static [type-initializer])
        0         0         6  UnsupportedOperationKind: binary NotEquals on struct (XMatrix: source struct static [type-initializer])
        0         0         3  UnsupportedOperationKind: binary NotEquals on struct (ZooKeeperPath: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Or on System_IntPtr
        0         0         1  UnsupportedOperationKind: binary Or on struct (DiscordPermissions: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Or on struct (bigint: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Or on type parameter
        0         0         1  UnsupportedOperationKind: binary RightShift on interface (: source class static)
        0         0         2  UnsupportedOperationKind: binary Subtract on System_Decimal
        1         0         0  UnsupportedOperationKind: binary Subtract on System_UIntPtr
        1         0         0  UnsupportedOperationKind: binary Subtract on class (BidAsk: source class static [type-initializer])
        0         0         2  UnsupportedOperationKind: binary Subtract on class (MapInternal: source class static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary Subtract on class (VariableAverageExpression: source class static [type-initializer])
       11        10         0  UnsupportedOperationKind: binary Subtract on enum
       79        38         4  UnsupportedOperationKind: binary Subtract on struct
       12         0         0  UnsupportedOperationKind: binary Subtract on struct (Ball: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Subtract on struct (Fraction: source struct static [type-initializer])
        5         0         0  UnsupportedOperationKind: binary Subtract on struct (GcStats: source struct static [type-initializer])
        0         0         1  UnsupportedOperationKind: binary Subtract on struct (Map: source struct static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary Subtract on struct (ParabolicStopValue: source struct static [type-initializer])
        4         0         0  UnsupportedOperationKind: binary Subtract on struct (RationalTime: source struct static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary Subtract on struct (TechnicalRatingValue: source struct static [type-initializer])
        0         0         1  UnsupportedOperationKind: binary Subtract on struct (WAngle: source struct static [type-initializer])
        9         5         0  UnsupportedOperationKind: binary Subtract on struct (WPos: source struct static ref/out [type-initializer])
        3         3         0  UnsupportedOperationKind: binary Subtract on struct (WPos: source struct static ref/out)
        3         3         0  UnsupportedOperationKind: binary Subtract on struct (WVec: source struct static ref/out)
        1         1         0  UnsupportedOperationKind: binary Subtract on struct (bigint: source struct static [type-initializer])
       10         5         4  UnsupportedOperationKind: binary Subtract on type parameter
        1         1         0  UnsupportedOperationKind: call BTCPayServer.Rating.Extensions static ref/out
       15        15         0  UnsupportedOperationKind: call Blazilla.EditContextExtensions static
        1         0         0  UnsupportedOperationKind: call CommunityToolkit.HighPerformance.Helpers.BitHelper static ref/out
        0         0         6  UnsupportedOperationKind: call CommunityToolkit.Mvvm.ComponentModel.ObservableObject instance ref/out generic
        1         1         0  UnsupportedOperationKind: call CsvHelper.CsvWriter instance
        9         9         0  UnsupportedOperationKind: call DotNetCore.CAP.Internal.Helper static ref/out generic
       19        15         0  UnsupportedOperationKind: call FASTER.core.ClientSession instance ref/out
        8         8         0  UnsupportedOperationKind: call FASTER.core.LockableUnsafeContext instance ref/out
        1         1         0  UnsupportedOperationKind: call FASTER.core.LongFasterEqualityComparer instance ref/out
        7         7         0  UnsupportedOperationKind: call FASTER.core.SpanByte instance ref/out
        2         2         0  UnsupportedOperationKind: call FASTER.core.SpanByteComparer static ref/out
        1         1         0  UnsupportedOperationKind: call FASTER.core.StringFasterEqualityComparer instance ref/out
        5         2         0  UnsupportedOperationKind: call Garnet.client.GarnetClientSession instance ref/out
       14         4         0  UnsupportedOperationKind: call Garnet.common.NumUtils static ref/out
        5         3         0  UnsupportedOperationKind: call Garnet.common.ReadOptimizedConcurrentSet instance ref/out
        2         0         0  UnsupportedOperationKind: call Garnet.common.ReadOptimizedLock instance ref/out
        1         0         0  UnsupportedOperationKind: call Garnet.common.RespMemoryWriter instance ref/out
       15         0         0  UnsupportedOperationKind: call Garnet.common.RespReadUtils static ref/out
      327       121         8  UnsupportedOperationKind: call Garnet.common.RespWriteUtils static ref/out
        1         1         0  UnsupportedOperationKind: call Garnet.common.SimpleStack instance ref/out
        4         3         0  UnsupportedOperationKind: call Garnet.common.WaiterQueue instance ref/out
        5         1         0  UnsupportedOperationKind: call Garnet.networking.INetworkSender interface ref/out
       12         7         0  UnsupportedOperationKind: call Garnet.server.AofAddress instance ref/out
        1         0         0  UnsupportedOperationKind: call Garnet.server.Custom.ObjectInputExtensions static ref/out
       11         9         0  UnsupportedOperationKind: call Garnet.server.CustomObjectFunctions static ref/out
       14        13         0  UnsupportedOperationKind: call Garnet.server.CustomProcedureBase static ref/out
       17        17         0  UnsupportedOperationKind: call Garnet.server.CustomRawStringFunctions static ref/out
        3         3         0  UnsupportedOperationKind: call Garnet.server.GarnetApi instance ref/out generic
        1         0         0  UnsupportedOperationKind: call Garnet.server.GarnetAppendOnlyFile instance ref/out
        2         1         0  UnsupportedOperationKind: call Garnet.server.GarnetCheckpointManager instance ref/out
        3         0         0  UnsupportedOperationKind: call Garnet.server.GarnetLog instance ref/out
        1         1         0  UnsupportedOperationKind: call Garnet.server.GarnetServerBase instance ref/out
        1         0         0  UnsupportedOperationKind: call Garnet.server.ModuleRegistrar instance ref/out
        1         0         0  UnsupportedOperationKind: call Garnet.server.ModuleUtils static ref/out
        1         1         0  UnsupportedOperationKind: call Garnet.server.RangeIndexManager instance ref/out
       22         3         0  UnsupportedOperationKind: call Garnet.server.SessionParseState instance
        1         0         0  UnsupportedOperationKind: call Garnet.server.SessionParseStateExtensions static ref/out
        1         0         0  UnsupportedOperationKind: call Garnet.server.VectorManager instance ref/out
        2         0         0  UnsupportedOperationKind: call Garnet.server.VectorManager static ref/out
       11        11         0  UnsupportedOperationKind: call Grand.Business.Core.Interfaces.Storage.IFileStoreExtensions static
        0         0         6  UnsupportedOperationKind: call HandlebarsDotNet.BlockHelperOptions instance ref/out
        3         3         0  UnsupportedOperationKind: call HandlebarsDotNet.Collections.IReadOnlyIndexed interface ref/out
        7         6         0  UnsupportedOperationKind: call ICSharpCode.Decompiler.Disassembler.ILParser static ref/out
        1         1         0  UnsupportedOperationKind: call ICSharpCode.Decompiler.Disassembler.MethodBodyDisassembler virtual ref/out
        1         1         0  UnsupportedOperationKind: call ICSharpCode.Decompiler.TextTokenWriter static ref/out
        3         3         0  UnsupportedOperationKind: call ICSharpCode.Decompiler.Util.LazyInit static ref/out generic
        1         0         0  UnsupportedOperationKind: call Iced.Intel.Decoder instance ref/out
        5         5         0  UnsupportedOperationKind: call Iced.Intel.Encoder instance ref/out
        6         5         0  UnsupportedOperationKind: call Iced.Intel.Formatter virtual ref/out
        1         0         0  UnsupportedOperationKind: call Iced.Intel.InstructionInfoFactory instance ref/out
        1         0         0  UnsupportedOperationKind: call ImGuiNET.ImFontAtlasPtr instance ref/out
        2         0         0  UnsupportedOperationKind: call ImGuiNET.ImGui static ref/out
        3         3         0  UnsupportedOperationKind: call Jint.Engine instance ref/out
        4         4         0  UnsupportedOperationKind: call Kogel.Dapper.Extension.Core.Interfaces.IProviderOption virtual ref/out
      112       112         0  UnsupportedOperationKind: call Kogel.Dapper.Extension.Core.Interfaces.IResolveExpression virtual ref/out
       24        24         4  UnsupportedOperationKind: call MassTransit.INewIdFormatter interface ref/out
        4         4         0  UnsupportedOperationKind: call MassTransit.PipeContext interface ref/out generic
        9         9         0  UnsupportedOperationKind: call MassTransit.Response instance ref/out
        4         4         0  UnsupportedOperationKind: call MassTransit.Transports.ITransportSetHeaderAdapter interface ref/out
        5         5         0  UnsupportedOperationKind: call Medallion.Threading.Internal.RefBox static ref/out generic
        2         2         0  UnsupportedOperationKind: call MediaBrowser.Common.Net.NetworkUtils static ref/out
       36        31         0  UnsupportedOperationKind: call MessagePack.Formatters.IMessagePackFormatter interface ref/out
        4         4         0  UnsupportedOperationKind: call MessagePack.Internal.AutomataDictionary instance ref/out
        4         4         0  UnsupportedOperationKind: call MessagePack.Internal.ByteArrayStringHashTable instance ref/out
        6         6         0  UnsupportedOperationKind: call MessagePack.MessagePackBinary static ref/out
        1         0         0  UnsupportedOperationKind: call MessagePack.MessagePackReader instance ref/out
        4         0         0  UnsupportedOperationKind: call MessagePack.MessagePackSecurity instance ref/out
        6         0         0  UnsupportedOperationKind: call MessagePack.MessagePackSerializer static ref/out
        2         0         0  UnsupportedOperationKind: call MessagePack.MessagePackSerializer static ref/out generic
       84        52         0  UnsupportedOperationKind: call Microsoft.AspNetCore.Components.Forms.EditContext instance ref/out
        0         0        68  UnsupportedOperationKind: call Microsoft.AspNetCore.Components.Forms.EditContextFieldClassExtensions static ref/out
       26        26         0  UnsupportedOperationKind: call Microsoft.AspNetCore.Components.Forms.ValidationMessageStore instance ref/out
        9         9         0  UnsupportedOperationKind: call Microsoft.AspNetCore.Components.ParameterView instance ref/out generic
        3         2         0  UnsupportedOperationKind: call Microsoft.CodeAnalysis.Compilation instance ref/out
       76         0         0  UnsupportedOperationKind: call Microsoft.CodeAnalysis.Diagnostics.AnalysisContext virtual
       25         1         0  UnsupportedOperationKind: call Microsoft.CodeAnalysis.Diagnostics.AnalysisContext virtual generic
        0         0        98  UnsupportedOperationKind: call Microsoft.CodeAnalysis.Diagnostics.CompilationStartAnalysisContext virtual
        0         0         2  UnsupportedOperationKind: call Microsoft.CodeAnalysis.Diagnostics.CompilationStartAnalysisContext virtual generic
        6         6         2  UnsupportedOperationKind: call Microsoft.CodeAnalysis.Diagnostics.OperationBlockStartAnalysisContext virtual
        1         1         0  UnsupportedOperationKind: call Microsoft.CodeAnalysis.MetadataDecoder instance ref/out
       16         4         0  UnsupportedOperationKind: call Microsoft.EntityFrameworkCore.RelationalPropertyExtensions static ref/out
        0         0         1  UnsupportedOperationKind: call Microsoft.Extensions.Primitives.StringValues static ref/out
        0         0         1  UnsupportedOperationKind: call NUnit.Framework.Constraints.NUnitEqualityComparer instance ref/out
        3         2         0  UnsupportedOperationKind: call NzbDrone.Common.Serializer.STJson static ref/out generic
        2         2         0  UnsupportedOperationKind: call OPCAutomation.OPCBrowser interface ref/out
        1         1         1  UnsupportedOperationKind: call OpenAL.AL10 static ref/out
        0         0         1  UnsupportedOperationKind: call OpenRA.ActorInfoDictionary instance ref/out
       10         3         1  UnsupportedOperationKind: call OpenRA.Exts static ref/out
       24        10         0  UnsupportedOperationKind: call OpenRA.GameRules.WeaponInfo instance ref/out
        6         5         0  UnsupportedOperationKind: call OpenRA.Graphics.Animation instance ref/out
       27        13         0  UnsupportedOperationKind: call OpenRA.Graphics.RgbaColorRenderer instance ref/out
        7         6         0  UnsupportedOperationKind: call OpenRA.Graphics.RgbaSpriteRenderer instance ref/out
        2         2         0  UnsupportedOperationKind: call OpenRA.Graphics.SpriteRenderer instance ref/out
        1         0         0  UnsupportedOperationKind: call OpenRA.Graphics.TerrainSpriteLayer instance ref/out
       14         5         0  UnsupportedOperationKind: call OpenRA.Graphics.Viewport instance ref/out
        8         2         1  UnsupportedOperationKind: call OpenRA.Graphics.WorldRenderer instance ref/out
        1         1         0  UnsupportedOperationKind: call OpenRA.Hotkey static ref/out
        2         0         0  UnsupportedOperationKind: call OpenRA.Map instance ref/out
        1         0         1  UnsupportedOperationKind: call OpenRA.Mods.Common.FileFormats.ImaAdpcmReader static ref/out
        1         1         0  UnsupportedOperationKind: call OpenRA.Mods.Common.Traits.Armament virtual ref/out
        5         1         0  UnsupportedOperationKind: call OpenRA.Mods.Common.Traits.AttackBase instance ref/out
        4         2         0  UnsupportedOperationKind: call OpenRA.Mods.Common.Traits.AttackBase virtual ref/out
        1         1         0  UnsupportedOperationKind: call OpenRA.Mods.Common.Traits.AttackFollow instance ref/out
        2         1         0  UnsupportedOperationKind: call OpenRA.Mods.Common.Traits.AttackFrontal virtual ref/out
        1         0         0  UnsupportedOperationKind: call OpenRA.Mods.Common.Traits.AttackTurreted virtual ref/out
        1         0         0  UnsupportedOperationKind: call OpenRA.Mods.Common.Traits.BodyOrientation instance ref/out
        2         0         0  UnsupportedOperationKind: call OpenRA.Mods.Common.Traits.IMove interface ref/out
        2         1         0  UnsupportedOperationKind: call OpenRA.Mods.Common.Traits.Mobile instance ref/out
        2         1         0  UnsupportedOperationKind: call OpenRA.Mods.Common.Traits.Turreted instance ref/out
        1         0         0  UnsupportedOperationKind: call OpenRA.Primitives.Color static ref/out
        2         1         0  UnsupportedOperationKind: call OpenRA.Traits.IOrderTargeter interface ref/out
       10         2         0  UnsupportedOperationKind: call OpenRA.Traits.Target static ref/out
       11         4         0  UnsupportedOperationKind: call OpenRA.WPos static ref/out
        2         2         2  UnsupportedOperationKind: call OpenRA.WRot instance ref/out
        3         0         0  UnsupportedOperationKind: call OpenRA.WRot static ref/out
       36         5         6  UnsupportedOperationKind: call OpenRA.WVec instance ref/out
        2         0         0  UnsupportedOperationKind: call OpenRA.WVec static ref/out
        0         0         2  UnsupportedOperationKind: call Orleans.Core.Messaging.OverloadDetectionLogic static ref/out
        0         0         1  UnsupportedOperationKind: call Orleans.Durable.Messaging.HierarchicalKey static
        1         1         0  UnsupportedOperationKind: call Orleans.Durable.Messaging.MessageId static
        2         0         0  UnsupportedOperationKind: call Orleans.Durable.Tasks.TaskId static ref/out
       24        21         0  UnsupportedOperationKind: call Orleans.IConverter interface ref/out
        6         3         0  UnsupportedOperationKind: call Orleans.IPopulator interface ref/out
        4         4         2  UnsupportedOperationKind: call Orleans.Providers.Streams.Common.SegmentBuilder static ref/out
        1         0         0  UnsupportedOperationKind: call Orleans.Runtime.GrainId static ref/out
       41        34         0  UnsupportedOperationKind: call Orleans.Runtime.GrainTypePrefix static ref/out
        6         2         0  UnsupportedOperationKind: call Orleans.Runtime.IdSpanCodec static ref/out generic
        2         0         0  UnsupportedOperationKind: call Orleans.Runtime.Messaging.MessageFrames static ref/out
        6         2         0  UnsupportedOperationKind: call Orleans.Runtime.TimeProviderValueStopwatch instance ref/out
        2         2         0  UnsupportedOperationKind: call Orleans.Serialization.Buffers.Adaptors.PooledBufferStream instance ref/out
        6         1         0  UnsupportedOperationKind: call Orleans.Serialization.Buffers.ArcBufferReader instance ref/out
        6         0         2  UnsupportedOperationKind: call Orleans.Serialization.Buffers.PooledBuffer instance ref/out generic
        3         0         0  UnsupportedOperationKind: call Orleans.Serialization.Buffers.Reader instance ref/out
        6         0         0  UnsupportedOperationKind: call Orleans.Serialization.Buffers.Reader instance ref/out generic
       49         0         0  UnsupportedOperationKind: call Orleans.Serialization.Codecs.ConsumeFieldExtension static ref/out generic
       72         0         0  UnsupportedOperationKind: call Orleans.Serialization.Codecs.FieldHeaderCodec static ref/out generic
        2         2         0  UnsupportedOperationKind: call Orleans.Serialization.Codecs.GuidCodec static ref/out generic
      107        22         0  UnsupportedOperationKind: call Orleans.Serialization.Codecs.IFieldCodec interface ref/out generic
        8         4         0  UnsupportedOperationKind: call Orleans.Serialization.Codecs.IPAddressCodec static ref/out generic
        4         0         0  UnsupportedOperationKind: call Orleans.Serialization.Codecs.Int32Codec static ref/out generic
        4         4         0  UnsupportedOperationKind: call Orleans.Serialization.Codecs.ObjectCodec static ref/out generic
      101        17         0  UnsupportedOperationKind: call Orleans.Serialization.Codecs.ReferenceCodec static ref/out generic
        3         0         0  UnsupportedOperationKind: call Orleans.Serialization.Codecs.SkipFieldCodec instance ref/out generic
        3         0         0  UnsupportedOperationKind: call Orleans.Serialization.Codecs.SkipFieldExtension static ref/out generic
       10         4         0  UnsupportedOperationKind: call Orleans.Serialization.Codecs.StringCodec static ref/out generic
        4         0         0  UnsupportedOperationKind: call Orleans.Serialization.Codecs.UInt16Codec static ref/out generic
       12         0         0  UnsupportedOperationKind: call Orleans.Serialization.Codecs.UInt32Codec static ref/out generic
        5         0         0  UnsupportedOperationKind: call Orleans.Serialization.GeneratedCodeHelpers.OrleansGeneratedCodeHelper static ref/out generic
        4         0         0  UnsupportedOperationKind: call Orleans.Serialization.Invocation.ResponseCodec virtual ref/out generic
       23        20         0  UnsupportedOperationKind: call Orleans.Serialization.Serializer instance ref/out generic
        3         3         0  UnsupportedOperationKind: call Orleans.Serialization.Serializers.IValueSerializer interface ref/out generic
       24         0         0  UnsupportedOperationKind: call Orleans.Serialization.TypeSystem.TypeCodec instance ref/out generic
        3         0         0  UnsupportedOperationKind: call Orleans.Serialization.Utilities.BitStreamFormatter static ref/out generic
        3         3         0  UnsupportedOperationKind: call Orleans.Serialization.ValueSerializer instance ref/out
        1         1         0  UnsupportedOperationKind: call PKHeX.Core.Encounter9RNG static ref/out generic
        1         1         0  UnsupportedOperationKind: call PKHeX.Core.Vivillon3DS static ref/out
        6         6         0  UnsupportedOperationKind: call Pchp.Core.Context instance
        6         6         0  UnsupportedOperationKind: call Pchp.Core.Convert static ref/out
        2         2         0  UnsupportedOperationKind: call Pchp.Core.Reflection.RoutineInfo virtual
        1         1         0  UnsupportedOperationKind: call Pchp.Core.Reflection.TObjectCreator virtual
        3         3         0  UnsupportedOperationKind: call Pchp.Library.StandardPhpOptions static ref/out
        1         1         0  UnsupportedOperationKind: call Peachpie.Library.RegularExpressions.Regex instance ref/out
        6         0         0  UnsupportedOperationKind: call Polly.Telemetry.TelemetryListener virtual ref/out generic
       36        36         0  UnsupportedOperationKind: call ProtoBuf.BclHelpers static ref/out
       12        12         0  UnsupportedOperationKind: call ProtoBuf.Extensible static ref/out
        2         2         0  UnsupportedOperationKind: call ProtoBuf.Internal.DynamicStub static ref/out
        4         4         0  UnsupportedOperationKind: call ProtoBuf.Meta.TypeModel instance ref/out
        8         8         0  UnsupportedOperationKind: call ProtoBuf.Meta.TypeModel static ref/out generic
       24        24         0  UnsupportedOperationKind: call ProtoBuf.Serializers.ISerializer interface ref/out
        8         8         0  UnsupportedOperationKind: call ProtoBuf.Serializers.MapSerializer instance ref/out
        8         8         0  UnsupportedOperationKind: call ProtoBuf.Serializers.RepeatedSerializer instance ref/out
        4         4         0  UnsupportedOperationKind: call ProtoBuf.Serializers.SubTypeState instance ref/out generic
        4         0         0  UnsupportedOperationKind: call Python.Runtime.Converter static ref/out
       14         9         0  UnsupportedOperationKind: call Python.Runtime.NewReferenceExtensions static ref/out
        0         0         3  UnsupportedOperationKind: call Python.Runtime.PyObject instance ref/out generic
        4         2         0  UnsupportedOperationKind: call Python.Runtime.Runtime static ref/out
        1         1         0  UnsupportedOperationKind: call QuantConnect.Extensions static generic
        0         0         1  UnsupportedOperationKind: call QuantConnect.Extensions static ref/out
       13        11         0  UnsupportedOperationKind: call Quartz.HttpApiContract.WireRoute instance
        6         6         0  UnsupportedOperationKind: call Quartz.IListenerManager interface
        0         0        80  UnsupportedOperationKind: call ReactiveUI.IReactiveObjectExtensions static ref/out generic
        4         2         3  UnsupportedOperationKind: call Roslyn.Utilities.InterlockedOperations static ref/out generic
       15        15         0  UnsupportedOperationKind: call Roslyn.Utilities.ThreadSafeFlagOperations static ref/out
        0         0         1  UnsupportedOperationKind: call SQLitePCL.raw static ref/out
        2         2         0  UnsupportedOperationKind: call Secp256k1Net.Secp256k1 instance ref/out
        1         1         0  UnsupportedOperationKind: call Server.Collections.PooledRefQueue instance ref/out
        2         2         0  UnsupportedOperationKind: call Server.Collections.ValueLinkListExt static ref/out generic
       41        37         0  UnsupportedOperationKind: call Server.Item virtual ref/out
        6         5         0  UnsupportedOperationKind: call Server.Items.Container virtual ref/out
        1         1         0  UnsupportedOperationKind: call Server.Json.Point3DConverter virtual ref/out
        6         2         0  UnsupportedOperationKind: call Server.Mobile virtual ref/out
       13         6         0  UnsupportedOperationKind: call Server.Movement.Movement static ref/out
       13         1         0  UnsupportedOperationKind: call Server.Network.PacketUtilities static ref/out
        2         1         0  UnsupportedOperationKind: call Server.Region virtual ref/out
        2         0         0  UnsupportedOperationKind: call Server.StringHelpers static ref/out
        3         3         0  UnsupportedOperationKind: call Server.Targeting.Target virtual ref/out
        3         2         3  UnsupportedOperationKind: call Server.Timer static ref/out
       38        35         1  UnsupportedOperationKind: call Server.Utility static generic
       10         9         0  UnsupportedOperationKind: call Server.Utility static ref/out
        3         2         0  UnsupportedOperationKind: call SharpHook.GlobalHookBase instance ref/out
       11        10         0  UnsupportedOperationKind: call SkiaSharp.SKCanvas instance ref/out
        5         5         0  UnsupportedOperationKind: call SkiaSharp.SKPaint instance ref/out
        8         7         0  UnsupportedOperationKind: call SkiaSharp.SKPath instance ref/out
        1         0         0  UnsupportedOperationKind: call System.Array instance
        0         0         2  UnsupportedOperationKind: call System.Array static generic
      261       166         5  UnsupportedOperationKind: call System.Array static ref/out generic
        2         1         0  UnsupportedOperationKind: call System.Boolean static ref/out
       12         0         0  UnsupportedOperationKind: call System.Buffers.Binary.BinaryPrimitives static
        1         1         0  UnsupportedOperationKind: call System.Buffers.Binary.BinaryPrimitives static ref/out
      227       114         1  UnsupportedOperationKind: call System.Buffers.BuffersExtensions static ref/out generic
       24         0         0  UnsupportedOperationKind: call System.Buffers.ReadOnlySequence instance ref/out
        6         6         0  UnsupportedOperationKind: call System.Buffers.SequenceReader instance ref/out
       18        18         0  UnsupportedOperationKind: call System.Buffers.SequenceReaderExtensions static ref/out
       12        12         0  UnsupportedOperationKind: call System.Buffers.Text.Utf8Formatter static ref/out
       25        13         0  UnsupportedOperationKind: call System.Buffers.Text.Utf8Parser static ref/out
       12        12         1  UnsupportedOperationKind: call System.Byte instance
        0         0         1  UnsupportedOperationKind: call System.Byte instance ref/out
        3         1         0  UnsupportedOperationKind: call System.Byte static ref/out
        4         4         0  UnsupportedOperationKind: call System.Collections.Generic.AlternateLookup instance ref/out
        2         2         0  UnsupportedOperationKind: call System.Collections.Generic.CollectionExtensions static generic
        1         0         0  UnsupportedOperationKind: call System.Collections.Generic.ICollection interface
        4         1         0  UnsupportedOperationKind: call System.Collections.Generic.IDictionary interface ref/out
        1         1         0  UnsupportedOperationKind: call System.Collections.Generic.IReadOnlyDictionary interface ref/out
       13        13         0  UnsupportedOperationKind: call System.Collections.Generic.List instance
        2         2         0  UnsupportedOperationKind: call System.Collections.Immutable.Builder instance
        1         0         4  UnsupportedOperationKind: call System.Collections.Immutable.ImmutableArray static generic
        1         0         0  UnsupportedOperationKind: call System.Collections.Immutable.ImmutableDictionary instance
       22        18         9  UnsupportedOperationKind: call System.Collections.Immutable.ImmutableInterlocked static ref/out generic
        0         0         2  UnsupportedOperationKind: call System.Collections.Immutable.ImmutableList static generic
        1         0         0  UnsupportedOperationKind: call System.Collections.Immutable.ImmutableSortedDictionary instance
        8         6         0  UnsupportedOperationKind: call System.Console static
        4         1         0  UnsupportedOperationKind: call System.Convert static ref/out
        2         2         0  UnsupportedOperationKind: call System.DataTimeExtension static ref/out
        1         1         0  UnsupportedOperationKind: call System.DateOnly static ref/out
        1         0         0  UnsupportedOperationKind: call System.DateTime instance
        1         0         0  UnsupportedOperationKind: call System.Decimal instance
        1         0         0  UnsupportedOperationKind: call System.Decimal static ref/out
       17        12         0  UnsupportedOperationKind: call System.Diagnostics.Activity instance ref/out
       80        17         0  UnsupportedOperationKind: call System.Diagnostics.Metrics.Counter instance ref/out
       34        10         0  UnsupportedOperationKind: call System.Diagnostics.Metrics.Histogram instance ref/out
        4         0         0  UnsupportedOperationKind: call System.Diagnostics.Metrics.UpDownCounter instance ref/out
        9         7         0  UnsupportedOperationKind: call System.Double static ref/out
        1         0         0  UnsupportedOperationKind: call System.Enum instance
        1         0         1  UnsupportedOperationKind: call System.Enum static ref/out generic
        2         1         0  UnsupportedOperationKind: call System.FormattableString static
        8         5         0  UnsupportedOperationKind: call System.Func virtual
        1         0         0  UnsupportedOperationKind: call System.Guid instance
        1         0         0  UnsupportedOperationKind: call System.Guid static ref/out
        1         1         0  UnsupportedOperationKind: call System.IO.Compression.BrotliDecoder instance ref/out
        1         1         0  UnsupportedOperationKind: call System.IO.Compression.BrotliEncoder instance ref/out
        2         1         0  UnsupportedOperationKind: call System.IO.Compression.IGzipBinding instance ref/out
        0         0         5  UnsupportedOperationKind: call System.IO.Directory static
        0         0         3  UnsupportedOperationKind: call System.IO.DirectoryInfo instance
       56        49         0  UnsupportedOperationKind: call System.IO.Path static
       11         7         0  UnsupportedOperationKind: call System.ISpanFormattable interface ref/out
        1         1         0  UnsupportedOperationKind: call System.Int16 static ref/out
        5         5        10  UnsupportedOperationKind: call System.Int32 instance
       36        23         1  UnsupportedOperationKind: call System.Int32 static ref/out
        6         5         6  UnsupportedOperationKind: call System.Int64 instance
        4         2         0  UnsupportedOperationKind: call System.Int64 instance ref/out
        6         5         0  UnsupportedOperationKind: call System.Int64 static ref/out
       40        34         2  UnsupportedOperationKind: call System.Linq.Enumerable static generic
        1         0         0  UnsupportedOperationKind: call System.Linq.Expressions.Expression instance
        0         0         1  UnsupportedOperationKind: call System.Linq.ImmutableArrayExtensions static generic
        3         0         1  UnsupportedOperationKind: call System.MemoryExtensions static generic
        0         0         7  UnsupportedOperationKind: call System.Net.Dns static
        2         2         0  UnsupportedOperationKind: call System.Net.IPAddress instance ref/out
        1         0         0  UnsupportedOperationKind: call System.Net.IPAddress static ref/out
        1         1         0  UnsupportedOperationKind: call System.Net.Sockets.Socket instance ref/out
       26        21         1  UnsupportedOperationKind: call System.Nullable virtual
        8         8         0  UnsupportedOperationKind: call System.Numerics.IBinaryInteger interface ref/out
        7         4         0  UnsupportedOperationKind: call System.Numerics.Vector static ref/out generic
        6         0         0  UnsupportedOperationKind: call System.ReadOnlySpan instance
        0         0        32  UnsupportedOperationKind: call System.Reflection.Assembly virtual
        8         8         0  UnsupportedOperationKind: call System.Reflection.Binder virtual ref/out
        0         0         6  UnsupportedOperationKind: call System.Reflection.MemberInfo virtual
        2         2         0  UnsupportedOperationKind: call System.Reflection.Metadata.BlobReader instance ref/out
        0         0         7  UnsupportedOperationKind: call System.Reflection.MethodBase virtual
        2         2         0  UnsupportedOperationKind: call System.Runtime.CompilerServices.RuntimeHelpers static ref/out
        6         4         0  UnsupportedOperationKind: call System.Runtime.CompilerServices.Unsafe static generic
      376       186        14  UnsupportedOperationKind: call System.Runtime.CompilerServices.Unsafe static ref/out generic
        5         0         0  UnsupportedOperationKind: call System.Runtime.InteropServices.CollectionsMarshal static generic
       43         2         1  UnsupportedOperationKind: call System.Runtime.InteropServices.CollectionsMarshal static ref/out generic
       11         0         0  UnsupportedOperationKind: call System.Runtime.InteropServices.Marshal static ref/out
       83         0         0  UnsupportedOperationKind: call System.Runtime.InteropServices.MemoryMarshal static generic
       77        28        10  UnsupportedOperationKind: call System.Runtime.InteropServices.MemoryMarshal static ref/out generic
        1         0         0  UnsupportedOperationKind: call System.Runtime.InteropServices.SafeBuffer instance ref/out
        3         3         0  UnsupportedOperationKind: call System.Runtime.InteropServices.SafeHandle instance ref/out
       32         7         6  UnsupportedOperationKind: call System.Runtime.Intrinsics.Vector128 static ref/out generic
       20         3         0  UnsupportedOperationKind: call System.Runtime.Intrinsics.Vector256 static ref/out generic
        1         0         0  UnsupportedOperationKind: call System.Runtime.Intrinsics.Vector512 static ref/out generic
        1         1         0  UnsupportedOperationKind: call System.Security.Cryptography.ECAlgorithm virtual ref/out
       18        18         0  UnsupportedOperationKind: call System.Security.Cryptography.RSA virtual ref/out
        4         1         0  UnsupportedOperationKind: call System.Single static ref/out
       68        52        32  UnsupportedOperationKind: call System.String instance
      205       189        16  UnsupportedOperationKind: call System.String static
        1         0         0  UnsupportedOperationKind: call System.String static ref/out
        1         1         0  UnsupportedOperationKind: call System.Text.Encoding instance
        1         0         0  UnsupportedOperationKind: call System.Text.Encoding virtual ref/out
        5         5         0  UnsupportedOperationKind: call System.Text.EncodingExtensions static ref/out
       79        63         0  UnsupportedOperationKind: call System.Text.Json.JsonDocument static ref/out
      250       187         0  UnsupportedOperationKind: call System.Text.Json.JsonElement instance ref/out
       14        11         0  UnsupportedOperationKind: call System.Text.Json.JsonElement static ref/out
       21        10         0  UnsupportedOperationKind: call System.Text.Json.JsonSerializer static ref/out
       97        88         0  UnsupportedOperationKind: call System.Text.Json.JsonSerializer static ref/out generic
       13         7         0  UnsupportedOperationKind: call System.Text.Json.Nodes.JsonNode static ref/out
        8         5         0  UnsupportedOperationKind: call System.Text.Json.Serialization.JsonConverter virtual ref/out
        1         0         0  UnsupportedOperationKind: call System.Text.Json.Utf8JsonReader instance ref/out
        0         0         3  UnsupportedOperationKind: call System.Text.RegularExpressions.Regex virtual
        7         7         0  UnsupportedOperationKind: call System.Text.StringBuilder instance
      658       425        30  UnsupportedOperationKind: call System.Threading.Interlocked static ref/out
      223       153         6  UnsupportedOperationKind: call System.Threading.Interlocked static ref/out generic
        6         6         9  UnsupportedOperationKind: call System.Threading.LazyInitializer static ref/out generic
       19        19         0  UnsupportedOperationKind: call System.Threading.Monitor static ref/out
       42        10         0  UnsupportedOperationKind: call System.Threading.SpinLock instance ref/out
       85        71         0  UnsupportedOperationKind: call System.Threading.Tasks.Task static
       16        14         0  UnsupportedOperationKind: call System.Threading.Tasks.Task static generic
        6         3         0  UnsupportedOperationKind: call System.Threading.Thread static ref/out
      111        50        51  UnsupportedOperationKind: call System.Threading.Volatile static ref/out
       99        57        19  UnsupportedOperationKind: call System.Threading.Volatile static ref/out generic
        2         2         0  UnsupportedOperationKind: call System.TimeSpan instance ref/out
        0         0        12  UnsupportedOperationKind: call System.Type instance
        0         0        41  UnsupportedOperationKind: call System.Type virtual
        1         1         1  UnsupportedOperationKind: call System.UInt16 instance
        1         1         0  UnsupportedOperationKind: call System.UInt16 static ref/out
        0         0         5  UnsupportedOperationKind: call System.UInt32 instance
        3         3         4  UnsupportedOperationKind: call System.UInt32 static ref/out
        1         0         0  UnsupportedOperationKind: call System.UInt64 instance
        1         1         0  UnsupportedOperationKind: call System.UInt64 instance ref/out
        1         1         0  UnsupportedOperationKind: call System.UInt64 static ref/out
        2         2         0  UnsupportedOperationKind: call Tesseract.Pix static ref/out
        1         0         0  UnsupportedOperationKind: call Throw.ValidatableExtensions static ref/out generic
       15         1         0  UnsupportedOperationKind: call Tsavorite.core.BasicContext instance ref/out
        1         0         0  UnsupportedOperationKind: call Tsavorite.core.Checkpoint static ref/out generic
        8         6         0  UnsupportedOperationKind: call Tsavorite.core.ClientSession instance ref/out generic
        3         1         0  UnsupportedOperationKind: call Tsavorite.core.DiskLogRecord static ref/out generic
       33        25         0  UnsupportedOperationKind: call Tsavorite.core.ITsavoriteContext interface ref/out
        3         1         0  UnsupportedOperationKind: call Tsavorite.core.ITsavoriteContext interface ref/out generic
        7         0         0  UnsupportedOperationKind: call Tsavorite.core.LogAccessor instance ref/out
       24         7         0  UnsupportedOperationKind: call Tsavorite.core.LogRecord instance ref/out
        9         5         0  UnsupportedOperationKind: call Tsavorite.core.LogRecord instance ref/out generic
        1         0         0  UnsupportedOperationKind: call Tsavorite.core.PinnedSpanByte instance
        2         2         0  UnsupportedOperationKind: call Tsavorite.core.SessionFunctionsBase virtual ref/out
        1         1         0  UnsupportedOperationKind: call Tsavorite.core.SessionFunctionsBase virtual ref/out generic
        1         1         0  UnsupportedOperationKind: call Tsavorite.core.TransactionalContext instance ref/out generic
        7         0         0  UnsupportedOperationKind: call Tsavorite.core.TsavoriteLog instance ref/out generic
        4         4         0  UnsupportedOperationKind: call Tsavorite.core.Utility static ref/out
        1         0         0  UnsupportedOperationKind: call Veldrid.GraphicsDevice instance ref/out generic
        1         0         0  UnsupportedOperationKind: call Veldrid.ResourceFactory instance ref/out
        1         1         0  UnsupportedOperationKind: call Veldrid.StartupUtilities.VeldridStartup static ref/out
        0         0         1  UnsupportedOperationKind: call Volo.Abp.Modularity.AbpModuleDescriptorExtensions static
        0         0         1  UnsupportedOperationKind: call Volo.Abp.Modularity.IDependedTypesProvider interface
       48        42         1  UnsupportedOperationKind: call source class instance
        6         6         0  UnsupportedOperationKind: call source class instance [iterator]
      204        38         3  UnsupportedOperationKind: call source class instance [iterator] [same-type]
       11        11         0  UnsupportedOperationKind: call source class instance [iterator] [throws] [same-type]
       40        19         0  UnsupportedOperationKind: call source class instance [non-value-domain]
       98        18         0  UnsupportedOperationKind: call source class instance [non-value-domain] [same-type]
        4         4         0  UnsupportedOperationKind: call source class instance [non-value-domain] [throws]
       11         7         0  UnsupportedOperationKind: call source class instance [non-value-domain] [throws] [same-type]
       11         8         0  UnsupportedOperationKind: call source class instance [non-value-domain] [type-initializer]
        6         6         0  UnsupportedOperationKind: call source class instance [non-value-domain] [type-initializer] [same-type]
    1,033       489        67  UnsupportedOperationKind: call source class instance [same-type]
        4         0         0  UnsupportedOperationKind: call source class instance [throws]
      101        31         0  UnsupportedOperationKind: call source class instance [throws] [same-type]
    4,611     2,782       782  UnsupportedOperationKind: call source class instance [type-initializer]
        8         8         0  UnsupportedOperationKind: call source class instance [type-initializer] [iterator]
       15        15         0  UnsupportedOperationKind: call source class instance [type-initializer] [iterator] [throws]
      176       126         1  UnsupportedOperationKind: call source class instance [type-initializer] [same-type]
      826       500        57  UnsupportedOperationKind: call source class instance [type-initializer] [throws]
       30        21         0  UnsupportedOperationKind: call source class instance [type-initializer] [throws] [same-type]
        3         3         0  UnsupportedOperationKind: call source class instance generic
        1         1         0  UnsupportedOperationKind: call source class instance generic [iterator]
        6         6         0  UnsupportedOperationKind: call source class instance generic [non-value-domain] [type-initializer] [same-type]
       34        26         0  UnsupportedOperationKind: call source class instance generic [same-type]
        4         4         0  UnsupportedOperationKind: call source class instance generic [throws] [same-type]
      596       436       115  UnsupportedOperationKind: call source class instance generic [type-initializer]
        2         2         0  UnsupportedOperationKind: call source class instance generic [type-initializer] [iterator]
       12        12         0  UnsupportedOperationKind: call source class instance generic [type-initializer] [iterator] [throws]
        1         1         0  UnsupportedOperationKind: call source class instance generic [type-initializer] [same-type]
      182       136         4  UnsupportedOperationKind: call source class instance generic [type-initializer] [throws]
      285        84         1  UnsupportedOperationKind: call source class instance ref/out
        3         0         0  UnsupportedOperationKind: call source class instance ref/out [non-value-domain]
       13         1         0  UnsupportedOperationKind: call source class instance ref/out [non-value-domain] [same-type]
        4         4         0  UnsupportedOperationKind: call source class instance ref/out [non-value-domain] [type-initializer]
      384       152        18  UnsupportedOperationKind: call source class instance ref/out [same-type]
       16         6         0  UnsupportedOperationKind: call source class instance ref/out [throws]
       68        15         9  UnsupportedOperationKind: call source class instance ref/out [throws] [same-type]
      234        67         6  UnsupportedOperationKind: call source class instance ref/out [type-initializer]
       24         6         0  UnsupportedOperationKind: call source class instance ref/out [type-initializer] [same-type]
       66        16         2  UnsupportedOperationKind: call source class instance ref/out [type-initializer] [throws]
       39        20         0  UnsupportedOperationKind: call source class instance ref/out generic
        1         0         0  UnsupportedOperationKind: call source class instance ref/out generic [non-value-domain] [same-type]
      103        41         5  UnsupportedOperationKind: call source class instance ref/out generic [same-type]
        8         8         0  UnsupportedOperationKind: call source class instance ref/out generic [throws]
       13        12         0  UnsupportedOperationKind: call source class instance ref/out generic [throws] [same-type]
       12         8        22  UnsupportedOperationKind: call source class instance ref/out generic [type-initializer]
        2         2         0  UnsupportedOperationKind: call source class instance ref/out generic [type-initializer] [same-type]
      120        44        14  UnsupportedOperationKind: call source class static
       19        19         0  UnsupportedOperationKind: call source class static [iterator] [same-type]
        1         1         0  UnsupportedOperationKind: call source class static [iterator] [throws] [same-type]
    6,510       798         2  UnsupportedOperationKind: call source class static [non-value-domain]
      155        35         3  UnsupportedOperationKind: call source class static [non-value-domain] [same-type]
        8         7         0  UnsupportedOperationKind: call source class static [non-value-domain] [throws]
        4         4         0  UnsupportedOperationKind: call source class static [non-value-domain] [throws] [same-type]
       58        15         0  UnsupportedOperationKind: call source class static [non-value-domain] [type-initializer]
        1         1         0  UnsupportedOperationKind: call source class static [non-value-domain] [type-initializer] [throws]
      110        71        30  UnsupportedOperationKind: call source class static [same-type]
        2         1         0  UnsupportedOperationKind: call source class static [throws]
        8         3         0  UnsupportedOperationKind: call source class static [throws] [same-type]
   14,137     8,422     1,518  UnsupportedOperationKind: call source class static [type-initializer]
       62        41         9  UnsupportedOperationKind: call source class static [type-initializer] [iterator]
        7         4         0  UnsupportedOperationKind: call source class static [type-initializer] [iterator] [throws]
      472       323        33  UnsupportedOperationKind: call source class static [type-initializer] [same-type]
    3,097     1,106       206  UnsupportedOperationKind: call source class static [type-initializer] [throws]
       20         9         2  UnsupportedOperationKind: call source class static [type-initializer] [throws] [same-type]
       23         9         5  UnsupportedOperationKind: call source class static generic
        6         5         0  UnsupportedOperationKind: call source class static generic [non-value-domain]
       14        14         0  UnsupportedOperationKind: call source class static generic [non-value-domain] [same-type]
        9         9         0  UnsupportedOperationKind: call source class static generic [same-type]
       10         6         0  UnsupportedOperationKind: call source class static generic [throws] [same-type]
    2,007     1,269       578  UnsupportedOperationKind: call source class static generic [type-initializer]
        6         4         2  UnsupportedOperationKind: call source class static generic [type-initializer] [iterator]
        7         7         0  UnsupportedOperationKind: call source class static generic [type-initializer] [iterator] [same-type]
       29        29         0  UnsupportedOperationKind: call source class static generic [type-initializer] [same-type]
      503       260        14  UnsupportedOperationKind: call source class static generic [type-initializer] [throws]
        6         6         0  UnsupportedOperationKind: call source class static generic [type-initializer] [throws] [same-type]
      309       152        69  UnsupportedOperationKind: call source class static ref/out
       40        32        10  UnsupportedOperationKind: call source class static ref/out [non-value-domain]
       22         1         0  UnsupportedOperationKind: call source class static ref/out [non-value-domain] [same-type]
        1         1         0  UnsupportedOperationKind: call source class static ref/out [non-value-domain] [throws]
       12         0         0  UnsupportedOperationKind: call source class static ref/out [non-value-domain] [type-initializer]
      825       385        63  UnsupportedOperationKind: call source class static ref/out [same-type]
       72         2         2  UnsupportedOperationKind: call source class static ref/out [throws]
       52         8         1  UnsupportedOperationKind: call source class static ref/out [throws] [same-type]
      961       479        47  UnsupportedOperationKind: call source class static ref/out [type-initializer]
       14         2         0  UnsupportedOperationKind: call source class static ref/out [type-initializer] [same-type]
       39        28         9  UnsupportedOperationKind: call source class static ref/out [type-initializer] [throws]
      176        57        10  UnsupportedOperationKind: call source class static ref/out generic
        1         1         0  UnsupportedOperationKind: call source class static ref/out generic [non-value-domain]
      101        61         5  UnsupportedOperationKind: call source class static ref/out generic [same-type]
       47         8         0  UnsupportedOperationKind: call source class static ref/out generic [throws] [same-type]
       23        14        40  UnsupportedOperationKind: call source class static ref/out generic [type-initializer]
        5         5         0  UnsupportedOperationKind: call source class static ref/out generic [type-initializer] [same-type]
       10        10         0  UnsupportedOperationKind: call source class static ref/out generic [type-initializer] [throws] [same-type]
      107        16         0  UnsupportedOperationKind: call source class virtual
        4         0         0  UnsupportedOperationKind: call source class virtual [non-value-domain] [same-type]
       16         2         0  UnsupportedOperationKind: call source class virtual [same-type]
       10         0         0  UnsupportedOperationKind: call source class virtual [type-initializer]
       23         7         0  UnsupportedOperationKind: call source class virtual ref/out
       40        20         0  UnsupportedOperationKind: call source class virtual ref/out [same-type]
        8         0         0  UnsupportedOperationKind: call source class virtual ref/out [throws]
        2         2         0  UnsupportedOperationKind: call source class virtual ref/out [throws] [same-type]
       33        24         0  UnsupportedOperationKind: call source class virtual ref/out [type-initializer]
      180       144         0  UnsupportedOperationKind: call source class virtual ref/out [type-initializer] [same-type]
        0         0        15  UnsupportedOperationKind: call source class virtual ref/out generic
        4         0         0  UnsupportedOperationKind: call source class virtual ref/out generic [same-type]
       30         6         0  UnsupportedOperationKind: call source class virtual ref/out generic [type-initializer] [same-type]
       31        31         0  UnsupportedOperationKind: call source delegate virtual
       30         4         0  UnsupportedOperationKind: call source delegate virtual ref/out
       11         2         0  UnsupportedOperationKind: call source delegate virtual ref/out [type-initializer]
       29        11         0  UnsupportedOperationKind: call source interface interface
        1         1         0  UnsupportedOperationKind: call source interface interface [iterator] [same-type]
        6         5         0  UnsupportedOperationKind: call source interface interface [same-type]
        2         2         0  UnsupportedOperationKind: call source interface interface generic
      488       153        20  UnsupportedOperationKind: call source interface interface ref/out
        5         1         0  UnsupportedOperationKind: call source interface interface ref/out [non-value-domain]
        6         0         0  UnsupportedOperationKind: call source interface interface ref/out [type-initializer]
      193        41         4  UnsupportedOperationKind: call source interface interface ref/out generic
    1,301       471     1,761  UnsupportedOperationKind: call source struct instance
       23         2         0  UnsupportedOperationKind: call source struct instance [non-value-domain]
       14         0         0  UnsupportedOperationKind: call source struct instance [non-value-domain] [same-type]
        8         8         0  UnsupportedOperationKind: call source struct instance [non-value-domain] [throws] [same-type]
      241        65         2  UnsupportedOperationKind: call source struct instance [same-type]
      124        20        12  UnsupportedOperationKind: call source struct instance [throws]
       15        14         0  UnsupportedOperationKind: call source struct instance [throws] [same-type]
    2,225     1,401       116  UnsupportedOperationKind: call source struct instance [type-initializer]
        5         5         0  UnsupportedOperationKind: call source struct instance [type-initializer] [iterator]
        0         0         1  UnsupportedOperationKind: call source struct instance [type-initializer] [same-type]
      106        68        19  UnsupportedOperationKind: call source struct instance [type-initializer] [throws]
        0         0         1  UnsupportedOperationKind: call source struct instance [type-initializer] [throws] [same-type]
       67         0         0  UnsupportedOperationKind: call source struct instance generic
      120         0         0  UnsupportedOperationKind: call source struct instance generic [same-type]
       29         0         0  UnsupportedOperationKind: call source struct instance generic [throws] [same-type]
      160        77         1  UnsupportedOperationKind: call source struct instance generic [type-initializer]
       11        10         2  UnsupportedOperationKind: call source struct instance generic [type-initializer] [iterator]
      141        36        12  UnsupportedOperationKind: call source struct instance ref/out
        2         0         0  UnsupportedOperationKind: call source struct instance ref/out [non-value-domain]
       75        10         0  UnsupportedOperationKind: call source struct instance ref/out [same-type]
       76        45         0  UnsupportedOperationKind: call source struct instance ref/out [throws]
      172        40         0  UnsupportedOperationKind: call source struct instance ref/out [type-initializer]
       59        46         5  UnsupportedOperationKind: call source struct instance ref/out [type-initializer] [throws]
        2         2         0  UnsupportedOperationKind: call source struct instance ref/out generic
       13        11         0  UnsupportedOperationKind: call source struct instance ref/out generic [same-type]
       12         0         0  UnsupportedOperationKind: call source struct instance ref/out generic [type-initializer]
       14         5         1  UnsupportedOperationKind: call source struct static
        3         3         0  UnsupportedOperationKind: call source struct static [iterator] [same-type]
       51        36         2  UnsupportedOperationKind: call source struct static [non-value-domain]
       36        26         0  UnsupportedOperationKind: call source struct static [non-value-domain] [same-type]
        7         3         1  UnsupportedOperationKind: call source struct static [same-type]
       87         1         0  UnsupportedOperationKind: call source struct static [throws]
      512       227        39  UnsupportedOperationKind: call source struct static [type-initializer]
       18         6         3  UnsupportedOperationKind: call source struct static [type-initializer] [throws]
        2         0         0  UnsupportedOperationKind: call source struct static generic [type-initializer]
      220       116        15  UnsupportedOperationKind: call source struct static ref/out
        3         0         0  UnsupportedOperationKind: call source struct static ref/out [non-value-domain] [same-type]
      220       147        16  UnsupportedOperationKind: call source struct static ref/out [same-type]
        6         3         0  UnsupportedOperationKind: call source struct static ref/out [throws]
      123         3       119  UnsupportedOperationKind: call source struct static ref/out [throws] [same-type]
       60        31         9  UnsupportedOperationKind: call source struct static ref/out [type-initializer]
       16        11         0  UnsupportedOperationKind: call source struct static ref/out [type-initializer] [throws]
       17         5         0  UnsupportedOperationKind: call source struct static ref/out generic [same-type]
        1         1         0  UnsupportedOperationKind: call source struct static ref/out generic [type-initializer]
        1         0         9  UnsupportedOperationKind: conversion to System_Int32
        7         6         0  UnsupportedOperationKind: conversion to System_String
        1         1         1  UnsupportedOperationKind: conversion to array
        8         0        13  UnsupportedOperationKind: conversion to class
        2         0         0  UnsupportedOperationKind: conversion to dynamic
        1         0         7  UnsupportedOperationKind: conversion to interface
        3         3         1  UnsupportedOperationKind: downcast to System_String
        7         6         9  UnsupportedOperationKind: downcast to class
        1         0         0  UnsupportedOperationKind: field Microsoft.Cci.MetadataWriter static
        0         0         8  UnsupportedOperationKind: field OpenRA.DescAttribute
        0         0         1  UnsupportedOperationKind: field OpenRA.IncludeChromeLogicArgsFluentReferencesAttribute
       18        18         8  UnsupportedOperationKind: field System.ValueTuple
       76        32        34  UnsupportedOperationKind: field source class
    6,202     4,235     1,219  UnsupportedOperationKind: field source class static
        3         3         0  UnsupportedOperationKind: field source interface static
       74         0        11  UnsupportedOperationKind: field source struct
      222        89       331  UnsupportedOperationKind: field source struct static
        3         1         0  UnsupportedOperationKind: new DSharpPlus.Entities.DiscordPermissions
       62        11         0  UnsupportedOperationKind: new Garnet.common.RespMemoryWriter
        1         1         0  UnsupportedOperationKind: new OpenRA.Graphics.Sprite
        1         0         0  UnsupportedOperationKind: new OpenRA.Mods.Common.Activities.MoveAdjacentTo
        9         9         0  UnsupportedOperationKind: new OpenRA.Order
        1         0         0  UnsupportedOperationKind: new Python.Runtime.PyObject
        0         0         2  UnsupportedOperationKind: new System.Byte
        1         1        10  UnsupportedOperationKind: new System.Diagnostics.Metrics.Measurement
       10         6         3  UnsupportedOperationKind: new System.Nullable
       81        38         7  UnsupportedOperationKind: new System.ReadOnlySpan
      143        34        13  UnsupportedOperationKind: new System.Span
       35         5         0  UnsupportedOperationKind: new System.String
        4         4         0  UnsupportedOperationKind: new System.Text.Json.Nodes.JsonArray
        0         0         1  UnsupportedOperationKind: new System.Text.RegularExpressions.RegexOptions
        3         2         1  UnsupportedOperationKind: new System.Threading.Mutex
    3,815     2,748       472  UnsupportedOperationKind: new source class
        7         7         0  UnsupportedOperationKind: new source struct
       24        20         0  UnsupportedOperationKind: new source struct ActiveMqEndpointAddress
       12        12         0  UnsupportedOperationKind: new source struct ActiveMqHostAddress
       24        20         0  UnsupportedOperationKind: new source struct AmazonSqsEndpointAddress
        4         4         0  UnsupportedOperationKind: new source struct AmazonSqsHostAddress
       24        17         2  UnsupportedOperationKind: new source struct Arr [generic]
        3         0         0  UnsupportedOperationKind: new source struct AsinKernel
        2         1         0  UnsupportedOperationKind: new source struct AudioBufferLease [mutable]
        6         0         0  UnsupportedOperationKind: new source struct AuthorRole
        1         1         0  UnsupportedOperationKind: new source struct BorderedRegionRenderable
        2         2         0  UnsupportedOperationKind: new source struct BoundedOutput
       15        15         0  UnsupportedOperationKind: new source struct BufferSlice
        1         1         0  UnsupportedOperationKind: new source struct BufferSliceReaderInput [mutable]
        4         2         1  UnsupportedOperationKind: new source struct CVec
       10         0         0  UnsupportedOperationKind: new source struct CodeBuilder [mutable]
        2         0         0  UnsupportedOperationKind: new source struct CollectedActivation
        2         0         0  UnsupportedOperationKind: new source struct CollectionItemResult
        6         6         0  UnsupportedOperationKind: new source struct Color
       18         6         0  UnsupportedOperationKind: new source struct Color [mutable]
        1         0         0  UnsupportedOperationKind: new source struct ComfyBackendData [mutable]
        3         3         0  UnsupportedOperationKind: new source struct Compositions [mutable] [generic]
        1         0         0  UnsupportedOperationKind: new source struct ConditionallyHoistedKey [mutable]
        1         0         0  UnsupportedOperationKind: new source struct Cost [mutable]
        2         0         0  UnsupportedOperationKind: new source struct CustomProcedureInput [mutable]
        4         0         0  UnsupportedOperationKind: new source struct DeleteAsyncResult [mutable] [generic]
        1         1         0  UnsupportedOperationKind: new source struct DescendingValueListEnumerator [mutable] [generic]
        0         0         4  UnsupportedOperationKind: new source struct DiscordColor
        1         1         2  UnsupportedOperationKind: new source struct DiscordPermissions [mutable]
        1         0         0  UnsupportedOperationKind: new source struct DiskLogRecord [mutable]
        1         1         0  UnsupportedOperationKind: new source struct Enumerator [mutable]
        1         1         0  UnsupportedOperationKind: new source struct Enumerator [mutable] [generic]
        7         2         3  UnsupportedOperationKind: new source struct EquatableArray [generic]
        1         1         0  UnsupportedOperationKind: new source struct ExclusiveRangeIndexLock
       10        10         0  UnsupportedOperationKind: new source struct ExecutionContextSuppressor [mutable]
        0         0         1  UnsupportedOperationKind: new source struct FastEnumerator [mutable]
        2         0         0  UnsupportedOperationKind: new source struct FileDiscoveryResult
        3         0         0  UnsupportedOperationKind: new source struct Fraction
        0         0         4  UnsupportedOperationKind: new source struct FutureLocation
        3         3         0  UnsupportedOperationKind: new source struct GeminiFinishReason
        3         3         0  UnsupportedOperationKind: new source struct GeminiSafetyCategory
        3         3         0  UnsupportedOperationKind: new source struct GeminiSafetyProbability
        3         3         0  UnsupportedOperationKind: new source struct GeminiSafetyThreshold
        0         0         1  UnsupportedOperationKind: new source struct GridLength [mutable]
        3         0         3  UnsupportedOperationKind: new source struct ImDrawDataPtr [mutable]
       18         0         0  UnsupportedOperationKind: new source struct ImDrawListPtr [mutable]
        0         0         3  UnsupportedOperationKind: new source struct ImDrawVertPtr [mutable]
        3         0         0  UnsupportedOperationKind: new source struct ImFontAtlasCustomRectPtr [mutable]
        0         0         6  UnsupportedOperationKind: new source struct ImFontAtlasPtr [mutable]
        0         0         3  UnsupportedOperationKind: new source struct ImFontConfigPtr [mutable]
        6         0         3  UnsupportedOperationKind: new source struct ImFontGlyphPtr [mutable]
       60         0         9  UnsupportedOperationKind: new source struct ImFontPtr [mutable]
        3         0         0  UnsupportedOperationKind: new source struct ImGuiIOPtr [mutable]
       12         0         0  UnsupportedOperationKind: new source struct ImGuiMultiSelectIOPtr [mutable]
       13         0         0  UnsupportedOperationKind: new source struct ImGuiPayloadPtr [mutable]
        3         0         0  UnsupportedOperationKind: new source struct ImGuiPlatformIOPtr [mutable]
        3         0         0  UnsupportedOperationKind: new source struct ImGuiStoragePtr [mutable]
        3         0         0  UnsupportedOperationKind: new source struct ImGuiStylePtr [mutable]
        0         0         3  UnsupportedOperationKind: new source struct ImGuiTableColumnSortSpecsPtr [mutable]
        3         0         0  UnsupportedOperationKind: new source struct ImGuiTableSortSpecsPtr [mutable]
       12         0         3  UnsupportedOperationKind: new source struct ImGuiViewportPtr [mutable]
        2         0         0  UnsupportedOperationKind: new source struct ImPlotInputMapPtr [mutable]
        2         0         0  UnsupportedOperationKind: new source struct ImPlotStylePtr [mutable]
        4         4         0  UnsupportedOperationKind: new source struct InMemoryEndpointAddress
        4         4         0  UnsupportedOperationKind: new source struct InMemoryHostAddress
        2         0         0  UnsupportedOperationKind: new source struct InPlaceAsinConsumer
       90        45         0  UnsupportedOperationKind: new source struct IndexRange
       14         9         2  UnsupportedOperationKind: new source struct IntStringKey
       32        32         8  UnsupportedOperationKind: new source struct JEnumerable [generic]
        1         0         0  UnsupportedOperationKind: new source struct JsonCommandReader [mutable]
        1         1         0  UnsupportedOperationKind: new source struct LatencyMetricsEntry [mutable]
        1         1         0  UnsupportedOperationKind: new source struct LatencyMetricsEntrySession [mutable]
        1         1         0  UnsupportedOperationKind: new source struct Length
        4         0         0  UnsupportedOperationKind: new source struct LiteralToken [mutable]
        1         0         0  UnsupportedOperationKind: new source struct LogRecord [mutable]
       10         0         2  UnsupportedOperationKind: new source struct LongSet [mutable]
       22        21         0  UnsupportedOperationKind: new source struct Lst [generic]
       28        26         0  UnsupportedOperationKind: new source struct Map [generic]
        2         0         0  UnsupportedOperationKind: new source struct Measure [mutable]
        0         0         6  UnsupportedOperationKind: new source struct MemoryEnumerator [mutable]
        2         2         0  UnsupportedOperationKind: new source struct MemoryStreamBufferWriter
       20         0         0  UnsupportedOperationKind: new source struct MessagePackReader [mutable]
        1         0         0  UnsupportedOperationKind: new source struct NetStateGumps
       18         6         0  UnsupportedOperationKind: new source struct NewId
        0         0        15  UnsupportedOperationKind: new source struct NullTerminatedString [mutable]
       63         1         0  UnsupportedOperationKind: new source struct ObjectInput [mutable]
        3         2         0  UnsupportedOperationKind: new source struct OperationState [mutable] [generic]
        4         4         0  UnsupportedOperationKind: new source struct ParameterChangedContext
        5         5         0  UnsupportedOperationKind: new source struct Patch [generic]
        1         1         0  UnsupportedOperationKind: new source struct PeIndexResult
       12         4         0  UnsupportedOperationKind: new source struct PendingContext [mutable] [generic]
        2         0         0  UnsupportedOperationKind: new source struct PhpValue
        2         0         0  UnsupportedOperationKind: new source struct Pointer [mutable]
        4         4         0  UnsupportedOperationKind: new source struct RabbitMqEndpointAddress
        4         4         0  UnsupportedOperationKind: new source struct RabbitMqHostAddress
        0         0        69  UnsupportedOperationKind: new source struct RangeAccessor [mutable] [generic]
        1         0         0  UnsupportedOperationKind: new source struct RationalTime
        4         0         0  UnsupportedOperationKind: new source struct ReadAsyncResult [mutable] [generic]
        2         1         0  UnsupportedOperationKind: new source struct ReadLockScope [mutable]
       12        12         0  UnsupportedOperationKind: new source struct Reader [mutable] [generic]
        2         0         0  UnsupportedOperationKind: new source struct RecursionCheckToken [mutable]
        2         0         0  UnsupportedOperationKind: new source struct ReservationInfo
        4         0         0  UnsupportedOperationKind: new source struct RmwAsyncResult [mutable] [generic]
        0         0         2  UnsupportedOperationKind: new source struct RoleMention
        6         0         0  UnsupportedOperationKind: new source struct ScaledTicks
        1         1         0  UnsupportedOperationKind: new source struct SectionData
        3         3         0  UnsupportedOperationKind: new source struct Seed
       49        44         4  UnsupportedOperationKind: new source struct Seq [generic]
       16        12         0  UnsupportedOperationKind: new source struct ServiceBusEndpointAddress
        2         2         0  UnsupportedOperationKind: new source struct SessionParseState [mutable]
        6         6         0  UnsupportedOperationKind: new source struct SpanEnumerator [mutable]
        4         4         0  UnsupportedOperationKind: new source struct SqlEndpointAddress
        4         4         0  UnsupportedOperationKind: new source struct SqlHostAddress
        1         0         0  UnsupportedOperationKind: new source struct State
        2         0         0  UnsupportedOperationKind: new source struct StateEntity
        3         3         0  UnsupportedOperationKind: new source struct StaticTileEnumerable
        2         0         0  UnsupportedOperationKind: new source struct StatusKey [generic]
        1         1         0  UnsupportedOperationKind: new source struct StringCultureIgnoreCaseM
        1         1         0  UnsupportedOperationKind: new source struct StringCultureM
       59         4         0  UnsupportedOperationKind: new source struct StringInput [mutable]
        1         1         0  UnsupportedOperationKind: new source struct StringInvariantIgnoreCaseM
        1         1         0  UnsupportedOperationKind: new source struct StringInvariantM
        1         1         0  UnsupportedOperationKind: new source struct StringM
        1         1         0  UnsupportedOperationKind: new source struct StringOrdinalIgnoreCaseM
        1         1         0  UnsupportedOperationKind: new source struct StringOrdinalM
      300        40        10  UnsupportedOperationKind: new source struct StringSlice [mutable]
       12         9         0  UnsupportedOperationKind: new source struct Style
        6         3         0  UnsupportedOperationKind: new source struct TechnicalRatingValue
        9         9         0  UnsupportedOperationKind: new source struct Temperature
        1         0         0  UnsupportedOperationKind: new source struct TileInfo
        6         2         0  UnsupportedOperationKind: new source struct TrackingHashMap [generic]
        4         0         0  UnsupportedOperationKind: new source struct TransactionDiagnosticIdentity
        1         1         0  UnsupportedOperationKind: new source struct Transform
        0         0         1  UnsupportedOperationKind: new source struct TypeInfo
        8         8         0  UnsupportedOperationKind: new source struct TypeMapEntry
       13         7         2  UnsupportedOperationKind: new source struct TypeRef
        6         6         0  UnsupportedOperationKind: new source struct TypeRewriter [mutable] [generic]
        0         0    14,496  UnsupportedOperationKind: new source struct UnicodeSequence [mutable]
        4         0         0  UnsupportedOperationKind: new source struct UpsertAsyncResult [mutable] [generic]
        8         0         0  UnsupportedOperationKind: new source struct UpsertInfo [mutable]
        0         0         2  UnsupportedOperationKind: new source struct UserMention
        1         1         0  UnsupportedOperationKind: new source struct ValueEnumerator [mutable] [generic]
        1         1         0  UnsupportedOperationKind: new source struct ValueListEnumerator [mutable] [generic]
        1         0         0  UnsupportedOperationKind: new source struct ValueStringBuilder [mutable]
       21        17         0  UnsupportedOperationKind: new source struct ValueTuple [mutable] [generic]
        1         0         0  UnsupportedOperationKind: new source struct Values [mutable]
        1         0         0  UnsupportedOperationKind: new source struct VectorOutput [mutable]
        4         1         0  UnsupportedOperationKind: new source struct VectorSetLock
        2         1         1  UnsupportedOperationKind: new source struct WAngle
        1         0         0  UnsupportedOperationKind: new source struct WRot
        3         0         0  UnsupportedOperationKind: new source struct WhiteSpaceSegmentEnumerator [mutable]
        2         0         0  UnsupportedOperationKind: new source struct WorldLocation [mutable]
        1         0         0  UnsupportedOperationKind: new source struct WriteLockScope [mutable]
       12         6         0  UnsupportedOperationKind: new source struct XMatrix [mutable]
        0         0         3  UnsupportedOperationKind: new source struct ZooKeeperPath
        1         1         0  UnsupportedOperationKind: property Acornima.Ast.Program
        0         0         1  UnsupportedOperationKind: property Amazon.Auth.AccessControlPolicy.Condition
        0         0         1  UnsupportedOperationKind: property BTCPayServer.Data.PendingTransaction
        0         0         5  UnsupportedOperationKind: property BenchmarkDotNet.Attributes.BenchmarkCategoryAttribute
        1         0         0  UnsupportedOperationKind: property FASTER.core.CompletedOutput
        3         2         0  UnsupportedOperationKind: property FASTER.core.CompletedOutputIterator
        1         0         0  UnsupportedOperationKind: property Iced.Intel.Enumerator
        1         0         0  UnsupportedOperationKind: property Iced.Intel.InstructionList
        2         0         0  UnsupportedOperationKind: property ImGuiNET.ImDrawCmdPtr
        3         0         0  UnsupportedOperationKind: property ImGuiNET.ImDrawDataPtr
        5         2         0  UnsupportedOperationKind: property ImGuiNET.ImGuiIOPtr
        3         0         0  UnsupportedOperationKind: property ImGuiNET.ImVector
        0         0         7  UnsupportedOperationKind: property MassTransit.Fault
        5         0         5  UnsupportedOperationKind: property Medallion.Threading.Internal.RefBox
        0         0         5  UnsupportedOperationKind: property MediaBrowser.Controller.Entities.BaseItem
        0         0         2  UnsupportedOperationKind: property MediaBrowser.Controller.Entities.CollectionFolder
        0         0         1  UnsupportedOperationKind: property MediaBrowser.Controller.Entities.Folder
        0         0         3  UnsupportedOperationKind: property MediaBrowser.Model.Entities.VirtualFolderInfo
       26        25         0  UnsupportedOperationKind: property MediatR.Unit static
        1         1         0  UnsupportedOperationKind: property Microsoft.AspNetCore.Routing.Matching.CandidateSet
        3         3         0  UnsupportedOperationKind: property OpenAI.Chat.ChatCompletionOptions
       49        37         0  UnsupportedOperationKind: property OpenRA.Order
        2         0         0  UnsupportedOperationKind: property OpenTelemetry.Metrics.Enumerator
       15         0         0  UnsupportedOperationKind: property Orleans.Serialization.Buffers.Adaptors.BufferWriterBox
       50        40         1  UnsupportedOperationKind: property Pchp.Core.FastEnumerator
        1         1         0  UnsupportedOperationKind: property QuantConnect.Data.Slice
        7         0         0  UnsupportedOperationKind: property Refit.ValueStringBuilder
        2         2         0  UnsupportedOperationKind: property Server.Mobile
        1         0         0  UnsupportedOperationKind: property SnapX.Core.Job.OcrTextLine
      167         6        18  UnsupportedOperationKind: property System.Array
        1         0         0  UnsupportedOperationKind: property System.Buffers.MemoryHandle
       33        26         0  UnsupportedOperationKind: property System.Collections.Frozen.FrozenDictionary
        0         0         3  UnsupportedOperationKind: property System.Collections.Generic.Dictionary
        0         0        18  UnsupportedOperationKind: property System.Collections.Generic.IReadOnlyDictionary
        7         7         5  UnsupportedOperationKind: property System.Collections.Generic.KeyValuePair
        1         0         0  UnsupportedOperationKind: property System.Collections.Generic.List
        1         0         0  UnsupportedOperationKind: property System.Collections.Immutable.ImmutableDictionary
        1         0         0  UnsupportedOperationKind: property System.Collections.Immutable.ImmutableSortedDictionary
      504       410        21  UnsupportedOperationKind: property System.Enumerator
        0         0         4  UnsupportedOperationKind: property System.Numerics.INumberBase static
       82        34         5  UnsupportedOperationKind: property System.ReadOnlySpan
        1         0         0  UnsupportedOperationKind: property System.Reflection.Metadata.BlobReader
        1         1         0  UnsupportedOperationKind: property System.Reflection.Metadata.MetadataReader
        1         1         2  UnsupportedOperationKind: property System.Reflection.PortableExecutable.PEMemoryBlock
       50         8         0  UnsupportedOperationKind: property System.Span
        0         0         2  UnsupportedOperationKind: property System.Threading.Tasks.Task
       21        18         0  UnsupportedOperationKind: property System.Xml.XmlAttribute
        2         0         0  UnsupportedOperationKind: property Tsavorite.core.CompletedOutput
        9         5         1  UnsupportedOperationKind: property Tsavorite.core.CompletedOutputIterator
        0         0         7  UnsupportedOperationKind: property Volo.Abp.DependencyInjection.ReplaceDbContextAttribute
        0         0         2  UnsupportedOperationKind: property Volo.Abp.Modularity.IAbpModuleDescriptor
    1,236       676       455  UnsupportedOperationKind: property source class
    3,425     2,296       579  UnsupportedOperationKind: property source class static
        2         2        15  UnsupportedOperationKind: property source interface
    4,862     2,583     2,017  UnsupportedOperationKind: property source struct
      302       221        26  UnsupportedOperationKind: property source struct static
        0         0         5  UnsupportedOperationKind: type pattern on System_Object [constant,property,recursive,to-array]
        1         1         0  UnsupportedOperationKind: type pattern on System_Object [declaration,recursive,to-value-type]
        1         0         0  UnsupportedOperationKind: type pattern on class [and,constant,declaration,property,recursive,relational,to-value-type]
       12        12         0  UnsupportedOperationKind: type pattern on class [and,declaration,not,null,property,recursive]
        1         1         0  UnsupportedOperationKind: type pattern on class [and,declaration,not,property,recursive,type]
        2         2         0  UnsupportedOperationKind: type pattern on class [constant,declaration,list,property,recursive,slice,to-value-type]
        4         4         0  UnsupportedOperationKind: type pattern on class [constant,declaration,list,property,recursive]
        1         0         0  UnsupportedOperationKind: type pattern on class [constant,discard,list,property,recursive,slice]
        2         2         0  UnsupportedOperationKind: type pattern on class [constant,list,property,recursive,slice]
        1         1         0  UnsupportedOperationKind: type pattern on class [constant,not,null,or,property,recursive]
        3         2         2  UnsupportedOperationKind: type pattern on class [constant,not,null,property,recursive]
       12        12         6  UnsupportedOperationKind: type pattern on class [constant,null,property,recursive]
        3         3         0  UnsupportedOperationKind: type pattern on class [constant,or,property,recursive]
        5         0         0  UnsupportedOperationKind: type pattern on class [constant,property,recursive,relational]
        2         0         0  UnsupportedOperationKind: type pattern on class [constant,property,recursive,to-value-type]
       15        11         0  UnsupportedOperationKind: type pattern on class [constant,property,recursive]
        1         0         0  UnsupportedOperationKind: type pattern on class [declaration,discard,list,property,recursive]
        1         0         0  UnsupportedOperationKind: type pattern on class [declaration,list,or,property,recursive,type]
        7         3         0  UnsupportedOperationKind: type pattern on class [declaration,list,property,recursive]
        1         1         0  UnsupportedOperationKind: type pattern on class [declaration,property,recursive,to-value-type]
        0         0         3  UnsupportedOperationKind: type pattern on class [discard,list,property,recursive]
       13         9         0  UnsupportedOperationKind: type pattern on class [not,null,property,recursive]
        2         2         0  UnsupportedOperationKind: type pattern on class [not,or,property,recursive,type]
        7         4         0  UnsupportedOperationKind: type pattern on class [null,property,recursive]
        2         1         0  UnsupportedOperationKind: type pattern on class [or,property,recursive,type]
        9         5         2  UnsupportedOperationKind: type pattern on class [property,recursive,relational]
        1         0         0  UnsupportedOperationKind: type pattern on class [property,recursive,to-string,to-value-type]
        8         6         0  UnsupportedOperationKind: type pattern on class [property,recursive,to-value-type]
        1         1         0  UnsupportedOperationKind: type pattern on dynamic [constant,property,recursive,to-value-type]
        3         3         0  UnsupportedOperationKind: type pattern on dynamic [declaration]
        2         2         0  UnsupportedOperationKind: type pattern on interface [and,constant,or,property,recursive,relational]
        2         0         0  UnsupportedOperationKind: type pattern on interface [and,property,recursive,relational]
        2         2         0  UnsupportedOperationKind: type pattern on interface [constant,declaration,list,property,recursive,to-string,to-value-type]
       21        19         0  UnsupportedOperationKind: type pattern on interface [constant,declaration,list,property,recursive]
        2         0         0  UnsupportedOperationKind: type pattern on interface [constant,discard,list,not,null,property,recursive,to-value-type,type]
        2         0         0  UnsupportedOperationKind: type pattern on interface [constant,list,property,recursive,slice]
        6         6         0  UnsupportedOperationKind: type pattern on interface [constant,list,property,recursive]
        1         0         0  UnsupportedOperationKind: type pattern on interface [constant,not,null,property,recursive]
        2         2         0  UnsupportedOperationKind: type pattern on interface [constant,not,property,recursive,to-string,to-value-type,type]
        2         2         0  UnsupportedOperationKind: type pattern on interface [constant,null,or,property,recursive,to-string,to-value-type]
        6         6         0  UnsupportedOperationKind: type pattern on interface [constant,or,property,recursive,to-value-type]
        1         1         0  UnsupportedOperationKind: type pattern on interface [constant,property,recursive,to-array]
        3         3         0  UnsupportedOperationKind: type pattern on interface [constant,property,recursive,to-value-type]
        1         0         0  UnsupportedOperationKind: type pattern on interface [declaration,list,property,recursive,slice]
        6         4         0  UnsupportedOperationKind: type pattern on interface [declaration,list,property,recursive]
        2         2         0  UnsupportedOperationKind: type pattern on interface [list,property,recursive]
        1         1         0  UnsupportedOperationKind: type pattern on interface [not,null,property,recursive]
       12        12         0  UnsupportedOperationKind: type pattern on type parameter [constant,property,recursive]
        1         1         0  UnsupportedOperationKind: type pattern on type parameter [declaration,property,recursive]
        3         0         0  UnsupportedOperationKind: type test class
        1         1         0  UnsupportedOperationKind: type test nullable
        2         2         0  UnsupportedOperationKind: type test struct
```

### `UnsupportedStatement`

```text
  Methods      Sole     Other  Reason
        1         0         0  UnsupportedStatement: LocalReference of class
```

### `UnsupportedType`

```text
  Methods      Sole     Other  Reason
       17        10        13  UnsupportedType
        0         0         1  UnsupportedType: AddressOf of function pointer
       95         0         5  UnsupportedType: AddressOf of pointer
        5         0         0  UnsupportedType: ArrayCreation of array [initializer,array elements]
       47         0         6  UnsupportedType: ArrayCreation of array [sized,array elements]
        1         1         0  UnsupportedType: ArrayElementReference of System_String
       24        10        10  UnsupportedType: ArrayElementReference of array
        1         1         0  UnsupportedType: ArrayElementReference of type parameter
        1         0         0  UnsupportedType: Await of array
       18        17         0  UnsupportedType: Await of struct
        1         0         0  UnsupportedType: Await of type parameter
        2         0         0  UnsupportedType: BracketedArgumentList
        1         0         0  UnsupportedType: CollectionExpression of array [elements]
        2         0         0  UnsupportedType: CompoundAssignment of dynamic to local
        1         0         0  UnsupportedType: CompoundAssignment of pointer to None
        2         0         0  UnsupportedType: CompoundAssignment of pointer to field of another object
       13         1         0  UnsupportedType: CompoundAssignment of pointer to field of this
        2         0         0  UnsupportedType: CompoundAssignment of pointer to field of this struct
       45         0         0  UnsupportedType: CompoundAssignment of pointer to local
        0         0         1  UnsupportedType: CompoundAssignment of pointer to property source interface virtual explicit
        2         2         0  UnsupportedType: Conditional of System_Int32
        1         0         0  UnsupportedType: Conditional of System_String
        2         2         0  UnsupportedType: Conditional of array
        4         4         1  UnsupportedType: Conditional of struct
        1         1         0  UnsupportedType: Conditional of type parameter
        3         2         0  UnsupportedType: ConditionalAccess of nullable
        2         0         0  UnsupportedType: Decrement of pointer to local
       10         0         0  UnsupportedType: DefaultValue of pointer
        1         0         0  UnsupportedType: DynamicIndexerAccess of dynamic
       19         0         0  UnsupportedType: DynamicInvocation of dynamic
       10         0         0  UnsupportedType: DynamicMemberReference of dynamic
        1         0         0  UnsupportedType: Increment of pointer to None
        2         0         0  UnsupportedType: Increment of pointer to field of this
        7         0         0  UnsupportedType: Increment of pointer to local
        2         2         5  UnsupportedType: InstanceReference of class
       88         1         1  UnsupportedType: InterpolatedString of System_String
        1         0         0  UnsupportedType: Invalid of class
        1         0         0  UnsupportedType: IsPattern of System_Boolean on System_Object [and,not,null,type]
       15         2         0  UnsupportedType: Literal
        3         0         0  UnsupportedType: Literal of System_Double
       29        18        15  UnsupportedType: Literal of System_Int32
       33        15        13  UnsupportedType: Literal of System_String
        3         0         0  UnsupportedType: LocalReference of System_Double
       15         2         0  UnsupportedType: LocalReference of System_Int32
        0         0         2  UnsupportedType: LocalReference of System_IntPtr
        4         1         0  UnsupportedType: LocalReference of System_String
      146         5         6  UnsupportedType: LocalReference of array
       53        19         1  UnsupportedType: LocalReference of class
       25         0         0  UnsupportedType: LocalReference of dynamic
        1         0         1  UnsupportedType: LocalReference of function pointer
        3         2         0  UnsupportedType: LocalReference of nullable
    3,645         0        14  UnsupportedType: LocalReference of pointer
       33         3         0  UnsupportedType: LocalReference of struct
       15         3         0  UnsupportedType: LocalReference of type parameter
    6,213        16        25  UnsupportedType: None of pointer
        3         3         1  UnsupportedType: ParameterReference of System_Boolean
        4         1         1  UnsupportedType: ParameterReference of System_Double
       11         8         1  UnsupportedType: ParameterReference of System_Int32
        2         1         1  UnsupportedType: ParameterReference of System_Int64
       12         8         1  UnsupportedType: ParameterReference of System_String
        1         1         0  UnsupportedType: ParameterReference of System_UInt32
       17        13         1  UnsupportedType: ParameterReference of class
        1         1         0  UnsupportedType: ParameterReference of nullable
       45        30        17  UnsupportedType: ParameterReference of struct
       54        54         1  UnsupportedType: ParameterReference of type parameter
        6         0         0  UnsupportedType: SimpleAssignment of System_Boolean to field of this struct
        1         1         0  UnsupportedType: SimpleAssignment of System_Boolean to local
        4         0         0  UnsupportedType: SimpleAssignment of System_Boolean to property source struct auto
        6         0        19  UnsupportedType: SimpleAssignment of System_Boolean to property source struct auto init
        2         0         0  UnsupportedType: SimpleAssignment of System_Boolean to property source struct explicit init
        0         0         1  UnsupportedType: SimpleAssignment of System_Double to field of this struct
        4         0         0  UnsupportedType: SimpleAssignment of System_Double to property source struct auto init
        4         0         0  UnsupportedType: SimpleAssignment of System_Int32 to field of this struct
        1         0         0  UnsupportedType: SimpleAssignment of System_Int32 to local
        1         0         0  UnsupportedType: SimpleAssignment of System_Int32 to property source struct auto
        1         0         0  UnsupportedType: SimpleAssignment of System_Int32 to property source struct explicit
       18         0         0  UnsupportedType: SimpleAssignment of System_Int64 to field of this struct
       20         0         0  UnsupportedType: SimpleAssignment of System_Int64 to property source struct auto
        1         0         0  UnsupportedType: SimpleAssignment of System_IntPtr to field of this struct
        4         0         0  UnsupportedType: SimpleAssignment of System_String to field of this struct
      205         0         0  UnsupportedType: SimpleAssignment of System_String to property source struct auto init
        5         0         0  UnsupportedType: SimpleAssignment of System_UInt16 to property source struct explicit
        3         0         0  UnsupportedType: SimpleAssignment of System_UInt32 to field of this struct
        3         0         9  UnsupportedType: SimpleAssignment of array to array element
       55         9        53  UnsupportedType: SimpleAssignment of array to field of this
        3         0         0  UnsupportedType: SimpleAssignment of array to field of this struct
        2         0         0  UnsupportedType: SimpleAssignment of array to local
        6         0         5  UnsupportedType: SimpleAssignment of array to property source auto
        0         0        16  UnsupportedType: SimpleAssignment of array to property source explicit
       10         0         5  UnsupportedType: SimpleAssignment of array to property source struct auto init
        0         0         1  UnsupportedType: SimpleAssignment of array to static field
        4         0         0  UnsupportedType: SimpleAssignment of class to field of this struct
        4         0         0  UnsupportedType: SimpleAssignment of class to property source struct auto init
        5         3         0  UnsupportedType: SimpleAssignment of dynamic to DynamicIndexerAccess
      103        75         3  UnsupportedType: SimpleAssignment of dynamic to DynamicMemberReference
        2         1         0  UnsupportedType: SimpleAssignment of dynamic to field of this
        1         1         0  UnsupportedType: SimpleAssignment of dynamic to indexer
        2         0         0  UnsupportedType: SimpleAssignment of dynamic to local
        2         2         0  UnsupportedType: SimpleAssignment of dynamic to property source auto
       14         0         0  UnsupportedType: SimpleAssignment of enum to property source struct auto init
        1         1         0  UnsupportedType: SimpleAssignment of function pointer to static property
        1         0         0  UnsupportedType: SimpleAssignment of interface to property source struct auto init
        4         0         2  UnsupportedType: SimpleAssignment of nullable to property source struct auto init
      234         0         0  UnsupportedType: SimpleAssignment of pointer to None
        2         0         0  UnsupportedType: SimpleAssignment of pointer to array element
       21         0        94  UnsupportedType: SimpleAssignment of pointer to field of a struct value
       10         2         0  UnsupportedType: SimpleAssignment of pointer to field of another object
       40        12         3  UnsupportedType: SimpleAssignment of pointer to field of this
       19         2         0  UnsupportedType: SimpleAssignment of pointer to field of this struct
    5,172         0         0  UnsupportedType: SimpleAssignment of pointer to local
        3         0         0  UnsupportedType: SimpleAssignment of pointer to property source auto
        1         0         0  UnsupportedType: SimpleAssignment of pointer to property source interface virtual explicit
        1         0         0  UnsupportedType: SimpleAssignment of pointer to property source struct auto
        3         0         0  UnsupportedType: SimpleAssignment of pointer to static field
        1         0         0  UnsupportedType: SimpleAssignment of struct to field of this struct
        4         0         0  UnsupportedType: SimpleAssignment of struct to property source struct auto
       16         0         0  UnsupportedType: SimpleAssignment of struct to property source struct auto init
        1         0         0  UnsupportedType: SimpleAssignment of type parameter to property source struct auto init
        3         3         0  UnsupportedType: SwitchExpression of struct
      227       175        13  UnsupportedType: Tuple of struct
        0         0         2  UnsupportedType: Unary of System_Int32
        3         1         0  UnsupportedType: Unary of System_IntPtr
        1         1         0  UnsupportedType: Unary of class
        4         0         0  UnsupportedType: Unary of dynamic
      234       124        43  UnsupportedType: Unary of struct
        4         2         0  UnsupportedType: Unary of type parameter
        1         0         0  UnsupportedType: VariableDeclarator
       19        18         0  UnsupportedType: as nullable
        4         4         0  UnsupportedType: as type parameter
        0         0         1  UnsupportedType: binary Add on System_String
       12         0         0  UnsupportedType: binary Add on dynamic
      336        28         6  UnsupportedType: binary Add on pointer
        8         1         0  UnsupportedType: binary ConditionalAnd on System_Boolean
        1         0         0  UnsupportedType: binary Divide on System_Decimal
        0         0         1  UnsupportedType: binary Divide on System_Int64 (PhpNumber: source struct static [type-initializer])
        1         0         0  UnsupportedType: binary Divide on dynamic
        1         0         0  UnsupportedType: binary Equals on System_DateTime
       11         4         3  UnsupportedType: binary Equals on dynamic
        2         0         0  UnsupportedType: binary GreaterThan on dynamic
        1         0         0  UnsupportedType: binary GreaterThanOrEqual on dynamic
        2         0         0  UnsupportedType: binary LessThan on System_Int32
        1         0         0  UnsupportedType: binary LessThanOrEqual on dynamic
        9         2         2  UnsupportedType: binary Multiply on System_Int32
        0         0         1  UnsupportedType: binary Multiply on System_Int32 (WVec: source struct static ref/out)
       22         1         0  UnsupportedType: binary NotEquals on dynamic
        1         0         0  UnsupportedType: binary Subtract on System_Int32
        1         0         0  UnsupportedType: binary Subtract on dynamic
        3         0         0  UnsupportedType: binary Subtract on pointer
        2         0         0  UnsupportedType: call Garnet.networking.INetworkSender interface
        1         1         0  UnsupportedType: call Microsoft.Scripting.Hosting.ScriptSource instance
        2         0         0  UnsupportedType: call QuantConnect.Extensions static
        6         1         0  UnsupportedType: call System.Array static generic
        6         1         0  UnsupportedType: call System.Collections.Immutable.Builder instance
        9         2         1  UnsupportedType: call System.Collections.Immutable.ImmutableArray static generic
        1         0         0  UnsupportedType: call System.Convert static
       66        22         0  UnsupportedType: call System.Func virtual
        2         0         0  UnsupportedType: call System.Globalization.TextInfo instance
        1         0         0  UnsupportedType: call System.Globalization.TextInfo virtual
        1         1         0  UnsupportedType: call System.Guid instance
        4         4         0  UnsupportedType: call System.IntPtr instance
       80        22         0  UnsupportedType: call System.Linq.Enumerable static generic
        5         0         0  UnsupportedType: call System.Linq.Expressions.Expression instance
        1         1         0  UnsupportedType: call System.Linq.Queryable static generic
        3         1         0  UnsupportedType: call System.Object virtual
       38         9         3  UnsupportedType: call System.Runtime.CompilerServices.Unsafe static ref/out generic
        3         2         0  UnsupportedType: call System.String instance
        1         0         0  UnsupportedType: call System.Threading.Interlocked static ref/out generic
        4         0         0  UnsupportedType: call System.Threading.Volatile static ref/out generic
        1         0         0  UnsupportedType: call TerraFX.Interop.Mimalloc.Mimalloc static
       15         3         0  UnsupportedType: call Tsavorite.core.PinnedSpanByte instance
        7         0         0  UnsupportedType: call Tsavorite.core.SectorAlignedMemory instance
        3         3         0  UnsupportedType: call source class instance
       32        21         6  UnsupportedType: call source class instance [non-value-domain]
       13         8         0  UnsupportedType: call source class instance [non-value-domain] [same-type]
       12        10         0  UnsupportedType: call source class instance [non-value-domain] [throws] [same-type]
        3         3         0  UnsupportedType: call source class instance [non-value-domain] [type-initializer]
        4         2         0  UnsupportedType: call source class instance [same-type]
        3         3         0  UnsupportedType: call source class instance [throws]
       14        12         0  UnsupportedType: call source class instance [type-initializer]
        2         2         0  UnsupportedType: call source class instance generic
        1         1         0  UnsupportedType: call source class instance generic [non-value-domain] [same-type]
        1         1         0  UnsupportedType: call source class instance ref/out
       10         6         0  UnsupportedType: call source class instance ref/out [same-type]
        1         0         2  UnsupportedType: call source class static
      244         3         7  UnsupportedType: call source class static [non-value-domain]
       15         3         0  UnsupportedType: call source class static [non-value-domain] [same-type]
       14        13         0  UnsupportedType: call source class static [non-value-domain] [type-initializer]
        2         2         0  UnsupportedType: call source class static [non-value-domain] [type-initializer] [throws]
        2         1         0  UnsupportedType: call source class static [throws]
        1         0         0  UnsupportedType: call source class static [type-initializer]
        7         0         0  UnsupportedType: call source class static generic [non-value-domain]
       42        42         0  UnsupportedType: call source class static generic [non-value-domain] [type-initializer]
        0         0         6  UnsupportedType: call source class static generic [same-type]
        1         1         0  UnsupportedType: call source class static generic [throws]
        1         0         0  UnsupportedType: call source class static generic [type-initializer]
        4         1         0  UnsupportedType: call source class static ref/out
        2         0         0  UnsupportedType: call source class static ref/out [non-value-domain] [same-type]
       16        12         4  UnsupportedType: call source class static ref/out [same-type]
        4         4         1  UnsupportedType: call source class static ref/out [type-initializer]
        6         6         0  UnsupportedType: call source class virtual [non-value-domain] [throws] [same-type]
        2         2         0  UnsupportedType: call source class virtual [same-type]
       15        15         0  UnsupportedType: call source delegate virtual [non-value-domain]
        3         3         1  UnsupportedType: call source interface interface
        4         3         0  UnsupportedType: call source interface interface [non-value-domain]
        4         0         1  UnsupportedType: call source struct instance [non-value-domain] [same-type]
        3         0         0  UnsupportedType: call source struct static [non-value-domain] [same-type]
        1         0         0  UnsupportedType: call source struct static [type-initializer]
        4         4         0  UnsupportedType: call source struct static ref/out [same-type]
        2         1         0  UnsupportedType: conversion to System_Int32
       33        12         2  UnsupportedType: conversion to System_IntPtr
       21         0         0  UnsupportedType: conversion to System_UInt32
       84         6         0  UnsupportedType: conversion to System_UIntPtr
        5         0         0  UnsupportedType: conversion to array
      103         3         2  UnsupportedType: conversion to dynamic
        7         0         0  UnsupportedType: conversion to function pointer
      802        19        10  UnsupportedType: conversion to pointer
       61        35        23  UnsupportedType: conversion to struct
       22        14         0  UnsupportedType: conversion to type parameter
        1         0         0  UnsupportedType: downcast to System_String
        5         0         0  UnsupportedType: downcast to delegate
        2         1         0  UnsupportedType: field Microsoft.CodeAnalysis.AttributeDescription
        6         2         0  UnsupportedType: field Python.Runtime.Exceptions static
        2         2         0  UnsupportedType: field Python.Runtime.Runtime static
        1         0         0  UnsupportedType: field SDL2.SDL_TextInputEvent
        1         0         0  UnsupportedType: field System.Collections.Immutable.ImmutableArray static
        1         0         0  UnsupportedType: field System.String static
       11         6        17  UnsupportedType: field System.ValueTuple
       11         3         0  UnsupportedType: field Tsavorite.core.PinnedSpanByte
        2         2         0  UnsupportedType: field Tsavorite.core.SectorAlignedMemory
      453       164        22  UnsupportedType: field source class
      202        92         7  UnsupportedType: field source class static
        0         0         2  UnsupportedType: field source enum static
       52        12       101  UnsupportedType: field source struct
        1         0         0  UnsupportedType: field source struct static
        6         0         0  UnsupportedType: new Microsoft.SemanticKernel.ChatCompletion.AuthorRole
        0         0         1  UnsupportedType: new Orleans.Durable.Tasks.DurableTaskAddress
       12        10         0  UnsupportedType: new Orleans.Runtime.GrainTimerCreationOptions
        1         1         0  UnsupportedType: new Quartz.AddJobOptions
        1         1         0  UnsupportedType: new System.DateTimeOffset
       31         6         0  UnsupportedType: new System.Diagnostics.TagList
        1         1         0  UnsupportedType: new System.Net.ServerSentEvents.SseItem
        1         1         0  UnsupportedType: new System.Text.Json.JsonWriterOptions
       20         8         0  UnsupportedType: new source class
        5         5         0  UnsupportedType: new source struct Alignment
        0         0        15  UnsupportedType: new source struct CoordinateRect [mutable]
        4         4         0  UnsupportedType: new source struct Explanation
        2         0         0  UnsupportedType: new source struct FieldDeclarationInfo
        1         1         0  UnsupportedType: new source struct GeneratedSchemas
        0         0         7  UnsupportedType: new source struct NullObject [generic]
        6         0         0  UnsupportedType: new source struct Outcome [generic]
        1         0         0  UnsupportedType: new source struct PdfMergePaper
        1         1         0  UnsupportedType: new source struct ProcessMemoryUsage
        1         1         0  UnsupportedType: new source struct StagedChild
        3         3         0  UnsupportedType: new source struct TypePair
        2         0         0  UnsupportedType: property ImGuiNET.ImDrawListPtr
        1         1         0  UnsupportedType: property MediaBrowser.Controller.Entities.BaseItem
        1         1         0  UnsupportedType: property MediaBrowser.Controller.Entities.Video
        6         0         0  UnsupportedType: property Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor
        3         0         0  UnsupportedType: property OpenAI.Chat.ChatToolCall
        6         3         0  UnsupportedType: property OpenAI.Responses.FunctionCallResponseItem
        2         0         0  UnsupportedType: property QuantConnect.Data.Slice
        5         2         0  UnsupportedType: property System.Array
        1         0         0  UnsupportedType: property System.Collections.Generic.Dictionary
        1         0         0  UnsupportedType: property System.Collections.Generic.IReadOnlyCollection
       17        15        15  UnsupportedType: property System.Collections.Generic.KeyValuePair
        1         0         0  UnsupportedType: property System.Collections.ICollection
        1         0         0  UnsupportedType: property System.IntPtr static
        1         0         0  UnsupportedType: property System.Memory
        3         3         0  UnsupportedType: property System.Nullable
        1         0         0  UnsupportedType: property System.Reflection.Metadata.BlobReader
        1         0         0  UnsupportedType: property System.Reflection.PortableExecutable.PEMemoryBlock
        1         0         0  UnsupportedType: property System.Version
       58        32         5  UnsupportedType: property source class
       11         2         0  UnsupportedType: property source class static
        1         0         1  UnsupportedType: property source interface
        3         3         4  UnsupportedType: property source interface static
      171         1         0  UnsupportedType: property source struct
        0         0         1  UnsupportedType: unboxing to System_Double
        1         0         0  UnsupportedType: unboxing to System_Int32
        9         7         0  UnsupportedType: unboxing to struct
```

### `UserDefinedOperator`

```text
  Methods      Sole     Other  Reason
        1         0         0  UserDefinedOperator: call source class instance [same-type]
        1         0         0  UserDefinedOperator: call source class static
        1         0         0  UserDefinedOperator: call source class static generic
        4         2         2  UserDefinedOperator: unboxing to System_Int32
```
