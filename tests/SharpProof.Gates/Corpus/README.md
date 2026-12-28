# Open-source corpus provenance

The corpus includes 500 selected methods from four real, buildable libraries, separate from synthetic metamorphic cases. Transformed seeds do not count toward the OSS floor. Measuring several unrelated codebases keeps the reported coverage honest: one algorithms library alone overstates how much ordinary code the verifier handles.

## Pinned sources and licenses

[sources.json](sources.json) is the reviewed importer configuration. Each entry pins a full commit and lists the license and notice files with the SHA-256 of their reviewed text, the source roots and excludes, a method quota, and the compile settings that change meaning (nullable context, checked arithmetic, global usings, preprocessor symbols).

| Source | Repository | Commit | License | Roots | Methods (files) | Supported | Proven / Refuted / Unknown |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `aalhour-c-sharp-algorithms` | `https://github.com/aalhour/C-Sharp-Algorithms` | `b82432474a916ac784cd1446eabcba615c333463` | MIT | `Algorithms/`, `DataStructures/` | 200 (87) | 27 | 17 / 10 / 173 |
| `morelinq` | `https://github.com/morelinq/MoreLINQ` | `d217ab1e8eac68247650c27e977b767dd66bcab0` | Apache-2.0 | `MoreLinq/` | 100 (100) | 37 | 3 / 34 / 63 |
| `nodatime` | `https://github.com/nodatime/nodatime` | `6e024ddefed3ea21169f0eca5ab5c32312adb9cf` | Apache-2.0 | `src/NodaTime/` | 100 (100) | 32 | 23 / 9 / 68 |
| `humanizer` | `https://github.com/Humanizr/Humanizer` | `3ebc38de585fc641a04b0e78ed69468453b0f8a1` (v2.14.1) | MIT | `src/Humanizer/` | 100 (100) | 9 | 9 / 0 / 91 |

No Unknown is silent: each carries a diagnostic that names its reason, and the ratchet allows no `silent-unclassified` bucket. One trivially pure method, Humanizer `IsAndSplitNeeded`, remains Unknown with SP0047 `Advisory:EntryInitialization:TypeInitializer`. Its declaring type's static initializer calls code (a `Dictionary` collection initializer), which is an entry effect. The gate prints this table's last three columns per source on every run. [verdicts-by-source.md](verdicts-by-source.md) is generated with the snapshot and breaks the Unknowns down by diagnostic and reason for each source.

Source notes:

- MoreLINQ compiles with its net9.0 symbols. Its generated `Extensions.g.cs` and `Extensions.ToDataTable.g.cs` wrappers are excluded; nothing else depends on them. `Lookup.cs` and `UnreachableException.cs` are MIT-licensed by their own headers, which stay embedded in the pinned text; `COPYING.txt` repeats that notice.
- NodaTime compiles with its net8.0 symbols, nullable enabled, and checked arithmetic, as its build does. Its Apache `NOTICE.txt` is copied with the license.
- Humanizer is pinned at release v2.14.1 because later commits generate locale code with a source generator, which a BCL-only build cannot run. The T4-generated `FluentDate` files are excluded. `Bytes/` and `Inflections/` carry their own MIT licenses, copied as notices.

The lock embeds every C# file under each source's roots (less excludes): 604 files. Included dependency files do not count as extra selected methods. [oss-methods.json](oss-methods.json) stores each source's pin, license and notice hashes and compile settings, file hashes, method hashes, source paths and line ranges, expected verdicts, and independent support classifications. License and notice copies live under [third-party/](third-party/) as `third-party/<source-id>/<upstream path>`.

Gate validation accepts MIT and Apache-2.0 only, checks full commit pins, license and notice hashes, distinct locations and declaration hashes, a 200-500 method range, and at least 25 source files. The importer also requires each source's selection to span at least 25 files.

## Instrumentation and observations

Source text is pinned with normalized LF line endings and no byte-order mark. At test time the runner adds `[SharpProof.Attributes.EnforcePure]` to selected declarations without rewriting bodies, signatures, or dependencies. Each source compiles as its own assembly (`SharpProofOssCorpus.<source-id>`) against the runtime's BCL and SharpProof's attributes only; a source that needs a NuGet package fails to compile and cannot be added. Syntax trees carry source-qualified paths (`<source-id>/<path>`), so diagnostic locations stay distinct across sources.

Portable diagnostics and native semantic outcomes are observed separately. Native verification consumes the compiler-produced artifact and runs the worker. Unsupported targets remain explicit; silence is not proof.

The [ratchet](unknown-reason-ratchet.json) sets floors for supported cases overall and supported OSS methods, a cap on total Unknown, and independent reason-bucket caps; the file holds the current values. Support labels are reviewed evidence, not derived from the expected verdict. The 2026-11 review marked a new method Supported only when its observed Proven verdict was checked against the body (constant or concatenation results, `[Conditional("DEBUG")]` calls removed in release builds, and modular arithmetic); every other new method is IntentionallyUnsupported. When the exact module-initializer search replaced a 4,096-symbol scan, three NodaTime methods were reviewed against their bodies and marked Supported. `JulianYearMonthDayCalculator.IsLeapYear` (`(year & 3) == 0`) and `RegularYearMonthDayCalculator.GetMonthsInYear` (a field read) are Proven. `ValueCursor.Match` is Refuted, because it calls `MoveNext`, which writes the cursor's `Index` and `Current`. When purity claims began admitting type initializers that only construct fresh values (SEMANTICS.md), four more methods were reviewed against their bodies and marked Supported. MoreLINQ `IdFn` (`x => x`), NodaTime `Era.ToString` (an auto-property read) and `DateAdjusters.DayOfMonth` (returns a new lambda) are Proven. MoreLINQ `Aggregate` (OSS0202) is Refuted, because it enumerates a caller's sequence and invokes the caller's delegates, either of which may write state. `MoreEnumerable`'s string-array initializer had masked that verdict; `TypeInitializerEffectTests` checks that an admitted initializer leaves a body's verdict unchanged.

### Reviewed exceptional-resource correction (OSS0015)

`OSS0015.baseline` (`FindGCDEuclidean`) was previously classified Supported/Proven. Its unchanged upstream body calls `Math.Abs(a)` and `Math.Abs(b)` before checking either input. For `a == int.MinValue`, runtime exception-message lookup invokes the ambient culture's virtual `Name` getter, which can mutate observable state or throw another exception. The previous unrestricted purity claim was therefore unsound.

Only this declaration is reclassified IntentionallyUnsupported/Unknown until exceptional resource callbacks have an exact purity model. Its source file hash `fd34466c9843b6b88c3f73cb71a18f6a2e9236393d4ceafaf1f1b3c8afce7f0f`, declaration hash `905e65ea85f97ec8985ab0a655079eb25464267fb4e8fc6e05027eec3ddec554`, signature, and body remain unchanged. `ResourceCallbackCorrectionRetainsPinnedGreatestCommonDivisorSource` executes that exact pinned source with a culture callback; `ExceptionalFrameworkCultureTests` also covers resource callback effects and exception substitution.

