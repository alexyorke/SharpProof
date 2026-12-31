# OSS audit coverage gaps

SharpProof lowered **2,632,195 of 3,285,399 declarations (80.12%)** exactly in the last audit baseline across [500 pinned repositories](tests/oss-corpus/sources.json). Exact lowering covers the whole body. Purity requires a separate verdict.

The [reason inventory](#all-reported-reasons) retains **3,683** baseline labels after review through [`8e5bf4b18`](https://github.com/alexyorke/SharpProof/commit/8e5bf4b185da3e9fde4328641a402c63fc480341). The [four-library census](#four-library-census) and [selected methods](#selected-methods) give current results for their smaller samples.

## Scope and changes reviewed

The [full audit](https://github.com/alexyorke/SharpProof/actions/runs/52194439103) and [retry of shards 057 and 077](https://github.com/alexyorke/SharpProof/actions/runs/52207652513) used the analyzer from [`c11da3a97`](https://github.com/alexyorke/SharpProof/commit/c11da3a97872fcd6f2b66288fcd2185fda67a73c) with [Linux extraction fixes](https://github.com/alexyorke/SharpProof/compare/c11da3a97...a9c249132). All 500 submodule commits match the [manifest](tests/oss-corpus/sources.json). Each target framework counts separately.

[The extraction fixes in #1045](https://github.com/alexyorke/SharpProof/pull/1045) preserve generated sources when a later build skips compilation, let four repositories create Git snapshots inside the Linux build container, and make a restrictive `rusttext` source file readable by the audit.

A follow-up audit ran the first 100 repositories in manifest order on [`eb5bdfff7`](https://github.com/alexyorke/SharpProof/commit/eb5bdfff7cd96fc9394dfdf89c47a640e2255b87). The historical 500-repository figures below use its 96 complete reports with identical declaration sets; the other 404 repositories retain the full audit results, including `garnet`, `ilspy`, `kavita` and `restsharp`, whose cached inputs differed.

| Measurement | Exact | Incomplete | Distinct reasons |
| --- | ---: | ---: | ---: |
| [Previous full inventory](https://github.com/alexyorke/SharpProof/blob/386a7458e/GAPS.md) | 2,594,608 | 690,791 | 3,794 |
| All 500 at `c11da3a97` | 2,629,867 | 655,532 | 3,789 |
| After 96 matching replays (`eb5bdfff7`) | 2,632,195 | 653,204 | 3,784 |
| Pruned at `0f30c7e90` | — | — | 3,711 |
| Pruned at `0f4fef50f` | — | — | 3,690 |
| Pruned at `f3dcf3234` | — | — | 3,689 |
| Pruned at `4599ce2fb` | — | — | 3,688 |
| Pruned at `8e5bf4b18` | — | — | 3,683 |

### Inventory pruning at `0f30c7e90` and `0f4fef50f`

The review at [`0f30c7e90`](https://github.com/alexyorke/SharpProof/commit/0f30c7e90078ddbfe6a976df7aa11c06be15ea59) removed **73** of the 3,784 baseline labels. They accounted for 20,821 method occurrences, 3,537 sole-method occurrences and 10,190 non-method occurrences.

- **`ContractBinding` (14 removed):** pointer and function-pointer parameters, returns, and `ref`/`out` pointer parameters (#1439); by-value `dynamic` parameters and returns (#1325, #1373) and `out dynamic` parameters (#1335); `ref`/`out` struct and nullable parameters (#1334, #1337); and `async` struct members (#1414).
- **`UnsupportedType` (41 removed):** 34 pointer and function-pointer expression, assignment, conversion, and mutation labels now admitted into the value domain (#1439); 5 `dynamic` local, parameter, field, and auto-property store labels (#1325, #1373, #1412); and 2 `System_IntPtr` local and struct-field labels (#1343, #1371, #1427).
- **`ConversionMayChangeValue` (8 removed):** native integer (`System_IntPtr`/`System_UIntPtr`) reference conversions (#1343, #1371, #1462) and scalar unboxing conversions to `bool`, `char`, `long`, and `ulong` (#1327, #1462).
- **`UnsupportedCallable` (5 removed):** base finalizers, static constructors, and constructors beside a primary constructor (#1338, #1435); unmodeled struct constructors (#1427); and plain constructors of types with member initializers (#1377, #1443).
- **`UnsupportedControlFlow` (3 removed):** `dynamic`, pointer, and function-pointer local variables (#1373, #1439).
- **`UnsupportedOperationKind` (2 removed):** `InstanceReference` of `System.ValueType` (`base.ToString`/`GetHashCode`/`Equals` on structs) and `InstanceReference` of `class` in class constructors (#1430).

The same review narrowed other blockers, including calls and static member access on types with initializers (#1455, #1411), method groups and captures (#1442), derived and record constructors (#1324, #1410, #1427), root field initializers and struct members (#1443), volatile and generic field stores (#1412), by-reference arguments and returns (#1434, #1461), class construction and instance calls (#1459), span enumerators and iterators (#1471), pointer and fixed-buffer reads (#1463), and native and nullable conversions (#1462).

The review of code and regression tests through `0f4fef50f` removed **21** more labels. These represented 146 method occurrences, 9 sole-method occurrences and 7 other occurrences in the baseline. Of the remaining labels, **1,016** appeared once. A full replay is still pending, so the exact and incomplete totals above remain historical.

| Change | Labels removed | Methods | Sole | Other |
| --- | ---: | ---: | ---: | ---: |
| [#1486](https://github.com/alexyorke/SharpProof/pull/1486) covers [null patterns on pointers and function pointers](tests/SharpProof.Gates.Tests/BlockerCensusTests.RefPointerArrayDynamicLocals.cs) | 3 | 12 | 2 | 0 |
| [#1395](https://github.com/alexyorke/SharpProof/pull/1395) covers `UnsupportedType` for [unary](src/SharpProof.Frontend.Tests/DynamicUnaryLoweringTests.cs) and [eager binary](src/SharpProof.Frontend.Tests/DynamicBinaryLoweringTests.cs) operations on `dynamic` | 17 | 133 | 7 | 7 |
| [#1494](https://github.com/alexyorke/SharpProof/pull/1494) covers [assigning a dynamic value to a discard](src/SharpProof.Frontend.Tests/DynamicParamsAndUnsupportedTypesLoweringTests.cs) | 1 | 1 | 0 | 0 |

The review through `f3dcf3234` removed the remaining `ExpressionDepthLimit` label for instance calls on `System.String`. Both baseline occurrences came from [Piranha's `GenerateSlug`](https://github.com/PiranhaCMS/piranha.core/blob/90f9636b10f9e80b2bfaf7c45daa61d01d012f5a/core/Piranha/Utils.cs#L58). The [44-target replay in #1328](https://github.com/alexyorke/SharpProof/pull/1328) confirmed exact lowering for both `net8.0` and `net9.0`, raising the exact count from 7,182 to 7,184 of 9,682 declarations.

The review at `4599ce2fb` removed `ContractBinding: UnsupportedTarget: In parameter of nullable`. The 13 methods and five other entries came from seven declarations. A focused census on the pinned sources confirmed that all seven signatures bind. Both [Serilog padding overloads](https://github.com/serilog/serilog/blob/43105b35095337d77f022561a8f2d3db2f9a7937/src/Serilog/Rendering/Padding.cs#L24), the [property token constructor](https://github.com/serilog/serilog/blob/43105b35095337d77f022561a8f2d3db2f9a7937/src/Serilog/Parsing/PropertyToken.cs#L34) and the two [ConsoleGUI character methods](https://github.com/TomaszRewak/C-sharp-console-gui-framework/blob/474c8c4601c2050a8aac2a4264be74277f227570/ConsoleGUI/Data/Character.cs#L29) lowered exactly. The two [cell methods](https://github.com/TomaszRewak/C-sharp-console-gui-framework/blob/474c8c4601c2050a8aac2a4264be74277f227570/ConsoleGUI/Data/Cell.cs#L37) reached a separate blocker, `UnsupportedOperationKind: new source struct Cell`.

The review through `8e5bf4b18` retired two signature labels. The `RefReadOnlyParameter parameter of struct` reports covered two Orleans methods on two target frameworks each and four Garnet constructors. The [overload check](https://github.com/dotnet/orleans/blob/4e887e9c914a2f2647fb3c81de963511521dd9cb/src/Orleans.Core/Messaging/OverloadDetectionLogic.cs#L12) and [placement score](https://github.com/dotnet/orleans/blob/4e887e9c914a2f2647fb3c81de963511521dd9cb/src/Orleans.Runtime/Placement/ResourceOptimizedPlacementDirector.cs#L185) lowered exactly in focused probes. The [range index](https://github.com/microsoft/garnet/blob/ff769f86e0ca316e7308d14682ac4e648c1de05c/libs/server/Resp/RangeIndex/RangeIndexManager.Locking.cs#L43) and [vector](https://github.com/microsoft/garnet/blob/ff769f86e0ca316e7308d14682ac4e648c1de05c/libs/server/Resp/Vector/VectorManager.Locking.cs#L32) constructors passed signature checks and reached reference field assignments or constructor forwarding.

All three `async result of array` reports used jagged arrays. The [Pororoca resolver](https://github.com/alexandrehtrb/Pororoca/blob/3c3404d4484be47f3162b34b13e67ed6cd95b9aa/src/Pororoca.Domain/Features/RequestRepeater/HttpRepetitionValidator.cs#L75) lowered exactly in a focused probe. Both Element-Blazor `ScanFilesAsync` methods reached `Await of dynamic` and `DynamicInvocation of dynamic` after their `Task<string[][]>` signatures bound. The probes used the pinned method bodies with local definitions for dependencies.

Two `Out parameter of array` reports and one `Ref parameter of array` report also involved jagged arrays. The [DiscImageStudio Jacobian](https://github.com/JiaFeiMiao-K-Cat/DiscImageStudio/blob/37c7ec82490344f4d71046b94a861814bb03ef1a/src/DiscImageStudio.Core/Calibration/CalibrationCubicFitter.cs#L199) and the [ModernUO condition parser](https://github.com/modernuo/ModernUO/blob/61fb517b0c004dd69f2bd2f5a164354640c985e1/Projects/UOContent/Engines/Advanced%20Search/AdvancedSearchConditions.cs#L123) lowered exactly in the focused checks. The [Celeste64 spectrum method](https://github.com/EXOK/Celeste64/blob/6edfe1ebd2a21a6134d7675a28e357891025407e/Source/Audio/FMOD/fmod_dsp.cs#L297) reached `call source struct instance ref/out [same-type]` at the call passing `ref buffer[i]`.

The 15 methods and one lambda reported under `async void` all passed signature binding in focused Docker probes. All 15 methods lowered exactly, including the BeetleX SSL reader, AsyncAwaitBestPractices callbacks and the server observer methods. The lambda in AspNetCoreDiagnosticScenarios reached the separate captured-state check. The probes used the pinned declaration shapes, local dependencies and the corresponding framework references.

Since the previous full inventory (`386a7458e`), 37,587 declarations gained exact coverage and none lost it. The comparison matched all declarations by repository, project and framework, file, line, method name and kind. It preserved duplicate entries and normalized the NuGet cache directory.

The `eb5bdfff7` inventory dropped 90 reasons and added 80. A further 25,874 declarations remained incomplete but reported different reasons. For example, the earlier audit refused 7,286 constructors that chain through `this(...)` and 10,014 async anonymous functions at entry. Neither entry restriction appears in the newer reports. A fix can expose another operation in the same body. The table shows the most frequent transitions for declarations with one reason in each audit.

| Previous reason | Remaining reason | Declarations |
| --- | --- | ---: |
| `ContractBinding: UnsupportedTarget: async anonymous function` | `UnsupportedCallable: captures state or nests a function` | 8,879 |
| `UnsupportedCallable: constructor of a type with member initializers` | `UnsupportedControlFlow: field initializer inventory` | 3,228 |
| `UnsupportedCallable: constructor of a type with member initializers` | `UnsupportedControlFlow: field initializer store` | 1,006 |
| `UnsupportedCallable: constructor of a type with member initializers` | `UnsupportedControlFlow: field initializer UnsupportedOperationKind` | 889 |
| `UnsupportedCallable: constructor that calls this(...)` | `UnsupportedOperationKind: call source class instance [same-type]` | 567 |

The 96-repository follow-up compared 1,919,963 declarations. It found 2,328 more exact results and no losses. The table groups the largest gains by the only reason the first pass reported.

| Previous sole reason | Newly exact declarations |
| --- | ---: |
| `UnsupportedOperationKind: SimpleAssignment of type parameter to property source explicit` | 346 |
| `UnsupportedOperationKind: CollectionExpression of class [empty]` | 289 |
| `UnsupportedOperationKind: ArrayCreation of array [initializer,struct elements]` | 276 |
| `UnsupportedOperationKind: SimpleAssignment of struct to property source auto` | 269 |
| `UnsupportedOperationKind: SimpleAssignment of type parameter to property source auto` | 252 |

## Remaining frontend work

These six reasons had the most sole occurrences among methods with bodies in the 500-repository baseline. A method can encounter another blocker after the first one clears. The [four-library census](#four-library-census) gives current counts for a smaller sample.

| Sole reason | Baseline methods | Repositories | Coverage through `be545b6d3` |
| --- | ---: | ---: | --- |
| `UnsupportedOperationKind: call source class static [type-initializer]` | 13,710 | 247 | Calls after earlier observations on types with effectful `beforefieldinit` initializers and callees that access static storage on types with explicit `.cctor` methods. #1513 covered later calls after a guaranteed storage read. #1569 tracks earlier initialization by constructed generic type. #1571 and #1575 cover leading calls with by-reference arguments and calls after entry branches rejoin. |
| `UnsupportedOperationKind: field source class static` | 7,598 | 230 | Conditional or protected reads, reads after calls that might trigger initialization and reads of unmodeled types remain gaps. #1517 covered straight-line reads after independent observations. #1526 and #1548 added `[ThreadStatic]` reads and `??=` on supported fields with initializers. #1609 checks the declaring type initializer on nested static field reads. |
| `UnsupportedOperationKind: AnonymousFunction` | 5,418 | 309 | Lambdas with non-forgettable mutable captures or unsupported closure shapes. #1520 covered synchronous writes to captured modeled unmanaged structs. #1595 tracks captured generic receivers across constrained callbacks. #1603 handles counters captured by async continuations. #1626 preserves initializer effects on direct instance calls inside lambdas. |
| `UnsupportedOperationKind: call source class instance [type-initializer]` | 4,302 | 149 | Instance calls with earlier observations or indirect access to another type's static storage. #1518 covered later calls after a guaranteed read of the same type's static storage. #1544 covered nonvirtual calls after a null guard, including two NodaTime zone resolvers. #1612 recognizes leading static reads in generic instance methods. |
| `UnsupportedOperationKind: new source class` | 4,108 | 179 | Allocations that can access static state and unmodeled object or collection initializers. #1519 covered non-leading allocations through plain constructors that avoid static state. |
| `UnsupportedOperationKind: property source class static` | 4,049 | 160 | #1411 lowered leading and static-ctor auto-property cases. #1521 covered reads after entry guards including argument null checks. #1618 covers reads after guarded immutable string selectors. Earlier heap observations and protected paths still block some reads. |

Of the 653,204 incomplete declarations in the baseline, 173,809 have no body. These comprise 124,485 methods and 49,324 other declarations.

Outside ordinary methods, the largest baseline categories were captured state or nested functions (153,744), derived and record constructors (85,885 and 1,109), and expression trees (33,734). Remaining cases include mutable captures, constructors with finalizers or deep chains, and quoted lambdas whose enclosing expression tree cannot be lowered.

Lane14 genH2 cycle (2026-12-31): ranked the four-library census and this snapshot against coordinator claims and open PRs. The highest baseline reasons are claimed (call-static, property-static, captures-state, no-source-body), taken by open PRs (field-static reads in StaticFieldReads, new-source-class unchecked construction, constructor-chain depth), or, for the remaining instance-call type-initializer shapes, absent from the current four-library census and dependent on per-type initializer-owner tracking in the source-call planner. No PR was opened this cycle; see the lane14 territory cache for the ranking and probe table.

### Changes since `0f30c7e90`

- **References and storage.** #1486 covers single-binding `ref` locals over array and span elements, fields and selected calls, along with mixed, async jagged and dynamic array locals. #1516 covers standalone reassignments with a unique reaching target at each use. Ambiguous joins and reassignments across exception regions remain gaps. #1487 models supported `Interlocked` and `Unsafe` calls with opaque effects. Thread-static fields and effectful type initializers still block those calls. #1537 covers address effects on `ref dynamic` and bounded nested array returns. #1557 retains a `Span<T>` or `ReadOnlySpan<T>` enumerator’s `Current` address across cursor changes. #1573 tracks struct receiver and field addresses in source calls. #1581 handles read-only projections from writable span enumerators. #1582 covers readonly ref struct getters on short-lived receivers. #1606 and #1608 handle selected instance and static calls with aliased arguments.
- **Arrays and collections.** #1413 admits jagged, mixed, dynamic and by-reference array signatures within depth and storage limits. #1488 covers selected empty source collections, builders, span literals, wider dimensions, rectangular initializers and floating-point stores using `System.Index`. #1540 preserves evaluation order for side effects around supported spreads, including `[..first, n++, ..second]`. #1572 covers jagged arrays passed by reference to static source methods. #1607 handles `Length` and `LongLength` on modeled jagged arrays.
- **Dynamic values.** #1395 preserves effects of eager operators, member and indexer reads and writes, and supported construction through opaque calls. #1546 covers supported object and collection initializers on dynamic construction. #1589 preserves argument evaluation and exceptional writes for supported dynamic `ref` and `out` calls. Some aliases and static receivers still fail. #1494 adds nonvolatile dynamic and jagged fields, array upcasts and standard tuple conversions. #1542 adds user-defined element conversions, including checked and lifted operators.
- **Source calls and expression trees.** #1464 admits more calls with jagged or dynamic arguments and quoted projections such as `row => row.Count`. #1551 handles nested quotes with captures from the enclosing projection. #1580 covers explicit source calls, #1594 captures the enclosing class receiver, #1604 handles struct member reads and #1619 covers captured delegate invocations inside projections.
- **Control flow.** #1497 covers synchronized static and class instance methods and generic catches and filters with exception constraints. #1515 reports an unsupported target when a value type has a synchronized member because CoreCLR rejects the type at load time. #1553 distinguishes interface properties with the same name and admits repeated reads of `TimeOnly` components in patterns. Some handler shapes remain unresolved.
- **Async.** #1490 handles completed `ValueTask` awaits, partial implementations and more awaits yielding class values or `void`. Preconditions and static initialization can still block a call. #1565 handles builder attributes that C# ignores on `async void`. Custom task-like builders and unsupported async bodies remain gaps.
- **Strings.** #1498 handles the span parameter collections of `string.Concat`, `Format` and `Join` with expanded arguments or spread-free collection expressions. #1514 covers branching interpolations after a string prefix, including `(a + b) + $"middle {b} {(f ? a : b)} end {a}"`.
- **Compound writes.** #1534 and #1552 preserve receiver evaluation and getter order across branching right-hand sides for supported indexers and instance properties. #1536 covers user-defined compound operators on struct fields of the current class instance.
- **Delegate equality.** #1547 handles null and identity comparisons and keeps equality of distinct non-null delegates symbolic when their invocation lists could match.
- **Async results.** #1600 covers custom task-like class results with builder effects and completion. #1603 preserves custom awaiter result types across opaque source calls. #1623 handles `Task<dynamic>` and `ValueTask<dynamic>` awaits.
- **Struct construction.** #1590 covers target-typed construction of a generic struct in a nullable result. #1605 handles readonly fields of opaque struct receivers in constructors. #1615 preserves reference addresses in readonly ref struct constructors.

Unsafe pointer writes and arithmetic, reference returns with ambiguous targets and unresolved aliases in by-reference calls remain gaps.

## Selected methods

The [500-method gate](tests/SharpProof.Gates/Corpus/oss-methods.json) samples four libraries (`aalhour-c-sharp-algorithms`, `morelinq`, `nodatime`, `humanizer`). The [canonical snapshot](tests/SharpProof.Gates/Corpus/expected.canonical.snapshot) at `8660a07b8` on 2026-12-30 records **53 proven, 54 refuted and 393 unknown** methods. MoreLINQ's `Fold` (`OSS0234`) moved from `SP0047 UnsupportedOperationKind` to `SP0002` in [#1488](https://github.com/alexyorke/SharpProof/pull/1488). The analyzer now reports uncertainty about its effects. [#1512](https://github.com/alexyorke/SharpProof/pull/1512) moved seven Humanizer methods from `SP0047 UnsupportedOperationKind` to `SP0002` after adding long indices on string array reads. These are `OSS0455`, `OSS0459`, `OSS0461`, `OSS0475`, `OSS0485`, `OSS0486` and `OSS0490`. After the Z3 upgrade in [#1560](https://github.com/alexyorke/SharpProof/pull/1560), MoreLINQ’s `ForEach` (`OSS0236`) moved from unknown to refuted. The table counts only unknowns.

| Diagnostic | Methods | Examples to investigate |
| --- | ---: | --- |
| `SP0002` | 328 | Observable effects and whether fresh state escapes (`OSS0234`, `OSS0308`, `OSS0229`, `OSS0326`). |
| `SP0047 UnsupportedOperationKind` | 55 | Locate the first unsupported operation in the method body (`OSS0019`, `OSS0040`, `OSS0203`, `OSS0283`). |
| `SP0047 UnsupportedTarget` | 9 | By-reference parameters and overrides (`OSS0008`, `OSS0009`, `OSS0012`, `OSS0095`, `OSS0096`, `OSS0104`, `OSS0212`, `OSS0470`, `OSS0471`). |
| `SP0047 UnsupportedControlFlow` | 1 | Nested enumeration and early returns in `BellmanFordShortestPaths._checkOptimalityConditions` (`OSS0171`). |

The following selected methods still report `SP0047 UnsupportedOperationKind`.

- Check tree comparisons and null tests (`OSS0019`).
- Trace construction into array slots and calls with `out` arguments (`OSS0082`, `OSS0163`, `OSS0083`, `OSS0164`).
- Inspect pattern matching in switches and nullable equality (`OSS0203`, `OSS0283`, `OSS0226`).
- Trace captured variables, method groups and callbacks (`OSS0235`, `OSS0237`, `OSS0293`, `OSS0405`, `OSS0422`).
- Check interface dispatch, static caches and struct calls (`OSS0301`, `OSS0313`, `OSS0328`, `OSS0358`, `OSS0392`, `OSS0406`, `OSS0420`, `OSS0434`).
- Check culture-sensitive formatting, interpolation and `StringBuilder` calls (`OSS0385`, `OSS0403`, `OSS0447`, `OSS0449`).
- Trace floating-point casts, struct iteration and concatenation in loops (`OSS0426`, `OSS0466`, `OSS0499`).

Between `2e73eb9a9` and `0f30c7e90`, `OSS0479` moved from `SP0047 TypeInitializer` to proven, bringing the total from 52 to 53 proven. `OSS0018`, `OSS0035` and `OSS0091` moved from `SP0047 UnsupportedOperationKind` to `SP0002`.

## Four-library census

Running `dotnet run --project tests/SharpProof.Gates -- blocker-census` at [`8660a07b8`](https://github.com/alexyorke/SharpProof/commit/8660a07b83b9be78e01005fd68b33ce2f7864049) on 2026-12-30 across the same four libraries found **3,009 of 3,048 methods (98.72%)** and **2,607 of 2,761 other entries (94.42%)** lowering exactly. Since `be545b6d3`, 26 more methods and one more entry lower exactly. The totals are unchanged since `467bb9ffa`. Since `4599ce2fb`, 19 more methods and one more entry lower exactly. The gains include six NodaTime static property reads (#1618), three XML readers (#1579) and one Humanizer array length read (#1607). The additional entry is a NodaTime lambda (#1626). #1512 and #1513 cleared 43 Humanizer method blockers and one other entry. Between `49ba235b9` and `4599ce2fb`, 30 more methods became exact. These included 16 guarded static property reads (#1521), three compound indexer writes (#1534), three compound field writes (#1536), two guarded resolver calls (#1544), two delegate comparisons (#1547) and four property patterns (#1553).

| Sole blocker | Methods | Other entries |
| --- | ---: | ---: |
| Static property on a class with static member initializers | 18 | 21 |
| Static call on a class with a type initializer | 12 | 4 |
| Instance property on a class with static member initializers | 0 | 13 |
| Captured state or nested function | 0 | 67 |
| Declaration without a body | 0 | 41 |

Of 16 methods blocked solely by source calls, 12 reach a callee type initializer. Four NodaTime parsers call a local function named `ParseNoStandardExpansion`. The census reports those four under `callee has no source body` because its call analysis looks for method declarations.

## Repository audit

The 500-repository baseline classified 6,183 project targets and skipped 47,421 generated files. It recorded no failed builds, missing references, missing inputs, compile errors or analyzer exceptions.

| Declaration | Total | Exact | Incomplete |
| --- | ---: | ---: |
| Method | 1,409,183 | 1,140,922 | 268,261 |
| Accessor | 1,151,981 | 1,090,260 | 61,721 |
| Anonymous method | 425 | 129 | 296 |
| Constructor | 211,243 | 92,328 | 118,915 |
| Conversion | 4,584 | 4,035 | 549 |
| Destructor | 627 | 525 | 102 |
| Expression indexer | 930 | 889 | 41 |
| Expression property | 154,122 | 149,312 | 4,810 |
| Lambda | 327,722 | 142,749 | 184,973 |
| Local function | 16,770 | 4,090 | 12,680 |
| Operator | 7,812 | 6,956 | 856 |
| Total | 3,285,399 | 2,632,195 | 653,204 |

The ten-second timer expired on `actions-runner` (`UriUtility.Combine`, net8.0) and `spectre-console` (`ControlCode.Create`, netstandard2.0). Both had reported static member access on the first pass. Three first-pass timeouts produced more specific results on replay. The DSharpPlus constructor reached the lowering work limit, `TryComputeFast` in OoplesFinance reported a static call and field access, and `CreateCatalogMaps` in nopCommerce reported an anonymous function.

Three repositories contributed no declarations. The audit skipped the non-product target in `samples` and found no eligible declarations in `eventcloud` or `regiontoshare`. Compared with the previous full inventory, one fewer project target appears. The [Sharpmake functional test project](https://github.com/ubisoft/Sharpmake/blob/c28b2d629c3a13672b66f5a96cd907c80b29bb21/Sharpmake.FunctionalTests/Sharpmake.FunctionalTests.csproj) uses `Microsoft.Build.NoTargets` and previously contributed zero declarations.

### Projects outside the audit

The audit excluded nine targets that use other source languages or project formats.

```text
asp-net-core-clean-architecture-cqrs-event-sourcing / docker-compose: not a C# project (.dcproj)
dotnet-api-boilerplate / docker-compose: not a C# project (.dcproj)
gsharp / Gsharp.Extensions [net10.0]: unsupported source language in 'src/Sdk/Gsharp.Extensions/Concurrency/Concurrency.gs'
gsharp / Gsharp.Runtime.Channels [net10.0]: not a C# project (.gsproj)
propertychanged / AssemblyFSharp [netstandard2.0]: not a C# project (.fsproj)
rabbitmq-stream-dotnet-client / RabbitMQ.Stream.Client.PerfTest [net8.0]: not a C# project (.fsproj)
rabbitmq-stream-dotnet-client / RabbitMQ.Stream.Client.PerfTest [net9.0]: not a C# project (.fsproj)
visitormanagement / docker-compose: not a C# project (.dcproj)
wtrace / wtrace.cmd [net48]: not a C# project (.fsproj)
```

## All reported reasons

The counts below come from the 500-repository baseline. `Methods` counts methods reporting the reason. `Sole` counts the subset with no other reported reason. `Other` counts all other declaration kinds reporting it. A declaration can report several reasons, so the columns do not sum to the number of incomplete declarations.

To reproduce a case, use the [manifest](tests/oss-corpus/sources.json) to identify the repository and revision. With the extracted build inputs under `artifacts/oss-audit/<id>/`, including `build-status.txt` and `projects/*.txt`, run `dotnet run --project tests/SharpProof.Gates -- oss-audit <id>`. The [audit](tests/SharpProof.Gates/Audit/OssAudit.cs) writes `methods.jsonl` and `non-methods.jsonl` under `artifacts/oss-audit-report/`. Search for the label to find the project, target framework, source file and line. The hosted artifacts cover the first pass. Reproducing a follow-up result requires the matching replay inputs.

### `(lowering work budget exhausted)`

```text
  Methods      Sole     Other  Reason
    3,356       702       222  (lowering work budget exhausted)
```

### `AuditTimeout`

```text
  Methods      Sole     Other  Reason
        2         2         0  AuditTimeout: 10s
```

### `ContractBinding`

```text
  Methods      Sole     Other  Reason
      489       489       282  ContractBinding: ContractApiUnavailable
        5         5       111  ContractBinding: UnsupportedTarget: In parameter of struct
        7         7         0  ContractBinding: UnsupportedTarget: async method builder
      368       368        18  ContractBinding: UnsupportedTarget: async return of class
        2         2         0  ContractBinding: UnsupportedTarget: async return of struct
        0         0        32  ContractBinding: UnsupportedTarget: by-reference parameters in a combination not admitted
        0         0     4,375  ContractBinding: UnsupportedTarget: callable shape
  124,485   124,485    49,324  ContractBinding: UnsupportedTarget: declaration has no body
       43        43         9  ContractBinding: UnsupportedTarget: parameter of array
      524       524     1,429  ContractBinding: UnsupportedTarget: ref return
      442       442        85  ContractBinding: UnsupportedTarget: return of array
```

### `ConversionMayChangeValue`

```text
  Methods      Sole     Other  Reason
        1         1         0  ConversionMayChangeValue: call source class instance [throws] [same-type]
        1         0         0  ConversionMayChangeValue: conversion to System_Byte
        1         0         0  ConversionMayChangeValue: conversion to System_Char
        1         0         0  ConversionMayChangeValue: conversion to System_Int16
      110        14         1  ConversionMayChangeValue: conversion to System_Int32
       88        23        23  ConversionMayChangeValue: conversion to System_Int64
        1         0         0  ConversionMayChangeValue: conversion to System_SByte
        1         0         0  ConversionMayChangeValue: conversion to System_UInt16
       89         0         0  ConversionMayChangeValue: conversion to System_UInt32
      115        28         5  ConversionMayChangeValue: conversion to System_UInt64
        2         0         0  ConversionMayChangeValue: conversion to enum
        7         0         0  ConversionMayChangeValue: field source struct
```

### `InvalidOperation`

```text
  Methods      Sole     Other  Reason
        9         0         0  InvalidOperation: LocalReference of pointer
        3         0         6  InvalidOperation: None of System_Boolean
       99        29        16  InvalidOperation: None of System_Byte
       70         0         0  InvalidOperation: None of System_Char
        3         0         0  InvalidOperation: None of System_Decimal
       45        25         0  InvalidOperation: None of System_Double
       10         2         2  InvalidOperation: None of System_Int16
      296        35        10  InvalidOperation: None of System_Int32
      100        44         7  InvalidOperation: None of System_Int64
        8         2         0  InvalidOperation: None of System_IntPtr
        4         0         0  InvalidOperation: None of System_SByte
       50        29         2  InvalidOperation: None of System_Single
        1         0         0  InvalidOperation: None of System_TypedReference
       15         0         0  InvalidOperation: None of System_UInt16
       41         9         0  InvalidOperation: None of System_UInt32
       29         6         2  InvalidOperation: None of System_UInt64
      127        33        18  InvalidOperation: None of struct
       36        36         0  InvalidOperation: None of type parameter
        4         0         0  InvalidOperation: ParenthesizedExpression
        1         1         0  InvalidOperation: call source class instance ref/out
        2         1         0  InvalidOperation: call source class instance ref/out [same-type]
        1         1         0  InvalidOperation: call source class instance ref/out [type-initializer]
        2         0         0  InvalidOperation: call source class static ref/out
       13         5         0  InvalidOperation: call source class static ref/out [same-type]
        2         0         0  InvalidOperation: call source struct instance ref/out [same-type]
       14        14         0  InvalidOperation: call source struct static [throws] [same-type]
        4         4         0  InvalidOperation: call source struct static ref/out [same-type]
        5         0         4  InvalidOperation: field source class
        1         1         0  InvalidOperation: property WindivertDotnet.WinDivertParseResult
        4         2        30  InvalidOperation: property source class
        0         0        75  InvalidOperation: property source struct
```

### `UnsupportedCallable`

```text
  Methods      Sole     Other  Reason
        0         0         6  UnsupportedCallable
        0         0   153,744  UnsupportedCallable: captures state or nests a function
        0         0    85,885  UnsupportedCallable: constructor of a derived class
        0         0     1,109  UnsupportedCallable: constructor of a record
        0         0    33,734  UnsupportedCallable: expression tree
```

### `UnsupportedControlFlow`

```text
  Methods      Sole     Other  Reason
        1         0         0  UnsupportedControlFlow: ArrayElementReference of class
        2         2         0  UnsupportedControlFlow: ArrayElementReference of enum
        2         1         0  UnsupportedControlFlow: Coalesce of System_Object
        4         2         0  UnsupportedControlFlow: CompoundAssignment of System_String to local
      165         0         4  UnsupportedControlFlow: Condition
        1         1         0  UnsupportedControlFlow: Conditional of class
        1         1         0  UnsupportedControlFlow: ConditionalAccess of class
        2         2         3  UnsupportedControlFlow: ConditionalAccess of nullable
        1         1         0  UnsupportedControlFlow: ExplicitThrow
        1         1         0  UnsupportedControlFlow: InstanceReference of class
      586       475        37  UnsupportedControlFlow: InterpolatedString of System_String
        1         0         0  UnsupportedControlFlow: IsPattern of System_Boolean on array [declaration,list,property,recursive,slice]
        5         1         0  UnsupportedControlFlow: Literal of System_Char
        4         4         0  UnsupportedControlFlow: LocalReference of System_Double
        3         0         0  UnsupportedControlFlow: LocalReference of System_Int32
       10         9         0  UnsupportedControlFlow: LocalReference of System_Object
       42        35         1  UnsupportedControlFlow: LocalReference of class
        6         4         0  UnsupportedControlFlow: LocalReference of enum
        2         2         0  UnsupportedControlFlow: LocalReference of interface
        2         0         0  UnsupportedControlFlow: LocalReference of type parameter
      430       430         0  UnsupportedControlFlow: LowerCore
      354       354         0  UnsupportedControlFlow: LowerRegions
        1         0         0  UnsupportedControlFlow: LowerSharedFrame
        2         2         0  UnsupportedControlFlow: ParameterReference of System_DateTime
        4         4         2  UnsupportedControlFlow: ParameterReference of System_Double
        1         1         0  UnsupportedControlFlow: ParameterReference of System_Object
       29        23         5  UnsupportedControlFlow: ParameterReference of class
        9         9         0  UnsupportedControlFlow: ParameterReference of delegate
        7         7         0  UnsupportedControlFlow: ParameterReference of enum
       48        48         0  UnsupportedControlFlow: ParameterReference of interface
        4         4         0  UnsupportedControlFlow: ParameterReference of nullable
        2         1         0  UnsupportedControlFlow: ParameterReference of struct
        1         0         0  UnsupportedControlFlow: ParameterReference of type parameter
      112       105         0  UnsupportedControlFlow: PropertyPatternClause
       77        47         0  UnsupportedControlFlow: RecursivePattern
        0         0         5  UnsupportedControlFlow: SimpleAssignment of enum to local
       13         8         0  UnsupportedControlFlow: Spend
       84        75        29  UnsupportedControlFlow: StoreConstructionDefaults
      139       103         9  UnsupportedControlFlow: SwitchExpressionArm
        1         0         0  UnsupportedControlFlow: Tuple of struct
        2         2         0  UnsupportedControlFlow: TypeOf of class
       31        18         0  UnsupportedControlFlow: binary Add on System_String
        1         0         0  UnsupportedControlFlow: binary Divide on System_Single
        1         0         0  UnsupportedControlFlow: call QuantConnect.Extensions static
        2         2         0  UnsupportedControlFlow: call QuantConnect.Securities.SecurityTransactionManager instance
        1         0         0  UnsupportedControlFlow: call Statiq.Common.IExecutionStateGetLinkExtensions static ref/out
        9         9         0  UnsupportedControlFlow: call System.Char static
        1         1         0  UnsupportedControlFlow: call System.Convert static
        2         2         0  UnsupportedControlFlow: call System.Exception instance
        1         0         0  UnsupportedControlFlow: call System.Nullable virtual
        2         2         0  UnsupportedControlFlow: call System.Object instance
        1         1         0  UnsupportedControlFlow: call System.Text.StringBuilder instance
        5         2         0  UnsupportedControlFlow: call source class instance [same-type]
        1         0         0  UnsupportedControlFlow: call source class instance [type-initializer]
        1         0         0  UnsupportedControlFlow: call source class instance ref/out [same-type]
        1         1         0  UnsupportedControlFlow: call source class instance ref/out [throws]
        4         0         0  UnsupportedControlFlow: call source class static
        2         0         0  UnsupportedControlFlow: call source class static [non-value-domain] [same-type]
        2         2         0  UnsupportedControlFlow: call source class static [same-type]
        8         0         1  UnsupportedControlFlow: call source class static [type-initializer]
        1         0         0  UnsupportedControlFlow: call source class static [type-initializer] [throws]
        4         0         0  UnsupportedControlFlow: call source class static generic [non-value-domain] [same-type]
        3         2         0  UnsupportedControlFlow: call source class virtual
        4         4         0  UnsupportedControlFlow: call source interface interface
        1         0         0  UnsupportedControlFlow: call source struct static ref/out [same-type]
        1         0         0  UnsupportedControlFlow: call source struct static ref/out generic [throws] [same-type]
       96        68         0  UnsupportedControlFlow: callee frame abstained
        6         6         0  UnsupportedControlFlow: conversion to enum
        0         0     1,297  UnsupportedControlFlow: field initializer UnsupportedOperationKind
        0         0        14  UnsupportedControlFlow: field initializer UnsupportedType
        0         0     3,228  UnsupportedControlFlow: field initializer inventory
        0         0     1,425  UnsupportedControlFlow: field initializer store
       28        24         8  UnsupportedControlFlow: field source class
        5         2         0  UnsupportedControlFlow: field source class static
        1         1         0  UnsupportedControlFlow: field source enum static
       15        15         0  UnsupportedControlFlow: field source struct
      325       325         6  UnsupportedControlFlow: local of <no-assembly>::/ArrayType:
        1         0         0  UnsupportedControlFlow: property DataStructures.Graphs.WeightedEdge
        1         1         0  UnsupportedControlFlow: property MediaBrowser.Controller.Entities.BaseItem
        3         3         3  UnsupportedControlFlow: property Microsoft.AspNetCore.Http.HttpRequest
        1         1         0  UnsupportedControlFlow: property Microsoft.ML.OnnxRuntime.NodeMetadata
        0         0         1  UnsupportedControlFlow: property Mono.Cecil.MethodDefinition
        1         1         0  UnsupportedControlFlow: property OfficeOpenXml.ExcelRangeBase
        7         7         0  UnsupportedControlFlow: property QuantConnect.Algorithm.QCAlgorithm
        1         1         0  UnsupportedControlFlow: property QuantConnect.Data.BaseData
        2         2         0  UnsupportedControlFlow: property QuantConnect.Orders.Order
        1         1         0  UnsupportedControlFlow: property QuantConnect.Orders.OrderEvent
        1         1         0  UnsupportedControlFlow: property Rtsp.Messages.RtspRequest
        1         0         0  UnsupportedControlFlow: property Rtsp.RtspListener
        1         0         0  UnsupportedControlFlow: property SIPSorcery.Net.RTCPHeader
        1         1         0  UnsupportedControlFlow: property StackExchange.Redis.ConnectionFailedEventArgs
        1         1         0  UnsupportedControlFlow: property StackExchange.Redis.HashSlotMovedEventArgs
        2         2         0  UnsupportedControlFlow: property System.Collections.Generic.Dictionary
        0         0         1  UnsupportedControlFlow: property System.Collections.Generic.KeyValuePair
        1         1         0  UnsupportedControlFlow: property System.Collections.IDictionaryEnumerator
        1         1         0  UnsupportedControlFlow: property System.Collections.Specialized.NotifyCollectionChangedEventArgs
        2         1         0  UnsupportedControlFlow: property System.Data.DataRow
        6         0         0  UnsupportedControlFlow: property System.Dynamic.UnaryOperationBinder
        1         1         0  UnsupportedControlFlow: property System.Linq.Expressions.ConstantExpression
        0         0         4  UnsupportedControlFlow: property System.Net.IPNetwork
        6         6         0  UnsupportedControlFlow: property System.Net.Sockets.SocketException
        1         1         0  UnsupportedControlFlow: property System.Reflection.Metadata.EntityHandle
        1         0         0  UnsupportedControlFlow: property System.Text.RegularExpressions.GroupCollection
        1         0         0  UnsupportedControlFlow: property System.TimeSpan
       16        16         0  UnsupportedControlFlow: property System.Xml.Linq.XDocument
       88        80        61  UnsupportedControlFlow: property source class
        6         0         0  UnsupportedControlFlow: property source class static
       11         9         1  UnsupportedControlFlow: property source struct
      433       433         2  UnsupportedControlFlow: ref local
        1         1         0  UnsupportedControlFlow: type pattern on class [constant,declaration,list,property,recursive]
        2         2         0  UnsupportedControlFlow: type pattern on interface [constant,or,property,recursive]
       20        18         0  UnsupportedControlFlow: type pattern on interface [constant,property,recursive]
```

### `UnsupportedInvocationShape`

```text
  Methods      Sole     Other  Reason
        3         3         0  UnsupportedInvocationShape: Await of System_Object
        5         5         0  UnsupportedInvocationShape: Await of array
       75        53        11  UnsupportedInvocationShape: InterpolatedString of System_String
        2         2         1  UnsupportedInvocationShape: SimpleAssignment of class to field of this
        2         0         0  UnsupportedInvocationShape: SimpleAssignment of class to local
        1         1         0  UnsupportedInvocationShape: SimpleAssignment of class to parameter
        4         4         0  UnsupportedInvocationShape: SimpleAssignment of class to property source auto
        1         0         0  UnsupportedInvocationShape: SimpleAssignment of interface to property source auto
        1         0         0  UnsupportedInvocationShape: SimpleAssignment of struct to local
        6         1         2  UnsupportedInvocationShape: call Dapper.SqlMapper static
        6         3         0  UnsupportedInvocationShape: call Dapper.SqlMapper static generic
        5         3         0  UnsupportedInvocationShape: call Microsoft.Extensions.Configuration.ConfigurationBinder static
        2         2         0  UnsupportedInvocationShape: call Microsoft.Extensions.Configuration.ConfigurationBinder static generic
        8         6         0  UnsupportedInvocationShape: call Microsoft.Extensions.DependencyInjection.OpenApiServiceCollectionExtensions static
        1         1         0  UnsupportedInvocationShape: call Microsoft.Extensions.DependencyInjection.OptionsBuilderConfigurationExtensions static generic
        3         1         0  UnsupportedInvocationShape: call Microsoft.Extensions.DependencyInjection.OptionsConfigurationServiceCollectionExtensions static generic
        4         4         0  UnsupportedInvocationShape: call ReactiveUI.Binding.ReactiveUIBindingExtensions static generic
        1         1         0  UnsupportedInvocationShape: call System.Collections.Generic.ICollection interface
        1         1         0  UnsupportedInvocationShape: call System.Collections.Generic.List instance
        1         1         0  UnsupportedInvocationShape: call System.Linq.Enumerable static generic
       63        46         3  UnsupportedInvocationShape: call source class instance
       77        56         2  UnsupportedInvocationShape: call source class instance [same-type]
        1         1         1  UnsupportedInvocationShape: call source class instance [throws]
       20        18         1  UnsupportedInvocationShape: call source class instance [throws] [same-type]
        4         4         0  UnsupportedInvocationShape: call source class instance [type-initializer]
        3         3         0  UnsupportedInvocationShape: call source class instance generic
       55        55         0  UnsupportedInvocationShape: call source class instance generic [same-type]
        2         2         0  UnsupportedInvocationShape: call source class instance ref/out [same-type]
        1         1         0  UnsupportedInvocationShape: call source class instance ref/out [type-initializer]
       14         8         5  UnsupportedInvocationShape: call source class static
        4         0         2  UnsupportedInvocationShape: call source class static [same-type]
       36        32         0  UnsupportedInvocationShape: call source class static [throws]
        6         6         0  UnsupportedInvocationShape: call source class static [throws] [same-type]
        7         1         0  UnsupportedInvocationShape: call source class static generic
        1         1         0  UnsupportedInvocationShape: call source class static generic [type-initializer]
        2         2         0  UnsupportedInvocationShape: call source class static generic [type-initializer] [throws]
       21        20         0  UnsupportedInvocationShape: call source class virtual [same-type]
        1         0         0  UnsupportedInvocationShape: field source class static
       85        72         0  UnsupportedInvocationShape: new source class
        1         0         0  UnsupportedInvocationShape: property source class static
```

### `UnsupportedMutation`

```text
  Methods      Sole     Other  Reason
        8         0         0  UnsupportedMutation: CompoundAssignment of System_IntPtr to local
        7         0         0  UnsupportedMutation: CompoundAssignment of System_IntPtr to parameter
       41         0         0  UnsupportedMutation: CompoundAssignment of System_UIntPtr to local
        1         0         0  UnsupportedMutation: CompoundAssignment of class to field of another object
       27        25         0  UnsupportedMutation: CompoundAssignment of class to field of this
       36        33         0  UnsupportedMutation: CompoundAssignment of class to local
        2         2         0  UnsupportedMutation: CompoundAssignment of class to property source auto
        1         0         0  UnsupportedMutation: CompoundAssignment of delegate to local
       30        29         0  UnsupportedMutation: CompoundAssignment of delegate to parameter
       36        36         2  UnsupportedMutation: CompoundAssignment of delegate to property source auto
        3         1         3  UnsupportedMutation: CompoundAssignment of delegate to static field
        2         1         0  UnsupportedMutation: CompoundAssignment of enum to local
        7         7         0  UnsupportedMutation: CompoundAssignment of enum to property metadata virtual
       23        16         0  UnsupportedMutation: CompoundAssignment of nullable to local
        2         2         0  UnsupportedMutation: CompoundAssignment of nullable to parameter
       45        15         2  UnsupportedMutation: CompoundAssignment of struct to array element
        8         0         0  UnsupportedMutation: CompoundAssignment of struct to field of a struct value
        3         0         0  UnsupportedMutation: CompoundAssignment of struct to indexer
      253       182        48  UnsupportedMutation: CompoundAssignment of struct to local
       45        36         0  UnsupportedMutation: CompoundAssignment of struct to parameter
        9         5         0  UnsupportedMutation: CompoundAssignment of type parameter to array element
       21         4         0  UnsupportedMutation: CompoundAssignment of type parameter to local
       38        20         0  UnsupportedMutation: CompoundAssignment of type parameter to parameter
        2         0         0  UnsupportedMutation: Decrement of System_IntPtr to local
        4         0         0  UnsupportedMutation: Decrement of class to local
        9         0         0  UnsupportedMutation: Decrement of struct to local
        4         2         0  UnsupportedMutation: Decrement of struct to parameter
       28         6         0  UnsupportedMutation: Increment of System_IntPtr to local
        1         0         0  UnsupportedMutation: Increment of System_IntPtr to parameter
       61         0         1  UnsupportedMutation: Increment of System_UIntPtr to local
       28        21        16  UnsupportedMutation: Increment of class to local
        1         0         0  UnsupportedMutation: Increment of enum to property source virtual auto
       71        34         0  UnsupportedMutation: Increment of struct to local
        6         2         0  UnsupportedMutation: Increment of struct to parameter
```

### `UnsupportedOperationKind`

```text
  Methods      Sole     Other  Reason
       25        19         0  UnsupportedOperationKind: AddressOf of function pointer
       35        17         8  UnsupportedOperationKind: AddressOf of pointer
    7,599     5,418     2,511  UnsupportedOperationKind: AnonymousFunction
        1         1         0  UnsupportedOperationKind: AnonymousObjectCreation of class
       35        35         0  UnsupportedOperationKind: ArrayCreation of array [initializer,System_Double elements,multi-dimensional]
        0         0         9  UnsupportedOperationKind: ArrayCreation of array [initializer,System_Double elements]
       84        84         0  UnsupportedOperationKind: ArrayCreation of array [initializer,System_IDisposable elements]
        7         5         0  UnsupportedOperationKind: ArrayCreation of array [initializer,System_Int32 elements,multi-dimensional]
        0         0         1  UnsupportedOperationKind: ArrayCreation of array [initializer,System_Int32 elements]
        2         0         0  UnsupportedOperationKind: ArrayCreation of array [initializer,System_Int64 elements,multi-dimensional]
        1         1         0  UnsupportedOperationKind: ArrayCreation of array [initializer,System_Object elements,multi-dimensional]
       70        67         1  UnsupportedOperationKind: ArrayCreation of array [initializer,System_Object elements]
        1         0         0  UnsupportedOperationKind: ArrayCreation of array [initializer,System_RuntimeTypeHandle elements]
        2         2         5  UnsupportedOperationKind: ArrayCreation of array [initializer,System_Single elements,multi-dimensional]
        3         2         0  UnsupportedOperationKind: ArrayCreation of array [initializer,System_String elements,multi-dimensional]
       99        80        57  UnsupportedOperationKind: ArrayCreation of array [initializer,System_String elements]
        3         3         0  UnsupportedOperationKind: ArrayCreation of array [initializer,System_UInt16 elements,multi-dimensional]
       51        34         1  UnsupportedOperationKind: ArrayCreation of array [initializer,array elements]
      336       269       161  UnsupportedOperationKind: ArrayCreation of array [initializer,class elements]
        0         0         1  UnsupportedOperationKind: ArrayCreation of array [initializer,delegate elements]
       33        28         5  UnsupportedOperationKind: ArrayCreation of array [initializer,interface elements]
       22        17         1  UnsupportedOperationKind: ArrayCreation of array [initializer,nullable elements]
      333       266        60  UnsupportedOperationKind: ArrayCreation of array [initializer,struct elements]
       58        54        15  UnsupportedOperationKind: ArrayCreation of array [initializer,type parameter elements]
       11         9         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Boolean elements,multi-dimensional]
        1         0         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Boolean elements]
       18        12         5  UnsupportedOperationKind: ArrayCreation of array [sized,System_Byte elements,multi-dimensional]
      401       294         8  UnsupportedOperationKind: ArrayCreation of array [sized,System_Byte elements]
        3         0         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Char elements,multi-dimensional]
       24        10         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Char elements]
        1         0         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_DateTime elements]
        3         3         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Decimal elements,multi-dimensional]
       73        56         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Double elements,multi-dimensional]
        7         5         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Double elements]
        3         0         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Int16 elements]
       37        18         3  UnsupportedOperationKind: ArrayCreation of array [sized,System_Int32 elements,multi-dimensional]
        3         2         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Int32 elements]
        4         4         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Int64 elements,multi-dimensional]
       13         1         1  UnsupportedOperationKind: ArrayCreation of array [sized,System_Int64 elements]
        5         1         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_IntPtr elements]
       19        13         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Object elements,multi-dimensional]
        6         2         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Object elements]
        8         7         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_Single elements,multi-dimensional]
       11         9         2  UnsupportedOperationKind: ArrayCreation of array [sized,System_Single elements]
        5         4         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_String elements,multi-dimensional]
        7         1         2  UnsupportedOperationKind: ArrayCreation of array [sized,System_String elements]
        2         1         0  UnsupportedOperationKind: ArrayCreation of array [sized,System_UInt16 elements,multi-dimensional]
        9         4         2  UnsupportedOperationKind: ArrayCreation of array [sized,System_UInt32 elements]
        1         0         1  UnsupportedOperationKind: ArrayCreation of array [sized,System_UInt64 elements]
       19         4         5  UnsupportedOperationKind: ArrayCreation of array [sized,class elements,multi-dimensional]
       26        24         2  UnsupportedOperationKind: ArrayCreation of array [sized,class elements]
        1         0         0  UnsupportedOperationKind: ArrayCreation of array [sized,enum elements,multi-dimensional]
        1         0         2  UnsupportedOperationKind: ArrayCreation of array [sized,enum elements]
        6         6         0  UnsupportedOperationKind: ArrayCreation of array [sized,interface elements]
        9         4         0  UnsupportedOperationKind: ArrayCreation of array [sized,nullable elements,multi-dimensional]
        1         1         0  UnsupportedOperationKind: ArrayCreation of array [sized,nullable elements]
        6         0         6  UnsupportedOperationKind: ArrayCreation of array [sized,struct elements,multi-dimensional]
       31        11        13  UnsupportedOperationKind: ArrayCreation of array [sized,struct elements]
       25         6         0  UnsupportedOperationKind: ArrayCreation of array [sized,type parameter elements,multi-dimensional]
       11         1         2  UnsupportedOperationKind: ArrayCreation of array [sized,type parameter elements]
        2         2         0  UnsupportedOperationKind: ArrayElementReference of System_Boolean
       39        33        10  UnsupportedOperationKind: ArrayElementReference of System_Byte
        4         2         6  UnsupportedOperationKind: ArrayElementReference of System_Char
       11         0         0  UnsupportedOperationKind: ArrayElementReference of System_DateTime
       14         9         0  UnsupportedOperationKind: ArrayElementReference of System_Int32
       54        26         1  UnsupportedOperationKind: ArrayElementReference of System_Int64
        5         5         0  UnsupportedOperationKind: ArrayElementReference of System_IntPtr
       12         1         0  UnsupportedOperationKind: ArrayElementReference of System_Object
        2         0         0  UnsupportedOperationKind: ArrayElementReference of System_Single
       20         6         1  UnsupportedOperationKind: ArrayElementReference of System_String
       10         4         0  UnsupportedOperationKind: ArrayElementReference of System_UInt32
       13        10         0  UnsupportedOperationKind: ArrayElementReference of System_UInt64
        2         0         1  UnsupportedOperationKind: ArrayElementReference of array
       58        21         1  UnsupportedOperationKind: ArrayElementReference of class
        2         1         0  UnsupportedOperationKind: ArrayElementReference of interface
        4         3         0  UnsupportedOperationKind: ArrayElementReference of nullable
      383        70         6  UnsupportedOperationKind: ArrayElementReference of struct
       12         1         1  UnsupportedOperationKind: ArrayElementReference of type parameter
       48        47         0  UnsupportedOperationKind: ArrayInitializer
      157        72         1  UnsupportedOperationKind: Await of System_Boolean
        1         0         0  UnsupportedOperationKind: Await of System_DateTime
        1         0         0  UnsupportedOperationKind: Await of System_IDisposable
      195        65         0  UnsupportedOperationKind: Await of System_Int32
       28        11         0  UnsupportedOperationKind: Await of System_Int64
       18        11         0  UnsupportedOperationKind: Await of System_Object
      183        67         9  UnsupportedOperationKind: Await of System_String
        1         0         0  UnsupportedOperationKind: Await of System_UInt32
        2         2         0  UnsupportedOperationKind: Await of System_UInt64
      699       261        82  UnsupportedOperationKind: Await of System_Void
      112        83         0  UnsupportedOperationKind: Await of array
      745       369         9  UnsupportedOperationKind: Await of class
       13         6         0  UnsupportedOperationKind: Await of dynamic
       13         9         0  UnsupportedOperationKind: Await of enum
      139        93         1  UnsupportedOperationKind: Await of interface
       13         7         0  UnsupportedOperationKind: Await of nullable
      146        84         5  UnsupportedOperationKind: Await of struct
       61        56         0  UnsupportedOperationKind: Await of type parameter
        6         1         1  UnsupportedOperationKind: BinaryPattern
        7         1         0  UnsupportedOperationKind: Coalesce of System_String
        1         1        26  UnsupportedOperationKind: Coalesce of array
        1         1         0  UnsupportedOperationKind: CoalesceAssignment of System_Double to array element
        1         1         0  UnsupportedOperationKind: CoalesceAssignment of System_Int32 to array element
        1         1         0  UnsupportedOperationKind: CoalesceAssignment of System_Int32 to field of this struct
        2         0         0  UnsupportedOperationKind: CoalesceAssignment of System_String to field of a struct value
        1         0         0  UnsupportedOperationKind: CoalesceAssignment of System_String to field of this struct
        2         0         0  UnsupportedOperationKind: CoalesceAssignment of System_String to property source struct explicit
        9         0         2  UnsupportedOperationKind: CoalesceAssignment of array to field of this struct
        2         0         0  UnsupportedOperationKind: CoalesceAssignment of array to property source struct explicit
        0         0         1  UnsupportedOperationKind: CoalesceAssignment of array to static field
       30        18         1  UnsupportedOperationKind: CoalesceAssignment of class to array element
       16        15         0  UnsupportedOperationKind: CoalesceAssignment of class to field of a struct value
       30        18         8  UnsupportedOperationKind: CoalesceAssignment of class to field of this
       33        21        13  UnsupportedOperationKind: CoalesceAssignment of class to field of this struct
        3         2         0  UnsupportedOperationKind: CoalesceAssignment of class to indexer
        2         2         0  UnsupportedOperationKind: CoalesceAssignment of class to property source explicit
        3         0         0  UnsupportedOperationKind: CoalesceAssignment of class to property source struct auto
        1         1         6  UnsupportedOperationKind: CoalesceAssignment of class to static field
        8         8         6  UnsupportedOperationKind: CoalesceAssignment of class to static property
        1         1         0  UnsupportedOperationKind: CoalesceAssignment of delegate to indexer
        7         0         0  UnsupportedOperationKind: CoalesceAssignment of delegate to static property
        3         3         0  UnsupportedOperationKind: CoalesceAssignment of enum to array element
        1         0         0  UnsupportedOperationKind: CoalesceAssignment of enum to field of a struct value
        1         1         0  UnsupportedOperationKind: CoalesceAssignment of enum to indexer
        2         2         0  UnsupportedOperationKind: CoalesceAssignment of interface to array element
        2         0         0  UnsupportedOperationKind: CoalesceAssignment of interface to field of this
        2         2         0  UnsupportedOperationKind: CoalesceAssignment of interface to property source interface virtual auto
        6         0        12  UnsupportedOperationKind: CoalesceAssignment of interface to static field
       33        24         0  UnsupportedOperationKind: CoalesceAssignment of interface to static property
        1         0         0  UnsupportedOperationKind: CoalesceAssignment of struct to field of a struct value
        0         0        10  UnsupportedOperationKind: CoalesceAssignment of type parameter to array element
        1         1         6  UnsupportedOperationKind: CoalesceAssignment of type parameter to field of this
      292       258        42  UnsupportedOperationKind: CollectionExpression of array [empty]
       43        29         6  UnsupportedOperationKind: CollectionExpression of array [spread]
      118        55        36  UnsupportedOperationKind: CollectionExpression of class [elements]
      303       259        16  UnsupportedOperationKind: CollectionExpression of class [empty]
      218       176         8  UnsupportedOperationKind: CollectionExpression of class [spread]
       43        31        46  UnsupportedOperationKind: CollectionExpression of interface [empty]
       56        39        32  UnsupportedOperationKind: CollectionExpression of interface [spread]
      490       299       205  UnsupportedOperationKind: CollectionExpression of struct [elements]
       62        42         3  UnsupportedOperationKind: CollectionExpression of struct [empty]
      103        84         1  UnsupportedOperationKind: CollectionExpression of struct [spread]
        3         2         0  UnsupportedOperationKind: ComplexElementInitializerExpression
        1         0         0  UnsupportedOperationKind: CompoundAssignment of System_Boolean to array element
        9         7         2  UnsupportedOperationKind: CompoundAssignment of System_Boolean to field of another object
        0         0         3  UnsupportedOperationKind: CompoundAssignment of System_Boolean to field of this
        2         1         0  UnsupportedOperationKind: CompoundAssignment of System_Boolean to field of this struct
       10         9         0  UnsupportedOperationKind: CompoundAssignment of System_Boolean to indexer
        1         0         0  UnsupportedOperationKind: CompoundAssignment of System_Boolean to property metadata
        8         7         0  UnsupportedOperationKind: CompoundAssignment of System_Boolean to property source auto
        0         0         3  UnsupportedOperationKind: CompoundAssignment of System_Boolean to property source explicit
        2         0         0  UnsupportedOperationKind: CompoundAssignment of System_Boolean to static field
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_Byte to ImplicitIndexerReference
        1         0         0  UnsupportedOperationKind: CompoundAssignment of System_Byte to None
        9         2         0  UnsupportedOperationKind: CompoundAssignment of System_Byte to array element
        1         0         0  UnsupportedOperationKind: CompoundAssignment of System_Byte to field of a struct value
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_Byte to field of another object
        0         0         1  UnsupportedOperationKind: CompoundAssignment of System_Byte to field of this struct
        6         6         0  UnsupportedOperationKind: CompoundAssignment of System_Byte to indexer
        0         0        16  UnsupportedOperationKind: CompoundAssignment of System_Byte to local
       33        19         0  UnsupportedOperationKind: CompoundAssignment of System_Byte to property metadata struct
        3         2         0  UnsupportedOperationKind: CompoundAssignment of System_DateTime to field of this
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_DateTime to static field
        4         3         0  UnsupportedOperationKind: CompoundAssignment of System_DateTime to static property
        3         0         0  UnsupportedOperationKind: CompoundAssignment of System_Decimal to field of a struct value
        4         4         0  UnsupportedOperationKind: CompoundAssignment of System_Decimal to indexer
       10        10         0  UnsupportedOperationKind: CompoundAssignment of System_Decimal to property metadata
        2         1         0  UnsupportedOperationKind: CompoundAssignment of System_Decimal to property metadata virtual
       12        10         0  UnsupportedOperationKind: CompoundAssignment of System_Decimal to property source auto
       15         3         0  UnsupportedOperationKind: CompoundAssignment of System_Decimal to property source explicit
        8         8         0  UnsupportedOperationKind: CompoundAssignment of System_Decimal to property source virtual auto
        3         3         0  UnsupportedOperationKind: CompoundAssignment of System_Decimal to property source virtual explicit
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_Double to InlineArrayAccess
        9         3         0  UnsupportedOperationKind: CompoundAssignment of System_Double to array element
       44        24         0  UnsupportedOperationKind: CompoundAssignment of System_Double to field of a struct value
        2         1         0  UnsupportedOperationKind: CompoundAssignment of System_Double to field of another object
       93        16         0  UnsupportedOperationKind: CompoundAssignment of System_Double to field of this struct
      102        87         9  UnsupportedOperationKind: CompoundAssignment of System_Double to indexer
       17        13         0  UnsupportedOperationKind: CompoundAssignment of System_Double to property metadata
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_Double to property metadata interface virtual
       96        78         0  UnsupportedOperationKind: CompoundAssignment of System_Double to property metadata struct
        3         3         0  UnsupportedOperationKind: CompoundAssignment of System_Double to property source auto
       32        30         5  UnsupportedOperationKind: CompoundAssignment of System_Double to property source explicit
        5         0         0  UnsupportedOperationKind: CompoundAssignment of System_Double to property source struct auto
       48        18         0  UnsupportedOperationKind: CompoundAssignment of System_Double to property source struct explicit
       24        24         0  UnsupportedOperationKind: CompoundAssignment of System_Double to property source virtual explicit
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_Double to static field
       45        27         0  UnsupportedOperationKind: CompoundAssignment of System_Int16 to field of a struct value
       25        12         0  UnsupportedOperationKind: CompoundAssignment of System_Int16 to field of another object
        5         5         0  UnsupportedOperationKind: CompoundAssignment of System_Int16 to indexer
        5         0         0  UnsupportedOperationKind: CompoundAssignment of System_Int32 to Invocation
        5         3         0  UnsupportedOperationKind: CompoundAssignment of System_Int32 to array element
       72        21         0  UnsupportedOperationKind: CompoundAssignment of System_Int32 to field of a struct value
      121        69         4  UnsupportedOperationKind: CompoundAssignment of System_Int32 to field of another object
        0         0        13  UnsupportedOperationKind: CompoundAssignment of System_Int32 to field of this
      341       227        12  UnsupportedOperationKind: CompoundAssignment of System_Int32 to field of this struct
       63        51         1  UnsupportedOperationKind: CompoundAssignment of System_Int32 to indexer
        4         0         0  UnsupportedOperationKind: CompoundAssignment of System_Int32 to local
        2         2         0  UnsupportedOperationKind: CompoundAssignment of System_Int32 to parameter
        3         3         0  UnsupportedOperationKind: CompoundAssignment of System_Int32 to property metadata
       14        10         0  UnsupportedOperationKind: CompoundAssignment of System_Int32 to property metadata struct
       43        28        12  UnsupportedOperationKind: CompoundAssignment of System_Int32 to property source auto
        2         0         4  UnsupportedOperationKind: CompoundAssignment of System_Int32 to property source explicit
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_Int32 to property source interface virtual auto
      239        75        10  UnsupportedOperationKind: CompoundAssignment of System_Int32 to property source struct auto
       27        18         5  UnsupportedOperationKind: CompoundAssignment of System_Int32 to property source struct explicit
       13        12         0  UnsupportedOperationKind: CompoundAssignment of System_Int32 to static field
        3         3         0  UnsupportedOperationKind: CompoundAssignment of System_Int32 to static property
        5         0         0  UnsupportedOperationKind: CompoundAssignment of System_Int64 to None
       16         1         0  UnsupportedOperationKind: CompoundAssignment of System_Int64 to field of a struct value
       56        28         0  UnsupportedOperationKind: CompoundAssignment of System_Int64 to field of another object
        0         0         2  UnsupportedOperationKind: CompoundAssignment of System_Int64 to field of this
       58        50        68  UnsupportedOperationKind: CompoundAssignment of System_Int64 to field of this struct
       10         8         0  UnsupportedOperationKind: CompoundAssignment of System_Int64 to indexer
       17         0         0  UnsupportedOperationKind: CompoundAssignment of System_Int64 to local
        1         0         0  UnsupportedOperationKind: CompoundAssignment of System_Int64 to property metadata
       36        18         0  UnsupportedOperationKind: CompoundAssignment of System_Int64 to property source auto
       35         0         0  UnsupportedOperationKind: CompoundAssignment of System_Int64 to property source struct auto
        2         2         0  UnsupportedOperationKind: CompoundAssignment of System_Object to indexer
        1         0         0  UnsupportedOperationKind: CompoundAssignment of System_Object to property metadata
        1         0         0  UnsupportedOperationKind: CompoundAssignment of System_Single to array element
      100        31         5  UnsupportedOperationKind: CompoundAssignment of System_Single to field of a struct value
        2         1         0  UnsupportedOperationKind: CompoundAssignment of System_Single to field of another object
       36        28         0  UnsupportedOperationKind: CompoundAssignment of System_Single to field of this struct
        4         1         0  UnsupportedOperationKind: CompoundAssignment of System_Single to indexer
        1         0         0  UnsupportedOperationKind: CompoundAssignment of System_Single to local
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_Single to property metadata struct
        2         0         0  UnsupportedOperationKind: CompoundAssignment of System_Single to property source auto
        7         6         0  UnsupportedOperationKind: CompoundAssignment of System_Single to property source explicit
        7         5         0  UnsupportedOperationKind: CompoundAssignment of System_String to ImplicitIndexerReference
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_String to array element
        2         0         0  UnsupportedOperationKind: CompoundAssignment of System_String to field of a struct value
       10         2         0  UnsupportedOperationKind: CompoundAssignment of System_String to field of another object
        0         0        10  UnsupportedOperationKind: CompoundAssignment of System_String to field of this
        1         0         0  UnsupportedOperationKind: CompoundAssignment of System_String to field of this struct
        3         3         0  UnsupportedOperationKind: CompoundAssignment of System_String to property metadata
        9         9         0  UnsupportedOperationKind: CompoundAssignment of System_String to property metadata struct
       25        14         0  UnsupportedOperationKind: CompoundAssignment of System_String to property source auto
        1         1         4  UnsupportedOperationKind: CompoundAssignment of System_String to property source explicit
        1         0         0  UnsupportedOperationKind: CompoundAssignment of System_UInt16 to field of a struct value
       16         0         0  UnsupportedOperationKind: CompoundAssignment of System_UInt16 to field of another object
        2         2         0  UnsupportedOperationKind: CompoundAssignment of System_UInt16 to field of this struct
       12         0         0  UnsupportedOperationKind: CompoundAssignment of System_UInt32 to field of a struct value
       23         0         0  UnsupportedOperationKind: CompoundAssignment of System_UInt32 to field of another object
        0         0         3  UnsupportedOperationKind: CompoundAssignment of System_UInt32 to field of this
        3         3         2  UnsupportedOperationKind: CompoundAssignment of System_UInt32 to field of this struct
        2         2         0  UnsupportedOperationKind: CompoundAssignment of System_UInt32 to indexer
        1         0         0  UnsupportedOperationKind: CompoundAssignment of System_UInt32 to property source struct explicit
        4         0         0  UnsupportedOperationKind: CompoundAssignment of System_UInt64 to None
        1         0         0  UnsupportedOperationKind: CompoundAssignment of System_UInt64 to array element
       12         1         0  UnsupportedOperationKind: CompoundAssignment of System_UInt64 to field of a struct value
       21        18         0  UnsupportedOperationKind: CompoundAssignment of System_UInt64 to field of another object
       35        20         3  UnsupportedOperationKind: CompoundAssignment of System_UInt64 to field of this struct
        6         4         2  UnsupportedOperationKind: CompoundAssignment of System_UInt64 to indexer
        1         0         0  UnsupportedOperationKind: CompoundAssignment of System_UInt64 to property source auto
        1         1         0  UnsupportedOperationKind: CompoundAssignment of System_UInt64 to property source struct auto
        6         3         0  UnsupportedOperationKind: CompoundAssignment of System_UInt64 to property source struct explicit
        3         0         0  UnsupportedOperationKind: CompoundAssignment of class to array element
        2         0         0  UnsupportedOperationKind: CompoundAssignment of class to indexer
        6         0         0  UnsupportedOperationKind: CompoundAssignment of class to property metadata
      145       145         8  UnsupportedOperationKind: CompoundAssignment of class to property source explicit
       14         2        14  UnsupportedOperationKind: CompoundAssignment of delegate to field of another object
        0         0         4  UnsupportedOperationKind: CompoundAssignment of delegate to field of this
        6         6         0  UnsupportedOperationKind: CompoundAssignment of delegate to indexer
       30        30         2  UnsupportedOperationKind: CompoundAssignment of delegate to property metadata
       32        32         0  UnsupportedOperationKind: CompoundAssignment of delegate to property source auto
       15         8         3  UnsupportedOperationKind: CompoundAssignment of delegate to static field
        4         4         0  UnsupportedOperationKind: CompoundAssignment of delegate to static property
       46        12         0  UnsupportedOperationKind: CompoundAssignment of enum to field of a struct value
        1         0         0  UnsupportedOperationKind: CompoundAssignment of enum to field of another object
        4         4         3  UnsupportedOperationKind: CompoundAssignment of enum to field of this
       23         5        30  UnsupportedOperationKind: CompoundAssignment of enum to field of this struct
        1         1         0  UnsupportedOperationKind: CompoundAssignment of enum to indexer
        2         2         0  UnsupportedOperationKind: CompoundAssignment of enum to property metadata
        7         4         1  UnsupportedOperationKind: CompoundAssignment of enum to property metadata struct
       12        10         0  UnsupportedOperationKind: CompoundAssignment of enum to property source auto
        0         0         8  UnsupportedOperationKind: CompoundAssignment of enum to property source explicit
        0         0         1  UnsupportedOperationKind: CompoundAssignment of enum to property source struct auto
        4         4         0  UnsupportedOperationKind: CompoundAssignment of enum to property source struct explicit
        1         1         0  UnsupportedOperationKind: CompoundAssignment of enum to static property
        9         3         0  UnsupportedOperationKind: CompoundAssignment of nullable to field of another object
        6         5         1  UnsupportedOperationKind: CompoundAssignment of nullable to field of this
        4         3         0  UnsupportedOperationKind: CompoundAssignment of nullable to property metadata
       33        15         8  UnsupportedOperationKind: CompoundAssignment of nullable to property source auto
        3         2         0  UnsupportedOperationKind: CompoundAssignment of nullable to property source explicit
       42        36         0  UnsupportedOperationKind: CompoundAssignment of struct to InstanceReference
        1         1         0  UnsupportedOperationKind: CompoundAssignment of struct to Invocation
        3         2         0  UnsupportedOperationKind: CompoundAssignment of struct to array element
       13         0         6  UnsupportedOperationKind: CompoundAssignment of struct to field of a struct value
        2         0         2  UnsupportedOperationKind: CompoundAssignment of struct to field of another object
      200       125        11  UnsupportedOperationKind: CompoundAssignment of struct to field of this
       59        34         0  UnsupportedOperationKind: CompoundAssignment of struct to field of this struct
        5         2         0  UnsupportedOperationKind: CompoundAssignment of struct to indexer
        2         0         0  UnsupportedOperationKind: CompoundAssignment of struct to local
        3         1         0  UnsupportedOperationKind: CompoundAssignment of struct to property metadata
        2         0         0  UnsupportedOperationKind: CompoundAssignment of struct to property metadata struct
       29        26         1  UnsupportedOperationKind: CompoundAssignment of struct to property source auto
       16         8         2  UnsupportedOperationKind: CompoundAssignment of struct to property source explicit
        3         3         0  UnsupportedOperationKind: CompoundAssignment of struct to property source interface virtual auto
        1         0         0  UnsupportedOperationKind: CompoundAssignment of struct to property source struct explicit
       24        12         0  UnsupportedOperationKind: CompoundAssignment of struct to property source virtual auto
        1         1         0  UnsupportedOperationKind: CompoundAssignment of struct to static field
        2         0         0  UnsupportedOperationKind: CompoundAssignment of type parameter to Invocation
       20        11         2  UnsupportedOperationKind: Conditional of System_String
        1         1        10  UnsupportedOperationKind: Conditional of array
        5         0         1  UnsupportedOperationKind: Conditional of class
        2         0         0  UnsupportedOperationKind: Conditional of nullable
       14         0         0  UnsupportedOperationKind: Conditional of struct
        0         0         3  UnsupportedOperationKind: ConditionalAccess of System_String
        8         5         3  UnsupportedOperationKind: ConditionalAccess of array
        7         5         0  UnsupportedOperationKind: ConditionalAccess of nullable
        0         0       916  UnsupportedOperationKind: ConstructorBodyOperation
       97        30         3  UnsupportedOperationKind: DeclarationExpression of struct
       44        20         0  UnsupportedOperationKind: DeclarationPattern
        1         0         0  UnsupportedOperationKind: DeconstructionAssignment of struct from long tuple to discard,local
        5         1         0  UnsupportedOperationKind: DeconstructionAssignment of struct from long tuple to local
        1         1         0  UnsupportedOperationKind: DeconstructionAssignment of struct from metadata class to discard,local,property source auto
        2         2         0  UnsupportedOperationKind: DeconstructionAssignment of struct from metadata class to discard,property source auto
        1         1         0  UnsupportedOperationKind: DeconstructionAssignment of struct from metadata struct to local,property metadata
       30        14         1  UnsupportedOperationKind: DeconstructionAssignment of struct from source Deconstruct to discard,local
        6         0         0  UnsupportedOperationKind: DeconstructionAssignment of struct from source Deconstruct to field of this,local,property source auto
        4         4         0  UnsupportedOperationKind: DeconstructionAssignment of struct from source Deconstruct to field of this,parameter
      101        70         0  UnsupportedOperationKind: DeconstructionAssignment of struct from source Deconstruct to local
       17        17         0  UnsupportedOperationKind: DeconstructionAssignment of struct from source Deconstruct to local,parameter
        0         0        14  UnsupportedOperationKind: DeconstructionAssignment of struct from source Deconstruct to property source explicit
      116        61         2  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to array element
        3         0         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to array element,discard
        3         0         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to array element,local
        1         1         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to discard,field of this
        2         0         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to discard,field of this,local
      851        66         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to discard,local
        1         1         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to discard,parameter
        7         5         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to discard,property source auto
        2         1         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of a struct value
        3         0         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of a struct value,parameter
        7         1         5  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of another object
        1         0         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of another object,field of this
        3         2         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of another object,field of this,local
      108        83        80  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of this
        1         1         2  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of this struct
        7         2         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of this,local
        2         2         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of this,parameter
        1         0         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of this,property source auto
        1         1         5  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of this,property source explicit
        0         0         1  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of this,property source virtual explicit
       63        59         2  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to indexer
        3         3         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to indexer,local
      203        82         7  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to local
       10         8         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to local,parameter
       11         7         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to local,property source auto
        2         0         9  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to local,property source explicit
       34        26         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to parameter
       45        36         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to property metadata
        1         1         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to property metadata struct
        1         1         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to property metadata virtual,property source explicit
        3         3         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to property metadata,property metadata virtual
       29        16        10  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to property source auto
        0         0         2  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to property source auto init
        0         0         1  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to property source auto,property source explicit
        8         8        26  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to property source explicit
        0         0         2  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to property source explicit,property source virtual explicit
        0         0         1  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to property source struct auto
        0         0         5  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to property source struct explicit
        4         3         3  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to static field
        2         2         0  UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to static property
        1         0         0  UnsupportedOperationKind: Decrement of System_Double to field of this struct
        4         0         0  UnsupportedOperationKind: Decrement of System_Int16 to field of a struct value
       18         0         0  UnsupportedOperationKind: Decrement of System_Int16 to field of another object
        1         1         0  UnsupportedOperationKind: Decrement of System_Int16 to indexer
       18         2         0  UnsupportedOperationKind: Decrement of System_Int32 to field of a struct value
       11         8         0  UnsupportedOperationKind: Decrement of System_Int32 to field of another object
        6         6         0  UnsupportedOperationKind: Decrement of System_Int32 to field of this
       63        21         0  UnsupportedOperationKind: Decrement of System_Int32 to field of this struct
       50        43         0  UnsupportedOperationKind: Decrement of System_Int32 to indexer
        2         0         0  UnsupportedOperationKind: Decrement of System_Int32 to local
       11         0         0  UnsupportedOperationKind: Decrement of System_Int32 to property metadata struct
       30        16         4  UnsupportedOperationKind: Decrement of System_Int32 to property source auto
      286        45         3  UnsupportedOperationKind: Decrement of System_Int32 to property source struct auto
       20         3         0  UnsupportedOperationKind: Decrement of System_Int32 to property source struct explicit
       20         8         3  UnsupportedOperationKind: Decrement of System_Int32 to static field
        1         0         0  UnsupportedOperationKind: Decrement of System_Int64 to field of a struct value
        7         3         0  UnsupportedOperationKind: Decrement of System_Int64 to field of another object
        2         0         0  UnsupportedOperationKind: Decrement of System_Int64 to local
        1         0         0  UnsupportedOperationKind: Decrement of System_UInt16 to None
        1         0         0  UnsupportedOperationKind: Decrement of System_UInt16 to field of a struct value
        1         0         0  UnsupportedOperationKind: Decrement of System_UInt16 to field of another object
        3         3         0  UnsupportedOperationKind: Decrement of nullable to field of another object
        3         3         0  UnsupportedOperationKind: Decrement of nullable to property source explicit
        5         5         0  UnsupportedOperationKind: DelegateCreation of System_AsyncCallback
      138       121        21  UnsupportedOperationKind: DelegateCreation of delegate
        6         1         0  UnsupportedOperationKind: DynamicIndexerAccess of dynamic
      513       259         5  UnsupportedOperationKind: DynamicInvocation of dynamic
      122        22         7  UnsupportedOperationKind: DynamicMemberReference of dynamic
       16         5         1  UnsupportedOperationKind: DynamicObjectCreation of class
       35        28        13  UnsupportedOperationKind: EventAssignment of System_Void
        8         4         0  UnsupportedOperationKind: EventReference of delegate
        2         2         6  UnsupportedOperationKind: FromClause
       76        75         0  UnsupportedOperationKind: FunctionPointerInvocation of System_Boolean
        3         3         0  UnsupportedOperationKind: FunctionPointerInvocation of System_Byte
        2         1         0  UnsupportedOperationKind: FunctionPointerInvocation of System_Double
      409       238         8  UnsupportedOperationKind: FunctionPointerInvocation of System_Int32
        1         1         0  UnsupportedOperationKind: FunctionPointerInvocation of System_Int64
       42        40         0  UnsupportedOperationKind: FunctionPointerInvocation of System_IntPtr
        4         4         0  UnsupportedOperationKind: FunctionPointerInvocation of System_Object
        4         4         0  UnsupportedOperationKind: FunctionPointerInvocation of System_String
        4         3         0  UnsupportedOperationKind: FunctionPointerInvocation of System_UInt32
        1         1         0  UnsupportedOperationKind: FunctionPointerInvocation of System_UInt64
        1         1         0  UnsupportedOperationKind: FunctionPointerInvocation of System_UIntPtr
       51        38         0  UnsupportedOperationKind: FunctionPointerInvocation of System_Void
       98        93         0  UnsupportedOperationKind: FunctionPointerInvocation of enum
        1         1         0  UnsupportedOperationKind: FunctionPointerInvocation of interface
        8         8         0  UnsupportedOperationKind: FunctionPointerInvocation of nullable
      107       104         0  UnsupportedOperationKind: FunctionPointerInvocation of struct
       12         0         0  UnsupportedOperationKind: GenericName
      162       127         0  UnsupportedOperationKind: IdentifierName
        0         0         6  UnsupportedOperationKind: ImplicitIndexerReference of System_Char
        3         1         0  UnsupportedOperationKind: ImplicitIndexerReference of System_String
        2         0         0  UnsupportedOperationKind: Increment of System_Byte to field of another object
        1         1         0  UnsupportedOperationKind: Increment of System_Byte to indexer
        4         0         0  UnsupportedOperationKind: Increment of System_Int16 to field of a struct value
        6         0         0  UnsupportedOperationKind: Increment of System_Int16 to field of another object
        4         0         0  UnsupportedOperationKind: Increment of System_Int16 to field of this struct
        1         1         0  UnsupportedOperationKind: Increment of System_Int16 to indexer
        1         1         0  UnsupportedOperationKind: Increment of System_Int32 to ImplicitIndexerReference
        1         1         1  UnsupportedOperationKind: Increment of System_Int32 to Invocation
       60        26         1  UnsupportedOperationKind: Increment of System_Int32 to field of a struct value
       60        25         2  UnsupportedOperationKind: Increment of System_Int32 to field of another object
       16         9         4  UnsupportedOperationKind: Increment of System_Int32 to field of this
      470       173         1  UnsupportedOperationKind: Increment of System_Int32 to field of this struct
       87        65        10  UnsupportedOperationKind: Increment of System_Int32 to indexer
        5         0         0  UnsupportedOperationKind: Increment of System_Int32 to local
      124        87        10  UnsupportedOperationKind: Increment of System_Int32 to property source auto
        3         0         4  UnsupportedOperationKind: Increment of System_Int32 to property source explicit
      103        32         0  UnsupportedOperationKind: Increment of System_Int32 to property source struct auto
        9         9         1  UnsupportedOperationKind: Increment of System_Int32 to property source struct explicit
       21        15         9  UnsupportedOperationKind: Increment of System_Int32 to static field
        2         0         0  UnsupportedOperationKind: Increment of System_Int64 to array element
       13         3         0  UnsupportedOperationKind: Increment of System_Int64 to field of a struct value
       31        18         0  UnsupportedOperationKind: Increment of System_Int64 to field of another object
       19         1         0  UnsupportedOperationKind: Increment of System_Int64 to field of this struct
       20        20         6  UnsupportedOperationKind: Increment of System_Int64 to indexer
        2         0         0  UnsupportedOperationKind: Increment of System_Int64 to local
       22        19         0  UnsupportedOperationKind: Increment of System_Int64 to property source auto
        9         0         0  UnsupportedOperationKind: Increment of System_Int64 to property source struct auto
        1         0         0  UnsupportedOperationKind: Increment of System_UInt16 to field of a struct value
        2         0         0  UnsupportedOperationKind: Increment of System_UInt16 to field of another object
        2         0         0  UnsupportedOperationKind: Increment of System_UInt32 to field of this struct
        3         3         0  UnsupportedOperationKind: Increment of System_UInt32 to property source auto
        2         2         0  UnsupportedOperationKind: Increment of System_UInt32 to static field
        3         3         0  UnsupportedOperationKind: Increment of System_UInt64 to field of a struct value
        6         0         3  UnsupportedOperationKind: Increment of System_UInt64 to field of another object
        7         0         0  UnsupportedOperationKind: Increment of System_UInt64 to field of this struct
        9         4         0  UnsupportedOperationKind: Increment of nullable to property source auto
       18        11         0  UnsupportedOperationKind: Increment of struct to field of this
        0         0         2  UnsupportedOperationKind: Increment of struct to static field
        2         2         0  UnsupportedOperationKind: InlineArrayAccess of System_UInt16
        3         1         0  UnsupportedOperationKind: InlineArrayAccess of System_UInt32
        1         1         6  UnsupportedOperationKind: InlineArrayAccess of struct
      801       610       147  UnsupportedOperationKind: InstanceReference of struct
      226        15         6  UnsupportedOperationKind: InterpolatedString of System_String
      137        11        13  UnsupportedOperationKind: Interpolation
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Char [and,constant,declaration,not]
        4         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Double [and,declaration,relational]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Int32 [and,constant,declaration,not]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Int32 [and,constant,declaration,or]
        7         6         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Int32 [and,declaration,not,relational]
       81        55         2  UnsupportedOperationKind: IsPattern of System_Boolean on System_Int32 [and,declaration,relational]
       14         9         2  UnsupportedOperationKind: IsPattern of System_Boolean on System_Int32 [declaration]
        3         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Int32 [recursive]
        1         0         1  UnsupportedOperationKind: IsPattern of System_Boolean on System_Int64 [and,constant,declaration,not]
        5         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Int64 [and,declaration,relational]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_IntPtr [constant,or]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_IntPtr [or,relational]
        5         5         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [and,constant,declaration,property,recursive]
       45        41         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [and,declaration,not,type]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [and,declaration,not]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [and,declaration,relational]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [and,declaration]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [and,not,or,recursive,type]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [and,relational,type]
        4         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [constant,not,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [constant,or,property,recursive,type]
        3         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [constant,or,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [declaration,not,recursive,type]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [declaration,not,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [not,or,property,recursive,type]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_Object [not,property,recursive,relational]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_String [and,constant,declaration,not,or]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_String [and,constant,list,not,property,recursive,relational,slice]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_String [and,constant,not,or,property,recursive,relational]
        1         1         1  UnsupportedOperationKind: IsPattern of System_Boolean on System_String [and,list,relational,slice]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_String [constant,declaration,list,slice]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_String [declaration,list,not]
       10         6         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_String [declaration,list,slice]
        7         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_String [declaration,list]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_UInt16 [and,declaration,relational]
        3         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on System_UInt32 [and,constant,declaration,not]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,declaration,discard,list,not,or]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,declaration,list,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,declaration,list,slice]
        2         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,declaration,list]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,discard,list,not,slice]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,discard,list,or]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,discard,list]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,list,not,or]
        3         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,list,not,slice]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,list,null,property,recursive]
        6         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,list,or,slice]
        7         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,list,property,recursive]
       13         9         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,list,slice]
        4         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,list]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,not,null,or,property,recursive]
        5         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [constant,null,or,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [declaration,discard,list,not]
        2         0         1  UnsupportedOperationKind: IsPattern of System_Boolean on array [declaration,discard,list,slice]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [declaration,discard,list]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [declaration,list,not,slice]
       30        17         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [declaration,list,not]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [declaration,list,property,recursive,slice]
        6         6         1  UnsupportedOperationKind: IsPattern of System_Boolean on array [declaration,list,slice]
       19        10         2  UnsupportedOperationKind: IsPattern of System_Boolean on array [declaration,list]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [list,not,null,property,recursive]
        4         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [list,or,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [list,property,recursive,relational]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [list,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [list,recursive,slice]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [list,recursive]
        4         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [list]
       23        10         1  UnsupportedOperationKind: IsPattern of System_Boolean on array [not,null]
        8         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on array [null]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,constant,list,recursive,relational,slice]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,constant,not,null,or,property,recursive]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,constant,not,null,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,constant,not,or,property,recursive,type]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,constant,not,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,constant,or,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,declaration,not,or,type]
        4         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,declaration,not,type]
        3         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,declaration,or,property,recursive,type]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,declaration,property,recursive,relational]
        1         1         1  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,not,or,recursive,type]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,not,property,recursive,relational,type]
        4         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [and,not,recursive,type]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,declaration,discard,list,not,recursive]
        4         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,list,not,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,list,null,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,list,or]
        2         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,list,property,recursive,slice]
        6         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,list,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,list,recursive,slice]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,list,slice]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,list]
       11         8         1  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,not,null,or,property,recursive]
        4         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,not,null,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,not,or,property,recursive]
        3         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,not,property,recursive]
       18        16         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,null,or,property,recursive]
       15        10         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,or,property,recursive,type]
       13        12        10  UnsupportedOperationKind: IsPattern of System_Boolean on class [constant,or,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [declaration,discard,list,slice]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [declaration,discard,list]
        5         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [declaration,list,not,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [declaration,list,not,slice]
        3         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [declaration,list,not]
       11         8         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [declaration,list,slice]
       13         7         1  UnsupportedOperationKind: IsPattern of System_Boolean on class [declaration,list]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [discard,list,property,recursive,slice]
        3         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [list,not,null,property,recursive,type]
        6         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [list,not,null,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [list,not,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [list,null,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [list,property,recursive]
        3         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [list]
        3         1         2  UnsupportedOperationKind: IsPattern of System_Boolean on class [not,null,or,property,recursive,type]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [not,null,or,property,recursive]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [not,null,property,recursive]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [not,or,property,recursive,relational,type]
        8         2         2  UnsupportedOperationKind: IsPattern of System_Boolean on class [not,or,property,recursive,type]
        6         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [not,property,recursive,relational]
        6         6         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [not,property,recursive]
        3         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [null,or,property,recursive,type]
        2         2         1  UnsupportedOperationKind: IsPattern of System_Boolean on class [null,or,property,recursive]
        2         0         1  UnsupportedOperationKind: IsPattern of System_Boolean on class [or,property,recursive,relational,type]
        8         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [or,property,recursive,relational]
        9         5         0  UnsupportedOperationKind: IsPattern of System_Boolean on class [or,property,recursive,type]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on dynamic [declaration,not]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on enum [and,constant,declaration,not]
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
        3         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,declaration,list,property,recursive]
        3         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,list,not,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,list,null,or,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,list,or,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,list,property,recursive,relational]
        3         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,list,property,recursive,slice]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,list,property,recursive,type]
        1         0         1  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,list,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,list,slice]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,list]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,not,null,or,property,recursive]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,not,or,property,recursive,relational,type]
        6         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,not,or,property,recursive,type]
        3         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,not,or,property,recursive]
       28        28         1  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,null,or,property,recursive]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,or,property,recursive,relational,type]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,or,property,recursive,relational]
       13         9         3  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,or,property,recursive,type]
        8         8         2  UnsupportedOperationKind: IsPattern of System_Boolean on interface [constant,or,property,recursive]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [declaration,discard,list,not,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [declaration,discard,list,slice]
        7         5         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [declaration,discard,list]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [declaration,list,not,property,recursive,slice]
        4         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [declaration,list,not,property,recursive]
        6         6         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [declaration,list,not]
        3         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [declaration,list,property,recursive]
        3         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [declaration,list,slice]
       20         6         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [declaration,list]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [discard,list,not,slice]
        3         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [discard,list,slice]
        3         0         1  UnsupportedOperationKind: IsPattern of System_Boolean on interface [discard,list]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [list,not,null,or]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [list,not,type]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [list,not]
        0         0         1  UnsupportedOperationKind: IsPattern of System_Boolean on interface [list,null,or]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [list,null,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [list,property,recursive,slice]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [list,slice]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [list,type]
        7         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [list]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [not,null,property,recursive]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [null,or,property,recursive,type]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [null,or,property,recursive]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [or,property,recursive,relational,type]
        4         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [or,property,recursive,relational]
        6         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on interface [or,type]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [and,constant,declaration,not,or]
        2         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [and,constant,declaration,not]
        5         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [and,constant,not,recursive]
        7         7         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [and,declaration,not,relational]
       24        16         2  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [and,declaration,relational]
        1         0         1  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [and,property,recursive,relational]
       11         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [and,recursive,relational]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [and,relational,type]
        6         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [and,relational]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,declaration,discard,not,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,declaration,not,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,declaration,recursive]
        3         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,not,or,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,not,property,recursive,relational]
       34        23         4  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,not,property,recursive]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,not]
        1         1         2  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,null,or,property,recursive]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,null,or]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,or]
       54        48         9  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant,property,recursive]
        7         7         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [constant]
        3         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [declaration,discard,not,recursive]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [declaration,discard,recursive]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [declaration,not,property,recursive]
       10         6         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [declaration,not,recursive]
        3         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [declaration,property,recursive]
        9         3         1  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [declaration,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [declaration]
        3         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [discard,not,recursive]
        3         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [not,null,property,recursive]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [not,or,relational]
        7         6         1  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [not,property,recursive,relational]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [not,property,recursive]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [not,recursive]
        7         5         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [not,relational]
        5         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [null,or,relational]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [or,property,recursive,relational]
       10         4         1  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [or,relational]
       16         9         3  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [property,recursive,relational]
        5         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [property,recursive]
        3         3         0  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [recursive]
       40        28         5  UnsupportedOperationKind: IsPattern of System_Boolean on nullable [relational]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [and,constant,declaration,not,null,property,recursive]
        0         0         1  UnsupportedOperationKind: IsPattern of System_Boolean on struct [and,constant,list,not,or,relational,slice]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [and,constant,list,not,slice]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [and,declaration,property,recursive,relational]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,declaration,list,not,property,recursive]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,declaration,list,property,recursive,slice]
        4         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,declaration,list,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,discard,list,property,recursive,slice]
        1         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,list,not,or,slice]
        6         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,list,not,slice]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,list,or,property,recursive,slice]
        4         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,list,or,slice]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,list,property,recursive,slice]
        4         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,list,property,recursive]
       10         5         1  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,list,slice]
        3         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,list]
        4         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,not,null,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,not,or,property,recursive,type]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,not,or,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,not,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,not]
        2         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,or,property,recursive]
        4         4         3  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,or,recursive]
        9         5         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,or]
        0         0         2  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,property,recursive,relational]
       12         7         2  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant,property,recursive]
        6         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [constant]
        8         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [declaration,list,not,property,recursive]
       14        12         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [declaration,list,not]
        7         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [declaration,list,property,recursive,slice]
        8         6         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [declaration,list,property,recursive]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [declaration,list]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [declaration,not,property,recursive]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [declaration,property,recursive]
        6         6         1  UnsupportedOperationKind: IsPattern of System_Boolean on struct [declaration]
        2         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [list,null,property,recursive,type]
        6         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [list,property,recursive]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [not,null,recursive]
        2         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [not,type]
        0         0         1  UnsupportedOperationKind: IsPattern of System_Boolean on struct [null,property,recursive]
        9         8         1  UnsupportedOperationKind: IsPattern of System_Boolean on struct [property,recursive,relational]
        1         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [property,recursive,type]
        2         1         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [property,recursive]
        6         4         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [recursive]
        5         0         0  UnsupportedOperationKind: IsPattern of System_Boolean on struct [type]
        4         2         0  UnsupportedOperationKind: IsPattern of System_Boolean on type parameter [constant,not,property,recursive]
        7         7         0  UnsupportedOperationKind: IsPattern of System_Boolean on type parameter [constant,null,or,property,recursive]
        4         2        54  UnsupportedOperationKind: IsPattern of System_Boolean on type parameter [constant]
        7         6         0  UnsupportedOperationKind: ListPattern
        3         0         0  UnsupportedOperationKind: Literal
        1         0         0  UnsupportedOperationKind: Literal of System_Int32
      271        17        22  UnsupportedOperationKind: Literal of System_String
       35         0         0  UnsupportedOperationKind: LocalReference of System_Byte
        3         0         0  UnsupportedOperationKind: LocalReference of System_Char
        2         0         0  UnsupportedOperationKind: LocalReference of System_Double
       21         0         2  UnsupportedOperationKind: LocalReference of System_Int32
        7         0         0  UnsupportedOperationKind: LocalReference of System_Int64
       15         0         0  UnsupportedOperationKind: LocalReference of System_Object
        3         0         0  UnsupportedOperationKind: LocalReference of System_Single
       54        14         7  UnsupportedOperationKind: LocalReference of System_String
        1         0         0  UnsupportedOperationKind: LocalReference of System_UInt16
        6         0         0  UnsupportedOperationKind: LocalReference of System_UInt32
       17         0         0  UnsupportedOperationKind: LocalReference of System_UInt64
       68        36        29  UnsupportedOperationKind: LocalReference of array
       81         6         2  UnsupportedOperationKind: LocalReference of class
       35        32         0  UnsupportedOperationKind: LocalReference of delegate
        7         0         0  UnsupportedOperationKind: LocalReference of dynamic
        8         0         0  UnsupportedOperationKind: LocalReference of interface
        2         1         0  UnsupportedOperationKind: LocalReference of nullable
        1         0         0  UnsupportedOperationKind: LocalReference of pointer
      564        25        25  UnsupportedOperationKind: LocalReference of struct
       33         0         0  UnsupportedOperationKind: LocalReference of type parameter
    1,868     1,419     1,513  UnsupportedOperationKind: MethodReference
       10         0         0  UnsupportedOperationKind: None of System_Byte
        1         0         0  UnsupportedOperationKind: None of System_Char
        3         0         0  UnsupportedOperationKind: None of System_Int32
        1         0         0  UnsupportedOperationKind: None of System_IntPtr
        3         2         0  UnsupportedOperationKind: None of struct
        1         0         0  UnsupportedOperationKind: ParameterReference of System_Char
        0         0         2  UnsupportedOperationKind: ParameterReference of System_Collections_IEnumerable
       10        10         9  UnsupportedOperationKind: ParameterReference of System_DateTime
       90        54         1  UnsupportedOperationKind: ParameterReference of System_Double
        3         1         0  UnsupportedOperationKind: ParameterReference of System_Int32
        1         1         0  UnsupportedOperationKind: ParameterReference of System_IntPtr
       64        53        52  UnsupportedOperationKind: ParameterReference of System_String
      261       195       126  UnsupportedOperationKind: ParameterReference of array
       43        31        37  UnsupportedOperationKind: ParameterReference of class
      244       244         0  UnsupportedOperationKind: ParameterReference of delegate
       30        13         0  UnsupportedOperationKind: ParameterReference of dynamic
        0         0        16  UnsupportedOperationKind: ParameterReference of enum
        3         3        14  UnsupportedOperationKind: ParameterReference of interface
       58        34        11  UnsupportedOperationKind: ParameterReference of nullable
      258       127       105  UnsupportedOperationKind: ParameterReference of struct
       24        21        10  UnsupportedOperationKind: ParameterReference of type parameter
        1         0         0  UnsupportedOperationKind: PositionalPatternClause
        3         0         0  UnsupportedOperationKind: PropertyPatternClause
        9         2         0  UnsupportedOperationKind: Range of struct
       13         4         0  UnsupportedOperationKind: RecursivePattern
        2         1         0  UnsupportedOperationKind: RelationalPattern
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_AsyncCallback to field of this struct
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_Boolean to Discard
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_Boolean to Invocation
        6         6         0  UnsupportedOperationKind: SimpleAssignment of System_Boolean to None
       21         6         0  UnsupportedOperationKind: SimpleAssignment of System_Boolean to array element
      185        21        43  UnsupportedOperationKind: SimpleAssignment of System_Boolean to field of a struct value
      196        74        12  UnsupportedOperationKind: SimpleAssignment of System_Boolean to field of another object
      902       611        66  UnsupportedOperationKind: SimpleAssignment of System_Boolean to field of this
      451        48        59  UnsupportedOperationKind: SimpleAssignment of System_Boolean to field of this struct
       13        12        11  UnsupportedOperationKind: SimpleAssignment of System_Boolean to indexer
        0         0         1  UnsupportedOperationKind: SimpleAssignment of System_Boolean to local
        2         0         0  UnsupportedOperationKind: SimpleAssignment of System_Boolean to parameter
        2         0         0  UnsupportedOperationKind: SimpleAssignment of System_Boolean to property metadata struct
        7         6         0  UnsupportedOperationKind: SimpleAssignment of System_Boolean to property source auto
       43        19       132  UnsupportedOperationKind: SimpleAssignment of System_Boolean to property source explicit
       90        15         6  UnsupportedOperationKind: SimpleAssignment of System_Boolean to property source struct auto
      104        25        22  UnsupportedOperationKind: SimpleAssignment of System_Boolean to property source struct auto init
      101        24       206  UnsupportedOperationKind: SimpleAssignment of System_Boolean to property source struct explicit
       47        14         6  UnsupportedOperationKind: SimpleAssignment of System_Boolean to property source struct explicit init
        6         5         1  UnsupportedOperationKind: SimpleAssignment of System_Boolean to property source virtual auto
        0         0        18  UnsupportedOperationKind: SimpleAssignment of System_Boolean to property source virtual explicit
      195       106        51  UnsupportedOperationKind: SimpleAssignment of System_Boolean to static field
       21         9        15  UnsupportedOperationKind: SimpleAssignment of System_Boolean to static property
        9         8         0  UnsupportedOperationKind: SimpleAssignment of System_Byte to ImplicitIndexerReference
       85        16         0  UnsupportedOperationKind: SimpleAssignment of System_Byte to Invocation
    5,299         6         4  UnsupportedOperationKind: SimpleAssignment of System_Byte to None
      113        99         7  UnsupportedOperationKind: SimpleAssignment of System_Byte to array element
       89        24         1  UnsupportedOperationKind: SimpleAssignment of System_Byte to field of a struct value
        5         3         0  UnsupportedOperationKind: SimpleAssignment of System_Byte to field of another object
      231        17        11  UnsupportedOperationKind: SimpleAssignment of System_Byte to field of this
       87         8        58  UnsupportedOperationKind: SimpleAssignment of System_Byte to field of this struct
       14        13         0  UnsupportedOperationKind: SimpleAssignment of System_Byte to indexer
       14         0         0  UnsupportedOperationKind: SimpleAssignment of System_Byte to local
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_Byte to property source struct auto
        2         0         0  UnsupportedOperationKind: SimpleAssignment of System_Byte to property source struct auto init
       10         4        36  UnsupportedOperationKind: SimpleAssignment of System_Byte to property source struct explicit
        5         2         0  UnsupportedOperationKind: SimpleAssignment of System_Byte to property source struct explicit init
        6         0         0  UnsupportedOperationKind: SimpleAssignment of System_Byte to property source virtual auto
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_Byte to static field
        6         2         3  UnsupportedOperationKind: SimpleAssignment of System_Char to ImplicitIndexerReference
       10         0         0  UnsupportedOperationKind: SimpleAssignment of System_Char to Invocation
       13         0         0  UnsupportedOperationKind: SimpleAssignment of System_Char to None
       39        39         1  UnsupportedOperationKind: SimpleAssignment of System_Char to array element
       17         3         0  UnsupportedOperationKind: SimpleAssignment of System_Char to field of a struct value
       10         5         0  UnsupportedOperationKind: SimpleAssignment of System_Char to field of this
       33         0         2  UnsupportedOperationKind: SimpleAssignment of System_Char to field of this struct
        7         0         0  UnsupportedOperationKind: SimpleAssignment of System_Char to local
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_Char to parameter
       54         0         0  UnsupportedOperationKind: SimpleAssignment of System_Char to property source struct auto
        2         0         0  UnsupportedOperationKind: SimpleAssignment of System_Char to property source struct auto init
        0         0         2  UnsupportedOperationKind: SimpleAssignment of System_Char to property source struct explicit init
        0         0         3  UnsupportedOperationKind: SimpleAssignment of System_Char to static field
        0         0         2  UnsupportedOperationKind: SimpleAssignment of System_Collections_IEnumerable to property source explicit
       12         1         0  UnsupportedOperationKind: SimpleAssignment of System_DateTime to array element
        8         0         0  UnsupportedOperationKind: SimpleAssignment of System_DateTime to field of a struct value
        8         2         0  UnsupportedOperationKind: SimpleAssignment of System_DateTime to field of another object
       17         0         0  UnsupportedOperationKind: SimpleAssignment of System_DateTime to field of this
       31         0         0  UnsupportedOperationKind: SimpleAssignment of System_DateTime to field of this struct
        2         1         0  UnsupportedOperationKind: SimpleAssignment of System_DateTime to indexer
        0         0        15  UnsupportedOperationKind: SimpleAssignment of System_DateTime to property source explicit
        8         5         0  UnsupportedOperationKind: SimpleAssignment of System_DateTime to property source struct auto
        6         0         0  UnsupportedOperationKind: SimpleAssignment of System_DateTime to property source struct auto init
        1         0         1  UnsupportedOperationKind: SimpleAssignment of System_DateTime to property source struct explicit init
        0         0         4  UnsupportedOperationKind: SimpleAssignment of System_DateTime to static field
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_DateTime to static property
        3         0         0  UnsupportedOperationKind: SimpleAssignment of System_Decimal to None
        6         6         0  UnsupportedOperationKind: SimpleAssignment of System_Decimal to array element
        3         0         0  UnsupportedOperationKind: SimpleAssignment of System_Decimal to field of a struct value
        0         0         3  UnsupportedOperationKind: SimpleAssignment of System_Decimal to property source explicit
        3         0         0  UnsupportedOperationKind: SimpleAssignment of System_Double to None
      561       287        11  UnsupportedOperationKind: SimpleAssignment of System_Double to array element
      148        90        13  UnsupportedOperationKind: SimpleAssignment of System_Double to field of a struct value
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_Double to field of another object
        4         0         0  UnsupportedOperationKind: SimpleAssignment of System_Double to field of this
      353        61       175  UnsupportedOperationKind: SimpleAssignment of System_Double to field of this struct
       70        20        20  UnsupportedOperationKind: SimpleAssignment of System_Double to indexer
        0         0         1  UnsupportedOperationKind: SimpleAssignment of System_Double to property source auto
       10         5         4  UnsupportedOperationKind: SimpleAssignment of System_Double to property source explicit
       35        31         5  UnsupportedOperationKind: SimpleAssignment of System_Double to property source struct auto
       18         4         0  UnsupportedOperationKind: SimpleAssignment of System_Double to property source struct auto init
       88        36        67  UnsupportedOperationKind: SimpleAssignment of System_Double to property source struct explicit
       10         2         4  UnsupportedOperationKind: SimpleAssignment of System_Double to property source struct explicit init
        0         0         1  UnsupportedOperationKind: SimpleAssignment of System_Double to property source virtual explicit
        0         0         1  UnsupportedOperationKind: SimpleAssignment of System_Double to static field
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_Double to static property
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_IAsyncResult to field of this struct
        2         2         0  UnsupportedOperationKind: SimpleAssignment of System_IDisposable to field of this
       43         1         2  UnsupportedOperationKind: SimpleAssignment of System_Int16 to None
       10         9         0  UnsupportedOperationKind: SimpleAssignment of System_Int16 to array element
       72        37         0  UnsupportedOperationKind: SimpleAssignment of System_Int16 to field of a struct value
       29         5         0  UnsupportedOperationKind: SimpleAssignment of System_Int16 to field of this
       41         1         3  UnsupportedOperationKind: SimpleAssignment of System_Int16 to field of this struct
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_Int16 to parameter
        3         0         3  UnsupportedOperationKind: SimpleAssignment of System_Int16 to property source struct auto
        0         0         3  UnsupportedOperationKind: SimpleAssignment of System_Int16 to static field
       21         3         0  UnsupportedOperationKind: SimpleAssignment of System_Int32 to Invocation
      465         8         7  UnsupportedOperationKind: SimpleAssignment of System_Int32 to None
       79        50         0  UnsupportedOperationKind: SimpleAssignment of System_Int32 to array element
      481       137        39  UnsupportedOperationKind: SimpleAssignment of System_Int32 to field of a struct value
      115        20         0  UnsupportedOperationKind: SimpleAssignment of System_Int32 to field of another object
      186        40        36  UnsupportedOperationKind: SimpleAssignment of System_Int32 to field of this
    1,168       347       258  UnsupportedOperationKind: SimpleAssignment of System_Int32 to field of this struct
       63        41         7  UnsupportedOperationKind: SimpleAssignment of System_Int32 to indexer
       13         0         2  UnsupportedOperationKind: SimpleAssignment of System_Int32 to local
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_Int32 to parameter
        1         1         1  UnsupportedOperationKind: SimpleAssignment of System_Int32 to property metadata struct
       11         0        63  UnsupportedOperationKind: SimpleAssignment of System_Int32 to property source explicit
      819       135        56  UnsupportedOperationKind: SimpleAssignment of System_Int32 to property source struct auto
       26         3         2  UnsupportedOperationKind: SimpleAssignment of System_Int32 to property source struct auto init
      142        34       355  UnsupportedOperationKind: SimpleAssignment of System_Int32 to property source struct explicit
       29         7         9  UnsupportedOperationKind: SimpleAssignment of System_Int32 to property source struct explicit init
       11         4        14  UnsupportedOperationKind: SimpleAssignment of System_Int32 to property source virtual auto
        0         0        24  UnsupportedOperationKind: SimpleAssignment of System_Int32 to property source virtual explicit
       24         6        44  UnsupportedOperationKind: SimpleAssignment of System_Int32 to static field
       12         8        11  UnsupportedOperationKind: SimpleAssignment of System_Int32 to static property
      185         8         5  UnsupportedOperationKind: SimpleAssignment of System_Int64 to None
       30         9         0  UnsupportedOperationKind: SimpleAssignment of System_Int64 to array element
      232        31        13  UnsupportedOperationKind: SimpleAssignment of System_Int64 to field of a struct value
       67        19         2  UnsupportedOperationKind: SimpleAssignment of System_Int64 to field of another object
       22         1         2  UnsupportedOperationKind: SimpleAssignment of System_Int64 to field of this
      321        92        53  UnsupportedOperationKind: SimpleAssignment of System_Int64 to field of this struct
        9         6         7  UnsupportedOperationKind: SimpleAssignment of System_Int64 to indexer
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_Int64 to local
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_Int64 to parameter
        6         0        11  UnsupportedOperationKind: SimpleAssignment of System_Int64 to property source explicit
       60         5         5  UnsupportedOperationKind: SimpleAssignment of System_Int64 to property source struct auto
       37         2         8  UnsupportedOperationKind: SimpleAssignment of System_Int64 to property source struct auto init
       79         7         9  UnsupportedOperationKind: SimpleAssignment of System_Int64 to property source struct explicit
        9         3         0  UnsupportedOperationKind: SimpleAssignment of System_Int64 to property source struct explicit init
        0         0         1  UnsupportedOperationKind: SimpleAssignment of System_Int64 to property source virtual explicit
        5         1         6  UnsupportedOperationKind: SimpleAssignment of System_Int64 to static field
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_Int64 to static property
        9         0         0  UnsupportedOperationKind: SimpleAssignment of System_IntPtr to None
        0         0         3  UnsupportedOperationKind: SimpleAssignment of System_IntPtr to array element
       36         8         5  UnsupportedOperationKind: SimpleAssignment of System_IntPtr to field of a struct value
        7         5         0  UnsupportedOperationKind: SimpleAssignment of System_IntPtr to field of this
      159        26        29  UnsupportedOperationKind: SimpleAssignment of System_IntPtr to field of this struct
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_IntPtr to property source explicit
        8         1         1  UnsupportedOperationKind: SimpleAssignment of System_IntPtr to property source struct auto
        1         0         1  UnsupportedOperationKind: SimpleAssignment of System_IntPtr to static field
        2         1         0  UnsupportedOperationKind: SimpleAssignment of System_Object to ImplicitIndexerReference
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_Object to Invocation
       63        50         1  UnsupportedOperationKind: SimpleAssignment of System_Object to array element
       21         3         0  UnsupportedOperationKind: SimpleAssignment of System_Object to field of a struct value
        2         1         0  UnsupportedOperationKind: SimpleAssignment of System_Object to field of another object
       17        10         4  UnsupportedOperationKind: SimpleAssignment of System_Object to field of this
       84         7        14  UnsupportedOperationKind: SimpleAssignment of System_Object to field of this struct
      191       104        55  UnsupportedOperationKind: SimpleAssignment of System_Object to indexer
       13         0         0  UnsupportedOperationKind: SimpleAssignment of System_Object to local
        0         0        20  UnsupportedOperationKind: SimpleAssignment of System_Object to property source explicit
       12         0         0  UnsupportedOperationKind: SimpleAssignment of System_Object to property source struct auto
       22         2         4  UnsupportedOperationKind: SimpleAssignment of System_Object to property source struct auto init
       76         0         2  UnsupportedOperationKind: SimpleAssignment of System_Object to property source struct explicit
        0         0        49  UnsupportedOperationKind: SimpleAssignment of System_Object to property source virtual explicit
        1         1         0  UnsupportedOperationKind: SimpleAssignment of System_Object to static field
        3         2         0  UnsupportedOperationKind: SimpleAssignment of System_SByte to array element
        3         0         0  UnsupportedOperationKind: SimpleAssignment of System_SByte to field of a struct value
       13         6         0  UnsupportedOperationKind: SimpleAssignment of System_SByte to field of this
       15        12        14  UnsupportedOperationKind: SimpleAssignment of System_SByte to field of this struct
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_SByte to parameter
        7         0         2  UnsupportedOperationKind: SimpleAssignment of System_Single to None
        4         1         3  UnsupportedOperationKind: SimpleAssignment of System_Single to array element
      558       370       122  UnsupportedOperationKind: SimpleAssignment of System_Single to field of a struct value
       20         7         1  UnsupportedOperationKind: SimpleAssignment of System_Single to field of another object
       15         5        10  UnsupportedOperationKind: SimpleAssignment of System_Single to field of this
      195        50       152  UnsupportedOperationKind: SimpleAssignment of System_Single to field of this struct
       25        10         4  UnsupportedOperationKind: SimpleAssignment of System_Single to indexer
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_Single to local
        8         3         0  UnsupportedOperationKind: SimpleAssignment of System_Single to property metadata struct
       18        18         0  UnsupportedOperationKind: SimpleAssignment of System_Single to property source struct auto
        6         0         0  UnsupportedOperationKind: SimpleAssignment of System_Single to property source struct auto init
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_Single to property source struct explicit
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_Single to property source struct explicit init
        4         0         6  UnsupportedOperationKind: SimpleAssignment of System_Single to property source virtual auto
        1         0         2  UnsupportedOperationKind: SimpleAssignment of System_Single to static property
        2         2         0  UnsupportedOperationKind: SimpleAssignment of System_String to ImplicitIndexerReference
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_String to Invocation
       73        65         9  UnsupportedOperationKind: SimpleAssignment of System_String to array element
      110        51         2  UnsupportedOperationKind: SimpleAssignment of System_String to field of a struct value
       54        12         0  UnsupportedOperationKind: SimpleAssignment of System_String to field of another object
      186        37        19  UnsupportedOperationKind: SimpleAssignment of System_String to field of this
      150        50        51  UnsupportedOperationKind: SimpleAssignment of System_String to field of this struct
      128        99         5  UnsupportedOperationKind: SimpleAssignment of System_String to indexer
        8         0         1  UnsupportedOperationKind: SimpleAssignment of System_String to local
       43        22       677  UnsupportedOperationKind: SimpleAssignment of System_String to property source explicit
      120        18         7  UnsupportedOperationKind: SimpleAssignment of System_String to property source struct auto
      244         0         5  UnsupportedOperationKind: SimpleAssignment of System_String to property source struct auto init
       27        12       324  UnsupportedOperationKind: SimpleAssignment of System_String to property source struct explicit
       61        12         2  UnsupportedOperationKind: SimpleAssignment of System_String to property source struct explicit init
        4         1         3  UnsupportedOperationKind: SimpleAssignment of System_String to property source virtual auto
        0         0        78  UnsupportedOperationKind: SimpleAssignment of System_String to property source virtual explicit
       15         3         1  UnsupportedOperationKind: SimpleAssignment of System_String to static field
       20         8        10  UnsupportedOperationKind: SimpleAssignment of System_String to static property
        4         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to InlineArrayAccess
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to Invocation
       10         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to None
        4         2         0  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to array element
       31         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to field of a struct value
       29         3         0  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to field of another object
       62         5         3  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to field of this
      134         2        38  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to field of this struct
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to local
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to parameter
        0         0         5  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to property source explicit
        7         0         3  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to property source struct auto
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to property source struct auto init
       15         1         0  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to property source struct explicit
        3         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to property source virtual auto
        0         0         3  UnsupportedOperationKind: SimpleAssignment of System_UInt16 to static property
        6         2         0  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to Invocation
       28         1         1  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to None
        7         3         3  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to array element
      122        28         3  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to field of a struct value
        7         3         0  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to field of another object
      424        31         5  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to field of this
      324        23        67  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to field of this struct
       17         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to local
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to parameter
        1         0        13  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to property source explicit
       14         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to property source struct auto
       10         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to property source struct auto init
        5         1         3  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to property source struct explicit
        1         1         0  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to property source struct explicit init
        0         0         4  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to property source virtual explicit
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt32 to static property
        2         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to Invocation
       15         0         3  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to None
        2         1         0  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to array element
       66        13         0  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to field of a struct value
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to field of another object
       44         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to field of this
       81        26        18  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to field of this struct
       10         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to local
        5         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to parameter
        0         0         8  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to property source explicit
       67         9         2  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to property source struct auto
        4         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to property source struct auto init
        1         0         0  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to property source struct explicit
        0         0         2  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to property source virtual explicit
        0         0         4  UnsupportedOperationKind: SimpleAssignment of System_UInt64 to static field
        2         0         0  UnsupportedOperationKind: SimpleAssignment of System_UIntPtr to field of a struct value
        5         5         0  UnsupportedOperationKind: SimpleAssignment of System_UIntPtr to field of this
        7         0         0  UnsupportedOperationKind: SimpleAssignment of System_UIntPtr to field of this struct
        6         0         0  UnsupportedOperationKind: SimpleAssignment of array to array element
       67        25         5  UnsupportedOperationKind: SimpleAssignment of array to field of a struct value
       14         4         0  UnsupportedOperationKind: SimpleAssignment of array to field of another object
      119        76        19  UnsupportedOperationKind: SimpleAssignment of array to field of this
      295        59        18  UnsupportedOperationKind: SimpleAssignment of array to field of this struct
        1         1         2  UnsupportedOperationKind: SimpleAssignment of array to indexer
        2         0         0  UnsupportedOperationKind: SimpleAssignment of array to local
        7         6         0  UnsupportedOperationKind: SimpleAssignment of array to property source auto
        1         1        64  UnsupportedOperationKind: SimpleAssignment of array to property source explicit
       51        21        10  UnsupportedOperationKind: SimpleAssignment of array to property source struct auto
       29         0         6  UnsupportedOperationKind: SimpleAssignment of array to property source struct auto init
        2         0         3  UnsupportedOperationKind: SimpleAssignment of array to property source struct explicit
       36         5         9  UnsupportedOperationKind: SimpleAssignment of array to static field
        1         1        11  UnsupportedOperationKind: SimpleAssignment of array to static property
       21        12         0  UnsupportedOperationKind: SimpleAssignment of class to ImplicitIndexerReference
      178       116        32  UnsupportedOperationKind: SimpleAssignment of class to array element
      179        59         8  UnsupportedOperationKind: SimpleAssignment of class to field of a struct value
      119        35         3  UnsupportedOperationKind: SimpleAssignment of class to field of another object
      453       291        49  UnsupportedOperationKind: SimpleAssignment of class to field of this
      513       146        61  UnsupportedOperationKind: SimpleAssignment of class to field of this struct
      302       209         7  UnsupportedOperationKind: SimpleAssignment of class to indexer
       15         1         0  UnsupportedOperationKind: SimpleAssignment of class to local
        8         6         0  UnsupportedOperationKind: SimpleAssignment of class to parameter
        1         0         0  UnsupportedOperationKind: SimpleAssignment of class to property metadata struct
        0         0         3  UnsupportedOperationKind: SimpleAssignment of class to property source auto
       26         4       845  UnsupportedOperationKind: SimpleAssignment of class to property source explicit
        5         1         0  UnsupportedOperationKind: SimpleAssignment of class to property source explicit init
      111        26         9  UnsupportedOperationKind: SimpleAssignment of class to property source struct auto
      259        10         9  UnsupportedOperationKind: SimpleAssignment of class to property source struct auto init
       46        18        10  UnsupportedOperationKind: SimpleAssignment of class to property source struct explicit
       16         0        29  UnsupportedOperationKind: SimpleAssignment of class to property source struct explicit init
       15        13         6  UnsupportedOperationKind: SimpleAssignment of class to property source virtual auto
        0         0       130  UnsupportedOperationKind: SimpleAssignment of class to property source virtual explicit
      267       109        63  UnsupportedOperationKind: SimpleAssignment of class to static field
       40        22        87  UnsupportedOperationKind: SimpleAssignment of class to static property
       37        32        13  UnsupportedOperationKind: SimpleAssignment of delegate to EventReference
        2         2         0  UnsupportedOperationKind: SimpleAssignment of delegate to array element
       12         0         0  UnsupportedOperationKind: SimpleAssignment of delegate to field of a struct value
       93        48        19  UnsupportedOperationKind: SimpleAssignment of delegate to field of another object
       24        12         5  UnsupportedOperationKind: SimpleAssignment of delegate to field of this
       79         7         3  UnsupportedOperationKind: SimpleAssignment of delegate to field of this struct
        4         4         0  UnsupportedOperationKind: SimpleAssignment of delegate to indexer
        1         1         0  UnsupportedOperationKind: SimpleAssignment of delegate to parameter
        0         0        72  UnsupportedOperationKind: SimpleAssignment of delegate to property source explicit
        0         0         3  UnsupportedOperationKind: SimpleAssignment of delegate to property source struct auto
       18         7         4  UnsupportedOperationKind: SimpleAssignment of delegate to property source struct auto init
        3         0         0  UnsupportedOperationKind: SimpleAssignment of delegate to property source struct explicit
        4         4         0  UnsupportedOperationKind: SimpleAssignment of delegate to property source virtual auto
       57        28         0  UnsupportedOperationKind: SimpleAssignment of delegate to static field
       18        18         0  UnsupportedOperationKind: SimpleAssignment of delegate to static property
      384        27         1  UnsupportedOperationKind: SimpleAssignment of enum to array element
      139        15         6  UnsupportedOperationKind: SimpleAssignment of enum to field of a struct value
       45        15         1  UnsupportedOperationKind: SimpleAssignment of enum to field of another object
      500        96        16  UnsupportedOperationKind: SimpleAssignment of enum to field of this
      394        28       115  UnsupportedOperationKind: SimpleAssignment of enum to field of this struct
        4         3         0  UnsupportedOperationKind: SimpleAssignment of enum to indexer
        0         0        84  UnsupportedOperationKind: SimpleAssignment of enum to parameter
        5         2         0  UnsupportedOperationKind: SimpleAssignment of enum to property metadata struct
       12         4        64  UnsupportedOperationKind: SimpleAssignment of enum to property source explicit
      116        13        14  UnsupportedOperationKind: SimpleAssignment of enum to property source struct auto
       30         0         1  UnsupportedOperationKind: SimpleAssignment of enum to property source struct auto init
      181        22        21  UnsupportedOperationKind: SimpleAssignment of enum to property source struct explicit
       13         4        28  UnsupportedOperationKind: SimpleAssignment of enum to property source struct explicit init
        5         2         2  UnsupportedOperationKind: SimpleAssignment of enum to property source virtual auto
        1         1        30  UnsupportedOperationKind: SimpleAssignment of enum to property source virtual explicit
       13         7         4  UnsupportedOperationKind: SimpleAssignment of enum to static field
       11         7         5  UnsupportedOperationKind: SimpleAssignment of enum to static property
        3         3         0  UnsupportedOperationKind: SimpleAssignment of interface to Invocation
       19        12         1  UnsupportedOperationKind: SimpleAssignment of interface to array element
       88         8         0  UnsupportedOperationKind: SimpleAssignment of interface to field of a struct value
       26        16         1  UnsupportedOperationKind: SimpleAssignment of interface to field of another object
       83        51        17  UnsupportedOperationKind: SimpleAssignment of interface to field of this
      145        46        27  UnsupportedOperationKind: SimpleAssignment of interface to field of this struct
       65        62         0  UnsupportedOperationKind: SimpleAssignment of interface to indexer
        1         0         0  UnsupportedOperationKind: SimpleAssignment of interface to local
        3         3         0  UnsupportedOperationKind: SimpleAssignment of interface to property metadata struct
       11         0       443  UnsupportedOperationKind: SimpleAssignment of interface to property source explicit
       24         5         0  UnsupportedOperationKind: SimpleAssignment of interface to property source struct auto
       77         4         0  UnsupportedOperationKind: SimpleAssignment of interface to property source struct auto init
        3         0         9  UnsupportedOperationKind: SimpleAssignment of interface to property source struct explicit
       13        12        28  UnsupportedOperationKind: SimpleAssignment of interface to property source virtual auto
        0         0        86  UnsupportedOperationKind: SimpleAssignment of interface to property source virtual explicit
       31        25         4  UnsupportedOperationKind: SimpleAssignment of interface to static field
       25        22        19  UnsupportedOperationKind: SimpleAssignment of interface to static property
       65        52         1  UnsupportedOperationKind: SimpleAssignment of nullable to array element
        3         0         0  UnsupportedOperationKind: SimpleAssignment of nullable to field of a struct value
        3         0         2  UnsupportedOperationKind: SimpleAssignment of nullable to field of this
        9         2        16  UnsupportedOperationKind: SimpleAssignment of nullable to field of this struct
        5         3         0  UnsupportedOperationKind: SimpleAssignment of nullable to indexer
        1         0         0  UnsupportedOperationKind: SimpleAssignment of nullable to local
       25         8        38  UnsupportedOperationKind: SimpleAssignment of nullable to property source explicit
       25         3         9  UnsupportedOperationKind: SimpleAssignment of nullable to property source struct auto
       29         4         2  UnsupportedOperationKind: SimpleAssignment of nullable to property source struct auto init
       42        18         3  UnsupportedOperationKind: SimpleAssignment of nullable to property source struct explicit init
        0         0        16  UnsupportedOperationKind: SimpleAssignment of nullable to property source virtual explicit
        4         4         2  UnsupportedOperationKind: SimpleAssignment of nullable to static field
        1         1         0  UnsupportedOperationKind: SimpleAssignment of nullable to static property
        1         0         0  UnsupportedOperationKind: SimpleAssignment of pointer to property source auto init
       17        12         0  UnsupportedOperationKind: SimpleAssignment of struct to ImplicitIndexerReference
        2         0         0  UnsupportedOperationKind: SimpleAssignment of struct to InlineArrayAccess
      246       131        15  UnsupportedOperationKind: SimpleAssignment of struct to InstanceReference
       18         3         0  UnsupportedOperationKind: SimpleAssignment of struct to Invocation
       25         9         0  UnsupportedOperationKind: SimpleAssignment of struct to None
      405       148        10  UnsupportedOperationKind: SimpleAssignment of struct to array element
      330        52         4  UnsupportedOperationKind: SimpleAssignment of struct to field of a struct value
      322        90       258  UnsupportedOperationKind: SimpleAssignment of struct to field of another object
    1,390       568       307  UnsupportedOperationKind: SimpleAssignment of struct to field of this
      754       105        81  UnsupportedOperationKind: SimpleAssignment of struct to field of this struct
      151        36         7  UnsupportedOperationKind: SimpleAssignment of struct to indexer
       68         3         2  UnsupportedOperationKind: SimpleAssignment of struct to local
        5         2         0  UnsupportedOperationKind: SimpleAssignment of struct to parameter
        5         1         0  UnsupportedOperationKind: SimpleAssignment of struct to property metadata struct
      455       315       526  UnsupportedOperationKind: SimpleAssignment of struct to property source auto
       18        10        76  UnsupportedOperationKind: SimpleAssignment of struct to property source explicit
      259        20        11  UnsupportedOperationKind: SimpleAssignment of struct to property source struct auto
       79         9         6  UnsupportedOperationKind: SimpleAssignment of struct to property source struct auto init
       44         8         6  UnsupportedOperationKind: SimpleAssignment of struct to property source struct explicit
       16         6         0  UnsupportedOperationKind: SimpleAssignment of struct to property source struct explicit init
        1         1         2  UnsupportedOperationKind: SimpleAssignment of struct to property source virtual auto
        0         0        51  UnsupportedOperationKind: SimpleAssignment of struct to property source virtual explicit
       10         7        28  UnsupportedOperationKind: SimpleAssignment of struct to static field
        3         2         2  UnsupportedOperationKind: SimpleAssignment of struct to static property
       14        10         0  UnsupportedOperationKind: SimpleAssignment of type parameter to Invocation
       18         1         0  UnsupportedOperationKind: SimpleAssignment of type parameter to None
       16        13         1  UnsupportedOperationKind: SimpleAssignment of type parameter to array element
      104        62         8  UnsupportedOperationKind: SimpleAssignment of type parameter to field of a struct value
       79        70        10  UnsupportedOperationKind: SimpleAssignment of type parameter to field of another object
      497       415       758  UnsupportedOperationKind: SimpleAssignment of type parameter to field of this
       96         2         1  UnsupportedOperationKind: SimpleAssignment of type parameter to field of this struct
       18        18         1  UnsupportedOperationKind: SimpleAssignment of type parameter to indexer
       30         0         0  UnsupportedOperationKind: SimpleAssignment of type parameter to local
       64         0         0  UnsupportedOperationKind: SimpleAssignment of type parameter to parameter
      345       307       158  UnsupportedOperationKind: SimpleAssignment of type parameter to property source auto
        6         6         5  UnsupportedOperationKind: SimpleAssignment of type parameter to property source auto init
        0         0       166  UnsupportedOperationKind: SimpleAssignment of type parameter to property source explicit
        4         0         0  UnsupportedOperationKind: SimpleAssignment of type parameter to property source interface virtual explicit
       34        11         0  UnsupportedOperationKind: SimpleAssignment of type parameter to property source struct auto
        4         0         1  UnsupportedOperationKind: SimpleAssignment of type parameter to property source struct auto init
       13         1         9  UnsupportedOperationKind: SimpleAssignment of type parameter to static field
        3         3         0  UnsupportedOperationKind: SimpleAssignment of type parameter to static property
        3         0         0  UnsupportedOperationKind: SimpleMemberAccessExpression
        1         1         0  UnsupportedOperationKind: SwitchExpression of System_String
      163       129         7  UnsupportedOperationKind: SwitchExpressionArm
    1,217       699        61  UnsupportedOperationKind: Tuple of struct
       64        28         3  UnsupportedOperationKind: TupleBinaryOperator of System_Boolean
        2         1         0  UnsupportedOperationKind: Unary of System_Boolean
        1         0         0  UnsupportedOperationKind: Unary of System_Double
        1         0         0  UnsupportedOperationKind: Unary of System_Int32
        9         0         0  UnsupportedOperationKind: Unary of struct
        9         0         0  UnsupportedOperationKind: VariableDeclarator
        2         0         0  UnsupportedOperationKind: as System_Collections_IEnumerable
       18        12         0  UnsupportedOperationKind: as interface
        1         0         0  UnsupportedOperationKind: binary Add on System_Double
        1         0         0  UnsupportedOperationKind: binary Add on System_Int32
        6         2         0  UnsupportedOperationKind: binary Add on System_IntPtr
       28        18         0  UnsupportedOperationKind: binary Add on System_String
        8         0         0  UnsupportedOperationKind: binary Add on System_UIntPtr
        1         0         0  UnsupportedOperationKind: binary Add on class (BidAsk: source class static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary Add on class (InsertedNode: source class static [type-initializer])
        0         0         2  UnsupportedOperationKind: binary Add on class (MapInternal: source class static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary Add on class (VariableAverageExpression: source class static [type-initializer])
       13        13         0  UnsupportedOperationKind: binary Add on delegate
        3         1         1  UnsupportedOperationKind: binary Add on enum
       69        38         7  UnsupportedOperationKind: binary Add on struct
        1         1         0  UnsupportedOperationKind: binary Add on struct (Arr: source struct static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary Add on struct (Ball: source struct static [type-initializer])
        0         0         3  UnsupportedOperationKind: binary Add on struct (Color: source struct static [type-initializer])
        0         0         3  UnsupportedOperationKind: binary Add on struct (DiscordPermissions: source struct static [type-initializer])
        5         2         0  UnsupportedOperationKind: binary Add on struct (Fraction: source struct static [type-initializer])
        2         2         0  UnsupportedOperationKind: binary Add on struct (HashMap: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Add on struct (HashSet: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Add on struct (Lst: source struct static [type-initializer])
        1         1         1  UnsupportedOperationKind: binary Add on struct (Map: source struct static [type-initializer])
        2         2         0  UnsupportedOperationKind: binary Add on struct (MondValue: source struct static ref/out [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Add on struct (MondValue: source struct static ref/out)
        4         4         0  UnsupportedOperationKind: binary Add on struct (PaginationHelper: source struct static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary Add on struct (ParabolicStopValue: source struct static [type-initializer])
        4         0         0  UnsupportedOperationKind: binary Add on struct (RationalTime: source struct static [type-initializer])
        5         3         0  UnsupportedOperationKind: binary Add on struct (Seq: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Add on struct (Set: source struct static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary Add on struct (TechnicalRatingValue: source struct static [type-initializer])
       18         6         2  UnsupportedOperationKind: binary Add on struct (Vector3f: source struct static [type-initializer])
        0         0         1  UnsupportedOperationKind: binary Add on struct (WAngle: source struct static [type-initializer])
        6         4         1  UnsupportedOperationKind: binary Add on struct (WPos: source struct static ref/out [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Add on struct (WPos: source struct static ref/out)
        1         1         0  UnsupportedOperationKind: binary Add on struct (WVec: source struct static ref/out)
        2         2         0  UnsupportedOperationKind: binary Add on struct (bigint: source struct static [type-initializer])
       22        10        21  UnsupportedOperationKind: binary Add on type parameter
       11        11         1  UnsupportedOperationKind: binary Add on type parameter (Semigroup: source interface interface [type-initializer])
        5         2         0  UnsupportedOperationKind: binary And on System_IntPtr
        1         1         0  UnsupportedOperationKind: binary And on struct
        2         2         0  UnsupportedOperationKind: binary And on struct (MondValue: source struct static ref/out [type-initializer])
        1         1         0  UnsupportedOperationKind: binary And on struct (bigint: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary And on type parameter
       18         8         1  UnsupportedOperationKind: binary ConditionalAnd on System_Boolean
       11         1         0  UnsupportedOperationKind: binary ConditionalOr on System_Boolean
        0         0         1  UnsupportedOperationKind: binary Divide on System_Double (PhpNumber: source struct static [type-initializer])
        4         2         1  UnsupportedOperationKind: binary Divide on class (ActorPath: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Divide on class (BidAsk: source class static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary Divide on class (VariableAverageExpression: source class static [type-initializer] [throws])
        4         2         0  UnsupportedOperationKind: binary Divide on struct
        0         0         2  UnsupportedOperationKind: binary Divide on struct (Angle: source struct static [type-initializer])
        2         2         0  UnsupportedOperationKind: binary Divide on struct (MondValue: source struct static ref/out [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Divide on struct (PhpNumber: source struct static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary Divide on struct (TechnicalRatingValue: source struct static [type-initializer])
       16        12         4  UnsupportedOperationKind: binary Divide on struct (UPath: source struct static [type-initializer])
        6         0         0  UnsupportedOperationKind: binary Divide on struct (Vector3f: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Divide on struct (WVec: source struct static ref/out)
        1         1         0  UnsupportedOperationKind: binary Divide on struct (bigint: source struct static [type-initializer])
       13         1         4  UnsupportedOperationKind: binary Divide on type parameter
        4         4         0  UnsupportedOperationKind: binary Equals on System_DateTime
        2         1         0  UnsupportedOperationKind: binary Equals on System_Delegate
        8         0         0  UnsupportedOperationKind: binary Equals on System_Int32
        5         3         0  UnsupportedOperationKind: binary Equals on System_String
        2         2         0  UnsupportedOperationKind: binary Equals on class (Account: source class static [throws])
        3         3         0  UnsupportedOperationKind: binary Equals on class (ActivityCompletionCallbackEntry: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (ActivityPathSegment: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (ActorPath: source class static [type-initializer])
        5         4         0  UnsupportedOperationKind: binary Equals on class (Address: source class static [type-initializer])
        2         1         0  UnsupportedOperationKind: binary Equals on class (AdvancedSearchFilter: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (AdvancedSearchResult: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (AgentSchedule: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (AlterationDescriptor: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (ApiKeyEntry: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (AppRule: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ArtistPage: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (AudioFormat: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (BackendActionProgress: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (BackupAndScheduleInputDto: source class static)
        2         0         0  UnsupportedOperationKind: binary Equals on class (BackupInputDto: source class static)
        2         1         0  UnsupportedOperationKind: binary Equals on class (BidAsk: source class static [type-initializer])
        6         3         0  UnsupportedOperationKind: binary Equals on class (BindingTargetOption: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (BlogPostModel: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (BluRayDiscParameters: source class static [throws])
        6         0         0  UnsupportedOperationKind: binary Equals on class (BodyParameter: source class static [throws])
        3         0         0  UnsupportedOperationKind: binary Equals on class (BookmarkBinding: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (BoolExpr: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (BuildHostProject: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (CACertificatePair: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (CachedBuild: source class static)
        4         2         0  UnsupportedOperationKind: binary Equals on class (CachedFileEntry: source class static [type-initializer])
        3         1         0  UnsupportedOperationKind: binary Equals on class (CalibrationParameters: source class static [throws])
        1         1         0  UnsupportedOperationKind: binary Equals on class (CatalogState: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (CategoryModel: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (CellStyle: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (ChangedValueDescriptor: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (ChartOverlay: source class static [throws])
        1         0         0  UnsupportedOperationKind: binary Equals on class (ChatCompletionSnapshot: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (ChatMessageViewDto: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ChatTokenUsage: source class static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary Equals on class (ChatsResponse: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (CheckResultOrderingKey: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ClientCertificateUniqueness: source class static)
        3         2         1  UnsupportedOperationKind: binary Equals on class (ClientVersion: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (ClipboardField: source class static)
        2         1         0  UnsupportedOperationKind: binary Equals on class (Command: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (CommandInfo: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (CommandParameter: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (CommandRequestMessage: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (CommandResponseMessage: source class static)
        4         2         0  UnsupportedOperationKind: binary Equals on class (CompanionDocumentSnapshot: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (Connection: source class static)
        3         0         0  UnsupportedOperationKind: binary Equals on class (ConnectionLifecycleScope: source class static)
        9         9         3  UnsupportedOperationKind: binary Equals on class (ConnectionScope: source class static [type-initializer])
        2         2         0  UnsupportedOperationKind: binary Equals on class (ContractWithdrawalLink: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ConvertRequest: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (CountryModel: source class static)
        2         0         0  UnsupportedOperationKind: binary Equals on class (CoverImage: source class static [type-initializer])
        6         3         0  UnsupportedOperationKind: binary Equals on class (CredentialEnvelope: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (Currency: source class static [type-initializer] [throws])
        0         0         1  UnsupportedOperationKind: binary Equals on class (CustomFormatFieldData: source class static)
        0         0         1  UnsupportedOperationKind: binary Equals on class (CustomFormatSpecificationData: source class static [throws])
        1         1         0  UnsupportedOperationKind: binary Equals on class (Customer: source class static [throws])
        0         0         6  UnsupportedOperationKind: binary Equals on class (DashboardSnapshot: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (DataProperty: source class static [throws])
        2         0         0  UnsupportedOperationKind: binary Equals on class (DawnsMusicInfo: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (DeployDependencies: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on class (DeploymentDirectory: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (DeploymentInfo: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (DotNetSdkVersion: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (DownloadedImage: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (EditorFileFormat: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (Entry: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (EstimateShippingModel: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (EventMethodInfo: source class static)
        0         0         2  UnsupportedOperationKind: binary Equals on class (Exchange: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (ExistingObject: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ExistingProcedure: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (ExternalAuthenticationPkceTransaction: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (ExternalAuthenticationTokenSet: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ExternalListSnapshot: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ExternalRegistrationIdentity: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (FileEntry: source class static)
        5         1         0  UnsupportedOperationKind: binary Equals on class (FileStamp: source class static)
        4         0         0  UnsupportedOperationKind: binary Equals on class (FilenFileEntry: source class static)
        0         0         2  UnsupportedOperationKind: binary Equals on class (FilterInfo: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (FilterLevelValueModel: source class static)
        5         5         0  UnsupportedOperationKind: binary Equals on class (GetImageVersionRequest: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (GetTaskStateDto: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (GhPullRequest: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (GitRemote: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (GoogleProduct: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (GptHeader: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (HPage: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (HardInstallSelection: source class static [type-initializer])
        6         4         0  UnsupportedOperationKind: binary Equals on class (Hash: source class static [type-initializer])
        6         0         0  UnsupportedOperationKind: binary Equals on class (HeaderParameter: source class static [type-initializer] [throws])
        1         1         0  UnsupportedOperationKind: binary Equals on class (Identity: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (ImageBrowseEntry: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ImageGenerationRequest: source class static)
       12         3         0  UnsupportedOperationKind: binary Equals on class (IncludedMember: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (IndexUsageSent: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (IndexedWorkflowTriggers: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (InterfaceMembersModel: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (InvoicePdfResult: source class static)
        3         2         0  UnsupportedOperationKind: binary Equals on class (JsonKeycloakConfig: source class static)
        2         1         0  UnsupportedOperationKind: binary Equals on class (JsonPriceConfig: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (KernelProcessStepState: source class static [type-initializer])
        2         2         0  UnsupportedOperationKind: binary Equals on class (KeyInstance: source class static [throws])
        1         1         0  UnsupportedOperationKind: binary Equals on class (KeySettings: source class static)
        2         1         0  UnsupportedOperationKind: binary Equals on class (KnownVersion: source class static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary Equals on class (Language: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (LatticeNode: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (LicenseData: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on class (LinuxGraphicsInfo: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (LogModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (LogRow: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (LogSearchHit: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (MacOSGraphicsInfo: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (MailcowAppPassword: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ManagerBuild: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ManualAllowlistSettings: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ManufacturerModel: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (MatchedItem: source class static)
        2         2         1  UnsupportedOperationKind: binary Equals on class (McpTokenEntry: source class static)
        4         4         0  UnsupportedOperationKind: binary Equals on class (MeasuredLabels: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (MediaTiming: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (MemberSerializationInfo: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (MenuItemModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (MenuModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (MiniServerCertificate: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (MountEntry: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (NamedFilter: source class static [type-initializer])
        2         2         0  UnsupportedOperationKind: binary Equals on class (NeutralToolChoice: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (NeutralToolResponseGroup: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (NewsItemModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (NotificationMessage: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (NvidiaInfo: source class static)
        6         6         0  UnsupportedOperationKind: binary Equals on class (OAuth2TokenResponse: source class static)
        4         0         0  UnsupportedOperationKind: binary Equals on class (ObjectDescriptor: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ObjectSerializationInfo: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (OmniSharpRuntimeRequirement: source class static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary Equals on class (OpenTelemetryTraceDetail: source class static)
        3         0         0  UnsupportedOperationKind: binary Equals on class (OutputBindingDestination: source class static)
        3         0         0  UnsupportedOperationKind: binary Equals on class (OutputConverterConfiguration: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (OutputConverterDescriptor: source class static)
        2         0         0  UnsupportedOperationKind: binary Equals on class (OverlayAnalysis: source class static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary Equals on class (PackageEntry: source class static)
        2         1         0  UnsupportedOperationKind: binary Equals on class (PageMetadata: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (ParseAndCompileResult: source class static)
        9         9         0  UnsupportedOperationKind: binary Equals on class (ParticipantReference: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (PartitionInfoMetadata: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on class (PathReplaceResult: source class static)
        6         5         0  UnsupportedOperationKind: binary Equals on class (PaymentMethodId: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on class (PaymentMethodModel: source class static)
        5         5         0  UnsupportedOperationKind: binary Equals on class (PaymentRefundResult: source class static)
        5         5         0  UnsupportedOperationKind: binary Equals on class (PaymentRequestResult: source class static)
        5         5         0  UnsupportedOperationKind: binary Equals on class (PaymentVerifyResult: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (PermissionReachResponse: source class static)
        3         0         0  UnsupportedOperationKind: binary Equals on class (PermissionResourceDescriptor: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (PersistenceProvider: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (PersistenceStorageUnit: source class static)
        2         1         0  UnsupportedOperationKind: binary Equals on class (PixivRankingInfo: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (PixivUserProfileInfo: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (PluginCandidate: source class static)
        8         8         0  UnsupportedOperationKind: binary Equals on class (Point: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (Point: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (PororocaRequestAuthClientCertificate: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (PostgreSQLArchiveEntry: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (PredefinedProductAttributeValueModel: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (PreloadSettingsRoot: source class static [type-initializer])
        0         0         2  UnsupportedOperationKind: binary Equals on class (Prerequisite: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (ProbeEntry: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ProductEstimateShippingModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ProductModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ProductSpecificationAttributeModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ProductTagModel: source class static)
        2         1         0  UnsupportedOperationKind: binary Equals on class (ProjectItem: source class static [type-initializer])
        2         2         0  UnsupportedOperationKind: binary Equals on class (ProviderFileReference: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (ProviderFileTarget: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ProviderOffer: source class static)
        0         0         1  UnsupportedOperationKind: binary Equals on class (PublishedSet: source class static)
        0         0         1  UnsupportedOperationKind: binary Equals on class (Quality: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (QualityDefinitionItem: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (QueryPlan: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (RawEntry: source class static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary Equals on class (RawMessageCapture: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (RawMessageContent: source class static)
        3         0         0  UnsupportedOperationKind: binary Equals on class (ReadNextBlockResult: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (RecurringPaymentModel: source class static)
        2         1         2  UnsupportedOperationKind: binary Equals on class (Region: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (RegisterServiceInstanceCommand: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ReleaseFile: source class static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary Equals on class (RemoteEntry: source class static [type-initializer])
        3         1         0  UnsupportedOperationKind: binary Equals on class (RemoteSource: source class static)
        0         0         1  UnsupportedOperationKind: binary Equals on class (RemoteSyncConfig: source class static [type-initializer] [throws])
        1         0         0  UnsupportedOperationKind: binary Equals on class (ReportCellStyle: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (RequestTraceDetailsDto: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ResolutionInfo: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (ResolvedTaskConfigMode: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (ResolvedTool: source class static)
        9         0         0  UnsupportedOperationKind: binary Equals on class (ResolvedUserTaskForm: source class static)
       59         1         0  UnsupportedOperationKind: binary Equals on class (RestoreTargetData: source class static [type-initializer])
        2         2         0  UnsupportedOperationKind: binary Equals on class (Run: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (ScanFolderJob: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (ScanFolderTarget: source class static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary Equals on class (ScheduleInputDto: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (ScriptOutput: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (SearchFilterLevelValueModel: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (SearchModel: source class static)
        2         2         0  UnsupportedOperationKind: binary Equals on class (SearchOptions: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (SecurityIdentifier: source class static [type-initializer])
        6         0         0  UnsupportedOperationKind: binary Equals on class (SerializerRecord: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (ServerCertificatePair: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (SessionInfo: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (Settlement: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (Shipment: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (ShipmentUnitInfo: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (ShippingMethodModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (Signature: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (SiteInfo: source class static)
       20        20         4  UnsupportedOperationKind: binary Equals on class (Size: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on class (SoftInstallSelection: source class static [type-initializer])
        2         2         0  UnsupportedOperationKind: binary Equals on class (SourceCodePath: source class static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary Equals on class (SourceCodePath: source class static)
        0         0         1  UnsupportedOperationKind: binary Equals on class (SourceGeneratedFileInfo: source class static)
        2         1         0  UnsupportedOperationKind: binary Equals on class (SourceProviderState: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (SpecificationAttributeFilterModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (SpeedClassEntry: source class static [type-initializer])
        2         2         0  UnsupportedOperationKind: binary Equals on class (StepGenerateInfoDto: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (StfsDetails: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (StoreRoleId: source class static [type-initializer] [throws])
        3         3         0  UnsupportedOperationKind: binary Equals on class (StructuredLogException: source class static)
        5         3         0  UnsupportedOperationKind: binary Equals on class (SubsonicCredentials: source class static)
       18         8         3  UnsupportedOperationKind: binary Equals on class (Symbol: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on class (TabDrop: source class static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary Equals on class (TelemetryResource: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (TelemetryTrace: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (TextResourceContent: source class static)
        5         5         0  UnsupportedOperationKind: binary Equals on class (TextStyle: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (TierPriceModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (TokenFamily: source class static)
        3         2         0  UnsupportedOperationKind: binary Equals on class (TopicModel: source class static)
        3         3         1  UnsupportedOperationKind: binary Equals on class (Track: source class static)
        2         1         0  UnsupportedOperationKind: binary Equals on class (TurnMeta: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (TypeContainer: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (TypeModel: source class static)
        3         2         0  UnsupportedOperationKind: binary Equals on class (UnresolvedUri: source class static)
        4         1         0  UnsupportedOperationKind: binary Equals on class (UpdateInfo: source class static)
        3         0         0  UnsupportedOperationKind: binary Equals on class (UpdatedWorkflowDefinition: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (Urls: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on class (UserSettings: source class static)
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
        1         1         0  UnsupportedOperationKind: binary Equals on class (UserWord: source class static)
        2         0         0  UnsupportedOperationKind: binary Equals on class (VectorClock: source class static [throws])
        1         1         0  UnsupportedOperationKind: binary Equals on class (VendorModel: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (WarehouseModel: source class static)
        3         3         0  UnsupportedOperationKind: binary Equals on class (WeaverChatMessage: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (WebSocketAuthRequest: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (WebSocketRequest: source class static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary Equals on class (WebhookDelivery: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (Window: source class static)
        0         0         3  UnsupportedOperationKind: binary Equals on class (WorkflowImportFailure: source class static)
        2         0         2  UnsupportedOperationKind: binary Equals on class (XLColor: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on class (XRechnungInfo: source class static)
        1         0         0  UnsupportedOperationKind: binary Equals on class (XexDetails: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on class (YAxisConfiguration: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (YandexArtist: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (YandexArtistDirectAlbums: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (YandexPlaylist: source class static)
        1         1         0  UnsupportedOperationKind: binary Equals on class (YandexPlaylistTracks: source class static)
       23        16         5  UnsupportedOperationKind: binary Equals on delegate
        2         0         0  UnsupportedOperationKind: binary Equals on dynamic
        1         0         0  UnsupportedOperationKind: binary Equals on enum
        2         2         0  UnsupportedOperationKind: binary Equals on nullable (Area: source struct static [type-initializer])
        0         0         1  UnsupportedOperationKind: binary Equals on nullable (CPos: source struct static [type-initializer])
        0         0         1  UnsupportedOperationKind: binary Equals on nullable (Color: source struct static ref/out)
        3         0         0  UnsupportedOperationKind: binary Equals on nullable (ConverterRequestKey: source struct static)
        1         1         0  UnsupportedOperationKind: binary Equals on nullable (DateRangeBound: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on nullable (HBorder: source struct static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary Equals on nullable (HBorders: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on nullable (HInsets: source struct static)
        1         0         0  UnsupportedOperationKind: binary Equals on nullable (HLineSpacing: source struct static)
        1         1         0  UnsupportedOperationKind: binary Equals on nullable (Hotkey: source struct static)
        4         4         0  UnsupportedOperationKind: binary Equals on nullable (MaskOption: source struct static)
        1         0         0  UnsupportedOperationKind: binary Equals on nullable (PlanTableInstance: source struct static)
        1         1         0  UnsupportedOperationKind: binary Equals on nullable (Point3D: source struct static [type-initializer])
        2         0         2  UnsupportedOperationKind: binary Equals on nullable (Point: source struct static)
        2         2         0  UnsupportedOperationKind: binary Equals on nullable (SheetPoint: source struct static)
        1         0         0  UnsupportedOperationKind: binary Equals on nullable (Size: source struct static ref/out)
        1         1         0  UnsupportedOperationKind: binary Equals on nullable (Size: source struct static)
        1         1         0  UnsupportedOperationKind: binary Equals on nullable (UniqueAddress: source struct static)
       14         6         2  UnsupportedOperationKind: binary Equals on struct
        3         0         0  UnsupportedOperationKind: binary Equals on struct (AnsiStyle: source struct static)
        2         2         2  UnsupportedOperationKind: binary Equals on struct (Area: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on struct (BluRayDiffractionChannelState: source struct static)
        1         1         0  UnsupportedOperationKind: binary Equals on struct (BoundItemsBag: source struct static)
        1         1         0  UnsupportedOperationKind: binary Equals on struct (CanaryPoint: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on struct (CaretRange: source struct static)
        1         0         0  UnsupportedOperationKind: binary Equals on struct (CellBorder: source struct static [type-initializer])
        0         0         1  UnsupportedOperationKind: binary Equals on struct (Character: source struct static ref/out)
        1         0         0  UnsupportedOperationKind: binary Equals on struct (ClipReference: source struct static [type-initializer] [throws])
        1         1         1  UnsupportedOperationKind: binary Equals on struct (Color: source struct static ref/out)
        1         1         0  UnsupportedOperationKind: binary Equals on struct (Compositions: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on struct (Coord: source struct static)
        1         0         0  UnsupportedOperationKind: binary Equals on struct (Corner: source struct static)
        1         1         0  UnsupportedOperationKind: binary Equals on struct (CropQuad: source struct static [throws])
        4         0         0  UnsupportedOperationKind: binary Equals on struct (DirectedConnection: source struct static ref/out)
        1         1         0  UnsupportedOperationKind: binary Equals on struct (DurableTaskSubscriber: source struct static)
        1         0         0  UnsupportedOperationKind: binary Equals on struct (Edge: source struct static)
        3         2         0  UnsupportedOperationKind: binary Equals on struct (FileStamp: source struct static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary Equals on struct (Generation: source struct static)
        1         0         0  UnsupportedOperationKind: binary Equals on struct (GerberPoint: source struct static)
        1         0         0  UnsupportedOperationKind: binary Equals on struct (HBorder: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on struct (HBorders: source struct static [type-initializer])
        2         1         0  UnsupportedOperationKind: binary Equals on struct (HCharFormat: source struct static)
        1         1         0  UnsupportedOperationKind: binary Equals on struct (HeaderProviderState: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on struct (InterfaceNamesModel: source struct static)
        1         0         0  UnsupportedOperationKind: binary Equals on struct (InterfaceOptionsModel: source struct static)
       15        15         0  UnsupportedOperationKind: binary Equals on struct (Key: source struct static)
        6         6         0  UnsupportedOperationKind: binary Equals on struct (LocationId: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on struct (LogDraftId: source struct static)
        1         0         0  UnsupportedOperationKind: binary Equals on struct (MTextFormat: source struct static)
        3         3         0  UnsupportedOperationKind: binary Equals on struct (MemberPath: source struct static [type-initializer])
        2         2         0  UnsupportedOperationKind: binary Equals on struct (MondValue: source struct static ref/out [type-initializer])
       30         5         0  UnsupportedOperationKind: binary Equals on struct (MouseButton: source struct static)
        0         0         6  UnsupportedOperationKind: binary Equals on struct (NewId: source struct static ref/out)
        3         3         0  UnsupportedOperationKind: binary Equals on struct (Part: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Equals on struct (Patch: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Equals on struct (PhpValue: source struct static [type-initializer])
        1         1         1  UnsupportedOperationKind: binary Equals on struct (PixelInsets: source struct static [type-initializer])
        2         2         1  UnsupportedOperationKind: binary Equals on struct (Position: source struct static ref/out)
        1         1         0  UnsupportedOperationKind: binary Equals on struct (PresetJudgement: source struct static)
        1         1         0  UnsupportedOperationKind: binary Equals on struct (PreviewScreen: source struct static)
        1         0         0  UnsupportedOperationKind: binary Equals on struct (ReadingKey: source struct static)
        2         2         0  UnsupportedOperationKind: binary Equals on struct (ReminderTableEntryIdentity: source struct static)
        1         1         0  UnsupportedOperationKind: binary Equals on struct (SeqNo: source struct static [type-initializer])
        2         1         1  UnsupportedOperationKind: binary Equals on struct (Size: source struct static ref/out)
        1         0         0  UnsupportedOperationKind: binary Equals on struct (Snowflake: source struct static [type-initializer])
        4         2         0  UnsupportedOperationKind: binary Equals on struct (SqlRowLimit: source struct static)
        3         1         0  UnsupportedOperationKind: binary Equals on struct (StolenReference: source struct static ref/out)
        4         0         4  UnsupportedOperationKind: binary Equals on struct (Substring: source struct static ref/out)
        0         0         1  UnsupportedOperationKind: binary Equals on struct (Target: source struct static ref/out)
        4         4         0  UnsupportedOperationKind: binary Equals on struct (Token: source struct static ref/out)
        3         3         3  UnsupportedOperationKind: binary Equals on struct (TypePair: source struct static)
        1         1         0  UnsupportedOperationKind: binary Equals on struct (UInt128: source struct static ref/out [type-initializer])
        0         0         1  UnsupportedOperationKind: binary Equals on struct (UInt128: source struct static ref/out)
       44         7         0  UnsupportedOperationKind: binary Equals on struct (UPath: source struct static [type-initializer])
        0         0         2  UnsupportedOperationKind: binary Equals on struct (Vector3f: source struct static [type-initializer])
        2         1         1  UnsupportedOperationKind: binary Equals on struct (Vector: source struct static ref/out)
        0         0         1  UnsupportedOperationKind: binary Equals on struct (WAngle: source struct static [type-initializer])
        1         0         1  UnsupportedOperationKind: binary Equals on struct (WPos: source struct static ref/out [type-initializer])
        2         2         1  UnsupportedOperationKind: binary Equals on struct (WPos: source struct static ref/out)
        2         2         1  UnsupportedOperationKind: binary Equals on struct (WRot: source struct static ref/out)
        2         2         1  UnsupportedOperationKind: binary Equals on struct (WVec: source struct static ref/out)
        1         1         0  UnsupportedOperationKind: binary Equals on struct (WalProviderState: source struct static [type-initializer])
        0         0        18  UnsupportedOperationKind: binary Equals on struct (ZooKeeperPath: source struct static [type-initializer])
        4         4         0  UnsupportedOperationKind: binary Equals on struct (bigint: source struct static [type-initializer])
       10         1         0  UnsupportedOperationKind: binary Equals on type parameter
        5         0         0  UnsupportedOperationKind: binary ExclusiveOr on System_IntPtr
        8         0         0  UnsupportedOperationKind: binary ExclusiveOr on System_UIntPtr
        2         2         0  UnsupportedOperationKind: binary ExclusiveOr on struct (MondValue: source struct static ref/out [type-initializer])
        1         1         0  UnsupportedOperationKind: binary ExclusiveOr on struct (bigint: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary ExclusiveOr on type parameter
        1         0         0  UnsupportedOperationKind: binary GreaterThan on System_DateTime
        4         1         0  UnsupportedOperationKind: binary GreaterThan on nullable
        2         1         0  UnsupportedOperationKind: binary GreaterThan on struct
        2         2         0  UnsupportedOperationKind: binary GreaterThan on struct (DefunctSiloEntryPriority: source struct static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary GreaterThan on struct (DirectedConnection: source struct static ref/out)
        2         2         0  UnsupportedOperationKind: binary GreaterThan on struct (MondValue: source struct static ref/out [type-initializer])
       11         0         0  UnsupportedOperationKind: binary GreaterThan on struct (ParabolicStopValue: source struct static [type-initializer])
        6         0         0  UnsupportedOperationKind: binary GreaterThan on struct (Priority: source struct static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary GreaterThan on struct (RationalTime: source struct static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary GreaterThan on struct (SemVersion: source struct static [type-initializer])
       25         2         0  UnsupportedOperationKind: binary GreaterThan on type parameter
        0         0         1  UnsupportedOperationKind: binary GreaterThanOrEqual on class (ClientVersion: source class static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary GreaterThanOrEqual on nullable
        4         2         0  UnsupportedOperationKind: binary GreaterThanOrEqual on nullable (DateTimeUtc: source struct static)
        1         0         0  UnsupportedOperationKind: binary GreaterThanOrEqual on struct
        2         2         0  UnsupportedOperationKind: binary GreaterThanOrEqual on struct (MondValue: source struct static ref/out [type-initializer])
        3         0         0  UnsupportedOperationKind: binary GreaterThanOrEqual on struct (ParabolicStopValue: source struct static [type-initializer])
       11         0         4  UnsupportedOperationKind: binary GreaterThanOrEqual on type parameter
        1         0         0  UnsupportedOperationKind: binary LeftShift on System_UIntPtr
        2         2         0  UnsupportedOperationKind: binary LeftShift on struct
        4         1         0  UnsupportedOperationKind: binary LessThan on nullable
        2         0         0  UnsupportedOperationKind: binary LessThan on nullable (DateTimeUtc: source struct static)
        1         1         0  UnsupportedOperationKind: binary LessThan on nullable (Snowflake: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary LessThan on struct
        1         0         0  UnsupportedOperationKind: binary LessThan on struct (Cost: source struct static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary LessThan on struct (DirectedConnection: source struct static ref/out)
        2         2         0  UnsupportedOperationKind: binary LessThan on struct (MondValue: source struct static ref/out [type-initializer])
        9         0         0  UnsupportedOperationKind: binary LessThan on struct (ParabolicStopValue: source struct static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary LessThan on struct (RationalTime: source struct static [type-initializer])
       51         6         0  UnsupportedOperationKind: binary LessThan on type parameter
        3         0         0  UnsupportedOperationKind: binary LessThanOrEqual on nullable
        1         0         0  UnsupportedOperationKind: binary LessThanOrEqual on struct
        1         0         0  UnsupportedOperationKind: binary LessThanOrEqual on struct (Cost: source struct static [type-initializer])
        2         2         0  UnsupportedOperationKind: binary LessThanOrEqual on struct (MondValue: source struct static ref/out [type-initializer])
        3         0         0  UnsupportedOperationKind: binary LessThanOrEqual on struct (ParabolicStopValue: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary LessThanOrEqual on struct (RationalTime: source struct static [type-initializer])
        0         0         1  UnsupportedOperationKind: binary LessThanOrEqual on struct (Size: source struct static ref/out)
       13         1         0  UnsupportedOperationKind: binary LessThanOrEqual on type parameter
        2         2         0  UnsupportedOperationKind: binary Multiply on System_Single (Colorf: source struct static [type-initializer])
       42        18         6  UnsupportedOperationKind: binary Multiply on System_Single (Vector3f: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Multiply on System_UIntPtr
        1         0         0  UnsupportedOperationKind: binary Multiply on class (BidAsk: source class static [type-initializer])
       11         3         0  UnsupportedOperationKind: binary Multiply on class (VariableAverageExpression: source class static [type-initializer])
        0         0        18  UnsupportedOperationKind: binary Multiply on delegate (: source class static)
        8         0         2  UnsupportedOperationKind: binary Multiply on struct
        0         0         3  UnsupportedOperationKind: binary Multiply on struct (Ball: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Multiply on struct (Color: source struct static ref/out)
        2         2         0  UnsupportedOperationKind: binary Multiply on struct (MondValue: source struct static ref/out [type-initializer])
        4         2         0  UnsupportedOperationKind: binary Multiply on struct (Vector3f: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Multiply on struct (WVec: source struct static ref/out)
        0         0         6  UnsupportedOperationKind: binary Multiply on struct (XMatrix: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Multiply on struct (bigint: source struct static [type-initializer])
       39        22         6  UnsupportedOperationKind: binary Multiply on type parameter
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (AccessToken: source class static)
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (ActivitySnapshot: source class static)
        4         3         0  UnsupportedOperationKind: binary NotEquals on class (ActorPath: source class static [type-initializer])
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (AddBlogCommentModel: source class static)
        0         0         3  UnsupportedOperationKind: binary NotEquals on class (AddNewsCommentModel: source class static)
        0         0         3  UnsupportedOperationKind: binary NotEquals on class (AddProductReviewModel: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (Address: source class static [type-initializer])
        4         4         1  UnsupportedOperationKind: binary NotEquals on class (AgentSchedule: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (AnalyzerOptions: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (ApiKeyEntry: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (AssemblySnapshot: source class static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (AsusKeyboardExtraMapping: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (AudioFormat: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (AuthResponse: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (BaseAggregateRoot: source class static [throws])
        2         2         1  UnsupportedOperationKind: binary NotEquals on class (BidAsk: source class static [type-initializer])
        5         3         0  UnsupportedOperationKind: binary NotEquals on class (BluRayDiscParameters: source class static [throws])
        6         6         0  UnsupportedOperationKind: binary NotEquals on class (BodyParameter: source class static [throws])
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (BpmnDiagnosticLogPayload: source class static)
        3         1         0  UnsupportedOperationKind: binary NotEquals on class (CachedBuild: source class static)
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (CallBridgedPayload: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (CanaryReport: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (CatalogState: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (CcoCacheControl: source class static [type-initializer] [throws])
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (CertificateCacheEntry: source class static)
        4         0         0  UnsupportedOperationKind: binary NotEquals on class (ChainSegment: source class static [type-initializer])
        4         4         0  UnsupportedOperationKind: binary NotEquals on class (ChartTooltipRoom: source class static)
        2         2         0  UnsupportedOperationKind: binary NotEquals on class (Choice: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (ClaimedClientData: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (ClientProgram: source class static [type-initializer])
        1         0         1  UnsupportedOperationKind: binary NotEquals on class (ClientVersion: source class static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary NotEquals on class (CloseInformation: source class static [type-initializer])
        5         2         2  UnsupportedOperationKind: binary NotEquals on class (Command: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (CompilationCacheEntry: source class static)
        2         2         0  UnsupportedOperationKind: binary NotEquals on class (CompilerCommand: source class static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on class (ConnectionLifecycleResult: source class static)
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (ConnectionScope: source class static [type-initializer])
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (ContextModel: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (ContractWithdrawalLink: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (ConverterDelegateFactory: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (CostItem: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (CredentialsResponse: source class static [type-initializer])
        2         2         0  UnsupportedOperationKind: binary NotEquals on class (Currency: source class static [type-initializer] [throws])
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (Currency: source class static [type-initializer])
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (CurrencyPair: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (CustomerEmail: source class static [throws])
        6         6         0  UnsupportedOperationKind: binary NotEquals on class (DashboardSnapshot: source class static)
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (DataContract: source class static)
        4         2         0  UnsupportedOperationKind: binary NotEquals on class (DataProperty: source class static [throws])
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (Declaration: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (DeploymentDirectory: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (DiffResult: source class static)
        3         3         1  UnsupportedOperationKind: binary NotEquals on class (DirectoryPath: source class static)
        2         2         0  UnsupportedOperationKind: binary NotEquals on class (DiscoveryLookupResult: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (DlssNrOnAmdRelease: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (DomainConfig: source class static)
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (DotNetRuntimeVersion: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (DowngradeMarker: source class static)
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (DueCandidateCursor: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (DvdTitleChoice: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (EditorFileFormat: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (Entry: source class static)
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (EventMethodInfo: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (FileFormat: source class static)
        5         1         0  UnsupportedOperationKind: binary NotEquals on class (FileStamp: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (FilenFileEntry: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (FolderAudit: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (ForwardRequest: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (GenericGraphicsInfo: source class static)
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (GitRemote: source class static)
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (GlobalOptionInfo: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (GptHeader: source class static [type-initializer])
        2         2         0  UnsupportedOperationKind: binary NotEquals on class (HPage: source class static)
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (HandlerExit: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (HandlerRegion: source class static)
        2         1         0  UnsupportedOperationKind: binary NotEquals on class (HardInstallSelection: source class static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (HttpWorkflowLookupResult: source class static)
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (IncludedMember: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (IndexDefinitionsSent: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (IndexUsageSent: source class static)
        2         1         0  UnsupportedOperationKind: binary NotEquals on class (InlineIcon: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (InventoryItem: source class static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (InvitationReference: source class static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (JournalEntry: source class static)
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (Jump: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (LabelFonts: source class static)
        5         1         1  UnsupportedOperationKind: binary NotEquals on class (Language: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (LicenseData: source class static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary NotEquals on class (LinuxWrapperRunner: source class static)
        4         4         0  UnsupportedOperationKind: binary NotEquals on class (LiveControlEvent: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (LoaderBlockCache: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (MachineCpuSample: source class static [type-initializer])
        3         1         0  UnsupportedOperationKind: binary NotEquals on class (ManagerBuild: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (MatchedItem: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (McpTokenEntry: source class static)
        4         0         0  UnsupportedOperationKind: binary NotEquals on class (MessageTemplateHolder: source class static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on class (MetricPoint: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (MysUserSubscribeConfig: source class static)
        2         2         0  UnsupportedOperationKind: binary NotEquals on class (Namespace: source class static [throws])
        1         0         1  UnsupportedOperationKind: binary NotEquals on class (NeutralCacheControl: source class static)
        4         2         0  UnsupportedOperationKind: binary NotEquals on class (NeutralContent: source class static)
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (NeutralMessage: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (NeutralSystemMessage: source class static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on class (NeutralToolChoice: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (NoteEvent: source class static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (OpenTelemetryDroppedItemSummary: source class static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on class (OtlpLogRecord: source class static)
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (Outcomes: source class static [type-initializer])
        6         6         0  UnsupportedOperationKind: binary NotEquals on class (OutputConverterConfiguration: source class static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on class (OutputConverterRegistration: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (PackageCheckResult: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (PackageEntry: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (Paragraph: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (ParagraphBorderGroup: source class static [type-initializer])
        6         6         0  UnsupportedOperationKind: binary NotEquals on class (Parameter: source class static [throws])
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (ParseIssue: source class static)
        9         6         0  UnsupportedOperationKind: binary NotEquals on class (ParticipantReference: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (Payload: source class static [type-initializer])
        2         2         2  UnsupportedOperationKind: binary NotEquals on class (PaymentMethodId: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (PaymentMethodModel: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (PendingOperationEntry: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (PixivTagSubscribeConfig: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (PixivUserSubscribeConfig: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (PluginLoadProblem: source class static)
        2         1         0  UnsupportedOperationKind: binary NotEquals on class (PluginManifest: source class static)
        4         4         0  UnsupportedOperationKind: binary NotEquals on class (Point: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (Point: source class static)
        3         2         0  UnsupportedOperationKind: binary NotEquals on class (PoolRarityRef: source class static)
        2         0         0  UnsupportedOperationKind: binary NotEquals on class (PororocaCollection: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (PororocaEnvironment: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (PororocaHttpRequestBody: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (PororocaRequest: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (PororocaRequestAuth: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (PortMapping: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (PreCheck: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (ProcessModuleInfo: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (ProductAttributeValueModel: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (ProductReviewOverviewModel: source class static)
        4         2         1  UnsupportedOperationKind: binary NotEquals on class (ProjectItem: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (ProviderFileReference: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (QueueItem: source class static)
        3         2         0  UnsupportedOperationKind: binary NotEquals on class (RawMessageContent: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (RawMessageIntegrityFailure: source class static)
        1         0         1  UnsupportedOperationKind: binary NotEquals on class (Region: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (RemoteChild: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (RemoteControlConfig: source class static)
        2         1         0  UnsupportedOperationKind: binary NotEquals on class (RemoteEntry: source class static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary NotEquals on class (RemoteSource: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (RepairInputDto: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (Replacement: source class static)
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (ReplacementInfo: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (RequestProfile: source class static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on class (ResolvedUserTaskForm: source class static)
        2         2         0  UnsupportedOperationKind: binary NotEquals on class (RestoreTargetData: source class static [type-initializer])
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (Result: source class static [throws])
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (ResumedElement: source class static)
        4         4         0  UnsupportedOperationKind: binary NotEquals on class (SankeyEdge: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (ScannedFile: source class static [type-initializer])
        0         0         1  UnsupportedOperationKind: binary NotEquals on class (ScheduleChange: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (ScriptDeployState: source class static)
        2         0         0  UnsupportedOperationKind: binary NotEquals on class (SearchOptions: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (SecurityIdentifier: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (ServiceIdentity: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (ServiceRegistryBody: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (Settings: source class static [throws])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (ShippingMethodModel: source class static)
        2         2         0  UnsupportedOperationKind: binary NotEquals on class (ShoppingCartItemModel: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (ShoppingCartModel: source class static)
        0         0         2  UnsupportedOperationKind: binary NotEquals on class (SiloAddress: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (SingleOperationToken: source class static)
        2         2         0  UnsupportedOperationKind: binary NotEquals on class (SourceCodePath: source class static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary NotEquals on class (SourceCodePath: source class static)
        2         2         0  UnsupportedOperationKind: binary NotEquals on class (SpreadsheetRenderedRegion: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (Statements: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (StdioIpcEnvelope: source class static)
        6         3         0  UnsupportedOperationKind: binary NotEquals on class (StructuredLogDroppedEventSummary: source class static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on class (StructuredLogEvent: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (SubscribePO: source class static)
        2         1         0  UnsupportedOperationKind: binary NotEquals on class (SubsonicCredentials: source class static)
        5         5         0  UnsupportedOperationKind: binary NotEquals on class (SummaryStyle: source class static [type-initializer])
       20        15         4  UnsupportedOperationKind: binary NotEquals on class (Symbol: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (SystemStatusProcessDto: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (Target: source class static [throws])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (TaskResultSummary: source class static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on class (TelemetryTrace: source class static)
        5         5         0  UnsupportedOperationKind: binary NotEquals on class (TextStyle: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (ThemePreset: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (TitleSummaryConfig: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (TokenFamily: source class static)
        2         1         0  UnsupportedOperationKind: binary NotEquals on class (TokenFamilyReference: source class static)
        0         0         3  UnsupportedOperationKind: binary NotEquals on class (ToolInfo: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (TurnMeta: source class static)
        5         2         0  UnsupportedOperationKind: binary NotEquals on class (TypeModel: source class static)
        2         1         0  UnsupportedOperationKind: binary NotEquals on class (UnresolvedUri: source class static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (UpdateChatSpanRequest: source class static [throws])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (UsageChatSegment: source class static)
        9         0         0  UnsupportedOperationKind: binary NotEquals on class (UserTaskFormReference: source class static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on class (UserTaskInvitation: source class static)
        0         0         3  UnsupportedOperationKind: binary NotEquals on class (UserTaskInvitationDelivery: source class static)
        0         0         3  UnsupportedOperationKind: binary NotEquals on class (UserTaskMaterialization: source class static)
       18         9         0  UnsupportedOperationKind: binary NotEquals on class (UserTaskOperation: source class static)
        6         6         0  UnsupportedOperationKind: binary NotEquals on class (ValidationErrors: source class static)
        2         2         0  UnsupportedOperationKind: binary NotEquals on class (WalletId: source class static [type-initializer] [throws])
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (WalletObjectId: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (WebSearchCall: source class static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (WebsitePO: source class static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on class (Window: source class static)
        4         2         0  UnsupportedOperationKind: binary NotEquals on class (XLColor: source class static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary NotEquals on class (XLDifferentialFillValue: source class static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary NotEquals on class (XLDxfValue: source class static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on class (XRechnungInfo: source class static)
        7         6         4  UnsupportedOperationKind: binary NotEquals on delegate
        4         4         0  UnsupportedOperationKind: binary NotEquals on enum
        0         0         3  UnsupportedOperationKind: binary NotEquals on nullable (Color: source struct static [type-initializer])
        5         5         0  UnsupportedOperationKind: binary NotEquals on nullable (Color: source struct static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on nullable (ConverterRequestKey: source struct static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on nullable (FileVersion: source struct static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on nullable (LocationKey: source struct static [type-initializer])
        0         0         1  UnsupportedOperationKind: binary NotEquals on nullable (Position: source struct static ref/out)
        1         0         0  UnsupportedOperationKind: binary NotEquals on nullable (Size: source struct static)
        3         0         0  UnsupportedOperationKind: binary NotEquals on nullable (TypePair: source struct static)
       14         7         0  UnsupportedOperationKind: binary NotEquals on struct
        1         1         0  UnsupportedOperationKind: binary NotEquals on struct (AcmeChallengeType: source struct static)
        2         2         0  UnsupportedOperationKind: binary NotEquals on struct (Area: source struct static [type-initializer])
        4         4         0  UnsupportedOperationKind: binary NotEquals on struct (AutoSizingVisualState: source struct static)
        0         0         1  UnsupportedOperationKind: binary NotEquals on struct (BoundingBox: source struct static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on struct (CaretRange: source struct static)
        0         0         1  UnsupportedOperationKind: binary NotEquals on struct (Character: source struct static ref/out)
        7         1         0  UnsupportedOperationKind: binary NotEquals on struct (Color: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on struct (Coord: source struct static)
        0         0         2  UnsupportedOperationKind: binary NotEquals on struct (FieldIndex: source struct static [throws])
        1         1         0  UnsupportedOperationKind: binary NotEquals on struct (FileSignature: source struct static)
        5         4         0  UnsupportedOperationKind: binary NotEquals on struct (FileStamp: source struct static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary NotEquals on struct (Generation: source struct static)
        2         1         0  UnsupportedOperationKind: binary NotEquals on struct (GerberPoint: source struct static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on struct (HCharFormat: source struct static)
        3         2         0  UnsupportedOperationKind: binary NotEquals on struct (HeaderProviderState: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary NotEquals on struct (KeySignature: source struct static)
        6         0         0  UnsupportedOperationKind: binary NotEquals on struct (LocationId: source struct static [type-initializer])
        4         2         0  UnsupportedOperationKind: binary NotEquals on struct (MondValue: source struct static ref/out [type-initializer])
        0         0         1  UnsupportedOperationKind: binary NotEquals on struct (Position: source struct static ref/out)
        1         1         0  UnsupportedOperationKind: binary NotEquals on struct (SearchMarkerLayout: source struct static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on struct (SelectionRun: source struct static [type-initializer])
        2         2         2  UnsupportedOperationKind: binary NotEquals on struct (Size: source struct static ref/out)
        1         1         0  UnsupportedOperationKind: binary NotEquals on struct (Snowflake: source struct static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary NotEquals on struct (SqlRowLimit: source struct static)
        4         4         0  UnsupportedOperationKind: binary NotEquals on struct (Substring: source struct static ref/out)
        0         0         4  UnsupportedOperationKind: binary NotEquals on struct (TableLayoutOverrides: source struct static)
        1         0         0  UnsupportedOperationKind: binary NotEquals on struct (TimeSignature: source struct static)
        1         1         0  UnsupportedOperationKind: binary NotEquals on struct (TimelineEntityKey: source struct static)
        4         0         0  UnsupportedOperationKind: binary NotEquals on struct (UPath: source struct static [type-initializer])
        0         0         2  UnsupportedOperationKind: binary NotEquals on struct (Vector3f: source struct static [type-initializer])
        2         1         0  UnsupportedOperationKind: binary NotEquals on struct (WalProviderState: source struct static [type-initializer])
        4         4         0  UnsupportedOperationKind: binary NotEquals on struct (XLBorderLine: source struct static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary NotEquals on struct (XLFontName: source struct static [throws])
        0         0         6  UnsupportedOperationKind: binary NotEquals on struct (XMatrix: source struct static [type-initializer])
        0         0         3  UnsupportedOperationKind: binary NotEquals on struct (ZooKeeperPath: source struct static [type-initializer])
        2         0         0  UnsupportedOperationKind: binary NotEquals on type parameter
        1         0         0  UnsupportedOperationKind: binary Or on System_IntPtr
        2         0         0  UnsupportedOperationKind: binary Or on System_UIntPtr
        1         1         0  UnsupportedOperationKind: binary Or on struct
        0         0         1  UnsupportedOperationKind: binary Or on struct (DiscordPermissions: source struct static [type-initializer])
        2         2         0  UnsupportedOperationKind: binary Or on struct (MondValue: source struct static ref/out [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Or on struct (bigint: source struct static [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Or on type parameter
        2         2         0  UnsupportedOperationKind: binary Remainder on struct (MondValue: source struct static ref/out [type-initializer])
        2         0         0  UnsupportedOperationKind: binary Remainder on type parameter
        1         0         0  UnsupportedOperationKind: binary RightShift on System_IntPtr
        2         0         0  UnsupportedOperationKind: binary RightShift on System_UIntPtr
        0         0         1  UnsupportedOperationKind: binary RightShift on interface (: source class static)
        1         1         0  UnsupportedOperationKind: binary RightShift on struct
        1         0         0  UnsupportedOperationKind: binary Subtract on System_Double
       16         0         0  UnsupportedOperationKind: binary Subtract on System_IntPtr
        1         0         0  UnsupportedOperationKind: binary Subtract on System_UIntPtr
        1         0         0  UnsupportedOperationKind: binary Subtract on class (BidAsk: source class static [type-initializer])
        0         0         2  UnsupportedOperationKind: binary Subtract on class (MapInternal: source class static [type-initializer])
        3         0         0  UnsupportedOperationKind: binary Subtract on class (VariableAverageExpression: source class static [type-initializer])
       14        12         0  UnsupportedOperationKind: binary Subtract on enum
       82        43         6  UnsupportedOperationKind: binary Subtract on struct
       12         0         0  UnsupportedOperationKind: binary Subtract on struct (Ball: source struct static [type-initializer])
        1         0         0  UnsupportedOperationKind: binary Subtract on struct (Fraction: source struct static [type-initializer])
        5         0         0  UnsupportedOperationKind: binary Subtract on struct (GcStats: source struct static [type-initializer])
        0         0         1  UnsupportedOperationKind: binary Subtract on struct (Map: source struct static [type-initializer])
        2         2         0  UnsupportedOperationKind: binary Subtract on struct (MondValue: source struct static ref/out [type-initializer])
        1         1         0  UnsupportedOperationKind: binary Subtract on struct (MondValue: source struct static ref/out)
        3         0         0  UnsupportedOperationKind: binary Subtract on struct (ParabolicStopValue: source struct static [type-initializer])
        4         0         0  UnsupportedOperationKind: binary Subtract on struct (RationalTime: source struct static [type-initializer])
        3         3         0  UnsupportedOperationKind: binary Subtract on struct (TechnicalRatingValue: source struct static [type-initializer])
       48        18         2  UnsupportedOperationKind: binary Subtract on struct (Vector3f: source struct static [type-initializer])
        0         0         1  UnsupportedOperationKind: binary Subtract on struct (WAngle: source struct static [type-initializer])
        9         5         0  UnsupportedOperationKind: binary Subtract on struct (WPos: source struct static ref/out [type-initializer])
        3         3         0  UnsupportedOperationKind: binary Subtract on struct (WPos: source struct static ref/out)
        3         3         0  UnsupportedOperationKind: binary Subtract on struct (WVec: source struct static ref/out)
        1         1         0  UnsupportedOperationKind: binary Subtract on struct (bigint: source struct static [type-initializer])
       23         7         4  UnsupportedOperationKind: binary Subtract on type parameter
        0         0         4  UnsupportedOperationKind: call ATL.Logging.LogDelegator static ref/out
        1         0         0  UnsupportedOperationKind: call AgileConfig.Server.IService.ISettingService interface ref/out
        4         2         0  UnsupportedOperationKind: call Akka.Serialization.V2.AddressFormatter instance ref/out
        8         6         0  UnsupportedOperationKind: call Akka.Serialization.V2.AkkaSerializer instance ref/out
        2         1         0  UnsupportedOperationKind: call Akka.Serialization.V2.AkkaSerializer instance ref/out generic
        6         2         0  UnsupportedOperationKind: call Autarkysoft.Bitcoin.Cryptography.EllipticCurve.Calc instance ref/out
        2         0         0  UnsupportedOperationKind: call Autarkysoft.Bitcoin.Cryptography.EllipticCurve.PointJacobian instance ref/out
        1         0         0  UnsupportedOperationKind: call Autarkysoft.Bitcoin.Cryptography.EllipticCurve.Primitives.Scalar4x64 instance ref/out
        3         2         0  UnsupportedOperationKind: call Autarkysoft.Bitcoin.Encoders.Address static ref/out
        1         1        10  UnsupportedOperationKind: call Avalonia.AvaloniaObject instance ref/out generic
       17         6         0  UnsupportedOperationKind: call BEPUutilities.AffineTransform static ref/out
       22        17         0  UnsupportedOperationKind: call BEPUutilities.BoundingBox instance ref/out
       16         6         0  UnsupportedOperationKind: call BEPUutilities.BoundingBox static ref/out
        4         0         0  UnsupportedOperationKind: call BEPUutilities.DataStructures.QuickList instance ref/out
        3         0         0  UnsupportedOperationKind: call BEPUutilities.DataStructures.RawValueList instance ref/out
        5         0         0  UnsupportedOperationKind: call BEPUutilities.DataStructures.TinyStructList instance ref/out
        4         0         2  UnsupportedOperationKind: call BEPUutilities.Matrix static ref/out
        8         1         0  UnsupportedOperationKind: call BEPUutilities.Matrix2x2 static ref/out
        1         0         0  UnsupportedOperationKind: call BEPUutilities.Matrix2x3 static ref/out
      101        14        67  UnsupportedOperationKind: call BEPUutilities.Matrix3x3 static ref/out
       57         3        14  UnsupportedOperationKind: call BEPUutilities.Quaternion static ref/out
       11         7         0  UnsupportedOperationKind: call BEPUutilities.Ray instance ref/out
       23         2         2  UnsupportedOperationKind: call BEPUutilities.RigidTransform static ref/out
       22         5         0  UnsupportedOperationKind: call BEPUutilities.Toolbox static ref/out
        6         0         1  UnsupportedOperationKind: call BEPUutilities.Vector2 static ref/out
      296        91        33  UnsupportedOperationKind: call BEPUutilities.Vector3 static ref/out
        1         1         0  UnsupportedOperationKind: call BTCPayServer.Rating.Extensions static ref/out
       15        15         0  UnsupportedOperationKind: call Blazilla.EditContextExtensions static
       29        26         9  UnsupportedOperationKind: call C5.DictionaryBase virtual ref/out
        2         0         0  UnsupportedOperationKind: call C5.HashSet virtual ref/out
        4         4         0  UnsupportedOperationKind: call C5.IDictionary interface ref/out
        3         1         0  UnsupportedOperationKind: call C5.IPriorityQueue interface ref/out
        0         0         2  UnsupportedOperationKind: call ClosedXML.Excel.IXLWorksheets interface ref/out
        0         0         3  UnsupportedOperationKind: call Common.Streams.BitStream virtual ref/out
        1         0         0  UnsupportedOperationKind: call CommunityToolkit.HighPerformance.Helpers.BitHelper static ref/out
        0         0        19  UnsupportedOperationKind: call CommunityToolkit.Mvvm.ComponentModel.ObservableObject instance ref/out generic
        1         1         0  UnsupportedOperationKind: call Concentus.Common.SpeexResampler instance ref/out
        1         1         0  UnsupportedOperationKind: call CsvHelper.CsvWriter instance
        1         1         0  UnsupportedOperationKind: call DBADash.DBCollector static ref/out
        0         0         1  UnsupportedOperationKind: call DiscImageStudio.Core.DvdTrackGeometry instance ref/out
        9         9         0  UnsupportedOperationKind: call DotNetCore.CAP.Internal.Helper static ref/out generic
        8         5         0  UnsupportedOperationKind: call Duplicati.Library.AutoUpdater.PreloadSettingsLoader static ref/out
        1         0         0  UnsupportedOperationKind: call Duplicati.Library.Main.IOperationProgress interface ref/out
        1         0         0  UnsupportedOperationKind: call Duplicati.Library.Modules.Builtin.ReportHelper virtual ref/out
        2         2         0  UnsupportedOperationKind: call Duplicati.Library.Utility.Win32 static ref/out
        2         2         0  UnsupportedOperationKind: call ET.IAddBuffWatcher interface ref/out
        2         2         0  UnsupportedOperationKind: call ET.IRemoveBuffWatcher interface ref/out
       12         7         0  UnsupportedOperationKind: call ET.StepParaHelper static ref/out
       32         9         0  UnsupportedOperationKind: call ET.TimerComponentSystem static ref/out
       23        20         0  UnsupportedOperationKind: call FASTER.core.ClientSession instance ref/out
        8         8         0  UnsupportedOperationKind: call FASTER.core.LockableUnsafeContext instance ref/out
        1         1         0  UnsupportedOperationKind: call FASTER.core.LongFasterEqualityComparer instance ref/out
        7         7         0  UnsupportedOperationKind: call FASTER.core.SpanByte instance ref/out
        2         2         0  UnsupportedOperationKind: call FASTER.core.SpanByteComparer static ref/out
        1         1         0  UnsupportedOperationKind: call FASTER.core.StringFasterEqualityComparer instance ref/out
        3         2         0  UnsupportedOperationKind: call FluentIL.Arrays static ref/out
        2         1         0  UnsupportedOperationKind: call FluentIL.Extensions.PointCutExtensions static ref/out
        3         1         0  UnsupportedOperationKind: call FluentIL.Statements static ref/out
        7         7         0  UnsupportedOperationKind: call FluentIL.TypeMembers static ref/out
       12        10         0  UnsupportedOperationKind: call FluentIL.Values static ref/out
        0         0         1  UnsupportedOperationKind: call Fluid.FluidParserExtensions static ref/out
        2         0         0  UnsupportedOperationKind: call Fluxzy.Core.ClientH2FingerprintRecorder instance ref/out
       14         4         0  UnsupportedOperationKind: call Foster.Framework.Batcher instance ref/out
       15         6         0  UnsupportedOperationKind: call Foster.Framework.Calc static ref/out
        1         0         0  UnsupportedOperationKind: call Foster.Framework.Line instance ref/out
        1         0         0  UnsupportedOperationKind: call Foster.Framework.Rect static ref/out
        4         0         2  UnsupportedOperationKind: call Foster.Framework.Stage instance ref/out generic
        5         2         0  UnsupportedOperationKind: call Garnet.client.GarnetClientSession instance ref/out
       14         5         0  UnsupportedOperationKind: call Garnet.common.NumUtils static ref/out
        5         3         0  UnsupportedOperationKind: call Garnet.common.ReadOptimizedConcurrentSet instance ref/out
        2         0         0  UnsupportedOperationKind: call Garnet.common.ReadOptimizedLock instance ref/out
        1         0         0  UnsupportedOperationKind: call Garnet.common.RespMemoryWriter instance ref/out
       15         0         0  UnsupportedOperationKind: call Garnet.common.RespReadUtils static ref/out
      327       122         8  UnsupportedOperationKind: call Garnet.common.RespWriteUtils static ref/out
        1         1         0  UnsupportedOperationKind: call Garnet.common.SimpleStack instance ref/out
        4         3         0  UnsupportedOperationKind: call Garnet.common.WaiterQueue instance ref/out
        5         1         0  UnsupportedOperationKind: call Garnet.networking.INetworkSender interface ref/out
       12         9         0  UnsupportedOperationKind: call Garnet.server.AofAddress instance ref/out
        1         0         0  UnsupportedOperationKind: call Garnet.server.Custom.ObjectInputExtensions static ref/out
       11         9         0  UnsupportedOperationKind: call Garnet.server.CustomObjectFunctions static ref/out
       14        14         0  UnsupportedOperationKind: call Garnet.server.CustomProcedureBase static ref/out
       17        17         0  UnsupportedOperationKind: call Garnet.server.CustomRawStringFunctions static ref/out
        3         3         0  UnsupportedOperationKind: call Garnet.server.GarnetApi instance ref/out generic
        1         0         0  UnsupportedOperationKind: call Garnet.server.GarnetAppendOnlyFile instance ref/out
        2         1         0  UnsupportedOperationKind: call Garnet.server.GarnetCheckpointManager instance ref/out
        3         0         0  UnsupportedOperationKind: call Garnet.server.GarnetLog instance ref/out
        1         1         0  UnsupportedOperationKind: call Garnet.server.GarnetServerBase instance ref/out
        0         0         1  UnsupportedOperationKind: call Garnet.server.IConfigGroup interface ref/out
        1         0         0  UnsupportedOperationKind: call Garnet.server.ModuleRegistrar instance ref/out
        1         0         0  UnsupportedOperationKind: call Garnet.server.ModuleUtils static ref/out
        1         1         0  UnsupportedOperationKind: call Garnet.server.RangeIndexManager instance ref/out
       22         3         0  UnsupportedOperationKind: call Garnet.server.SessionParseState instance
        1         0         0  UnsupportedOperationKind: call Garnet.server.SessionParseStateExtensions static ref/out
        1         0         0  UnsupportedOperationKind: call Garnet.server.VectorManager instance ref/out
        2         0         0  UnsupportedOperationKind: call Garnet.server.VectorManager static ref/out
       11        11         0  UnsupportedOperationKind: call Grand.Business.Core.Interfaces.Storage.IFileStoreExtensions static
        0         0         8  UnsupportedOperationKind: call HandlebarsDotNet.BlockHelperOptions instance ref/out
        3         3         0  UnsupportedOperationKind: call HandlebarsDotNet.Collections.IReadOnlyIndexed interface ref/out
        1         0         0  UnsupportedOperationKind: call Hexa.NET.ImGui.ImDrawListPtr instance ref/out
       47        33         0  UnsupportedOperationKind: call Hexa.NET.ImGui.ImGui static ref/out
        4         3         1  UnsupportedOperationKind: call Hexa.NET.ImPlot.ImPlot static ref/out
        7         6         0  UnsupportedOperationKind: call ICSharpCode.Decompiler.Disassembler.ILParser static ref/out
        1         1         0  UnsupportedOperationKind: call ICSharpCode.Decompiler.Disassembler.MethodBodyDisassembler virtual ref/out
        1         1         0  UnsupportedOperationKind: call ICSharpCode.Decompiler.TextTokenWriter static ref/out
        3         3         0  UnsupportedOperationKind: call ICSharpCode.Decompiler.Util.LazyInit static ref/out generic
        1         0         0  UnsupportedOperationKind: call Iced.Intel.Decoder instance ref/out
        5         5         0  UnsupportedOperationKind: call Iced.Intel.Encoder instance ref/out
        6         5         0  UnsupportedOperationKind: call Iced.Intel.Formatter virtual ref/out
        1         1         0  UnsupportedOperationKind: call Iced.Intel.InstructionInfoFactory instance ref/out
        1         0         0  UnsupportedOperationKind: call ImGuiNET.ImFontAtlasPtr instance ref/out
        2         0         0  UnsupportedOperationKind: call ImGuiNET.ImGui static ref/out
        2         0         0  UnsupportedOperationKind: call JetBrains.Util.Internal.Memory static ref/out generic
        3         3         0  UnsupportedOperationKind: call Jint.Engine instance ref/out
        4         4         0  UnsupportedOperationKind: call Kogel.Dapper.Extension.Core.Interfaces.IProviderOption virtual ref/out
      112       112         0  UnsupportedOperationKind: call Kogel.Dapper.Extension.Core.Interfaces.IResolveExpression virtual ref/out
       18        18         0  UnsupportedOperationKind: call Magicodes.ExporterAndImporter.Core.Extension.Extension static ref/out
        1         1         0  UnsupportedOperationKind: call Markdig.Helpers.LinkHelper static ref/out generic
       24        24         4  UnsupportedOperationKind: call MassTransit.INewIdFormatter interface ref/out
        0         0         8  UnsupportedOperationKind: call MassTransit.Internals.QueryStringExtensions static ref/out
        4         4         0  UnsupportedOperationKind: call MassTransit.PipeContext interface ref/out generic
        9         9         0  UnsupportedOperationKind: call MassTransit.Response instance ref/out
        4         4         0  UnsupportedOperationKind: call MassTransit.Transports.ITransportSetHeaderAdapter interface ref/out
        1         1         0  UnsupportedOperationKind: call McMaster.Extensions.CommandLineUtils.DebugHelper static ref/out
        5         5         0  UnsupportedOperationKind: call Medallion.Threading.Internal.RefBox static ref/out generic
        2         2         0  UnsupportedOperationKind: call MediaBrowser.Common.Net.NetworkUtils static ref/out
        1         1         0  UnsupportedOperationKind: call MemoryPack.MemoryPackSerializer static ref/out generic
       39        32         0  UnsupportedOperationKind: call MessagePack.Formatters.IMessagePackFormatter interface ref/out
        4         4         0  UnsupportedOperationKind: call MessagePack.Internal.AutomataDictionary instance ref/out
        4         4         0  UnsupportedOperationKind: call MessagePack.Internal.ByteArrayStringHashTable instance ref/out
        6         6         0  UnsupportedOperationKind: call MessagePack.MessagePackBinary static ref/out
        1         1         0  UnsupportedOperationKind: call MessagePack.MessagePackPrimitives static ref/out
        1         0         0  UnsupportedOperationKind: call MessagePack.MessagePackReader instance ref/out
        4         0         0  UnsupportedOperationKind: call MessagePack.MessagePackSecurity instance ref/out
       12         3         0  UnsupportedOperationKind: call MessagePack.MessagePackSerializer static ref/out
        2         0         0  UnsupportedOperationKind: call MessagePack.MessagePackSerializer static ref/out generic
       84        76         0  UnsupportedOperationKind: call Microsoft.AspNetCore.Components.Forms.EditContext instance ref/out
        0         0        68  UnsupportedOperationKind: call Microsoft.AspNetCore.Components.Forms.EditContextFieldClassExtensions static ref/out
       27        27         0  UnsupportedOperationKind: call Microsoft.AspNetCore.Components.Forms.ValidationMessageStore instance ref/out
        9         9         0  UnsupportedOperationKind: call Microsoft.AspNetCore.Components.ParameterView instance ref/out generic
        5         5         0  UnsupportedOperationKind: call Microsoft.AspNetCore.Mvc.ControllerBase virtual
        1         1         0  UnsupportedOperationKind: call Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http.HttpParser instance ref/out
        3         2         0  UnsupportedOperationKind: call Microsoft.CodeAnalysis.Compilation instance ref/out
       78         2         0  UnsupportedOperationKind: call Microsoft.CodeAnalysis.Diagnostics.AnalysisContext virtual
       26         2         0  UnsupportedOperationKind: call Microsoft.CodeAnalysis.Diagnostics.AnalysisContext virtual generic
        0         0        98  UnsupportedOperationKind: call Microsoft.CodeAnalysis.Diagnostics.CompilationStartAnalysisContext virtual
        0         0         2  UnsupportedOperationKind: call Microsoft.CodeAnalysis.Diagnostics.CompilationStartAnalysisContext virtual generic
        6         6         2  UnsupportedOperationKind: call Microsoft.CodeAnalysis.Diagnostics.OperationBlockStartAnalysisContext virtual
        1         1         0  UnsupportedOperationKind: call Microsoft.CodeAnalysis.MetadataDecoder instance ref/out
        0         0         1  UnsupportedOperationKind: call Microsoft.CodeAnalysis.PEModule instance ref/out
        1         0         0  UnsupportedOperationKind: call Microsoft.EntityFrameworkCore.Infrastructure.RelationalModelValidator virtual ref/out
        2         2         0  UnsupportedOperationKind: call Microsoft.EntityFrameworkCore.Metadata.Conventions.RelationalValueGenerationConvention static ref/out
        1         1         0  UnsupportedOperationKind: call Microsoft.EntityFrameworkCore.Metadata.Conventions.SharedTableConvention virtual ref/out
        1         0         0  UnsupportedOperationKind: call Microsoft.EntityFrameworkCore.Metadata.Conventions.StoreGenerationConvention virtual ref/out
       37        22         1  UnsupportedOperationKind: call Microsoft.EntityFrameworkCore.RelationalPropertyExtensions static ref/out
        4         1         0  UnsupportedOperationKind: call Microsoft.EntityFrameworkCore.Storage.RelationalTypeMapping virtual ref/out
        1         0         0  UnsupportedOperationKind: call Microsoft.EntityFrameworkCore.Storage.RelationalTypeMappingSource virtual ref/out
        0         0         1  UnsupportedOperationKind: call Microsoft.Extensions.Primitives.StringValues static ref/out
        2         2         0  UnsupportedOperationKind: call Microsoft.Xna.Framework.Vector2 static ref/out
        1         0         0  UnsupportedOperationKind: call Mond.MondState instance
        4         4         0  UnsupportedOperationKind: call NATS.Client.Core.NatsConnection instance ref/out generic
        2         1         0  UnsupportedOperationKind: call NLog.Logger instance
       15         5         0  UnsupportedOperationKind: call NPoco.IDatabaseType interface ref/out
       10        10         0  UnsupportedOperationKind: call NPoco.PagingHelper static ref/out
        2         2         0  UnsupportedOperationKind: call NSubstitute.Arg static generic
        0         0         1  UnsupportedOperationKind: call NUnit.Framework.Constraints.NUnitEqualityComparer instance ref/out
        2         0         0  UnsupportedOperationKind: call Natasha.DynamicLoad.Base.INatashaDynamicLoadContextCreator interface ref/out
        1         1         0  UnsupportedOperationKind: call NewLife.Caching.RedisClient instance ref/out
        3         2         0  UnsupportedOperationKind: call NzbDrone.Common.Serializer.STJson static ref/out generic
        2         2         0  UnsupportedOperationKind: call OPCAutomation.OPCBrowser interface ref/out
        1         1         1  UnsupportedOperationKind: call OpenAL.AL10 static ref/out
        0         0         2  UnsupportedOperationKind: call OpenRA.ActorInfoDictionary instance ref/out
       10         3         1  UnsupportedOperationKind: call OpenRA.Exts static ref/out
       24        10         0  UnsupportedOperationKind: call OpenRA.GameRules.WeaponInfo instance ref/out
        6         5         0  UnsupportedOperationKind: call OpenRA.Graphics.Animation instance ref/out
       27        13         0  UnsupportedOperationKind: call OpenRA.Graphics.RgbaColorRenderer instance ref/out
        7         6         0  UnsupportedOperationKind: call OpenRA.Graphics.RgbaSpriteRenderer instance ref/out
        2         2         0  UnsupportedOperationKind: call OpenRA.Graphics.SpriteRenderer instance ref/out
        1         1         0  UnsupportedOperationKind: call OpenRA.Graphics.TerrainSpriteLayer instance ref/out
       14         5         0  UnsupportedOperationKind: call OpenRA.Graphics.Viewport instance ref/out
        8         2         2  UnsupportedOperationKind: call OpenRA.Graphics.WorldRenderer instance ref/out
        1         1         0  UnsupportedOperationKind: call OpenRA.Hotkey static ref/out
        2         0         0  UnsupportedOperationKind: call OpenRA.Map instance ref/out
        1         0         1  UnsupportedOperationKind: call OpenRA.Mods.Common.FileFormats.ImaAdpcmReader static ref/out
        1         1         0  UnsupportedOperationKind: call OpenRA.Mods.Common.Traits.Armament virtual ref/out
        5         1         0  UnsupportedOperationKind: call OpenRA.Mods.Common.Traits.AttackBase instance ref/out
        4         2         0  UnsupportedOperationKind: call OpenRA.Mods.Common.Traits.AttackBase virtual ref/out
        1         1         0  UnsupportedOperationKind: call OpenRA.Mods.Common.Traits.AttackFollow instance ref/out
        2         1         0  UnsupportedOperationKind: call OpenRA.Mods.Common.Traits.AttackFrontal virtual ref/out
        1         1         0  UnsupportedOperationKind: call OpenRA.Mods.Common.Traits.AttackTurreted virtual ref/out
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
       34         5         9  UnsupportedOperationKind: call OpenRA.WVec instance ref/out
        2         0         0  UnsupportedOperationKind: call OpenRA.WVec static ref/out
        1         1         1  UnsupportedOperationKind: call OpenTK.Audio.OpenAL.AL static ref/out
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
        6         3         0  UnsupportedOperationKind: call Orleans.Serialization.Buffers.ArcBufferReader instance ref/out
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
        1         1         0  UnsupportedOperationKind: call PInvoke.AdvApi32 static ref/out
        1         1         0  UnsupportedOperationKind: call PKHeX.Core.Encounter9RNG static ref/out generic
        1         1         0  UnsupportedOperationKind: call PKHeX.Core.Vivillon3DS static ref/out
        6         6         0  UnsupportedOperationKind: call Pchp.Core.Context instance
        6         6         0  UnsupportedOperationKind: call Pchp.Core.Convert static ref/out
        2         2         0  UnsupportedOperationKind: call Pchp.Core.Reflection.RoutineInfo virtual
        1         1         0  UnsupportedOperationKind: call Pchp.Core.Reflection.TObjectCreator virtual
        3         3         0  UnsupportedOperationKind: call Pchp.Library.StandardPhpOptions static ref/out
        1         1         0  UnsupportedOperationKind: call Peachpie.Library.RegularExpressions.Regex instance ref/out
        6         0         0  UnsupportedOperationKind: call Polly.Telemetry.TelemetryListener virtual ref/out generic
        7         7         0  UnsupportedOperationKind: call PowerKit.Disposable static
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
        0         0         1  UnsupportedOperationKind: call QuantConnect.Extensions static ref/out generic
       13        11         0  UnsupportedOperationKind: call Quartz.HttpApiContract.WireRoute instance
        6         6         0  UnsupportedOperationKind: call Quartz.IListenerManager interface
        2         0         0  UnsupportedOperationKind: call RBush.Envelope instance ref/out
        2         2         0  UnsupportedOperationKind: call RBush.RBush instance ref/out
       13         0         0  UnsupportedOperationKind: call REDox.DocumentWriter instance
        1         0         0  UnsupportedOperationKind: call REDox.LocalStack instance
        6         4         0  UnsupportedOperationKind: call REDox.Serialization.DataConverter virtual ref/out
        6         4         0  UnsupportedOperationKind: call REDox.Utf8Helper static ref/out
        0         0        36  UnsupportedOperationKind: call RGB.NET.Core.AbstractBindable instance ref/out generic
        0         0       101  UnsupportedOperationKind: call ReactiveUI. instance ref/out generic
        0         0       194  UnsupportedOperationKind: call ReactiveUI.IReactiveObjectExtensions static ref/out generic
        4         2         1  UnsupportedOperationKind: call Redzen.Collections.LightweightStack instance ref/out
        1         1         0  UnsupportedOperationKind: call Redzen.Sorting.TimSort static ref/out generic
        2         2         0  UnsupportedOperationKind: call Redzen.Structures.KeyedCircularBuffer instance ref/out
        1         1         0  UnsupportedOperationKind: call Redzen.VariableUtils static ref/out generic
        2         0         0  UnsupportedOperationKind: call Reloaded.Memory.Streams.BufferedStreamReader instance ref/out generic
        6         6         0  UnsupportedOperationKind: call Reloaded.Messaging.Messages.MessageWriterExtensions static ref/out generic
        4         3         3  UnsupportedOperationKind: call Roslyn.Utilities.InterlockedOperations static ref/out generic
       15        15         0  UnsupportedOperationKind: call Roslyn.Utilities.ThreadSafeFlagOperations static ref/out
        0         0         1  UnsupportedOperationKind: call SAEA.Common.IO.PathHelper static ref/out
        0         0         1  UnsupportedOperationKind: call SQLitePCL.raw static ref/out
        1         1         0  UnsupportedOperationKind: call STUN.Messages.StunMessage static ref/out
        1         1         0  UnsupportedOperationKind: call Sdcb.SimdCodecs.ImageCodecs static ref/out
        2         2         0  UnsupportedOperationKind: call Secp256k1Net.Secp256k1 instance ref/out
        1         1         0  UnsupportedOperationKind: call Server.Collections.PooledRefQueue instance ref/out
        2         2         0  UnsupportedOperationKind: call Server.Collections.ValueLinkListExt static ref/out generic
       41        37         0  UnsupportedOperationKind: call Server.Item virtual ref/out
        6         5         0  UnsupportedOperationKind: call Server.Items.Container virtual ref/out
        1         1         0  UnsupportedOperationKind: call Server.Json.Point3DConverter virtual ref/out
        6         2         0  UnsupportedOperationKind: call Server.Mobile virtual ref/out
       13         7         0  UnsupportedOperationKind: call Server.Movement.Movement static ref/out
       13         6         0  UnsupportedOperationKind: call Server.Network.PacketUtilities static ref/out
        2         1         0  UnsupportedOperationKind: call Server.Region virtual ref/out
        2         2         0  UnsupportedOperationKind: call Server.StringHelpers static ref/out
        3         3         0  UnsupportedOperationKind: call Server.Targeting.Target virtual ref/out
        3         2         5  UnsupportedOperationKind: call Server.Timer static ref/out
       38        35         1  UnsupportedOperationKind: call Server.Utility static generic
       10         9         0  UnsupportedOperationKind: call Server.Utility static ref/out
        3         2         0  UnsupportedOperationKind: call SharpHook.GlobalHookBase instance ref/out
        0         0         1  UnsupportedOperationKind: call Sharpmake.Util static ref/out
        5         4         0  UnsupportedOperationKind: call Sharpmake.WithArgOption static ref/out generic
        0         0         1  UnsupportedOperationKind: call Silk.NET.OpenGL.GL instance ref/out
       36        35         0  UnsupportedOperationKind: call SkiaSharp.SKCanvas instance ref/out
        1         0         0  UnsupportedOperationKind: call SkiaSharp.SKColor instance ref/out
        5         5         0  UnsupportedOperationKind: call SkiaSharp.SKPaint instance ref/out
        8         7         0  UnsupportedOperationKind: call SkiaSharp.SKPath instance ref/out
        1         0         0  UnsupportedOperationKind: call SmartSql.DataSource.DbProviderManager instance ref/out
        2         2         0  UnsupportedOperationKind: call SqlSugar.ISugarQueryable interface ref/out
        3         1         0  UnsupportedOperationKind: call Statiq.Common.IDocumentCloneExtensions static ref/out
        5         2         0  UnsupportedOperationKind: call Statiq.Common.IDocumentFactoryCreateDocumentExtensions static ref/out
        5         3         0  UnsupportedOperationKind: call Statiq.Common.IExecutionStateGetLinkExtensions static ref/out
        4         1         0  UnsupportedOperationKind: call Statiq.Common.IMetadataConversionExtensions static ref/out
       18        12         5  UnsupportedOperationKind: call Statiq.Common.IReadOnlyFileSystemExtensions static ref/out
        0         0         1  UnsupportedOperationKind: call Statiq.Common.MemoryExtensions static ref/out
       13         8         0  UnsupportedOperationKind: call Statiq.Common.NormalizedPath instance ref/out
        1         1         0  UnsupportedOperationKind: call Statiq.Common.ZipFileHelper static ref/out
        2         1         0  UnsupportedOperationKind: call System.Array instance
        0         0         7  UnsupportedOperationKind: call System.Array static generic
      251       195        21  UnsupportedOperationKind: call System.Array static ref/out generic
        6         1         0  UnsupportedOperationKind: call System.Boolean static ref/out
       12         0         0  UnsupportedOperationKind: call System.Buffers.Binary.BinaryPrimitives static
      292       200         1  UnsupportedOperationKind: call System.Buffers.BuffersExtensions static ref/out generic
       28         0         0  UnsupportedOperationKind: call System.Buffers.ReadOnlySequence instance ref/out
        6         6         0  UnsupportedOperationKind: call System.Buffers.SequenceReader instance ref/out
       20        18         0  UnsupportedOperationKind: call System.Buffers.SequenceReaderExtensions static ref/out
        5         1         0  UnsupportedOperationKind: call System.Buffers.Text.Base64 static ref/out
        1         1         0  UnsupportedOperationKind: call System.Buffers.Text.Base64Url static ref/out
       20        20         0  UnsupportedOperationKind: call System.Buffers.Text.Utf8Formatter static ref/out
       30        22         0  UnsupportedOperationKind: call System.Buffers.Text.Utf8Parser static ref/out
       13        13         5  UnsupportedOperationKind: call System.Byte instance
        1         0         1  UnsupportedOperationKind: call System.Byte instance ref/out
       15         4         0  UnsupportedOperationKind: call System.Byte static ref/out
        3         0         0  UnsupportedOperationKind: call System.Char static ref/out
        0         0         4  UnsupportedOperationKind: call System.Collections.Concurrent.ConcurrentDictionary instance ref/out
        1         1         0  UnsupportedOperationKind: call System.Collections.Concurrent.ConcurrentQueue instance ref/out
        1         0         0  UnsupportedOperationKind: call System.Collections.Frozen.AlternateLookup instance ref/out
        0         0         3  UnsupportedOperationKind: call System.Collections.Frozen.FrozenDictionary instance ref/out
        8         6         0  UnsupportedOperationKind: call System.Collections.Generic.AlternateLookup instance ref/out
        2         2         0  UnsupportedOperationKind: call System.Collections.Generic.CollectionExtensions static generic
        0         0         5  UnsupportedOperationKind: call System.Collections.Generic.Dictionary instance ref/out
        1         0         0  UnsupportedOperationKind: call System.Collections.Generic.ICollection interface
        4         1         0  UnsupportedOperationKind: call System.Collections.Generic.IDictionary interface ref/out
        1         1         1  UnsupportedOperationKind: call System.Collections.Generic.IReadOnlyDictionary interface ref/out
       24        15         0  UnsupportedOperationKind: call System.Collections.Generic.List instance
        6         2         0  UnsupportedOperationKind: call System.Collections.Immutable.Builder instance
        1         0         5  UnsupportedOperationKind: call System.Collections.Immutable.ImmutableArray static generic
        1         0         0  UnsupportedOperationKind: call System.Collections.Immutable.ImmutableDictionary instance
        3         3         0  UnsupportedOperationKind: call System.Collections.Immutable.ImmutableHashSet static generic
       33        28         9  UnsupportedOperationKind: call System.Collections.Immutable.ImmutableInterlocked static ref/out generic
        1         1         2  UnsupportedOperationKind: call System.Collections.Immutable.ImmutableList static generic
        1         0         0  UnsupportedOperationKind: call System.Collections.Immutable.ImmutableSortedDictionary instance
       10         7         0  UnsupportedOperationKind: call System.Console static
        1         0         0  UnsupportedOperationKind: call System.Convert static
        7         6         0  UnsupportedOperationKind: call System.Convert static ref/out
        2         2         0  UnsupportedOperationKind: call System.DataTimeExtension static ref/out
        1         1         0  UnsupportedOperationKind: call System.DateOnly static ref/out
        1         0         0  UnsupportedOperationKind: call System.DateTime instance
        3         2         0  UnsupportedOperationKind: call System.DateTime instance ref/out
        7         5         4  UnsupportedOperationKind: call System.DateTime static ref/out
        2         1         0  UnsupportedOperationKind: call System.DateTimeOffset instance ref/out
        2         2         0  UnsupportedOperationKind: call System.DateTimeOffset static ref/out
        1         0         0  UnsupportedOperationKind: call System.Decimal instance
        5         4         0  UnsupportedOperationKind: call System.Decimal static ref/out
       23        18         0  UnsupportedOperationKind: call System.Diagnostics.Activity instance ref/out
      158        77         0  UnsupportedOperationKind: call System.Diagnostics.Metrics.Counter instance ref/out
      118        21         0  UnsupportedOperationKind: call System.Diagnostics.Metrics.Histogram instance ref/out
        4         0         0  UnsupportedOperationKind: call System.Diagnostics.Metrics.UpDownCounter instance ref/out
        2         0         0  UnsupportedOperationKind: call System.Double instance ref/out
       15        13         0  UnsupportedOperationKind: call System.Double static ref/out
        1         0         0  UnsupportedOperationKind: call System.Enum instance
        0         0         1  UnsupportedOperationKind: call System.Enum static generic
        6         4         1  UnsupportedOperationKind: call System.Enum static ref/out generic
        2         1         0  UnsupportedOperationKind: call System.FormattableString static
        8         5         0  UnsupportedOperationKind: call System.Func virtual
        1         0         0  UnsupportedOperationKind: call System.Guid instance
        1         0         2  UnsupportedOperationKind: call System.Guid static ref/out
        0         0         1  UnsupportedOperationKind: call System.IO.Abstractions.IDirectoryInfo interface
        1         1         0  UnsupportedOperationKind: call System.IO.Compression.BrotliDecoder instance ref/out
        2         2         0  UnsupportedOperationKind: call System.IO.Compression.BrotliEncoder instance ref/out
        1         1         0  UnsupportedOperationKind: call System.IO.Compression.BrotliEncoder static ref/out
        2         1         0  UnsupportedOperationKind: call System.IO.Compression.IGzipBinding instance ref/out
        0         0         5  UnsupportedOperationKind: call System.IO.Directory static
        0         0         5  UnsupportedOperationKind: call System.IO.DirectoryInfo instance
        0         0         1  UnsupportedOperationKind: call System.IO.File static
      103        78         4  UnsupportedOperationKind: call System.IO.Path static
        2         1         0  UnsupportedOperationKind: call System.IO.StreamWriter virtual
        9         6         0  UnsupportedOperationKind: call System.IO.TextWriter virtual
       11         7         0  UnsupportedOperationKind: call System.ISpanFormattable interface ref/out
        3         0         0  UnsupportedOperationKind: call System.ISpanParsable interface ref/out
        7         1         0  UnsupportedOperationKind: call System.Int16 static ref/out
        7         7        33  UnsupportedOperationKind: call System.Int32 instance
       63        48         4  UnsupportedOperationKind: call System.Int32 static ref/out
        2         1         0  UnsupportedOperationKind: call System.Int32 virtual
        6         5         7  UnsupportedOperationKind: call System.Int64 instance
        4         2         0  UnsupportedOperationKind: call System.Int64 instance ref/out
       11         9         0  UnsupportedOperationKind: call System.Int64 static ref/out
       74        54        59  UnsupportedOperationKind: call System.Linq.Enumerable static generic
        1         0         0  UnsupportedOperationKind: call System.Linq.Expressions.Expression instance
        0         0         1  UnsupportedOperationKind: call System.Linq.ImmutableArrayExtensions static generic
        4         4         0  UnsupportedOperationKind: call System.Management.Automation.Cmdlet instance ref/out
        3         0         1  UnsupportedOperationKind: call System.MemoryExtensions static generic
        0         0         7  UnsupportedOperationKind: call System.Net.Dns static
        2         2         0  UnsupportedOperationKind: call System.Net.IPAddress instance ref/out
        4         0         1  UnsupportedOperationKind: call System.Net.IPAddress static ref/out
        6         2         0  UnsupportedOperationKind: call System.Net.Sockets.Socket instance ref/out
       19        15         0  UnsupportedOperationKind: call System.Net.Sockets.UdpClient instance ref/out
       37        32        15  UnsupportedOperationKind: call System.Nullable virtual
        3         0         0  UnsupportedOperationKind: call System.Numerics.BigInteger static ref/out
        8         8         0  UnsupportedOperationKind: call System.Numerics.IBinaryInteger interface ref/out
        1         0         0  UnsupportedOperationKind: call System.Numerics.Matrix4x4 static ref/out
        7         4         0  UnsupportedOperationKind: call System.Numerics.Vector static ref/out generic
        6         0         0  UnsupportedOperationKind: call System.ReadOnlySpan instance
        0         0        78  UnsupportedOperationKind: call System.Reflection.Assembly virtual
        8         8         0  UnsupportedOperationKind: call System.Reflection.Binder virtual ref/out
        0         0         3  UnsupportedOperationKind: call System.Reflection.CustomAttributeExtensions static generic
        0         0        14  UnsupportedOperationKind: call System.Reflection.MemberInfo virtual
        0         0         6  UnsupportedOperationKind: call System.Reflection.Metadata.AssemblyExtensions static ref/out
        2         2         0  UnsupportedOperationKind: call System.Reflection.Metadata.BlobReader instance ref/out
        0         0         7  UnsupportedOperationKind: call System.Reflection.MethodBase virtual
        2         2         0  UnsupportedOperationKind: call System.Runtime.CompilerServices.RuntimeHelpers static ref/out
        6         4         0  UnsupportedOperationKind: call System.Runtime.CompilerServices.Unsafe static generic
        9         1         0  UnsupportedOperationKind: call System.Runtime.CompilerServices.Unsafe static ref/out
      833       353        46  UnsupportedOperationKind: call System.Runtime.CompilerServices.Unsafe static ref/out generic
        7         0         0  UnsupportedOperationKind: call System.Runtime.InteropServices.CollectionsMarshal static generic
       45         2         3  UnsupportedOperationKind: call System.Runtime.InteropServices.CollectionsMarshal static ref/out generic
       19         4         1  UnsupportedOperationKind: call System.Runtime.InteropServices.Marshal static ref/out
      173         0         0  UnsupportedOperationKind: call System.Runtime.InteropServices.MemoryMarshal static generic
       98        41        10  UnsupportedOperationKind: call System.Runtime.InteropServices.MemoryMarshal static ref/out generic
       18        15         0  UnsupportedOperationKind: call System.Runtime.InteropServices.NativeLibrary static ref/out
        1         0         0  UnsupportedOperationKind: call System.Runtime.InteropServices.SafeBuffer instance ref/out
       13         3         2  UnsupportedOperationKind: call System.Runtime.InteropServices.SafeHandle instance ref/out
       57         9         6  UnsupportedOperationKind: call System.Runtime.Intrinsics.Vector128 static ref/out generic
       28         9         0  UnsupportedOperationKind: call System.Runtime.Intrinsics.Vector256 static ref/out generic
        9         2         0  UnsupportedOperationKind: call System.Runtime.Intrinsics.Vector512 static ref/out generic
        5         0         0  UnsupportedOperationKind: call System.SByte static ref/out
        1         0         0  UnsupportedOperationKind: call System.Security.Cryptography.AsymmetricAlgorithm virtual ref/out
        5         5         0  UnsupportedOperationKind: call System.Security.Cryptography.ECAlgorithm virtual ref/out
        2         2         0  UnsupportedOperationKind: call System.Security.Cryptography.ECDsa virtual ref/out
        2         2         0  UnsupportedOperationKind: call System.Security.Cryptography.HMACSHA256 static ref/out
        2         2         0  UnsupportedOperationKind: call System.Security.Cryptography.HMACSHA384 static ref/out
        2         2         0  UnsupportedOperationKind: call System.Security.Cryptography.HMACSHA512 static ref/out
        4         3         0  UnsupportedOperationKind: call System.Security.Cryptography.HashAlgorithm instance ref/out
       22        21         0  UnsupportedOperationKind: call System.Security.Cryptography.RSA virtual ref/out
        2         0         0  UnsupportedOperationKind: call System.Single instance ref/out
        6         3        10  UnsupportedOperationKind: call System.Single static ref/out
        2         2         0  UnsupportedOperationKind: call System.Span instance
       14         3        55  UnsupportedOperationKind: call System.String instance
      294       265        24  UnsupportedOperationKind: call System.String static
        1         0         0  UnsupportedOperationKind: call System.String static ref/out
        1         1         0  UnsupportedOperationKind: call System.Text.Decoder virtual ref/out
        1         1         0  UnsupportedOperationKind: call System.Text.Encoder virtual ref/out
        1         1         0  UnsupportedOperationKind: call System.Text.Encoding instance
        0         0         3  UnsupportedOperationKind: call System.Text.Encoding virtual
        1         0         0  UnsupportedOperationKind: call System.Text.Encoding virtual ref/out
       11         8         0  UnsupportedOperationKind: call System.Text.EncodingExtensions static ref/out
      131       116         0  UnsupportedOperationKind: call System.Text.Json.JsonDocument static ref/out
       16        12         0  UnsupportedOperationKind: call System.Text.Json.JsonElement static ref/out
       36        19         0  UnsupportedOperationKind: call System.Text.Json.JsonSerializer static ref/out
      116       103         0  UnsupportedOperationKind: call System.Text.Json.JsonSerializer static ref/out generic
       16         7         0  UnsupportedOperationKind: call System.Text.Json.Nodes.JsonNode static ref/out
       19        15         0  UnsupportedOperationKind: call System.Text.Json.Serialization.JsonConverter virtual ref/out
        1         1         0  UnsupportedOperationKind: call System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver static
        1         0         0  UnsupportedOperationKind: call System.Text.Json.Utf8JsonReader instance ref/out
       18        17         0  UnsupportedOperationKind: call System.Text.StringBuilder instance
        1         0         0  UnsupportedOperationKind: call System.Text.Unicode.Utf8 static ref/out
        4         3         0  UnsupportedOperationKind: call System.Threading.CancellationTokenSource static
      658       460        34  UnsupportedOperationKind: call System.Threading.Interlocked static ref/out
      240       166         4  UnsupportedOperationKind: call System.Threading.Interlocked static ref/out generic
        2         2        41  UnsupportedOperationKind: call System.Threading.LazyInitializer static ref/out generic
       38        36         2  UnsupportedOperationKind: call System.Threading.Monitor static ref/out
       90        47         0  UnsupportedOperationKind: call System.Threading.SpinLock instance ref/out
      142       115         0  UnsupportedOperationKind: call System.Threading.Tasks.Task static
       25        23         1  UnsupportedOperationKind: call System.Threading.Tasks.Task static generic
       26        20         9  UnsupportedOperationKind: call System.Threading.Thread static ref/out
      101        47        21  UnsupportedOperationKind: call System.Threading.Volatile static ref/out
       86        36         6  UnsupportedOperationKind: call System.Threading.Volatile static ref/out generic
        2         2         0  UnsupportedOperationKind: call System.TimeSpan instance ref/out
        3         0         5  UnsupportedOperationKind: call System.TimeSpan static ref/out
        1         0        29  UnsupportedOperationKind: call System.Type instance
        6         0        67  UnsupportedOperationKind: call System.Type virtual
        1         1         5  UnsupportedOperationKind: call System.UInt16 instance
       14         4         0  UnsupportedOperationKind: call System.UInt16 static ref/out
        1         1         6  UnsupportedOperationKind: call System.UInt32 instance
       11         3         4  UnsupportedOperationKind: call System.UInt32 static ref/out
        1         0         6  UnsupportedOperationKind: call System.UInt64 instance
        1         1         0  UnsupportedOperationKind: call System.UInt64 instance ref/out
        8         3         0  UnsupportedOperationKind: call System.UInt64 static ref/out
        0         0         1  UnsupportedOperationKind: call System.Uri static ref/out
        2         2         0  UnsupportedOperationKind: call Tesseract.Pix static ref/out
        1         0         0  UnsupportedOperationKind: call Throw.ValidatableExtensions static ref/out generic
       15         1         0  UnsupportedOperationKind: call Tsavorite.core.BasicContext instance ref/out
        1         0         0  UnsupportedOperationKind: call Tsavorite.core.Checkpoint static ref/out generic
        8         6         0  UnsupportedOperationKind: call Tsavorite.core.ClientSession instance ref/out generic
        3         1         0  UnsupportedOperationKind: call Tsavorite.core.DiskLogRecord static ref/out generic
       33        29         0  UnsupportedOperationKind: call Tsavorite.core.ITsavoriteContext interface ref/out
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
        2         2         0  UnsupportedOperationKind: call ZLogger.ZLoggerEntry static ref/out
       32        23         0  UnsupportedOperationKind: call nietras.SeparatedValues.SepReaderExtensions static ref/out
        7         4         0  UnsupportedOperationKind: call nietras.SeparatedValues.SepWriterExtensions static ref/out
      182       118     3,925  UnsupportedOperationKind: call source class instance
       13        13         0  UnsupportedOperationKind: call source class instance [iterator]
      420       405         5  UnsupportedOperationKind: call source class instance [iterator] [same-type]
       11        11         0  UnsupportedOperationKind: call source class instance [iterator] [throws] [same-type]
       54        24         0  UnsupportedOperationKind: call source class instance [non-value-domain]
      213        97         0  UnsupportedOperationKind: call source class instance [non-value-domain] [same-type]
       10         8         0  UnsupportedOperationKind: call source class instance [non-value-domain] [throws]
       53        45         0  UnsupportedOperationKind: call source class instance [non-value-domain] [throws] [same-type]
       14        11         0  UnsupportedOperationKind: call source class instance [non-value-domain] [type-initializer]
       12         6         0  UnsupportedOperationKind: call source class instance [non-value-domain] [type-initializer] [same-type]
    1,334       632       740  UnsupportedOperationKind: call source class instance [same-type]
       10         5       269  UnsupportedOperationKind: call source class instance [throws]
      141        52       206  UnsupportedOperationKind: call source class instance [throws] [same-type]
    7,079     4,302     2,190  UnsupportedOperationKind: call source class instance [type-initializer]
       48        13         0  UnsupportedOperationKind: call source class instance [type-initializer] [iterator]
       30        16         0  UnsupportedOperationKind: call source class instance [type-initializer] [iterator] [throws]
      238       178        32  UnsupportedOperationKind: call source class instance [type-initializer] [same-type]
    1,065       690       195  UnsupportedOperationKind: call source class instance [type-initializer] [throws]
       37        27        24  UnsupportedOperationKind: call source class instance [type-initializer] [throws] [same-type]
       11         9         0  UnsupportedOperationKind: call source class instance generic
        1         1         0  UnsupportedOperationKind: call source class instance generic [iterator]
        5         4         0  UnsupportedOperationKind: call source class instance generic [non-value-domain] [same-type]
        5         5         0  UnsupportedOperationKind: call source class instance generic [non-value-domain] [type-initializer] [iterator]
        9         9         0  UnsupportedOperationKind: call source class instance generic [non-value-domain] [type-initializer] [same-type]
      103        86         0  UnsupportedOperationKind: call source class instance generic [same-type]
        4         4         0  UnsupportedOperationKind: call source class instance generic [throws] [same-type]
      829       657       118  UnsupportedOperationKind: call source class instance generic [type-initializer]
       11        11         0  UnsupportedOperationKind: call source class instance generic [type-initializer] [iterator]
       12        12         0  UnsupportedOperationKind: call source class instance generic [type-initializer] [iterator] [throws]
        6         1         0  UnsupportedOperationKind: call source class instance generic [type-initializer] [same-type]
      204       158        18  UnsupportedOperationKind: call source class instance generic [type-initializer] [throws]
        1         0         0  UnsupportedOperationKind: call source class instance generic [type-initializer] [throws] [same-type]
      394       116        19  UnsupportedOperationKind: call source class instance ref/out
       11         3         0  UnsupportedOperationKind: call source class instance ref/out [non-value-domain]
       13         1         0  UnsupportedOperationKind: call source class instance ref/out [non-value-domain] [same-type]
        8         4         0  UnsupportedOperationKind: call source class instance ref/out [non-value-domain] [type-initializer]
      625       293        42  UnsupportedOperationKind: call source class instance ref/out [same-type]
       58        14        48  UnsupportedOperationKind: call source class instance ref/out [throws]
      122        52        18  UnsupportedOperationKind: call source class instance ref/out [throws] [same-type]
      408       127        15  UnsupportedOperationKind: call source class instance ref/out [type-initializer]
       36        18         0  UnsupportedOperationKind: call source class instance ref/out [type-initializer] [same-type]
      212        93         3  UnsupportedOperationKind: call source class instance ref/out [type-initializer] [throws]
        0         0         2  UnsupportedOperationKind: call source class instance ref/out [type-initializer] [throws] [same-type]
       41        22         3  UnsupportedOperationKind: call source class instance ref/out generic
        1         0         0  UnsupportedOperationKind: call source class instance ref/out generic [non-value-domain] [same-type]
      125        48         8  UnsupportedOperationKind: call source class instance ref/out generic [same-type]
        8         8        13  UnsupportedOperationKind: call source class instance ref/out generic [throws]
       22        21         0  UnsupportedOperationKind: call source class instance ref/out generic [throws] [same-type]
       26        15        22  UnsupportedOperationKind: call source class instance ref/out generic [type-initializer]
        2         2         0  UnsupportedOperationKind: call source class instance ref/out generic [type-initializer] [same-type]
       14         9         0  UnsupportedOperationKind: call source class instance ref/out generic [type-initializer] [throws]
      181        79        37  UnsupportedOperationKind: call source class static
       21        21         0  UnsupportedOperationKind: call source class static [iterator] [same-type]
        1         1         0  UnsupportedOperationKind: call source class static [iterator] [throws] [same-type]
    6,610       849         4  UnsupportedOperationKind: call source class static [non-value-domain]
      323       100         3  UnsupportedOperationKind: call source class static [non-value-domain] [same-type]
       32        31         0  UnsupportedOperationKind: call source class static [non-value-domain] [throws]
       19        13         0  UnsupportedOperationKind: call source class static [non-value-domain] [throws] [same-type]
      134        34         6  UnsupportedOperationKind: call source class static [non-value-domain] [type-initializer]
       27         0         0  UnsupportedOperationKind: call source class static [non-value-domain] [type-initializer] [same-type]
        1         1         0  UnsupportedOperationKind: call source class static [non-value-domain] [type-initializer] [throws]
      162        98        55  UnsupportedOperationKind: call source class static [same-type]
       16         1         0  UnsupportedOperationKind: call source class static [throws]
       13         7         0  UnsupportedOperationKind: call source class static [throws] [same-type]
   21,535    13,710     2,673  UnsupportedOperationKind: call source class static [type-initializer]
      137        98        13  UnsupportedOperationKind: call source class static [type-initializer] [iterator]
        2         0         2  UnsupportedOperationKind: call source class static [type-initializer] [iterator] [same-type]
       21         9         1  UnsupportedOperationKind: call source class static [type-initializer] [iterator] [throws]
      620       434        49  UnsupportedOperationKind: call source class static [type-initializer] [same-type]
    4,033     1,681       376  UnsupportedOperationKind: call source class static [type-initializer] [throws]
       30        16         3  UnsupportedOperationKind: call source class static [type-initializer] [throws] [same-type]
       86        24         5  UnsupportedOperationKind: call source class static generic
       15        13         0  UnsupportedOperationKind: call source class static generic [non-value-domain]
       69        61         0  UnsupportedOperationKind: call source class static generic [non-value-domain] [same-type]
        1         1         0  UnsupportedOperationKind: call source class static generic [non-value-domain] [throws] [same-type]
       30        25         0  UnsupportedOperationKind: call source class static generic [same-type]
       10         6         0  UnsupportedOperationKind: call source class static generic [throws] [same-type]
    2,435     1,554       645  UnsupportedOperationKind: call source class static generic [type-initializer]
       19        17         2  UnsupportedOperationKind: call source class static generic [type-initializer] [iterator]
        7         7         0  UnsupportedOperationKind: call source class static generic [type-initializer] [iterator] [same-type]
       31        31         0  UnsupportedOperationKind: call source class static generic [type-initializer] [same-type]
      614       353        25  UnsupportedOperationKind: call source class static generic [type-initializer] [throws]
        6         6         0  UnsupportedOperationKind: call source class static generic [type-initializer] [throws] [same-type]
      467       258        97  UnsupportedOperationKind: call source class static ref/out
       44        36        10  UnsupportedOperationKind: call source class static ref/out [non-value-domain]
       83        37         0  UnsupportedOperationKind: call source class static ref/out [non-value-domain] [same-type]
        1         1         0  UnsupportedOperationKind: call source class static ref/out [non-value-domain] [throws]
       14         0         0  UnsupportedOperationKind: call source class static ref/out [non-value-domain] [type-initializer]
    1,327       738       107  UnsupportedOperationKind: call source class static ref/out [same-type]
       84         5         3  UnsupportedOperationKind: call source class static ref/out [throws]
       89        26        17  UnsupportedOperationKind: call source class static ref/out [throws] [same-type]
    2,371     1,547       103  UnsupportedOperationKind: call source class static ref/out [type-initializer]
       29         8         8  UnsupportedOperationKind: call source class static ref/out [type-initializer] [same-type]
       92        41        34  UnsupportedOperationKind: call source class static ref/out [type-initializer] [throws]
        1         1         0  UnsupportedOperationKind: call source class static ref/out [type-initializer] [throws] [same-type]
      224        83        27  UnsupportedOperationKind: call source class static ref/out generic
        1         1         0  UnsupportedOperationKind: call source class static ref/out generic [non-value-domain]
        0         0         4  UnsupportedOperationKind: call source class static ref/out generic [non-value-domain] [same-type]
      116        66         9  UnsupportedOperationKind: call source class static ref/out generic [same-type]
       57        18         0  UnsupportedOperationKind: call source class static ref/out generic [throws] [same-type]
       48        23        42  UnsupportedOperationKind: call source class static ref/out generic [type-initializer]
        6         6         0  UnsupportedOperationKind: call source class static ref/out generic [type-initializer] [same-type]
       10        10         0  UnsupportedOperationKind: call source class static ref/out generic [type-initializer] [throws] [same-type]
      108        17         0  UnsupportedOperationKind: call source class virtual
        4         0         0  UnsupportedOperationKind: call source class virtual [non-value-domain] [same-type]
       16         2         0  UnsupportedOperationKind: call source class virtual [same-type]
       14         1         0  UnsupportedOperationKind: call source class virtual [type-initializer]
      100        30         0  UnsupportedOperationKind: call source class virtual ref/out
       67        36         0  UnsupportedOperationKind: call source class virtual ref/out [same-type]
       11         2         0  UnsupportedOperationKind: call source class virtual ref/out [throws]
        8         7         0  UnsupportedOperationKind: call source class virtual ref/out [throws] [same-type]
       96        81         3  UnsupportedOperationKind: call source class virtual ref/out [type-initializer]
      180       144         0  UnsupportedOperationKind: call source class virtual ref/out [type-initializer] [same-type]
        3         3         0  UnsupportedOperationKind: call source class virtual ref/out [type-initializer] [throws]
        2         2        15  UnsupportedOperationKind: call source class virtual ref/out generic
        4         0         0  UnsupportedOperationKind: call source class virtual ref/out generic [same-type]
       30         6         0  UnsupportedOperationKind: call source class virtual ref/out generic [type-initializer] [same-type]
       31        31         0  UnsupportedOperationKind: call source delegate virtual
       80        46         0  UnsupportedOperationKind: call source delegate virtual ref/out
       14         3         3  UnsupportedOperationKind: call source delegate virtual ref/out [type-initializer]
       35        17         0  UnsupportedOperationKind: call source interface interface
        1         1         0  UnsupportedOperationKind: call source interface interface [iterator] [same-type]
        6         5         0  UnsupportedOperationKind: call source interface interface [same-type]
        2         2         0  UnsupportedOperationKind: call source interface interface generic
      581       190        21  UnsupportedOperationKind: call source interface interface ref/out
        5         1         0  UnsupportedOperationKind: call source interface interface ref/out [non-value-domain]
       43         0         6  UnsupportedOperationKind: call source interface interface ref/out [non-value-domain] [same-type]
        7         3         0  UnsupportedOperationKind: call source interface interface ref/out [same-type]
        8         1         0  UnsupportedOperationKind: call source interface interface ref/out [type-initializer]
      197        45         4  UnsupportedOperationKind: call source interface interface ref/out generic
    1,624       654     1,781  UnsupportedOperationKind: call source struct instance
       23         2         0  UnsupportedOperationKind: call source struct instance [non-value-domain]
       14         0        12  UnsupportedOperationKind: call source struct instance [non-value-domain] [same-type]
        8         8         0  UnsupportedOperationKind: call source struct instance [non-value-domain] [throws] [same-type]
      263        74         5  UnsupportedOperationKind: call source struct instance [same-type]
      149        20        22  UnsupportedOperationKind: call source struct instance [throws]
       15        14         0  UnsupportedOperationKind: call source struct instance [throws] [same-type]
    2,382     1,484       126  UnsupportedOperationKind: call source struct instance [type-initializer]
        5         5         0  UnsupportedOperationKind: call source struct instance [type-initializer] [iterator]
        2         0         0  UnsupportedOperationKind: call source struct instance [type-initializer] [iterator] [throws]
        0         0         1  UnsupportedOperationKind: call source struct instance [type-initializer] [same-type]
      123        76        29  UnsupportedOperationKind: call source struct instance [type-initializer] [throws]
        0         0         1  UnsupportedOperationKind: call source struct instance [type-initializer] [throws] [same-type]
       73         2         0  UnsupportedOperationKind: call source struct instance generic
      122         2         0  UnsupportedOperationKind: call source struct instance generic [same-type]
       29         0         0  UnsupportedOperationKind: call source struct instance generic [throws] [same-type]
      161        77         3  UnsupportedOperationKind: call source struct instance generic [type-initializer]
       11        10         2  UnsupportedOperationKind: call source struct instance generic [type-initializer] [iterator]
      283        64        30  UnsupportedOperationKind: call source struct instance ref/out
       28        14         0  UnsupportedOperationKind: call source struct instance ref/out [non-value-domain]
      109        45         4  UnsupportedOperationKind: call source struct instance ref/out [same-type]
       76        45         0  UnsupportedOperationKind: call source struct instance ref/out [throws]
       63        16         2  UnsupportedOperationKind: call source struct instance ref/out [throws] [same-type]
      229        72         7  UnsupportedOperationKind: call source struct instance ref/out [type-initializer]
       69        46         5  UnsupportedOperationKind: call source struct instance ref/out [type-initializer] [throws]
        2         2         0  UnsupportedOperationKind: call source struct instance ref/out generic
       13        11         0  UnsupportedOperationKind: call source struct instance ref/out generic [same-type]
       12         0         0  UnsupportedOperationKind: call source struct instance ref/out generic [type-initializer]
       19         4         6  UnsupportedOperationKind: call source struct static
        3         3         0  UnsupportedOperationKind: call source struct static [iterator] [same-type]
       53        37         2  UnsupportedOperationKind: call source struct static [non-value-domain]
       36        26         0  UnsupportedOperationKind: call source struct static [non-value-domain] [same-type]
      234       230         1  UnsupportedOperationKind: call source struct static [same-type]
       87         1         0  UnsupportedOperationKind: call source struct static [throws]
      656       289        74  UnsupportedOperationKind: call source struct static [type-initializer]
       42        15         6  UnsupportedOperationKind: call source struct static [type-initializer] [throws]
       16         0         0  UnsupportedOperationKind: call source struct static generic
       32        20         6  UnsupportedOperationKind: call source struct static generic [type-initializer]
      353       186        31  UnsupportedOperationKind: call source struct static ref/out
        3         0         0  UnsupportedOperationKind: call source struct static ref/out [non-value-domain] [same-type]
      742       649        56  UnsupportedOperationKind: call source struct static ref/out [same-type]
        6         3         0  UnsupportedOperationKind: call source struct static ref/out [throws]
      138        18       119  UnsupportedOperationKind: call source struct static ref/out [throws] [same-type]
      107        58        15  UnsupportedOperationKind: call source struct static ref/out [type-initializer]
       16        11         0  UnsupportedOperationKind: call source struct static ref/out [type-initializer] [throws]
       17         5         0  UnsupportedOperationKind: call source struct static ref/out generic [same-type]
        1         1         0  UnsupportedOperationKind: call source struct static ref/out generic [type-initializer]
        2         2         0  UnsupportedOperationKind: call source struct virtual [same-type]
       47        36         0  UnsupportedOperationKind: conversion to System_String
        2         2         1  UnsupportedOperationKind: conversion to array
        8         0         7  UnsupportedOperationKind: conversion to class
        2         0         0  UnsupportedOperationKind: conversion to dynamic
        1         0        20  UnsupportedOperationKind: conversion to interface
        6         0         0  UnsupportedOperationKind: downcast to System_Collections_IEnumerable
       15         3         0  UnsupportedOperationKind: downcast to System_String
       20         9        11  UnsupportedOperationKind: downcast to class
        8         0         0  UnsupportedOperationKind: downcast to interface
        0         0         1  UnsupportedOperationKind: field Dora.OpenTelemetry.Tracing.ActivitySourceProvider static
        1         0         0  UnsupportedOperationKind: field Microsoft.Cci.MetadataWriter static
        0         0         8  UnsupportedOperationKind: field OpenRA.DescAttribute
        0         0         1  UnsupportedOperationKind: field OpenRA.IncludeChromeLogicArgsFluentReferencesAttribute
        3         3         0  UnsupportedOperationKind: field System.Double static
        4         2         0  UnsupportedOperationKind: field System.String static
       18        18        13  UnsupportedOperationKind: field System.ValueTuple
      106        39        33  UnsupportedOperationKind: field source class
   10,761     7,598     2,596  UnsupportedOperationKind: field source class static
        7         3         6  UnsupportedOperationKind: field source interface static
       92         6        11  UnsupportedOperationKind: field source struct
      603       279       379  UnsupportedOperationKind: field source struct static
        7         3         0  UnsupportedOperationKind: new Autarkysoft.Bitcoin.Cryptography.EllipticCurve.Primitives.Scalar4x64
        3         1         0  UnsupportedOperationKind: new DSharpPlus.Entities.DiscordPermissions
        9         8         0  UnsupportedOperationKind: new DigitalRuby.IPBanCore.TempConfigChanger
       62        11         0  UnsupportedOperationKind: new Garnet.common.RespMemoryWriter
        1         0         0  UnsupportedOperationKind: new MessagePack.MessagePackReader
        1         1         0  UnsupportedOperationKind: new OpenRA.Graphics.Sprite
        1         0         0  UnsupportedOperationKind: new OpenRA.Mods.Common.Activities.MoveAdjacentTo
        9         9         0  UnsupportedOperationKind: new OpenRA.Order
        1         0         0  UnsupportedOperationKind: new Python.Runtime.PyObject
        0         0         2  UnsupportedOperationKind: new System.Byte
        1         1        10  UnsupportedOperationKind: new System.Diagnostics.Metrics.Measurement
       98        47        15  UnsupportedOperationKind: new System.ReadOnlySpan
      208        69        13  UnsupportedOperationKind: new System.Span
       39         8         2  UnsupportedOperationKind: new System.String
       24        22         0  UnsupportedOperationKind: new System.Text.Json.Nodes.JsonArray
        0         0         1  UnsupportedOperationKind: new System.Text.RegularExpressions.RegexOptions
        7         5         2  UnsupportedOperationKind: new System.Threading.Mutex
        2         2         0  UnsupportedOperationKind: new YamlDotNet.Core.YamlException
    5,784     4,108     1,307  UnsupportedOperationKind: new source class
        7         7         0  UnsupportedOperationKind: new source struct
        1         0         0  UnsupportedOperationKind: new source struct AABB [mutable]
       24        20         0  UnsupportedOperationKind: new source struct ActiveMqEndpointAddress
       12        12         0  UnsupportedOperationKind: new source struct ActiveMqHostAddress
        3         3         0  UnsupportedOperationKind: new source struct AllowTerminationUnderExecutionCookie [mutable]
       24        20         0  UnsupportedOperationKind: new source struct AmazonSqsEndpointAddress
        4         4         0  UnsupportedOperationKind: new source struct AmazonSqsHostAddress
        5         5         1  UnsupportedOperationKind: new source struct Angle [mutable]
       42        20         6  UnsupportedOperationKind: new source struct Area
       24        17         2  UnsupportedOperationKind: new source struct Arr [generic]
        3         0         0  UnsupportedOperationKind: new source struct AsinKernel
        2         1         0  UnsupportedOperationKind: new source struct AudioBufferLease [mutable]
        9         3         0  UnsupportedOperationKind: new source struct AuthorRole
       16        16         0  UnsupportedOperationKind: new source struct AxisAlignedBox3d [mutable]
        4         2         2  UnsupportedOperationKind: new source struct AxisAlignedBox3f [mutable]
        2         2         0  UnsupportedOperationKind: new source struct BaseTypeRegistration
        4         0         0  UnsupportedOperationKind: new source struct BigInteger [mutable]
        2         2         0  UnsupportedOperationKind: new source struct BorderStyle
        1         1         0  UnsupportedOperationKind: new source struct BorderedRegionRenderable
        3         2         0  UnsupportedOperationKind: new source struct BoundedOutput
        0         0         2  UnsupportedOperationKind: new source struct Box3f [mutable]
       15        15         0  UnsupportedOperationKind: new source struct BufferSlice
        1         1         0  UnsupportedOperationKind: new source struct BufferSliceReaderInput [mutable]
        4         2         1  UnsupportedOperationKind: new source struct CVec
        2         2         0  UnsupportedOperationKind: new source struct CandidateKey
        2         2         0  UnsupportedOperationKind: new source struct Cell
       10         0         0  UnsupportedOperationKind: new source struct CodeBuilder [mutable]
        2         0         0  UnsupportedOperationKind: new source struct CollectedActivation
        2         0         0  UnsupportedOperationKind: new source struct CollectionItemResult
       77        75         0  UnsupportedOperationKind: new source struct Color
       18         6         0  UnsupportedOperationKind: new source struct Color [mutable]
        2         2         0  UnsupportedOperationKind: new source struct Colorf [mutable]
        1         0         0  UnsupportedOperationKind: new source struct ComfyBackendData [mutable]
        3         3         0  UnsupportedOperationKind: new source struct Compositions [mutable] [generic]
        1         0         0  UnsupportedOperationKind: new source struct ConditionallyHoistedKey [mutable]
        1         1         0  UnsupportedOperationKind: new source struct ConnectionGene [generic]
        1         0         0  UnsupportedOperationKind: new source struct Cost [mutable]
        3         3         0  UnsupportedOperationKind: new source struct CouldNotOpenSocketState
        2         0         0  UnsupportedOperationKind: new source struct CustomProcedureInput [mutable]
        2         2         0  UnsupportedOperationKind: new source struct DateRange [mutable]
        1         1         0  UnsupportedOperationKind: new source struct DateRangeBound [mutable]
        4         4         0  UnsupportedOperationKind: new source struct DeleteAsyncResult [mutable] [generic]
        1         1         0  UnsupportedOperationKind: new source struct DescendingValueListEnumerator [mutable] [generic]
        0         0         4  UnsupportedOperationKind: new source struct DiscordColor
        1         1         2  UnsupportedOperationKind: new source struct DiscordPermissions [mutable]
        1         0         0  UnsupportedOperationKind: new source struct DiskLogRecord [mutable]
       42         0         0  UnsupportedOperationKind: new source struct DocListBuilder [mutable]
        2         1         0  UnsupportedOperationKind: new source struct Duration [mutable]
        4         2         0  UnsupportedOperationKind: new source struct Edge [mutable] [generic]
        8         0         0  UnsupportedOperationKind: new source struct EdgeConstraint [mutable]
       12        12         0  UnsupportedOperationKind: new source struct EntryIndex [generic]
        1         1         0  UnsupportedOperationKind: new source struct Enumerator [mutable]
        1         1         0  UnsupportedOperationKind: new source struct Enumerator [mutable] [generic]
        7         4         3  UnsupportedOperationKind: new source struct EquatableArray [generic]
        1         0         0  UnsupportedOperationKind: new source struct EventStorageContactCreated [mutable]
        1         0         0  UnsupportedOperationKind: new source struct EventStorageContactRemoved [mutable]
        1         1         0  UnsupportedOperationKind: new source struct ExclusiveRangeIndexLock
       10        10         0  UnsupportedOperationKind: new source struct ExecutionContextSuppressor [mutable]
        0         0         1  UnsupportedOperationKind: new source struct FastEnumerator [mutable]
        2         0         0  UnsupportedOperationKind: new source struct FileDiscoveryResult
        3         0         0  UnsupportedOperationKind: new source struct Fraction
       44        24         2  UnsupportedOperationKind: new source struct Frame3f [mutable]
        0         0         4  UnsupportedOperationKind: new source struct FutureLocation
        3         3         0  UnsupportedOperationKind: new source struct GeminiFinishReason
        3         3         0  UnsupportedOperationKind: new source struct GeminiSafetyCategory
        3         3         0  UnsupportedOperationKind: new source struct GeminiSafetyProbability
        3         3         0  UnsupportedOperationKind: new source struct GeminiSafetyThreshold
        2         2         0  UnsupportedOperationKind: new source struct GraphNodeStruct [mutable]
        0         0         1  UnsupportedOperationKind: new source struct GridLength [mutable]
       32        28         0  UnsupportedOperationKind: new source struct IOReadResult [mutable]
       26        18         0  UnsupportedOperationKind: new source struct IOWriteResult [mutable]
        1         1         0  UnsupportedOperationKind: new source struct IPV6Range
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
       90        77         0  UnsupportedOperationKind: new source struct IndexRange
       14         9         2  UnsupportedOperationKind: new source struct IntStringKey
       32        32         8  UnsupportedOperationKind: new source struct JEnumerable [generic]
        4         4         1  UnsupportedOperationKind: new source struct JEnumerable [mutable] [generic]
        1         0         0  UnsupportedOperationKind: new source struct JsonCommandReader [mutable]
        3         0         0  UnsupportedOperationKind: new source struct Key
        1         1         0  UnsupportedOperationKind: new source struct LatencyMetricsEntry [mutable]
        1         1         0  UnsupportedOperationKind: new source struct LatencyMetricsEntrySession [mutable]
        1         1         0  UnsupportedOperationKind: new source struct Length
        4         0         0  UnsupportedOperationKind: new source struct LiteralToken [mutable]
        2         0         0  UnsupportedOperationKind: new source struct LocalList [mutable] [generic]
        3         0         0  UnsupportedOperationKind: new source struct LocalStack [mutable] [generic]
        3         3         3  UnsupportedOperationKind: new source struct LocationId
        1         0         0  UnsupportedOperationKind: new source struct LogRecord [mutable]
       10         0         2  UnsupportedOperationKind: new source struct LongSet [mutable]
       22        21         0  UnsupportedOperationKind: new source struct Lst [generic]
        6         0         2  UnsupportedOperationKind: new source struct LutEnumerator [mutable] [generic]
       28        26         0  UnsupportedOperationKind: new source struct Map [generic]
       10         4         0  UnsupportedOperationKind: new source struct Matrix3d [mutable]
        2         0         0  UnsupportedOperationKind: new source struct Measure [mutable]
        0         0         6  UnsupportedOperationKind: new source struct MemoryEnumerator [mutable]
        2         2         0  UnsupportedOperationKind: new source struct MemoryStreamBufferWriter
       20         0         0  UnsupportedOperationKind: new source struct MessagePackReader [mutable]
        0         0         2  UnsupportedOperationKind: new source struct MondValue
        1         0         0  UnsupportedOperationKind: new source struct NetStateGumps
       18         6         0  UnsupportedOperationKind: new source struct NewId
        2         1         1  UnsupportedOperationKind: new source struct NormalizedPath
        0         0        15  UnsupportedOperationKind: new source struct NullTerminatedString [mutable]
       64         1         0  UnsupportedOperationKind: new source struct ObjectInput [mutable]
        3         3         0  UnsupportedOperationKind: new source struct OpenAIFilePurpose
        3         2         0  UnsupportedOperationKind: new source struct OperationState [mutable] [generic]
        1         1         0  UnsupportedOperationKind: new source struct PairSimplex [mutable]
        4         4         0  UnsupportedOperationKind: new source struct ParameterChangedContext
        5         5         0  UnsupportedOperationKind: new source struct Patch [generic]
        4         0         0  UnsupportedOperationKind: new source struct PathSegment
        1         1         0  UnsupportedOperationKind: new source struct PeIndexResult
       12         4         0  UnsupportedOperationKind: new source struct PendingContext [mutable] [generic]
        5         0         0  UnsupportedOperationKind: new source struct Permutation [mutable]
        2         0         0  UnsupportedOperationKind: new source struct PhpValue
        3         0         0  UnsupportedOperationKind: new source struct PngChunkType
        2         0         0  UnsupportedOperationKind: new source struct Pointer [mutable]
       17        13         3  UnsupportedOperationKind: new source struct PropertyDescriptor [mutable]
        2         0         0  UnsupportedOperationKind: new source struct QEdge [mutable]
        2         0         0  UnsupportedOperationKind: new source struct QuadricError [mutable]
        2         2         0  UnsupportedOperationKind: new source struct QueryString
        4         4         0  UnsupportedOperationKind: new source struct RabbitMqEndpointAddress
        4         4         0  UnsupportedOperationKind: new source struct RabbitMqHostAddress
        0         0        69  UnsupportedOperationKind: new source struct RangeAccessor [mutable] [generic]
        1         0         0  UnsupportedOperationKind: new source struct RationalTime
        4         4         0  UnsupportedOperationKind: new source struct ReadAsyncResult [mutable] [generic]
        2         1         0  UnsupportedOperationKind: new source struct ReadLockScope [mutable]
       12        12         0  UnsupportedOperationKind: new source struct Reader [mutable] [generic]
        1         0         0  UnsupportedOperationKind: new source struct Rect
        2         0         0  UnsupportedOperationKind: new source struct RecursionCheckToken [mutable]
        2         0         0  UnsupportedOperationKind: new source struct ReferenceList [mutable]
        2         0         0  UnsupportedOperationKind: new source struct ReservationInfo
        2         0         2  UnsupportedOperationKind: new source struct ReverseLutEnumerator [mutable] [generic]
        4         4         0  UnsupportedOperationKind: new source struct RmwAsyncResult [mutable] [generic]
        0         0         2  UnsupportedOperationKind: new source struct RoleMention
        6         0         0  UnsupportedOperationKind: new source struct ScaledTicks
        4         4         0  UnsupportedOperationKind: new source struct SearchPattern [mutable]
        1         1         0  UnsupportedOperationKind: new source struct SectionData
        3         3         0  UnsupportedOperationKind: new source struct Seed
        1         0         1  UnsupportedOperationKind: new source struct Sep
       49        44         4  UnsupportedOperationKind: new source struct Seq [generic]
       16        12         0  UnsupportedOperationKind: new source struct ServiceBusEndpointAddress
        2         2         0  UnsupportedOperationKind: new source struct SessionParseState [mutable]
        6         6         0  UnsupportedOperationKind: new source struct SpanEnumerator [mutable]
        2         1         0  UnsupportedOperationKind: new source struct SpriteVertex
        4         4         0  UnsupportedOperationKind: new source struct SqlEndpointAddress
        4         4         0  UnsupportedOperationKind: new source struct SqlHostAddress
        4         0         0  UnsupportedOperationKind: new source struct StackBufferedByteWriter [mutable]
        1         0         0  UnsupportedOperationKind: new source struct State
        1         1         0  UnsupportedOperationKind: new source struct State [generic]
        2         0         0  UnsupportedOperationKind: new source struct StateEntity
        3         3         0  UnsupportedOperationKind: new source struct StaticTileEnumerable
        2         0         0  UnsupportedOperationKind: new source struct StatusKey [generic]
        0         0         4  UnsupportedOperationKind: new source struct StringBuilderPooledObjectPolicy
        1         1         0  UnsupportedOperationKind: new source struct StringCultureIgnoreCaseM
        1         1         0  UnsupportedOperationKind: new source struct StringCultureM
       59         5         0  UnsupportedOperationKind: new source struct StringInput [mutable]
        1         1         0  UnsupportedOperationKind: new source struct StringInvariantIgnoreCaseM
        1         1         0  UnsupportedOperationKind: new source struct StringInvariantM
        1         1         0  UnsupportedOperationKind: new source struct StringM
        1         1         0  UnsupportedOperationKind: new source struct StringOrdinalIgnoreCaseM
        1         1         0  UnsupportedOperationKind: new source struct StringOrdinalM
      300        40        10  UnsupportedOperationKind: new source struct StringSlice [mutable]
       12         9         0  UnsupportedOperationKind: new source struct Style
        7         7         0  UnsupportedOperationKind: new source struct Subscription
        4         0         0  UnsupportedOperationKind: new source struct Substring
        6         3         0  UnsupportedOperationKind: new source struct TechnicalRatingValue
        9         9         0  UnsupportedOperationKind: new source struct Temperature
        0         0         4  UnsupportedOperationKind: new source struct TextBufferVersion [mutable]
        2         2         8  UnsupportedOperationKind: new source struct TextRotation
        3         0         0  UnsupportedOperationKind: new source struct ThreadLocalDebugInfo
        1         0         0  UnsupportedOperationKind: new source struct TileInfo
        4         0         0  UnsupportedOperationKind: new source struct Timestamp
        6         2         0  UnsupportedOperationKind: new source struct TrackingHashMap [generic]
        4         0         0  UnsupportedOperationKind: new source struct TransactionDiagnosticIdentity
        1         1         0  UnsupportedOperationKind: new source struct Transform
        0         0         4  UnsupportedOperationKind: new source struct TrimmedPathEqualityComparer
        0         0         1  UnsupportedOperationKind: new source struct TypeInfo
        4         0         0  UnsupportedOperationKind: new source struct TypeKey
        8         8         0  UnsupportedOperationKind: new source struct TypeMapEntry
       13         7         2  UnsupportedOperationKind: new source struct TypeRef
        6         6         0  UnsupportedOperationKind: new source struct TypeRewriter [mutable] [generic]
        2         0         0  UnsupportedOperationKind: new source struct UInt128
       44        20        12  UnsupportedOperationKind: new source struct UPath
        4         4         0  UnsupportedOperationKind: new source struct UpsertAsyncResult [mutable] [generic]
        8         0         0  UnsupportedOperationKind: new source struct UpsertInfo [mutable]
        0         0         2  UnsupportedOperationKind: new source struct UserMention
        1         1         0  UnsupportedOperationKind: new source struct ValueEnumerator [mutable] [generic]
        1         1         0  UnsupportedOperationKind: new source struct ValueListEnumerator [mutable] [generic]
        7         0         0  UnsupportedOperationKind: new source struct ValueStringBuilder [mutable]
       28        23         0  UnsupportedOperationKind: new source struct ValueTuple [mutable] [generic]
        1         0         0  UnsupportedOperationKind: new source struct Values [mutable]
       82        50        28  UnsupportedOperationKind: new source struct Vector3f [mutable]
        1         0         0  UnsupportedOperationKind: new source struct VectorOutput [mutable]
        4         1         0  UnsupportedOperationKind: new source struct VectorSetLock
        2         1         2  UnsupportedOperationKind: new source struct Vertex
       10         2         0  UnsupportedOperationKind: new source struct VertexConstraint [mutable]
        2         1         1  UnsupportedOperationKind: new source struct WAngle
        1         0         0  UnsupportedOperationKind: new source struct WRot
        3         0         0  UnsupportedOperationKind: new source struct WhiteSpaceSegmentEnumerator [mutable]
        2         1         0  UnsupportedOperationKind: new source struct WorldLocation [mutable]
        1         0         0  UnsupportedOperationKind: new source struct WriteLockScope [mutable]
        2         0         6  UnsupportedOperationKind: new source struct XLBorderLine
       12         6         0  UnsupportedOperationKind: new source struct XMatrix [mutable]
        0         0         3  UnsupportedOperationKind: new source struct ZooKeeperPath
        1         1         0  UnsupportedOperationKind: property Acornima.Ast.Program
        0         0         1  UnsupportedOperationKind: property Amazon.Auth.AccessControlPolicy.Condition
        0         0         1  UnsupportedOperationKind: property Ape.Volo.Application.Contracts.Authorization.HasPermAttribute
        0         0         1  UnsupportedOperationKind: property Ape.Volo.Application.Contracts.Authorization.HasRoleAttribute
        1         0         0  UnsupportedOperationKind: property Autarkysoft.Bitcoin.Cryptography.EllipticCurve.Point static
        0         0         1  UnsupportedOperationKind: property BTCPayServer.Data.PendingTransaction
        0         0         5  UnsupportedOperationKind: property BenchmarkDotNet.Attributes.BenchmarkCategoryAttribute
        1         1         0  UnsupportedOperationKind: property Contracts.Services.Account.AccountActivated
        1         1         0  UnsupportedOperationKind: property Contracts.Services.Account.AccountCreated
        1         1         0  UnsupportedOperationKind: property Contracts.Services.Account.AccountDeleted
        1         1         0  UnsupportedOperationKind: property Contracts.Services.Order.OrderConfirmed
        1         1         0  UnsupportedOperationKind: property Contracts.Services.Payment.PaymentCompleted
        1         1         0  UnsupportedOperationKind: property Contracts.Services.Payment.PaymentNotCompleted
        1         0         0  UnsupportedOperationKind: property FASTER.core.CompletedOutput
        3         2         0  UnsupportedOperationKind: property FASTER.core.CompletedOutputIterator
        1         0         0  UnsupportedOperationKind: property Hexa.NET.ImGui.ImDrawCmdPtr
        2         0         0  UnsupportedOperationKind: property Hexa.NET.ImGui.ImDrawDataPtr
        1         0         0  UnsupportedOperationKind: property Hexa.NET.ImGui.ImDrawListPtr
        1         0         0  UnsupportedOperationKind: property Hexa.NET.ImGui.ImGuiContextPtr
       13         7         0  UnsupportedOperationKind: property Hexa.NET.ImGui.ImGuiIOPtr
        1         0         0  UnsupportedOperationKind: property Hexa.NET.ImGui.ImGuiListClipperPtr
        1         0         0  UnsupportedOperationKind: property Hexa.NET.ImGui.ImGuiPlatformIOPtr
       33         6         2  UnsupportedOperationKind: property Hexa.NET.ImGui.ImGuiStylePtr
        5         2         2  UnsupportedOperationKind: property Hexa.NET.ImGui.ImGuiViewportPtr
        4         1         0  UnsupportedOperationKind: property Hexa.NET.ImGui.ImTextureDataPtr
        1         0         0  UnsupportedOperationKind: property Iced.Intel.Enumerator
        1         0         0  UnsupportedOperationKind: property Iced.Intel.InstructionList
        2         0         0  UnsupportedOperationKind: property ImGuiNET.ImDrawCmdPtr
        3         0         0  UnsupportedOperationKind: property ImGuiNET.ImDrawDataPtr
        5         2         0  UnsupportedOperationKind: property ImGuiNET.ImGuiIOPtr
        3         0         0  UnsupportedOperationKind: property ImGuiNET.ImVector
        0         0         7  UnsupportedOperationKind: property MassTransit.Fault
        5         0         5  UnsupportedOperationKind: property Medallion.Threading.Internal.RefBox
        0         0         9  UnsupportedOperationKind: property MediaBrowser.Controller.Entities.BaseItem
        0         0         2  UnsupportedOperationKind: property MediaBrowser.Controller.Entities.CollectionFolder
        0         0         1  UnsupportedOperationKind: property MediaBrowser.Controller.Entities.Folder
        0         0         3  UnsupportedOperationKind: property MediaBrowser.Model.Entities.VirtualFolderInfo
       39        34         0  UnsupportedOperationKind: property MediatR.Unit static
        1         1         0  UnsupportedOperationKind: property Microsoft.AspNetCore.Routing.Matching.CandidateSet
        8         3         0  UnsupportedOperationKind: property Microsoft.CodeAnalysis.ISymbol
        1         1         0  UnsupportedOperationKind: property Microsoft.CodeAnalysis.SeparatedSyntaxList
        8         6         0  UnsupportedOperationKind: property Microsoft.CodeAnalysis.SyntaxToken
        1         0         0  UnsupportedOperationKind: property Mond.MondValue
        3         3         0  UnsupportedOperationKind: property OpenAI.Chat.ChatCompletionOptions
       49        37         0  UnsupportedOperationKind: property OpenRA.Order
        2         0         0  UnsupportedOperationKind: property OpenTelemetry.Metrics.Enumerator
       15         0         0  UnsupportedOperationKind: property Orleans.Serialization.Buffers.Adaptors.BufferWriterBox
       50        42         1  UnsupportedOperationKind: property Pchp.Core.FastEnumerator
        4         2         0  UnsupportedOperationKind: property Piranha.Models.DynamicContent
        4         0         0  UnsupportedOperationKind: property Piranha.Models.DynamicPage
        4         0         0  UnsupportedOperationKind: property Piranha.Models.DynamicPost
        4         4         0  UnsupportedOperationKind: property Piranha.Models.DynamicSiteContent
       14        14         0  UnsupportedOperationKind: property Piranha.Models.IDynamicContent
        1         1         0  UnsupportedOperationKind: property QuantConnect.Data.Slice
        1         0         0  UnsupportedOperationKind: property REDox.LocalList
        3         3         0  UnsupportedOperationKind: property RGB.NET.Core.Color static
        7         0         0  UnsupportedOperationKind: property Refit.ValueStringBuilder
        2         2         0  UnsupportedOperationKind: property Server.Mobile
        1         0         0  UnsupportedOperationKind: property SnapX.Core.Job.OcrTextLine
      244        13        37  UnsupportedOperationKind: property System.Array
        1         0         0  UnsupportedOperationKind: property System.Buffers.MemoryHandle
       34        26         1  UnsupportedOperationKind: property System.Collections.Frozen.FrozenDictionary
        8         4         4  UnsupportedOperationKind: property System.Collections.Generic.Dictionary
        1         0         0  UnsupportedOperationKind: property System.Collections.Generic.ICollection
        0         0        18  UnsupportedOperationKind: property System.Collections.Generic.IReadOnlyDictionary
        7         7        14  UnsupportedOperationKind: property System.Collections.Generic.KeyValuePair
        1         0         0  UnsupportedOperationKind: property System.Collections.Generic.List
        1         0         0  UnsupportedOperationKind: property System.Collections.Immutable.ImmutableDictionary
        1         0         0  UnsupportedOperationKind: property System.Collections.Immutable.ImmutableSortedDictionary
        1         0         0  UnsupportedOperationKind: property System.Data.DataRow
      773       621        33  UnsupportedOperationKind: property System.Enumerator
        1         0         0  UnsupportedOperationKind: property System.Nullable
      107        41         5  UnsupportedOperationKind: property System.ReadOnlySpan
        1         0         0  UnsupportedOperationKind: property System.Reflection.Metadata.BlobReader
        1         1         0  UnsupportedOperationKind: property System.Reflection.Metadata.MetadataReader
        1         1         2  UnsupportedOperationKind: property System.Reflection.PortableExecutable.PEMemoryBlock
      103        41         5  UnsupportedOperationKind: property System.Span
        0         0         2  UnsupportedOperationKind: property System.Threading.Tasks.Task
        2         2         0  UnsupportedOperationKind: property System.Threading.ThreadLocal
        0         0         1  UnsupportedOperationKind: property System.Tuple
       36        33         0  UnsupportedOperationKind: property System.Xml.XmlAttribute
        2         0         0  UnsupportedOperationKind: property Tsavorite.core.CompletedOutput
        9         5         1  UnsupportedOperationKind: property Tsavorite.core.CompletedOutputIterator
        0         0         7  UnsupportedOperationKind: property Volo.Abp.DependencyInjection.ReplaceDbContextAttribute
        0         0         2  UnsupportedOperationKind: property Volo.Abp.Modularity.IAbpModuleDescriptor
    1,868     1,039       792  UnsupportedOperationKind: property source class
    5,935     4,049     1,140  UnsupportedOperationKind: property source class static
       24         7        17  UnsupportedOperationKind: property source interface
    5,875     3,239     1,660  UnsupportedOperationKind: property source struct
      326       241       106  UnsupportedOperationKind: property source struct static
        1         1         0  UnsupportedOperationKind: type pattern on System_Object [constant,not,null,property,recursive]
        1         1         0  UnsupportedOperationKind: type pattern on System_Object [constant,null,property,recursive]
        3         0         5  UnsupportedOperationKind: type pattern on System_Object [constant,property,recursive,to-array]
        1         1         0  UnsupportedOperationKind: type pattern on System_Object [declaration,recursive,to-value-type]
        1         0         0  UnsupportedOperationKind: type pattern on class [and,constant,declaration,property,recursive,relational,to-value-type]
       12        12         0  UnsupportedOperationKind: type pattern on class [and,declaration,not,null,property,recursive]
        1         1         0  UnsupportedOperationKind: type pattern on class [and,declaration,not,property,recursive,type]
        1         1         0  UnsupportedOperationKind: type pattern on class [and,property,recursive,relational]
        1         0         0  UnsupportedOperationKind: type pattern on class [constant,declaration,list,null,or,property,recursive]
        3         1         0  UnsupportedOperationKind: type pattern on class [constant,declaration,list,null,property,recursive]
        1         1         0  UnsupportedOperationKind: type pattern on class [constant,declaration,list,or,property,recursive]
        2         2         0  UnsupportedOperationKind: type pattern on class [constant,declaration,list,property,recursive,slice,to-value-type]
        0         0         1  UnsupportedOperationKind: type pattern on class [constant,declaration,list,property,recursive,slice]
        4         4         0  UnsupportedOperationKind: type pattern on class [constant,declaration,list,property,recursive]
        1         0         0  UnsupportedOperationKind: type pattern on class [constant,discard,list,property,recursive,slice]
        1         0         0  UnsupportedOperationKind: type pattern on class [constant,list,null,property,recursive,relational]
        2         2         0  UnsupportedOperationKind: type pattern on class [constant,list,property,recursive,slice]
        2         1         0  UnsupportedOperationKind: type pattern on class [constant,not,null,or,property,recursive]
        4         2         3  UnsupportedOperationKind: type pattern on class [constant,not,null,property,recursive]
        0         0         1  UnsupportedOperationKind: type pattern on class [constant,not,property,recursive,relational]
       14        13         6  UnsupportedOperationKind: type pattern on class [constant,null,property,recursive]
        3         3         0  UnsupportedOperationKind: type pattern on class [constant,or,property,recursive]
        6         1         0  UnsupportedOperationKind: type pattern on class [constant,property,recursive,relational]
        5         2         0  UnsupportedOperationKind: type pattern on class [constant,property,recursive,to-value-type]
       28        21         2  UnsupportedOperationKind: type pattern on class [constant,property,recursive]
        1         0         0  UnsupportedOperationKind: type pattern on class [declaration,discard,list,property,recursive]
        1         0         0  UnsupportedOperationKind: type pattern on class [declaration,list,or,property,recursive,type]
        1         0         0  UnsupportedOperationKind: type pattern on class [declaration,list,property,recursive,slice]
       11         3         0  UnsupportedOperationKind: type pattern on class [declaration,list,property,recursive]
        2         0         0  UnsupportedOperationKind: type pattern on class [declaration,null,property,recursive,to-value-type]
        6         3         0  UnsupportedOperationKind: type pattern on class [declaration,property,recursive,to-value-type]
        0         0         3  UnsupportedOperationKind: type pattern on class [discard,list,property,recursive]
        1         1         0  UnsupportedOperationKind: type pattern on class [list,null,property,recursive]
       28        20         5  UnsupportedOperationKind: type pattern on class [not,null,property,recursive]
        3         3         0  UnsupportedOperationKind: type pattern on class [not,or,property,recursive,type]
        1         1         1  UnsupportedOperationKind: type pattern on class [null,or,property,recursive,type]
       11         7         1  UnsupportedOperationKind: type pattern on class [null,property,recursive]
        9         2         0  UnsupportedOperationKind: type pattern on class [or,property,recursive,type]
        3         3         0  UnsupportedOperationKind: type pattern on class [property,recursive,relational,to-value-type]
       12         6         4  UnsupportedOperationKind: type pattern on class [property,recursive,relational]
        2         1         0  UnsupportedOperationKind: type pattern on class [property,recursive,to-string,to-value-type]
       19        10         0  UnsupportedOperationKind: type pattern on class [property,recursive,to-value-type]
        1         1         0  UnsupportedOperationKind: type pattern on dynamic [constant,property,recursive,to-value-type]
        5         3         0  UnsupportedOperationKind: type pattern on dynamic [declaration]
        2         2         0  UnsupportedOperationKind: type pattern on interface [and,constant,or,property,recursive,relational]
        2         0         0  UnsupportedOperationKind: type pattern on interface [and,property,recursive,relational]
        2         2         0  UnsupportedOperationKind: type pattern on interface [constant,declaration,list,property,recursive,to-string,to-value-type]
       22        19         0  UnsupportedOperationKind: type pattern on interface [constant,declaration,list,property,recursive]
        2         0         0  UnsupportedOperationKind: type pattern on interface [constant,discard,list,not,null,property,recursive,to-value-type,type]
        2         0         0  UnsupportedOperationKind: type pattern on interface [constant,list,property,recursive,slice]
        6         6         0  UnsupportedOperationKind: type pattern on interface [constant,list,property,recursive]
        1         0         0  UnsupportedOperationKind: type pattern on interface [constant,not,null,property,recursive]
        2         2         0  UnsupportedOperationKind: type pattern on interface [constant,not,property,recursive,to-string,to-value-type,type]
        2         2         0  UnsupportedOperationKind: type pattern on interface [constant,null,or,property,recursive,to-string,to-value-type]
        0         0         1  UnsupportedOperationKind: type pattern on interface [constant,null,or,property,recursive]
        6         6         0  UnsupportedOperationKind: type pattern on interface [constant,or,property,recursive,to-value-type]
        1         1         0  UnsupportedOperationKind: type pattern on interface [constant,property,recursive,to-array]
        3         3         0  UnsupportedOperationKind: type pattern on interface [constant,property,recursive,to-value-type]
        1         0         0  UnsupportedOperationKind: type pattern on interface [declaration,list,property,recursive,slice]
        6         4         0  UnsupportedOperationKind: type pattern on interface [declaration,list,property,recursive]
        2         2         0  UnsupportedOperationKind: type pattern on interface [list,property,recursive]
        1         1         0  UnsupportedOperationKind: type pattern on interface [not,null,property,recursive]
        1         1         0  UnsupportedOperationKind: type pattern on interface [property,recursive,to-value-type]
       12        12         0  UnsupportedOperationKind: type pattern on type parameter [constant,property,recursive]
        1         1         0  UnsupportedOperationKind: type pattern on type parameter [declaration,property,recursive]
        2         2         0  UnsupportedOperationKind: type test System_Collections_IEnumerable
        1         0         0  UnsupportedOperationKind: type test System_Int64
        1         0         0  UnsupportedOperationKind: type test System_String
        7         0         0  UnsupportedOperationKind: type test class
        2         2         0  UnsupportedOperationKind: type test interface
        6         6         0  UnsupportedOperationKind: type test nullable
        2         2         0  UnsupportedOperationKind: type test struct
```

### `UnsupportedStatement`

```text
  Methods      Sole     Other  Reason
       10         0         0  UnsupportedStatement: DynamicInvocation of dynamic
        1         0         0  UnsupportedStatement: Interpolation
```

### `UnsupportedType`

```text
  Methods      Sole     Other  Reason
       27        18        16  UnsupportedType
       11         0         0  UnsupportedType: ArrayCreation of array [initializer,array elements]
       74         0         7  UnsupportedType: ArrayCreation of array [sized,array elements]
        1         1         0  UnsupportedType: ArrayElementReference of System_String
       31        12        12  UnsupportedType: ArrayElementReference of array
        2         2         0  UnsupportedType: ArrayElementReference of struct
        1         1         0  UnsupportedType: ArrayElementReference of type parameter
        2         0         0  UnsupportedType: Await of array
        3         3         0  UnsupportedType: Await of class
        4         0         0  UnsupportedType: Await of dynamic
        1         1         0  UnsupportedType: Await of nullable
       21        20         0  UnsupportedType: Await of struct
        4         3         0  UnsupportedType: Await of type parameter
       18         0         0  UnsupportedType: BracketedArgumentList
        2         0         0  UnsupportedType: Coalesce of System_String
       17        16         0  UnsupportedType: CollectionExpression of array [elements]
        2         0         0  UnsupportedType: CompoundAssignment of dynamic to local
        1         0         0  UnsupportedType: CompoundAssignment of dynamic to parameter
        2         0         0  UnsupportedType: Conditional of System_Double
        8         2         0  UnsupportedType: Conditional of System_Int32
        3         0         0  UnsupportedType: Conditional of System_String
        2         2         0  UnsupportedType: Conditional of array
        5         4         1  UnsupportedType: Conditional of struct
        1         1         0  UnsupportedType: Conditional of type parameter
        3         2         0  UnsupportedType: ConditionalAccess of nullable
        1         0         0  UnsupportedType: Decrement of dynamic to parameter
        4         0         0  UnsupportedType: DynamicIndexerAccess of dynamic
       42         0         0  UnsupportedType: DynamicInvocation of dynamic
       20         0         1  UnsupportedType: DynamicMemberReference of dynamic
        1         0         0  UnsupportedType: Increment of dynamic to parameter
        6         2         5  UnsupportedType: InstanceReference of class
      166         1         9  UnsupportedType: InterpolatedString of System_String
       72        48         6  UnsupportedType: Literal
        0         0         4  UnsupportedType: Literal of System_Boolean
        3         0         6  UnsupportedType: Literal of System_Double
       44        30        23  UnsupportedType: Literal of System_Int32
       54        35        22  UnsupportedType: Literal of System_String
        2         0         4  UnsupportedType: LocalReference of System_Boolean
        3         2         0  UnsupportedType: LocalReference of System_DateTime
       11         0         0  UnsupportedType: LocalReference of System_Double
       40         5         0  UnsupportedType: LocalReference of System_Int32
        4         0         0  UnsupportedType: LocalReference of System_Int64
       10         5         0  UnsupportedType: LocalReference of System_String
      222         5         7  UnsupportedType: LocalReference of array
       63        21         1  UnsupportedType: LocalReference of class
       18         0         4  UnsupportedType: LocalReference of enum
        7         2         0  UnsupportedType: LocalReference of nullable
       65        11         0  UnsupportedType: LocalReference of struct
       25         5         0  UnsupportedType: LocalReference of type parameter
        3         3         5  UnsupportedType: ParameterReference of System_Boolean
        4         1         7  UnsupportedType: ParameterReference of System_Double
       21        15         7  UnsupportedType: ParameterReference of System_Int32
        2         1         1  UnsupportedType: ParameterReference of System_Int64
       23        11        10  UnsupportedType: ParameterReference of System_String
        1         1         0  UnsupportedType: ParameterReference of System_UInt32
        1         0         0  UnsupportedType: ParameterReference of array
       42        25         9  UnsupportedType: ParameterReference of class
        0         0        38  UnsupportedType: ParameterReference of enum
        1         1         0  UnsupportedType: ParameterReference of nullable
       69        52        20  UnsupportedType: ParameterReference of struct
       61        61         1  UnsupportedType: ParameterReference of type parameter
       11         0         0  UnsupportedType: SimpleAssignment of System_Boolean to field of this struct
        1         1         0  UnsupportedType: SimpleAssignment of System_Boolean to local
        4         0         0  UnsupportedType: SimpleAssignment of System_Boolean to property source struct auto
        7         0        19  UnsupportedType: SimpleAssignment of System_Boolean to property source struct auto init
        2         0         0  UnsupportedType: SimpleAssignment of System_Boolean to property source struct explicit init
        0         0         1  UnsupportedType: SimpleAssignment of System_Double to field of this struct
        4         0         0  UnsupportedType: SimpleAssignment of System_Double to property source struct auto init
       18         0         0  UnsupportedType: SimpleAssignment of System_Int32 to field of this struct
        1         0         0  UnsupportedType: SimpleAssignment of System_Int32 to local
        3         0         0  UnsupportedType: SimpleAssignment of System_Int32 to property source struct auto
        2         0         0  UnsupportedType: SimpleAssignment of System_Int32 to property source struct explicit
       19         0         1  UnsupportedType: SimpleAssignment of System_Int64 to field of this struct
       20         0         0  UnsupportedType: SimpleAssignment of System_Int64 to property source struct auto
        1         0         0  UnsupportedType: SimpleAssignment of System_Single to field of this struct
        4         0         0  UnsupportedType: SimpleAssignment of System_String to field of this struct
      205         0         0  UnsupportedType: SimpleAssignment of System_String to property source struct auto init
        5         0         0  UnsupportedType: SimpleAssignment of System_UInt16 to property source struct explicit
        3         0         0  UnsupportedType: SimpleAssignment of System_UInt32 to field of this struct
        2         0         0  UnsupportedType: SimpleAssignment of System_UInt32 to property source struct auto init
        3         0        11  UnsupportedType: SimpleAssignment of array to array element
        2         0         0  UnsupportedType: SimpleAssignment of array to field of another object
       94        38       107  UnsupportedType: SimpleAssignment of array to field of this
       28         0         0  UnsupportedType: SimpleAssignment of array to field of this struct
       18         0         0  UnsupportedType: SimpleAssignment of array to local
        6         0         8  UnsupportedType: SimpleAssignment of array to property source auto
        0         0        22  UnsupportedType: SimpleAssignment of array to property source explicit
       10         0         5  UnsupportedType: SimpleAssignment of array to property source struct auto init
        0         0         3  UnsupportedType: SimpleAssignment of array to static field
        4         0         0  UnsupportedType: SimpleAssignment of class to field of this struct
        4         0         0  UnsupportedType: SimpleAssignment of class to property source struct auto init
       10         5         0  UnsupportedType: SimpleAssignment of dynamic to DynamicIndexerAccess
      157       112         4  UnsupportedType: SimpleAssignment of dynamic to DynamicMemberReference
       13         1         0  UnsupportedType: SimpleAssignment of dynamic to indexer
        1         0         0  UnsupportedType: SimpleAssignment of dynamic to parameter
       18        15         0  UnsupportedType: SimpleAssignment of dynamic to property metadata
        7         7         0  UnsupportedType: SimpleAssignment of dynamic to property source interface virtual auto
        2         2         1  UnsupportedType: SimpleAssignment of dynamic to static field
       14         0         0  UnsupportedType: SimpleAssignment of enum to property source struct auto init
        1         0         0  UnsupportedType: SimpleAssignment of interface to property source struct auto init
        4         0         2  UnsupportedType: SimpleAssignment of nullable to property source struct auto init
       12         0         0  UnsupportedType: SimpleAssignment of struct to field of this struct
        4         0         0  UnsupportedType: SimpleAssignment of struct to property source struct auto
       18         0         0  UnsupportedType: SimpleAssignment of struct to property source struct auto init
        2         0         0  UnsupportedType: SimpleAssignment of type parameter to property source struct auto init
        0         0         3  UnsupportedType: SwitchExpression of dynamic
        8         8         0  UnsupportedType: SwitchExpression of struct
      367       283        21  UnsupportedType: Tuple of struct
        0         0         8  UnsupportedType: Unary of System_Int32
        3         1         0  UnsupportedType: Unary of System_IntPtr
        3         2         0  UnsupportedType: Unary of class
      319       216        52  UnsupportedType: Unary of struct
        6         4         0  UnsupportedType: Unary of type parameter
        1         0         1  UnsupportedType: as dynamic
        1         0         0  UnsupportedType: as nullable
        4         4         0  UnsupportedType: as type parameter
        0         0         2  UnsupportedType: binary Add on System_Double
        3         0         0  UnsupportedType: binary Add on System_Int32
        0         0         1  UnsupportedType: binary Add on System_String
        1         0         0  UnsupportedType: binary Add on System_UInt32
      365        33         6  UnsupportedType: binary Add on pointer
       14         1         0  UnsupportedType: binary ConditionalAnd on System_Boolean
        1         0         0  UnsupportedType: binary ConditionalOr on System_Boolean
        1         0         0  UnsupportedType: binary Divide on System_Decimal
        0         0         4  UnsupportedType: binary Divide on System_Double
        0         0         1  UnsupportedType: binary Divide on System_Int64 (PhpNumber: source struct static [type-initializer])
        1         0         0  UnsupportedType: binary Equals on System_DateTime
        0         0         2  UnsupportedType: binary Equals on System_Double
        0         0         2  UnsupportedType: binary Equals on System_Int32
        0         0         2  UnsupportedType: binary GreaterThan on System_Int32
        0         0         2  UnsupportedType: binary GreaterThanOrEqual on System_Int32
        4         0         2  UnsupportedType: binary LessThan on System_Int32
        0         0         2  UnsupportedType: binary LessThanOrEqual on System_Int32
        0         0         2  UnsupportedType: binary Multiply on System_Double
       16         3         2  UnsupportedType: binary Multiply on System_Int32
        0         0         1  UnsupportedType: binary Multiply on System_Int32 (WVec: source struct static ref/out)
        0         0         2  UnsupportedType: binary NotEquals on System_Double
        0         0         2  UnsupportedType: binary NotEquals on System_Int32
        0         0         2  UnsupportedType: binary Subtract on System_Double
        1         0         0  UnsupportedType: binary Subtract on System_Int32
        6         0         0  UnsupportedType: binary Subtract on pointer
        3         3         0  UnsupportedType: call Anno.Loader.IocLoader static
        0         0         3  UnsupportedType: call Dapper.SqlMapper static
        2         0         0  UnsupportedType: call Garnet.networking.INetworkSender interface
        1         0         0  UnsupportedType: call Hexa.NET.ImGui.ImFontAtlasPtr instance
        1         0         0  UnsupportedType: call Hexa.NET.ImGui.ImTextureDataPtr instance
       94        22        12  UnsupportedType: call Jil.JSON static
        2         0         0  UnsupportedType: call JsonFlatFileDataStore.IDataStore interface
        3         0         0  UnsupportedType: call Microsoft.AspNetCore.Mvc.ControllerBase virtual
        1         1         0  UnsupportedType: call Microsoft.CodeAnalysis.IncrementalValueProviderExtensions static generic
        2         2         0  UnsupportedType: call Microsoft.Scripting.Hosting.ScriptSource instance
        6         0         0  UnsupportedType: call Newtonsoft.Json.JsonConvert static generic
        2         2         4  UnsupportedType: call Newtonsoft.Json.Linq.JToken instance generic
        2         0         0  UnsupportedType: call QuantConnect.Extensions static
        1         0         0  UnsupportedType: call SDL.SDL3 static
       11         1         0  UnsupportedType: call System.Array static generic
        0         0         6  UnsupportedType: call System.Boolean instance
        1         1         0  UnsupportedType: call System.Collections.Generic.IAlternateEqualityComparer interface
       26        26         0  UnsupportedType: call System.Collections.Generic.List instance
        6         1         0  UnsupportedType: call System.Collections.Immutable.Builder instance
        9         2         1  UnsupportedType: call System.Collections.Immutable.ImmutableArray static generic
        1         0         6  UnsupportedType: call System.Convert static
        4         4         0  UnsupportedType: call System.DateTimeOffset instance
        2         2         0  UnsupportedType: call System.DateTimeOffset static
        2         0         6  UnsupportedType: call System.Double instance
       71        24         0  UnsupportedType: call System.Func virtual
        2         0         0  UnsupportedType: call System.Globalization.TextInfo instance
        1         0         0  UnsupportedType: call System.Globalization.TextInfo virtual
        1         1         0  UnsupportedType: call System.Guid instance
        2         2         0  UnsupportedType: call System.Guid static
        2         2         0  UnsupportedType: call System.IO.Path static
        4         4         0  UnsupportedType: call System.IntPtr instance
      137        44         0  UnsupportedType: call System.Linq.Enumerable static generic
        5         0         0  UnsupportedType: call System.Linq.Expressions.Expression instance
        1         1         0  UnsupportedType: call System.Linq.Queryable static generic
        0         0         2  UnsupportedType: call System.Math static
        2         2         0  UnsupportedType: call System.Numerics.BigInteger static
        2         0         0  UnsupportedType: call System.Numerics.BitOperations static
        6         1         0  UnsupportedType: call System.Object virtual
        3         3         0  UnsupportedType: call System.ReadOnlySpan instance
       11         4         0  UnsupportedType: call System.ReadOnlySpan virtual
        1         0         0  UnsupportedType: call System.Runtime.CompilerServices.Unsafe static generic
       38         9        11  UnsupportedType: call System.Runtime.CompilerServices.Unsafe static ref/out generic
        2         0         0  UnsupportedType: call System.Runtime.InteropServices.Marshal static
        0         0         2  UnsupportedType: call System.Runtime.InteropServices.NativeMemory static
        1         1         0  UnsupportedType: call System.Runtime.Intrinsics.Vector128 static generic
        1         1         0  UnsupportedType: call System.Runtime.Intrinsics.Vector256 static generic
        1         1         0  UnsupportedType: call System.Runtime.Intrinsics.Vector64 static generic
        7         2         0  UnsupportedType: call System.String instance
        0         0         6  UnsupportedType: call System.String static
        1         1         0  UnsupportedType: call System.Text.Json.JsonSerializer static generic
        8         0         0  UnsupportedType: call System.Text.StringBuilder virtual
        1         0         0  UnsupportedType: call System.Threading.Interlocked static ref/out generic
        4         0         0  UnsupportedType: call System.Threading.Volatile static ref/out generic
        1         0         0  UnsupportedType: call TerraFX.Interop.Mimalloc.Mimalloc static
       15         3         0  UnsupportedType: call Tsavorite.core.PinnedSpanByte instance
        7         0         0  UnsupportedType: call Tsavorite.core.SectorAlignedMemory instance
        3         3         0  UnsupportedType: call source class instance
       33        22         6  UnsupportedType: call source class instance [non-value-domain]
       22        11         0  UnsupportedType: call source class instance [non-value-domain] [same-type]
        0         0         1  UnsupportedType: call source class instance [non-value-domain] [throws]
       16        14         0  UnsupportedType: call source class instance [non-value-domain] [throws] [same-type]
       12        12         0  UnsupportedType: call source class instance [non-value-domain] [type-initializer]
       19        14         0  UnsupportedType: call source class instance [same-type]
        3         3         0  UnsupportedType: call source class instance [throws]
       14        12         0  UnsupportedType: call source class instance [type-initializer]
        2         2         0  UnsupportedType: call source class instance generic
       33        33         0  UnsupportedType: call source class instance generic [non-value-domain] [same-type]
       16        16         0  UnsupportedType: call source class instance generic [non-value-domain] [throws] [same-type]
        2         2         0  UnsupportedType: call source class instance generic [same-type]
        7         1         0  UnsupportedType: call source class instance ref/out
       10         7         0  UnsupportedType: call source class instance ref/out [same-type]
        6         2         2  UnsupportedType: call source class static
      258        14         7  UnsupportedType: call source class static [non-value-domain]
       65        23         0  UnsupportedType: call source class static [non-value-domain] [same-type]
        9         0         0  UnsupportedType: call source class static [non-value-domain] [throws] [same-type]
       23        13         3  UnsupportedType: call source class static [non-value-domain] [type-initializer]
        2         2         0  UnsupportedType: call source class static [non-value-domain] [type-initializer] [throws]
        4         0         0  UnsupportedType: call source class static [same-type]
        2         1         0  UnsupportedType: call source class static [throws]
       12        12         0  UnsupportedType: call source class static [throws] [same-type]
        1         0         0  UnsupportedType: call source class static [type-initializer]
        1         0         0  UnsupportedType: call source class static generic
       17         0         0  UnsupportedType: call source class static generic [non-value-domain]
        1         1         0  UnsupportedType: call source class static generic [non-value-domain] [same-type]
       42        42         0  UnsupportedType: call source class static generic [non-value-domain] [type-initializer]
        0         0         6  UnsupportedType: call source class static generic [same-type]
        1         1         0  UnsupportedType: call source class static generic [throws]
        1         0         0  UnsupportedType: call source class static generic [type-initializer]
        4         3         0  UnsupportedType: call source class static ref/out
        2         1         0  UnsupportedType: call source class static ref/out [non-value-domain] [same-type]
       32        23         4  UnsupportedType: call source class static ref/out [same-type]
        4         4         1  UnsupportedType: call source class static ref/out [type-initializer]
        2         2         0  UnsupportedType: call source class virtual [non-value-domain] [same-type]
        6         6         0  UnsupportedType: call source class virtual [non-value-domain] [throws] [same-type]
        3         3         0  UnsupportedType: call source class virtual [same-type]
       15        15         0  UnsupportedType: call source delegate virtual [non-value-domain]
      175       175         0  UnsupportedType: call source delegate virtual [non-value-domain] [type-initializer]
        3         3         0  UnsupportedType: call source interface interface
       43        35         0  UnsupportedType: call source interface interface [non-value-domain]
        1         1         0  UnsupportedType: call source interface interface generic [non-value-domain]
        4         0         1  UnsupportedType: call source struct instance [non-value-domain] [same-type]
        3         0         0  UnsupportedType: call source struct static [non-value-domain] [same-type]
        1         0         0  UnsupportedType: call source struct static [type-initializer]
        5         5         0  UnsupportedType: call source struct static ref/out [same-type]
       18         4        38  UnsupportedType: conversion to System_Double
       19         2        10  UnsupportedType: conversion to System_Int32
       90        34         2  UnsupportedType: conversion to System_IntPtr
       25         4         0  UnsupportedType: conversion to System_UInt32
      137        41         0  UnsupportedType: conversion to System_UIntPtr
        5         0         0  UnsupportedType: conversion to array
      156         8         5  UnsupportedType: conversion to dynamic
       71        44        27  UnsupportedType: conversion to struct
       29        21         0  UnsupportedType: conversion to type parameter
        1         0         0  UnsupportedType: downcast to System_String
        0         0         4  UnsupportedType: downcast to array
        5         0         0  UnsupportedType: downcast to delegate
        1         0         0  UnsupportedType: field Hexa.NET.ImGui.ImFontPtr
        1         0         0  UnsupportedType: field Hexa.NET.ImGui.ImGuiPayloadPtr
        2         1         0  UnsupportedType: field Microsoft.CodeAnalysis.AttributeDescription
        6         2         0  UnsupportedType: field Python.Runtime.Exceptions static
        2         2         0  UnsupportedType: field Python.Runtime.Runtime static
        1         0         0  UnsupportedType: field REDox.Utf8Helper static
        1         0         0  UnsupportedType: field SDL2.SDL_TextInputEvent
        1         0         0  UnsupportedType: field System.Collections.Immutable.ImmutableArray static
        4         1         0  UnsupportedType: field System.String static
       11         6        17  UnsupportedType: field System.ValueTuple
       11         3         0  UnsupportedType: field Tsavorite.core.PinnedSpanByte
        2         2         0  UnsupportedType: field Tsavorite.core.SectorAlignedMemory
      683       290        73  UnsupportedType: field source class
      311       163        13  UnsupportedType: field source class static
       28         6        12  UnsupportedType: field source enum static
       94        14       102  UnsupportedType: field source struct
        7         2         0  UnsupportedType: field source struct static
        1         1         0  UnsupportedType: new DigitalRuby.IPBanCore.IPBanFirewallIPAddressDelta
        6         0         0  UnsupportedType: new Microsoft.SemanticKernel.ChatCompletion.AuthorRole
        1         1         0  UnsupportedType: new OmniSharp.Roslyn.RoslynInternals.Formatting.OmniSharpLineFormattingOptions
        1         0         0  UnsupportedType: new OmniSharp.Roslyn.RoslynInternals.InlayHints.OmniSharpInlineParameterHintsOptions
        1         0         0  UnsupportedType: new OmniSharp.Roslyn.RoslynInternals.InlayHints.OmniSharpInlineTypeHintsOptions
        0         0         1  UnsupportedType: new Orleans.Durable.Tasks.DurableTaskAddress
       12        10         0  UnsupportedType: new Orleans.Runtime.GrainTimerCreationOptions
        1         1         0  UnsupportedType: new Quartz.AddJobOptions
        1         1         0  UnsupportedType: new System.DateTimeOffset
       31         6         0  UnsupportedType: new System.Diagnostics.TagList
        1         1         0  UnsupportedType: new System.Net.ServerSentEvents.SseItem
        1         1         0  UnsupportedType: new System.Text.Json.JsonWriterOptions
       44        13         0  UnsupportedType: new source class
        5         5         0  UnsupportedType: new source struct Alignment
        2         0         0  UnsupportedType: new source struct CameraOverride [mutable]
        0         0         2  UnsupportedType: new source struct Character
        0         0        15  UnsupportedType: new source struct CoordinateRect [mutable]
        4         4         0  UnsupportedType: new source struct Explanation
        2         0         0  UnsupportedType: new source struct FieldDeclarationInfo
        1         1         0  UnsupportedType: new source struct GeneratedSchemas
        1         1         0  UnsupportedType: new source struct LogLineCheckpoint
        0         0         7  UnsupportedType: new source struct NullObject [generic]
        6         0         0  UnsupportedType: new source struct Outcome [generic]
        1         0         0  UnsupportedType: new source struct PdfMergePaper
        1         1         0  UnsupportedType: new source struct ProcessMemoryUsage
        2         1         0  UnsupportedType: new source struct ScrollSelection
        2         0         0  UnsupportedType: new source struct SquareDiff
        1         1         0  UnsupportedType: new source struct StagedChild
        1         0         0  UnsupportedType: new source struct TextMatch
        2         0         0  UnsupportedType: new source struct TextScrollAnchor
        3         3         0  UnsupportedType: new source struct TypePair
        1         1         0  UnsupportedType: property Blog.Core.Model.Models.TasksQz
        1         1         0  UnsupportedType: property Emby.Naming.Video.VideoFileInfo
        1         0         0  UnsupportedType: property Hexa.NET.ImGui.ImVector
        2         0         0  UnsupportedType: property ImGuiNET.ImDrawListPtr
        1         1         0  UnsupportedType: property MediaBrowser.Controller.Entities.BaseItem
        1         1         0  UnsupportedType: property MediaBrowser.Controller.Entities.Video
        1         1         0  UnsupportedType: property Meiam.System.Model.Sys_TasksQz
        6         0         0  UnsupportedType: property Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor
        3         0         0  UnsupportedType: property OpenAI.Chat.ChatToolCall
        6         3         0  UnsupportedType: property OpenAI.Responses.FunctionCallResponseItem
        2         0         0  UnsupportedType: property QuantConnect.Data.Slice
        2         0         0  UnsupportedType: property REDox.Serialization.Metadata.DataContract
        6         3         0  UnsupportedType: property System.Array
        7         0         0  UnsupportedType: property System.Collections.Generic.Dictionary
        1         0         0  UnsupportedType: property System.Collections.Generic.IReadOnlyCollection
        2         0         0  UnsupportedType: property System.Collections.Generic.IReadOnlyList
       21        19        15  UnsupportedType: property System.Collections.Generic.KeyValuePair
        1         0         0  UnsupportedType: property System.Collections.ICollection
        2         0         0  UnsupportedType: property System.Exception
        1         0         0  UnsupportedType: property System.IntPtr static
        1         0         0  UnsupportedType: property System.Memory
        3         3         1  UnsupportedType: property System.Nullable
        8         0         0  UnsupportedType: property System.ReadOnlySpan
        1         0         0  UnsupportedType: property System.Reflection.Metadata.BlobReader
        1         0         0  UnsupportedType: property System.Reflection.PortableExecutable.PEMemoryBlock
        1         0         0  UnsupportedType: property System.Version
      110        57        24  UnsupportedType: property source class
       11         2         0  UnsupportedType: property source class static
        1         0         5  UnsupportedType: property source interface
        3         3         4  UnsupportedType: property source interface static
      197        16         1  UnsupportedType: property source struct
        0         0        17  UnsupportedType: property source struct static
        6         6         0  UnsupportedType: unboxing to System_DateTime
        6         0         0  UnsupportedType: unboxing to System_Decimal
        6         0         0  UnsupportedType: unboxing to System_Double
        1         0         0  UnsupportedType: unboxing to System_Int32
       12         0         0  UnsupportedType: unboxing to System_Single
       35        30         6  UnsupportedType: unboxing to struct
```

### `UserDefinedOperator`

```text
  Methods      Sole     Other  Reason
       17         3         2  UserDefinedOperator: LocalReference of struct
        6         2         2  UserDefinedOperator: ParameterReference of struct
        1         0         0  UserDefinedOperator: call source class instance [same-type]
        1         0         0  UserDefinedOperator: call source class static
        1         0         0  UserDefinedOperator: call source class static generic
        8         4         0  UserDefinedOperator: conversion to System_Boolean
        1         1         0  UserDefinedOperator: conversion to System_UInt64
        2         2         2  UserDefinedOperator: property System.Nullable
       32        24         0  UserDefinedOperator: property source class
        4         2         2  UserDefinedOperator: unboxing to System_Int32
```