The reviewed correction lowered the supported-case and supported-OSS floors by one and raised the total-Unknown and SP0002 ceilings by one. All other classifications, reason buckets, snapshot entries, and support rules remain unchanged. This corrects one invalid historical proof; it is not a general allowance for precision regressions.

### Reviewed classification for struct, nullable and formatted interpolation holes

When an interpolated string's hole of a struct, a type parameter or a nullable, or with an alignment or a format clause, began to lower (SEMANTICS.md, "Concatenation"), `aalhour-c-sharp-algorithms` `CircularBuffer.Add` (OSS0062) stopped abstaining on the exception message that interpolates a value of its type parameter `T` and now lowers completely. It is `[EnforcePure]` and stores into the buffer through `innerInsert`, so its effects do not prove observable purity: it stays Unknown, with SP0002 in place of SP0047 `Advisory:Lowering:UnsupportedOperationKind`. No verdict changed and no support label changed. The SP0002 ceiling rose by one (261 to 262) and the SP0047 ceiling fell by one (137 to 136); the total-Unknown ceiling and the supported floors are unchanged.

### Reviewed classification for the enlarged work budget

A body that ran out of work is now lowered once more with eight times the budget (`docs/analysis-limits.md`, "Fixed construction bounds"). Six corpus methods that abstained with SP0047 `Advisory:Lowering:UnsupportedControlFlow` because their callee expansions used up the budget now lower completely: OSS0011, OSS0058 and OSS0129 in the C# algorithms repository, and OSS0472, OSS0478 and OSS0494 in Humanizer's number-to-words converters. None is proved: each stays Unknown, with SP0002 in place of SP0047. No verdict and no support label changed. The SP0002 ceiling rose by six (263 to 269) and the SP0047 ceiling fell by six (135 to 129); the total-Unknown ceiling and the supported floors are unchanged.

### Reviewed classification for framework values in type initializers

When a type initializer's framework values that only store their arguments were admitted (SEMANTICS.md, "Effects"; a constant `TimeSpan.FromSeconds`, `new AsyncLocal<T>()`, `new ConditionalWeakTable`, `new SemaphoreSlim`, `new UTF8Encoding`, `new Lazy<T>` over a lambda), Humanizer `InflectorExtensions.Pluralize` (OSS0429) stopped abstaining on the initializer of a type it reads: `Vocabularies.Default` returns the `Value` of a `static readonly Lazy<Vocabulary>` that is built from a static method with `LazyThreadSafetyMode.PublicationOnly`. The body now lowers completely, but its effects are not proved: it is `[EnforcePure]` and stays Unknown, with SP0002 in place of SP0047 `Advisory:Lowering:UnsupportedOperationKind`. No verdict changed and no support label changed. The SP0002 ceiling rose by one (262 to 263) and the SP0047 ceiling fell by one (136 to 135); the total-Unknown ceiling and the supported floors are unchanged.

### Reviewed classification for closed type initializers

When type initializers that are closed computations began to be run at analysis time (SEMANTICS.md, "Effects", closed computations), calls into NodaTime's `Duration`, `Instant`, `Offset`, `LocalTime` and the Hebrew calendar types stopped being opaque. Nine NodaTime methods became Proven and were reviewed against their bodies and marked Supported/Proven: `HebrewMonthConverter.CivilToScriptural` (OSS0310), `HebrewScripturalCalculator.IsLeapYear` (OSS0311), `HebrewYearMonthDayCalculator.CalendarToCivilMonth` (OSS0312), `WeekYearRules.ForMinDaysInFirstWeek` (OSS0321), `TimeSpanExtensions.ToDuration` (OSS0338), `Instant.FromTrustedDuration` (OSS0346), `Interval.Contains` (OSS0347), `Offset.Max` (OSS0352) and `PeriodBuilder.Build` (OSS0357). Nine methods that abstained now lower and stop at SP0002 instead: MoreLINQ `Random` (OSS0268), `RandomSubset` (OSS0269) and `Shuffle` (OSS0282), and NodaTime `GetStartOfYearInDays` (OSS0322), `ToLocalTime` (OSS0336), `TimePeriodField.Add` (OSS0341), `LocalInstant.Minus` (OSS0350), `OffsetDateTime.ToInstant` (OSS0354) and `GetPositiveHours` (OSS0379). No verdict became Refuted. The supported floors rose by nine (271 to 280, 45 to 54); the total-Unknown ceiling fell by nine (491 to 482), the SP0002 ceiling rose by seven (235 to 242) and the SP0047 ceiling fell by sixteen (220 to 204).

### Reviewed classification for runtime types

When allocations and boxes began to record their objects' runtime types and type tests began to read them (SEMANTICS.md, "Typed execution model"), NodaTime `Duration64.Equals(object)` (OSS0344, `obj is Duration64 other && Equals(other)` on a readonly struct, with `Equals(Duration64)` being `this == other`) became Proven: its purity holds whatever `obj` is. It was reviewed against the body and marked Supported/Proven. Three methods changed reason and stay Unknown: `aalhour-c-sharp-algorithms` `BellmanFordShortestPaths._bellmanFord` (OSS0003) and NodaTime `CachedDateTimeZone.ForZone` (OSS0400) now lower and stop at SP0002, and `OpenAddressingHashTable._rehash` (OSS0127) now lowers further into its callee and stops at SP0047 `Advisory:Lowering:UnsupportedControlFlow`. The supported floors rose by one (270 to 271, 44 to 45); the total-Unknown ceiling fell by one (492 to 491), the SP0002 ceiling rose by one (234 to 235) and the SP0047 ceiling fell by two (222 to 220).

The allocation's runtime-type fact is emitted only for programs that contain a type test. Emitted for every program, it changed which models the solver returned, so some purity counterexamples that had replayed stopped replaying and others started; omitting an unused fact keeps those programs' queries exactly as before.

### Reviewed classification for nullable values

When nullable value types over scalars began to lower (SEMANTICS.md, "Typed execution model"), two selected methods changed reason and both stay Unknown. MoreLINQ `Repeat(sequence, int count)` (OSS0273) passes `count` to `RepeatImpl(IEnumerable<T>, int?)`; that `int` to `int?` conversion was SP0047 `Advisory:Lowering:UnsupportedType`, and the method now lowers and stops at SP0002 because the iterator callee is not proven pure. Humanizer `DateHumanizeExtensions.Humanize` (OSS0410) assigns `utcDate ??= ...` on a `bool?`, which is now modeled, and stops at SP0047 `Advisory:Lowering:UnsupportedOperationKind` on its `DateTime?` argument, which is not. No verdict changed. The SP0002 ceiling rose by one (233 to 234) and the SP0047 ceiling fell by one (223 to 222); the total-Unknown ceiling is unchanged.

### Reviewed classification for enum values

When enum values began to lower as their underlying integer (SEMANTICS.md, "Typed execution model"), three NodaTime methods left Unknown. `PatternFields.HasAny` (OSS0386, `(fields & target) != 0`) is Proven. `DayOfWeekExtensions.ToIsoDayOfWeek` (OSS0333) and `IsoDayOfWeekExtensions.ToDayOfWeek` (OSS0334) are Refuted: each calls a `BclConversions` method that, for an out-of-range day, throws `new ArgumentOutOfRangeException(nameof(...))`, whose message lookup enters the runtime resource lock, a synchronization effect the worker replays. All three were reviewed against their bodies and marked Supported. The supported floors rose by three (267 to 270, 41 to 44); the total-Unknown ceiling fell by three (495 to 492), the SP0002 ceiling by two (235 to 233) and the SP0047 ceiling by one (224 to 223).

### Reviewed classification for exact dispatch targets

When a dispatched call whose target the program text fixes began to be inlined (SEMANTICS.md, "Calls and loops"), NodaTime `CopticYearMonthDayCalculator.CalculateStartOfYearDays` (OSS0304) became Proven. It calls `IsLeapYear` on `this` in a sealed calculator, which inherits the override `(year & 3) == 3`; the rest is `int` arithmetic on its argument. It was reviewed against the body and marked Supported/Proven. The supported floors rose by one (266 to 267, 40 to 41); the total-Unknown ceiling (496 to 495) and the SP0002 ceiling (236 to 235) fell by one.

### Reviewed classification for recursive purity

When a recursive call into the method being verified began to be assumed pure by the purity check alone, by induction on recursion depth (SEMANTICS.md, "Calls and loops"), `aalhour-c-sharp-algorithms` `GreatestCommonDivisor.Stein` (OSS0180) became Proven. Its body only compares, shifts and subtracts its two `int` arguments and calls itself; it reads and writes no state. It was reviewed against the body and marked Supported/Proven. The supported floors rose by one (265 to 266, 39 to 40); the total-Unknown ceiling (497 to 496) and the SP0002 ceiling (237 to 236) fell by one.

### Reviewed classification for ref and out source callees

When source callees with `ref` and `out` parameters began to be inlined (SEMANTICS.md, "Calls and loops"), six selected methods left SP0047 `Advisory:Lowering:UnsupportedOperationKind`. `aalhour-c-sharp-algorithms` `ChainedHashTable._contractCapacity` (OSS0125) became Refuted: after its `_rehash(ref newHashTableStore, ...)` call it assigns `_hashTableStore`, an instance field of `this`. It was reviewed against the body and marked Supported/Refuted. The other five now stop at SP0047 `Advisory:Lowering:UnsupportedControlFlow`. The supported floors rose by one (264 to 265, 38 to 39); the total-Unknown ceiling (498 to 497) and the SP0047 ceiling (225 to 224) fell by one.

### Reviewed classification for readonly struct values

When source `readonly struct` values were modeled (SEMANTICS.md, "Heap"), ten NodaTime methods that had stopped at SP0047 `Advisory:Lowering:UnsupportedOperationKind` lowered completely. Two became Proven and were reviewed against their bodies: `Instant64.CompareTo` (OSS0345, `=> nanoseconds.CompareTo(other.nanoseconds)`, two `long` field reads and a pure framework comparison) and `OffsetDate.WithOffset` (OSS0353, `=> new OffsetDate(date, offset)`, whose constructor only stores its two arguments). Both are marked Supported/Proven. Of the other eight, six are Unknown with SP0002 (their effects are not proved) and two with SP0047 `Advisory:EntryInitialization:TypeInitializer`. The supported floors rose by two (262 to 264, 36 to 38); the total-Unknown ceiling fell by two (500 to 498), the SP0047 ceiling fell by eight (233 to 225) and the SP0002 ceiling rose by six (231 to 237).

### Reviewed classification for constructor readonly stores

Once a constructor's stores to its own readonly fields and get-only auto-properties were modeled, NodaTime `Period.FromYears` (OSS0356, `=> new Period(years, 0, 0, 0)`) became Proven. Its private constructor only assigns four get-only auto-properties, and `Period`'s static initializer only constructs fresh `Period` values, which purity admits. It was reviewed against the body and marked Supported/Proven. The supported floors rose by one (261 to 262, 35 to 36), and the SP0002 ceiling (232 to 231) and total-Unknown ceiling (501 to 500) fell by one.

### Reviewed bucket move for same-type callees

When a source callee declared in the caller's own type began to be inlined under that type's initializer (SEMANTICS.md, "Calls and loops"), 48 selected methods that had stopped at SP0047 `Advisory:Lowering:UnsupportedOperationKind` lowered completely. None of them became Proven or Refuted: each is still Unknown, now with SP0002 because its effects are not proved (most enumerate a caller's sequence or invoke a caller's delegate). The ratchet therefore moved 48 from the SP0047 ceiling (281 to 233) to the SP0002 ceiling (184 to 232). Total Unknown, the supported floors and every support label are unchanged. [verdicts-by-source.md](verdicts-by-source.md) shows the per-source split.

### Reviewed classification for chained constructors

Once a constructor chained with `: this(...)` was inlined (SEMANTICS.md, "Heap"), NodaTime `OffsetTime.WithOffset` (OSS0355, `=> new OffsetTime(TimeOfDay, offset)`) became Proven. That public constructor chains to `: this(time.NanosecondOfDay, offset.Seconds)`, whose body packs both values into one readonly field. It was reviewed against the body and marked Supported/Proven. The supported floors rose by one (280 to 281, 54 to 55), and the SP0047 ceiling (204 to 203) and total-Unknown ceiling (482 to 481) fell by one.

### Reviewed classification for initialized statics

Once a readonly static, or a static get-only auto-property, took the value its type's closed initialization leaves (SEMANTICS.md, "Type initialization"), NodaTime `LocalDate.AtMidnight` (OSS0348, `=> new LocalDateTime(this, LocalTime.Midnight)`) became Proven. `LocalTime.Midnight` is `{ get; } = new LocalTime(0, 0, 0)`, whose initializer runs to completion at analysis time, so the read is the struct value it made; the method only builds a new value from it. It was reviewed against the body and marked Supported/Proven. The supported floors rose by one (281 to 282, 55 to 56), the total-Unknown ceiling fell by one (481 to 480), and the SP0047 ceiling fell by two (203 to 201) while the SP0002 ceiling rose by one (242 to 243): NodaTime `YearStartCacheEntry.CreateCache` (OSS0323), which fills a new array with the initialized static `Invalid`, now lowers and stays Unknown, because a store into an array that is returned cannot be shown local. Humanizer `MalteseNumberToWordsConvertor.Convert` (OSS0487) still abstains, now on its control flow rather than on an operation.

### Reviewed classification for null patterns on type parameters

Once `x is null` over a type-parameter value became an exact null test, NodaTime `Preconditions.CheckNotNull<T>` lowers, and three methods that call it became Refuted: `StopwatchExtensions.ElapsedDuration` (OSS0335), `TimeProviderExtensions.ToClock` (OSS0337) and `CachedDateTimeZone.ForZone` (OSS0400). Each passes its argument to `CheckNotNull`, which throws `ArgumentNullException` for `null`, and building that exception reads the ambient culture's resources, so none of them is observably pure. They were reviewed against the bodies and marked Supported/Refuted. The supported floors rose by three (282 to 285, 56 to 59), and the SP0002 ceiling (243 to 240) and total-Unknown ceiling (480 to 477) fell by three.

### Reviewed classification for iterator calls

Once a call to a synchronous iterator lowered as a fresh allocation of its enumerator (SEMANTICS.md, "Effects"), 23 selected methods changed verdict.

- **Proven (7, all from the C-Sharp-Algorithms source):** `TrieMapNode.GetByPrefix` (OSS0086), `TrieNode.GetByPrefix` (OSS0087), `DirectedSparseGraph.IncomingEdges` (OSS0131), `UndirectedSparseGraph.IncomingEdges` (OSS0135), `UndirectedWeightedSparseGraph.IncomingEdges` (OSS0137), `TrieMapNode.GetTerminalChildren` (OSS0167) and `TrieNode.GetTerminalChildren` (OSS0168). Each is an iterator itself. Calling one runs none of its body, so the claim, which describes the call, holds. They were SP0047 `UnsupportedStatement`.
- **Refuted (16, all MoreLINQ):** Cartesian (OSS0209), Choose (OSS0210), Exclude (OSS0223), Generate (OSS0240), Insert (OSS0246), Pairwise (OSS0261), Permutations (OSS0265), Pipe (OSS0266), PreScan (OSS0267), Repeat (OSS0273), SkipUntil (OSS0284), Subsets (OSS0289), TagFirstLast (OSS0290), TakeUntil (OSS0292), TraverseBreadthFirst (OSS0299) and Unfold (OSS0300). Each checks its arguments eagerly and then returns an iterator. The iterator call is no longer an unknown call, so what remains is the throw path: `new ArgumentNullException(nameof(x))` and the other parameter-name constructors build their message through a resource lookup that reads the ambient culture. They were SP0002.

All 23 were reviewed against the bodies and marked Supported. The supported floors rose by 23 (285 to 308, 59 to 82). The total-Unknown ceiling fell by 23 (477 to 454), the SP0047 ceiling by 7 (201 to 194) and the SP0002 ceiling by 16 (240 to 224).

### Reviewed classification for interpolated strings

Once an interpolated string over `string`, `char`, `bool`, integer and reference holes lowered (SEMANTICS.md, "Effects"), Humanizer `ArticlePrefixSort.AppendArticlePrefix` (OSS0401) stopped abstaining at its interpolation and now stops at SP0002: its body lowers, but it is not proven observably pure, since an integer hole formats through the current culture. The verdict stays Unknown. The SP0047 ceiling fell by one (194 to 193) and the SP0002 ceiling rose by one (224 to 225); the total-Unknown ceiling is unchanged.

### Reviewed classification for collection initializers

Once a static initializer that only builds framework collections, such as `new Dictionary<uint, BigInteger>()`, counted as making fresh values (SEMANTICS.md, "Type initialization"), `CatalanNumbers.GetNumberByBinomialCoefficients` (OSS0179) began to inline `BinomialCoefficients`, whose type has that cache. It now stops at SP0002 instead of SP0047: `Factorial` stores into the cache to memoize, a real write to shared state, so the verdict stays Unknown. The SP0047 ceiling fell by one (193 to 192) and the SP0002 ceiling rose by one (225 to 226); the total-Unknown ceiling is unchanged.

### Reviewed classification for lambda creation

Once creating a delegate from a lambda lowered without running its body (SEMANTICS.md, "Effects"), eight selected methods stopped abstaining at SP0047.

- **Proven:** NodaTime `CreateYearOfEraHandler` (OSS0383) and `CreatePeriodHandler` (OSS0388). Each only returns a lambda over parameters that are never written, so the call is pure.
- **Refuted:** NodaTime `GetAllZones` (OSS0332). It checks its argument with `Preconditions.CheckNotNull`, which throws for `null` and builds that exception from culture resources, as reviewed for OSS0335.
- **Unknown, now SP0002:** `_tryGetEdge` in the directed and undirected weighted sparse graphs (OSS0049, OSS0053), MoreLINQ `AssertCount` (OSS0205) and `TakeEvery` (OSS0291), and Humanizer `DefaultCollectionFormatter.Humanize<T>` (OSS0430). Each now lowers past its lambda and stops on unknown library calls.

All eight were reviewed against the bodies. The supported floors rose by three, the total-Unknown ceiling fell by three, the SP0047 ceiling fell by eight and the SP0002 ceiling rose by five.

### Reviewed lowering reasons for opaque floating-point conversions

Five C-Sharp-Algorithms methods stay Unknown with SP0047 after their integer-to-floating conversions lower. `SieveOfAtkin` (OSS0016) and `PrimesList.IsPrime` (OSS0124) stop at the conversion of `Math.Sqrt` back to `int`. The Sieve of Eratosthenes (OSS0017) and both comb-sort methods (OSS0107 and OSS0185) reach unsupported floating comparisons. Their verdicts, support classifications, and diagnostic ID counts are unchanged.

### Reviewed diagnostic for source base constructors

NodaTime's `DateTimeZone.ForOffset` (OSS0326) can reach the source base constructors in `new FixedDateTimeZone(offset)`. Its SP0047 lowering reason moves from `UnsupportedOperationKind` to `UnsupportedControlFlow`. The method still produces an Unknown verdict and the diagnostic ID counts are unchanged.

### Reviewed reasons for source calls that run out of work

Once a source callee whose expansion runs out of the lowering work budget became an unknown call instead of leaving its caller `Unknown` (SEMANTICS.md, "Calls and loops"), two C-Sharp-Algorithms methods began to lower. `BTree.Insert` (OSS0074) and `DijkstraShortestPaths._initialize` (OSS0098) now stop at SP0002 instead of SP0047. Both store into their own object's fields, and the unknown call may do anything, so their purity verdicts stay Unknown. The SP0047 ceiling fell by two (162 to 160) and the SP0002 ceiling rose by two (238 to 240); the total-Unknown ceiling is unchanged.

Once a type initializer could store into its own mutable statics (SEMANTICS.md, "Effects"), NodaTime's `BclDateTimeZoneSource.GetIds` (OSS0399) began to lower: `TimeZoneInfoInterceptor` keeps its shim in a mutable static. The method reads the system time-zone list through that shim, so its purity verdict stays Unknown and it stops at SP0002 instead of SP0047. The SP0047 ceiling fell by one (160 to 159) and the SP0002 ceiling rose by one (240 to 241); the total-Unknown ceiling is unchanged.

Once a generic source callee could be specialized to a `string`, `object`, array or struct type argument (SEMANTICS.md, "Calls and loops"), NodaTime's `Preconditions.CheckArgument<string, string>` began to inline. `SingleEraCalculator.ValidateEra` (OSS0319) moved from Unknown to Refuted: on its failing path it formats its message with `string.Format(CultureInfo.CurrentCulture, ...)`, which reads the ambient culture. Four more methods began to lower and stop at SP0002 instead of SP0047, with purity still Unknown: C-Sharp-Algorithms' `_doesVertexExist` (OSS0134) and NodaTime's `GJEraCalculator.ValidateEra` (OSS0307), `DateInterval.GetHashCode` (OSS0325) and `FixedFormatInfoPatternParser.ParsePattern` (OSS0364). The SP0047 ceiling fell from 159 to 154, the SP0002 ceiling rose from 241 to 245, the total-Unknown ceiling fell from 436 to 435, and the supported-method floor rose from 100 to 101.

Once `typeof(X)` lowered as an effect-free value of unknown identity (SEMANTICS.md), four methods began to lower and stop at SP0002 instead of SP0047, with purity still Unknown: C-Sharp-Algorithms' `MinPriorityQueue._validPriorityType` (OSS0060) and `OpenAddressingHashTable._rehash` (OSS0127), NodaTime's `TypeConverterBase.CanConvertFrom` (OSS0391) and Humanizer's `RomanianCardinalNumberConverter.Convert` (OSS0491). Humanizer's `EnumDehumanizeExtensions.DehumanizeTo` (OSS0421) stays at SP0047, now for an unsupported type rather than an unsupported operation. The SP0047 ceiling fell from 154 to 150 and the SP0002 ceiling rose from 245 to 249.

Once a static field of a type whose initializer is admitted was read as in a type with no initializer (SEMANTICS.md), nine methods began to lower and stop at SP0002 instead of SP0047, with purity still Unknown: C-Sharp-Algorithms' `PrimesList.GetNextPrime` (OSS0200) and eight Humanizer number-to-words converters (OSS0457, OSS0458, OSS0463, OSS0464, OSS0469, OSS0495, OSS0496, OSS0497). C-Sharp-Algorithms' `BinomialCoefficients.Factorial` (OSS0100) and Humanizer's `MalteseFormatter.GetResourceKey` (OSS0448) stay at SP0047 with a new first blocker. The SP0047 ceiling fell from 150 to 141 and the SP0002 ceiling rose from 249 to 258.

Four more methods get further before they abstain, so their SP0047 lowering reason moves from `UnsupportedControlFlow` to `UnsupportedOperationKind`: `BinomialMinHeap._mergeForestOnly` (OSS0142), `TernarySearchTree.Insert` (OSS0162), NodaTime's `DateTimeZone.ForOffset` (OSS0326) and Humanizer's `MalteseNumberToWordsConvertor.Convert` (OSS0487). Their verdicts and diagnostic ID counts are unchanged.

Once a source constructor the lowerer cannot expand, such as a class's primary constructor or one of a class whose instance initializers cannot be run apart from its body, ran as an unknown call (SEMANTICS.md, "Calls and loops"), four MoreLINQ methods changed. `Delegate.Disposable` (OSS0217), `PendNode.WithSource` (OSS0264) and `Return` (OSS0274) construct primary-constructor classes; they now lower and stop at SP0002 instead of SP0047, with purity still Unknown. `Minima` (OSS0254) moved from Unknown to Refuted: it forwards to the overload that throws `new ArgumentNullException(nameof(source))` for a `null` source, which builds its message from culture resources, as reviewed for OSS0335. The supported floors rose by one (327 to 328, 101 to 102), the total-Unknown ceiling fell by one (435 to 434), the SP0047 ceiling fell by three (141 to 138) and the SP0002 ceiling rose by two (258 to 260).

Once more type initializers were admitted (SEMANTICS.md: `string.Empty`, `typeof`, framework values and floating-point closed computations), Humanizer's `ItalianNumberToWordsConverter.Convert` (OSS0483) lowered and became Refuted: for an input outside the `int` range it throws `new NotImplementedException()`, whose message lookup enters a runtime lock that replays, as SEMANTICS.md describes for message-less framework exceptions. It was reviewed against the body and marked Supported/Refuted; it has since been reclassified as Unknown, as described below. Humanizer's `ByteSizeExtensions.Bits` (OSS0404), whose `ByteSize` bounds are now a finished floating-point closed computation, moved from SP0047 to SP0002 with purity still Unknown, and `ItalianOrdinalNumberCruncher.Convert` (OSS0482) stays at SP0047 on an unsupported mutation instead of an unsupported operation. The supported floors rose by one (328 to 329, 102 to 103), the total-Unknown ceiling fell from 434 to 433, the SP0047 ceiling fell from 138 to 136 and the SP0002 ceiling rose from 260 to 261.

Once string content and length became state that an opaque writing call can change (SEMANTICS.md; `StringStateAcrossUnknownCallTests`), `ItalianNumberToWordsConverter.Convert` (OSS0483) moved from Refuted to Unknown at SP0002. Its out-of-range throw path is unchanged and still reaches the replaying resource lock. But `ItalianCardinalNumberCruncher.Convert` builds `words` by concatenation in a loop that invokes a converter delegate, and the delegate may change `words`, so the lengths the concatenation reads after that call are fresh. The solver's purity witness then follows a path through the delegate rather than the throw, replay rejects it, and the case ends at `CounterexampleNotReplayable`. Keeping the Refuted would need witness search that retries per effect site, so the case was reclassified as IntentionallyUnsupported/Unknown. The supported floors fell by one (329 to 328, 103 to 102), the total-Unknown ceiling rose from 433 to 434 and the SP0002 ceiling rose from 261 to 262. This branch's changes then move one `aalhour-c-sharp-algorithms` method from SP0002 to SP0047 `Advisory:Lowering:UnsupportedOperationKind` relative to master, so the SP0002 ceiling is 261 here.

OSS0483 has since been reclassified as IntentionallyUnsupported with an Unknown expectation. Its Refuted result needs a string observation after its first write that may change memory. The passive proof builder no longer encodes such observations: it declines them until they carry heap state (`docs/design/string-observation-effects.md`). It stays at SP0002 with purity Unknown. In the same change, `UndirectedWeightedSparseGraph._tryGetEdge` (OSS0053) moved from SP0002 to SP0047 `UnsupportedOperationKind`, with its verdict still Unknown. It reads its captured `destination` after its first predicate has been passed out, and the captured-storage rule in `docs/design/anonymous-function-delegates.md` refuses reference captures read after exposure. The supported floors fell by one (329 to 328, 103 to 102). The total-Unknown ceiling rose from 433 to 434 and the SP0047 ceiling from 136 to 137. SP0002 stays at 261.

### Reviewed classification for generic delegate parameters

Once a delegate argument could be passed to a generic source callee whose parameter is declared with the callee's own type parameters (`Func<T, bool>` receiving `Func<int, bool>`), many MoreLINQ overloads that forward to such a callee, or pass it a lambda, began to lower. 24 selected methods changed.

- **Refuted (15):** MoreLINQ Assert (OSS0204), the equal-length zip (OSS0220), ExceptBy (OSS0222), Batch (OSS0227), FullJoin (OSS0239), LeftJoin (OSS0250), OrderBy (OSS0257), PartialSort (OSS0262), RightJoin (OSS0275), Scan (OSS0277), ScanBy (OSS0278), ScanRight (OSS0279), ToDelimitedString (OSS0295) and Trace (OSS0298), and NodaTime `CompositePatternBuilder.Add` (OSS0361). Each throws `ArgumentNullException` for a `null` argument, directly or in the overload it forwards to, and builds that exception from culture resources. MoreLINQ `Choose` (OSS0210) and `Pipe` (OSS0266) were already Refuted the same way.
- **Unknown, now SP0002 (9):** OSS0224, OSS0232, OSS0233, OSS0242, OSS0245, OSS0254, OSS0271, OSS0280 and OSS0296. Each now lowers and stops on delegate invocations or other unknown calls.

All 24 were reviewed against the bodies and marked accordingly. The supported floors rose by 15, the total-Unknown ceiling fell by 15, the SP0047 ceiling fell by 22 and the SP0002 ceiling rose by 7.

### Reviewed classification for framework struct construction

Once a `new` of a framework struct ran as an unknown call that builds an unknown value (SEMANTICS.md, unknown calls), five selected methods that build a `DateTime`, a `DateOnly` or a `TimeSpan` began to lower: NodaTime `LocalDateTime.ToDateTimeUnspecified` (OSS0349) and Humanizer `DateTimeHumanizeAlgorithms.PrecisionHumanize` (OSS0411), `In.TheYear` (OSS0423), `InDate.TheYear` (OSS0424) and `PrepositionsExtensions.At` (OSS0425). Each was reviewed against its body: a `return new DateTime(...)` or `new DateOnly(...)` over its parameters, or in `PrecisionHumanize` a `new TimeSpan(...)` that feeds a call into another overload. Each is marked `[EnforcePure]` and now stops at SP0002, because the constructor is an unknown call that may throw and change memory, so the method's purity is not proven. None changed its verdict: all five stay Unknown. One bucket gains what the other loses, so the total-Unknown ceiling is unchanged, the SP0047 ceiling fell by 5 and the SP0002 ceiling rose by 5.

### Reviewed classification for source struct construction

Once a `new` of a source struct that the lowerer does not model ran its declared constructor as an unknown call that builds an unknown value (SEMANTICS.md, unknown calls), one selected method began to lower: MoreLINQ `ListLike.AsListLike` (OSS0251), `list => new((IList<T>)list)`, a target-typed `new` of the generic struct `ListLike<T>` over its `IList<T>` constructor. It was reviewed against its body. It is checked for effects, and the constructor is an unknown call that may throw and change memory, so the effect-free claim is not proven and the method stops at SP0002. Its verdict did not change: it stays Unknown. One bucket gains what the other loses, so the total-Unknown ceiling is unchanged, the SP0047 ceiling fell by 1 and the SP0002 ceiling rose by 1.

Once a compound assignment with a branching value lowered for a local or a parameter (SEMANTICS.md, "Typed execution model"), C-Sharp-Algorithms' `BinomialMinHeap._mergeForestOnly` (OSS0142) began to lower. It builds `whichCase` with `whichCase += (treeRoot2 == null ? 0 : 2)` and stops at SP0002 instead of SP0047: it resizes and stores into its own `_forest` and calls `_combineTrees`, so its effects do not prove observable purity, and its verdict stays Unknown. The SP0047 ceiling fell by one (121 to 120) and the SP0002 ceiling rose by one (277 to 278); the total-Unknown ceiling is unchanged.

### Reviewed classification for a conversion declared in another assembly

Once a non-lifted user-defined conversion declared in another assembly ran as an unknown call after its operand (SEMANTICS.md, unknown calls), one selected method began to lower: C-Sharp-Algorithms' `BinomialCoefficients.Factorial` (OSS0100), which converts to `BigInteger` through its implicit conversion. It was reviewed against its body. It memoizes into its static cache, a real write to shared state, and the conversion is an unknown call that may throw or allocate, so its effects do not prove observable purity and the method stops at SP0002 instead of SP0047. Its verdict stays Unknown. The SP0047 ceiling fell by one (120 to 119) and the SP0002 ceiling rose by one (278 to 279); the total-Unknown ceiling is unchanged.

### Reviewed classification for floating-point operators

Once a built-in `float` or `double` operator ran as an unconstrained value after its operands (SEMANTICS.md, floating point), two selected methods began to lower. C-Sharp-Algorithms' `SieveOfEratosthenes.GeneratePrimesUpTo` (OSS0017) compares an integer with `Math.Sqrt(x)`; it builds and changes a `HashSet<int>` through unknown calls and returns a new list. `SkipList._getNextLevel` (OSS0067) compares `_randomizer.NextDouble()` with a probability; that unknown call changes the generator's state. Both were reviewed against their bodies: neither has proven observable purity, so both stop at SP0002 instead of SP0047 and stay Unknown. The SP0047 ceiling fell by two (119 to 117) and the SP0002 ceiling rose by two (279 to 281); the total-Unknown ceiling is unchanged. Four other methods still abstain, now at a floating-point conversion (`ConversionMayChangeValue`) instead of an operator.

### Reviewed classification for string operands and `+=`

Once a string `+` with an operand that is not a string, and `+=` on a `string` local or parameter, lowered as concatenations (SEMANTICS.md, "Typed execution model"), two selected methods began to lower and now stop at SP0002 instead of SP0047: C-Sharp-Algorithms' `BreadthFirstShortestPaths._breadthFirstSearch` (OSS0174) and Humanizer's `Vocabulary.AddIrregular` (OSS0428). Both write state their `[EnforcePure]` claim forbids or cannot prove, so both verdicts stay Unknown. `_checkOptimalityConditions` (OSS0171) and Humanizer's Italian `Convert` (OSS0482) still abstain, at a later construct.

Once an interpolated string converted to `FormattableString` or `IFormattable` lowered as an unknown call over its holes, three NodaTime methods began to lower and now stop at SP0002 instead of SP0047: `CalendarSystem.GetIslamicId` (OSS0302), `SimpleWeekYearRule.GetLocalDate` (OSS0318) and `TextCursor.ToString` (OSS0390). Their verdicts stay Unknown.

### Reviewed classification for conversions that may change the value

Once a numeric conversion from `float`, `double` or `decimal`, or from an enum to one of them, ran as an unconstrained value of the target type (SEMANTICS.md, floating point), four selected methods began to lower. C-Sharp-Algorithms' `CombSorter.CombSortAscending` (OSS0107) and `CombSortDescending` (OSS0185) sort their list in place, a real write. `PrimesList.IsPrime` (OSS0124) converts `Math.Sqrt(candidate)`, an unknown call whose effects the model does not know. Humanizer's `FarsiNumberToWordsConverter.Convert` (OSS0468) builds its result through unknown calls. All four were reviewed against their bodies: none has proven observable purity, so each stops at SP0002 instead of SP0047 and stays Unknown. The SP0047 ceiling fell by four (112 to 108) and the SP0002 ceiling rose by four (286 to 290); the total-Unknown ceiling is unchanged.

The contract on `PrimesList.IsPrime` (below) is now Proven. An even candidate returns `candidate == 2` before the loop and an odd candidate is not 2, so the claim does not depend on the converted bound; it was Unknown because the conversion did not lower.

### Reviewed classification for conversions to a type parameter

Once a built-in conversion from a reference to a type parameter lowered as a possible unbox (SEMANTICS.md, "Typed execution model"), one selected method began to lower: Humanizer's `EnumDehumanizeExtensions.DehumanizeTo` (OSS0421), which unboxes the object its helper returns to its `struct` type argument. The helper humanizes each value of the enum through a lambda, and its effects do not prove observable purity, so it stops at SP0002 instead of SP0047 and stays Unknown. The SP0047 ceiling fell by one (108 to 107) and the SP0002 ceiling rose by one (290 to 291); the total-Unknown ceiling is unchanged.

Once `lock` on a `System.Threading.Lock` lowered in nullable code (SEMANTICS.md), MoreLINQ `MemoizedEnumerable.Dispose` (OSS0229) stopped abstaining with SP0047 `Advisory:Lowering:InvalidOperation`. It stays Unknown, now with SP0002: it writes its own fields and disposes its enumerator, so it is not observably pure. The SP0047 ceiling fell by one and the SP0002 ceiling rose by one.

Once a captured reference read after its delegate exists was forgotten after what may write (SEMANTICS.md), C-Sharp-Algorithms' `SieveOfAtkin.GeneratePrimesUpTo` (OSS0016) and `UndirectedWeightedSparseGraph._tryGetEdge` (OSS0053) began to lower. Neither has proven observable purity, so both stop at SP0002 instead of SP0047 and stay Unknown. The SP0047 ceiling fell by two (105 to 103) and the SP0002 ceiling rose by two (293 to 295).

Once generic, external-instance, static-local-function, unmodeled-initializer, and static abstract/virtual interface method groups lowered, eight MoreLINQ methods changed. `Batch` (OSS0208), `FullGroupJoin` (OSS0238), `Lag` (OSS0248), `Lead` (OSS0249), and `Rank` (OSS0270) now lower and stop at SP0002 instead of SP0047, with purity still Unknown. `TrySingle` (OSS0230) and `Partition` (OSS0263) move past `MethodReference` to `Advisory:Lowering:UnsupportedType`. `GroupAdjacent` (OSS0242) moves from Unknown to Refuted: forwarding with `IdFn` now lowers into the overload that throws `new ArgumentNullException(nameof(source))` for a `null` source, which replays through culture resource lookup as reviewed for OSS0254. The supported floors rose by one (328 to 329, 102 to 103), the total-Unknown ceiling fell by one (434 to 433), the SP0047 ceiling fell by five (103 to 98), and the SP0002 ceiling rose by four (295 to 299).

Once `System.String` casts/patterns, call-argument reference array initializers, interpolated string formatting/handlers, and compositional switch patterns lowered, two selected methods began to lower and now stop at SP0002 instead of SP0047: MoreLINQ `Slice` (OSS0285) and Humanizer `MalteseNumberToWordsConvertor.Convert` (OSS0487). Neither has proven observable purity, so both verdicts stay Unknown. The SP0047 ceiling fell by two (91 to 89) and the SP0002 ceiling rose by two (306 to 308); the total-Unknown ceiling is unchanged.

Once instance property accessors on `beforefieldinit` types and auto-properties on types with an explicit static constructor lowered, C-Sharp-Algorithms' `OpenScatterHashTable._findSlot` (OSS0128) began to lower. It has no proven observable purity, so it stops at SP0002 instead of SP0047 and stays Unknown. The SP0047 ceiling fell by one (89 to 88) and the SP0002 ceiling rose by one (308 to 309); the total-Unknown ceiling is unchanged.

Once `StringBuilder` interpolation handlers, implicit index/range reads, unmodeled `struct` unboxing, and implicit array-to-span conversions lowered, Humanizer's `MalteseFormatter.GetResourceKey` (OSS0448) began to lower. It has no proven observable purity, so it stops at SP0002 instead of SP0047 and stays Unknown. The SP0047 ceiling fell by one (88 to 87) and the SP0002 ceiling rose by one (309 to 310); the total-Unknown ceiling is unchanged.

Once C# LINQ query expressions (`ITranslatedQueryOperation`) and their query-synthesized anonymous functions lowered, one selected method began to lower and now stops at SP0002 instead of SP0047: MoreLINQ `Evaluate` (OSS0221). Its translated `Enumerable.Select` call does not prove observable purity, so its verdict stays Unknown. The SP0047 ceiling fell by one (87 to 86) and the SP0002 ceiling rose by one (310 to 311); the total-Unknown ceiling is unchanged.

Once a source class constructor whose instance field initializers cannot be lowered in place fell back to an unknown call, Humanizer's `RomanianOrdinalNumberConverter.Convert` (OSS0492) and `RomanianNumberToWordsConverter.Convert` (OSS0493) began to lower instead of abstaining at SP0047 `Advisory:Lowering:UnsupportedControlFlow`. Both construct converter helpers whose effects do not prove observable purity, so both stop at SP0002 and stay Unknown. The SP0047 ceiling fell by two (86 to 84) and the SP0002 ceiling rose by two (311 to 313); the total-Unknown ceiling is unchanged.

Once `new string(...)` overloads, implicit default structs, `ref struct` span constructors, and source/framework constructor fallbacks lowered, C-Sharp-Algorithms' `LSDRadixSorter.LSDRadixSort` (OSS0028) and `Helpers.PadCenter` (OSS0039) began to lower instead of abstaining at SP0047 `Advisory:Lowering:UnsupportedOperationKind`. Neither has proven observable purity, so both stop at SP0002 and stay Unknown. The SP0047 ceiling fell by two (84 to 82) and the SP0002 ceiling rose by two (313 to 315); the total-Unknown ceiling is unchanged.

Once identity and tuple-element-rename conversions on opaque structs lowered without losing their operand value, MoreLINQ's `TrySingle` (OSS0230) and `Partition` (OSS0263) began to lower instead of abstaining at SP0047 `Advisory:Lowering:UnsupportedType`. Both forward with `ValueTuple.Create` and return the resulting `ValueTuple` under named tuple elements; the overloads they forward to do not prove observable purity, so both stop at SP0002 and stay Unknown. The SP0047 ceiling fell by two (82 to 80, bringing `UnsupportedType` to zero) and the SP0002 ceiling rose by two (315 to 317); the total-Unknown ceiling is unchanged.

Once an array collection expression with struct, nullable or type-parameter elements lowered as unknown values (SEMANTICS.md, "Heap"), MoreLINQ `Acquire` (OSS0201, `return [.. disposables];`) left SP0047 `Advisory:Lowering:UnsupportedOperationKind` and is Refuted with SP0002: it enumerates the caller's sequence and disposes what it acquired when that throws. It was reviewed against the body and marked Supported. The supported floors rose by one, and the total-Unknown and SP0047 ceilings fell by one.

The edit-distance matrix allocation in `GetMinDistance` (OSS0035) now lowers. The method remains Unknown because the analysis cannot prove observable purity of its matrix updates. The diagnostic moved from SP0047 `Advisory:Lowering:UnsupportedOperationKind` to SP0002. The SP0047 ceiling fell by one and the SP0002 ceiling rose by one. The total-Unknown ceiling and both support floors are unchanged.

## Contracts on real code

The corpus above checks one purity claim per method. [oss-contracts.json](oss-contracts.json) adds hand-written postconditions and preconditions for 15 of those methods, so contracts are also tested on real code. Each entry is a `[ContractFor]` companion class, compiled beside the unchanged pinned source with no effect attribute (`OpenSourceCorpusRunner.PrepareContracts`). A type has at most one companion, so a second method of the same type names the first entry in `sharedWith`. Each expected verdict was checked against the method's body, and its `review` says why it holds or why it is not decided. Two contracts are deliberately false.

`SharpProof.Gates contract-oracle` runs them, and `OssContractGateTests` fails when any verdict changes. Today three are Proven: C-Sharp-Algorithms `PrimesList.IsPrime` (OSS0124), NodaTime `JulianYearMonthDayCalculator.IsLeapYear` (OSS0315), a sealed override, and Humanizer `RussianGrammaticalNumberDetector.Detect` (OSS0453), whose result is an enum. One is Refuted: the deliberately false NodaTime `HebrewMonthConverter.CivilToScriptural` contract (OSS0310), whose witness runs through `HebrewScripturalCalculator`, a type whose initializer is a closed computation, and so replays. The others are Unknown for reasons each review names:

- Humanizer's formatter methods are overrides in unsealed classes. A postcondition there is a contract for every override, so it is not verified, and the two false contracts among them are not refuted either.
- NodaTime's checked 32-bit multiply with a remainder (OSS0311) exhausts the query budget.
- A witness through a loop and `Math.Sqrt` (OSS0124) cannot be replayed.
- A base-class property read (OSS0393), `Math.Abs` with a loop (OSS0015) and recursion (OSS0180) are not modeled for postconditions.

A change that turns one of them into Proven or Refuted updates its entry and this list.

## Reproduce, update, or add a source

Use a persistent canonical container workspace so edits survive (`docker compose run --rm tooling dev`, or the Dev Container). Inside its shell, clone the upstream repository, check out the commit pinned in `sources.json`, and import it:

```text
git clone https://github.com/morelinq/MoreLINQ /tmp/upstream/morelinq
git -C /tmp/upstream/morelinq checkout d217ab1e8eac68247650c27e977b767dd66bcab0
pwsh -NoLogo -NoProfile -File tests/SharpProof.Gates/Corpus/Import-OssCorpus.ps1 -UpstreamRoot /tmp/upstream/morelinq
```

The importer finds the source by the checkout's `origin`, requires a clean checkout whose HEAD is the pinned commit, checks that the commit exists on the approved repository, and re-reads the license and notices against their reviewed hashes. It reads only committed blobs. It then merges that one source into the manifest: other sources are untouched, methods still present keep their IDs, support labels, and order, and the snapshot is regenerated. Re-importing at the same pins is byte-identical.

To add a source:

1. Check the license is MIT or Apache-2.0 for every file under the roots, including vendored components, and that the code builds without NuGet packages (polyfill and analyzer packages are fine when the BCL already provides the types).
2. Append an entry to `sources.json`: a lowercase `id`, the repository URL, the full commit, the SPDX license, `license`/`notices` with the SHA-256 of each file's LF-normalized text (ending in one newline), `roots`, `excludes` (a file path, or a directory ending in `/`), `methodQuota`, and the upstream build's compile settings. Keep the quota total at 500 or less.
3. Run the import with `-Draft`. New methods are appended from the next free `OSSnnnn` ID with `"support": "Unspecified"` and their observed verdicts, and the catalog rejects the manifest until each is labeled.
4. Review every new method: mark it `Supported` only after checking its Proven or Refuted verdict against the body, and `IntentionallyUnsupported` otherwise. Then import again without `-Draft` and confirm nothing else changes.
5. Update the ratchet with the measured gate numbers, the table above, the [gate guide](../README.md), and `THIRD-PARTY-NOTICES.txt`.

Changing a pinned commit is a reviewed change too: methods that disappear are dropped (later IDs shift down), and replacements are appended. For observation-only updates, run `sp corpus-update -Configuration Release` without the importer; it does not replace the source lock. See the [gate guide](../README.md) for classifications and invariance checks.

## Census-only sources

Entries marked `censusOnly` have a zero `methodQuota`. The nightly census reads committed C# files at the configured revisions and verifies the pinned license and notice text. Its artifacts contain aggregate reports. The upstream source files stay out of the checked-in corpus and the reports.

| Census source ID | Reviewed license |
| --- | --- |
| `markdig` | BSD-2-Clause, with MIT .NET polyfills |
| `yamldotnet` | MIT, including the separate `libyaml` notice |
| `dapper` | Apache-2.0 for the C# library |
| `csvhelper` | Apache-2.0 option of the upstream dual license |
| `serilog` | Apache-2.0 |
| `polly` | BSD-3-Clause |
| `stateless` | Apache-2.0 |
| `diffplex` | Apache-2.0 |
| `sprache` | MIT |
| `scriban` | BSD-2-Clause |
| `newtonsoft` | MIT, including .NET polyfills |
| `guardclauses` | MIT, including the JetBrains annotations |

Review any new pin against the selected roots and refresh its license and notice hashes in [sources.json](sources.json). The BCL compilation settings in the lock apply to census compilation. The census does not run upstream build scripts or generators.
