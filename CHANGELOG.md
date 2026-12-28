# Changelog

The first public version will be `1.0.0-preview.2`. No earlier version was
published, so the section below describes that release as a whole instead of
listing changes against an earlier one. Development history is in the Git log.

## Unreleased

- An empty `[]` of a class declared in the source, or of a framework class
  whose constructor has only optional or `params` parameters (such as
  `JsonArray`), now lowers as an unknown constructor call. A source
  constructor with preconditions is still refused.

### Soundness

- Fixed a wrong proof: in a body with calls, what an exception filter observed
  was kept into the handler, although `finally` blocks of the frames being left
  run in between. The heap and variables a call may have written are now
  forgotten after the filter search.
- Fixed wrong effect proofs: reading a field-like instance event or a captured
  primary constructor parameter now counts as a state read, so
  `EffectContract(None, Complete = true)` is no longer proven for it.

### Strings

- Fixed a wrong proof: two evaluations of the same concatenation were treated
  as one object. A claim that compares their identity is no longer proven.
- A counterexample that needs the identity of a string computed at run time is
  `Unknown` instead of failing the whole run.
- `+` with one operand that is not a `string`, `+=` on a `string` local,
  parameter, field, property, indexer or array element, and an interpolation
  converted to `FormattableString` or `IFormattable` now lower. Formatted text
  is unknown.
- An interpolation whose later hole has a `?:`, `??`, `?.` or `switch` now
  lowers: earlier holes are formatted before that hole runs, as the handler
  does.
- In the body being verified, `s[^n]` and ranges written in the brackets, such
  as `s[1..^1]`, lower with their exceptions. The string a range gives is
  non-null and otherwise unknown.

### Collections, arrays and tuples

- A `ref` or `ref readonly` local bound once to an element of a
  one-dimensional array of booleans, integers or enums lowers when it is only
  read or assigned through.
- In the body being verified, array collection expressions with struct,
  nullable or type-parameter elements, such as `T[] a = [x]`, and array
  initializers with struct or type-parameter elements, such as
  `new[] { g, h }`, lower with unknown contents.
- Array initializers and collection expressions of reference elements, empty
  collection expressions, and other collection expressions lower in the body
  being verified. Their contents are largely unknown.
- A `stackalloc` held as a `Span<T>` or `ReadOnlySpan<T>` lowers in the body
  being verified. Its contents are unknown.
- A `foreach` over a one-dimensional array of strings, classes or interfaces
  lowers, with an unknown element.
- Anonymous object creation, framework tuple literals, and the deconstruction
  of tuples of two through seven elements into locals and discards lower.
  Nothing is proven about what they hold.

### Operators, assignments and patterns

- Built-in `float` and `double` arithmetic and comparisons, span element reads
  and writes, and non-lifted user-defined conversions declared in another
  assembly now lower as unknown values.
- Compound assignment and increment of integer and boolean properties with
  accessors, `??=` on properties and fields, assignments whose value branches,
  and stores to compiler-implemented `init` accessors now lower.
- `is` patterns that join type and null tests with `and`, `or` and `not`,
  property patterns over a reference, and patterns over nullable structs the
  verifier does not model now lower.

### Events, delegates, members and async

- Reading a field-like event, `+=` and `-=` on an event, and static method
  groups of the compilation now lower. Invoking them is an unknown call.
- A member can read its primary constructor's parameter, including in a struct,
  as an unknown value. Instance members of C# extension blocks are verified with
  the receiver as an input.
- Creating an async iterator lowers as one allocation. Async methods that return
  the `System.Threading.Tasks.Extensions` package's `ValueTask` now lower.

### Unknown calls on retry

- More calls that do not lower precisely run as unknown calls after their
  preconditions are checked: calls with `ref`, `out` or `in` arguments, expanded
  `params` arrays, native imports, `Interlocked` and `Volatile` calls, framework
  struct constructors, and constructors of source structs the verifier does not
  model. [Semantics](SEMANTICS.md#calls-and-loops) lists the conditions.
- `Interlocked` and `Volatile` calls may now take a mutable static field by
  reference, under the rules for a plain store into it.
- Parameter attributes and exported preconditions are now checked on
  non-lifted binary operators declared in referenced assemblies.

### Structs

- A `ref readonly` return of a struct's own static field now has an effect
  summary, as does one of a field of a generic class or struct.
- SharpProof can analyze a plain assignment to a nullable or unmodeled
  struct field of a class, including an auto-property with a compiler-generated
  setter. The verifier checks for exceptions and records the write. Each
  later read of the field remains unknown.

- A body that reads a field or auto-property of a struct the verifier does not
  model, such as one holding a `double`, a record struct, a generic struct or a
  tuple, now lowers, with the value read treated as unknown. It was refused.
  Nothing about such a value is proven, and writes into such a struct stay
  unmodeled. On the 100-repository audit this makes 4,491 more methods and
  6,649 more other bodies exact and none fewer.

### Source calls

- The verifier now expands a static method of a type that declares only static
  field initializers when the method reaches no static state of that type. Its
  preconditions and postconditions are checked. Effect claims stay `Unknown`.
- A body that did not lower with its source callees expanded, most often
  because the expansions used up the lowering work budget, is now lowered once
  more with them run as unknown calls, after their preconditions are checked.
  Nothing such a call may change is assumed. On the 100-repository audit this
  makes 1,114 more methods and 53 more other bodies exact and none fewer. The
  analyzer is unchanged.

### Properties

- Fixed wrong verdicts for a C# 14 `field` getter with a body. A read of
  `int P { get => field + 1; set; }` was modeled as a read of the field, so a
  false claim about `P` could be proved, and effects in the getter, such as a
  write or a throw, were missed. The getter now runs as written, or, where its
  body cannot be expanded, as an unknown call whose preconditions are checked.
  On the 100-repository audit no method or other body stops being exact.
- A plain assignment to an auto-property of a type parameter or a modeled
  struct now lowers. A modeled struct is stored with its value. A type
  parameter store records the write and forgets every field.

### By-reference parameters

- A method with an `in` parameter of a struct or type parameter now lowers, as
  one with an `in` scalar or reference parameter already did. It was refused at
  contract binding.

### String concatenation

- A concatenation of five or more operands now lowers as an unknown string. It
  was refused outright. On the 100-repository audit this makes 2,189 more
  methods exact and none fewer.
- Fixed a wrong proof: an interpolation of more than four parts, such as
  `$"{a}{""}{""}{""}{""}"`, was proved to be the same object as `a`. The
  compiler builds it with a handler, which makes a new string.
- Fixed wrong `ZeroAllocations` proofs. Where a later operand had control flow,
  such as `?:`, part of a chain inside an interpolation hole, or wrapped in `!`
  or `unchecked`, was counted apart from the concatenation the compiler folds it
  into, which allocates.

### Unknown calls

- A call into another type whose initializer does real work now lowers as an
  unknown call when that type declares a static constructor. It was refused
  outright. On the 100-repository audit this makes 1,805 more methods exact and
  none fewer.
- A call with an expanded `params` array, which every `ILogger.Log...` call is,
  now lowers as an unknown call. It was refused outright. On the 100-repository
  audit this makes 7,021 more methods exact and none fewer.

### Async methods

- Bodies with `await using` or `await foreach` are now lowered, with disposal
  and each move as an awaited call. They were refused outright. On the
  100-repository audit this makes 461 more methods exact and none fewer.

### Work budget

- A body that still runs out of work after the callee-extension retries is
  lowered once more with eight times the budget, and the larger lowering
  replaces the first only when it is exact, so no body that lowered exactly
  before can lose that. On eight repositories that hold most of the exhausted
  bodies it makes 2,922 more methods exact (of 8,022 that ran out of work) and
  none fewer, and no method takes more than 3 seconds.
- A retry that would repeat an earlier lowering, or stop where an earlier one
  did, is no longer run, so a body that runs out of work takes less time to
  analyze. What lowers is unchanged.

### Type initializers

- Fresh values also include `Version` over a text of two to four numbers, a
  `DateTime` with a millisecond, `HttpMethod` over a constant token,
  `HttpRequestOptionsKey<T>` over a constant string, `Task.FromResult` of a
  constant of a built-in type, and `Name` or `Namespace` of a `typeof`. On the
  100-repository audit 139 more methods are exact and none stops being exact.

- A static `Regex` built from a constant pattern in a recognized subset, with
  options that change no syntax and an accepted or default match timeout, is
  now a fresh value, so it no longer stops the type's methods at an effectful
  initializer. This assumes the host does not set
  `REGEX_DEFAULT_MATCH_TIMEOUT` to an invalid value. Invalid, unrecognized and
  non-constant patterns stay refused. On the 100-repository audit 770 more
  methods are exact and none stops being exact.

- Fresh values now also include `TimeSpan.FromDays`, `FromHours`, `FromMinutes`,
  `FromSeconds` and `FromMilliseconds` of a constant of modest size, and a `new`
  of `AsyncLocal<T>`, `ConditionalWeakTable<TKey, TValue>`, `SemaphoreSlim` over
  accepted constants, `UTF8Encoding` over constant flags, and `Lazy<T>` over a
  lambda or a static method. Their constructors only store their arguments, so
  a type that holds them as static fields no longer stops its callers and its
  own methods at an effectful initializer. A constant outside the range of its
  unit, a count the semaphore refuses, a mode outside the enumeration and a
  value a program can change stay refused.

- Fresh values also include a `new` of `Version` over non-negative constant
  components and of `DateTime` over constant ticks or a real calendar date and
  time, each checked against the range its constructor accepts, and
  `typeof(T)` of a type parameter of the type being initialized, which the
  runtime loaded before the initializer ran. A date that does not exist, a
  second of 60, ticks out of range, the millisecond and parsing overloads and
  a type built from the parameter stay refused. On the 100-repository audit
  376 more methods are exact and none stops being exact.

### Documentation validation claims

- New analyzer rule SP0061 (warning). A validation a reviewer accepted from an
  XML documentation `<param>`, `<returns>`, `<summary>`, `<value>` or `<remarks>`
  text, such as "Must be between 1 and 100" or "Must not be null", is compared
  with the SharpProof declaration on the same value: `[NonNull]`, `[Positive]`,
  `[InRange]`, or a prologue `Contract.Requires` or `Contract.Ensures` clause. It
  reports a claim that the declaration does not establish, and a claim that no
  declaration backs. The analyzer reads no documentation prose itself: only an
  accepted review sidecar entry is a claim, and any declaration it cannot read
  stays silent. This checks the documentation against the declarations. It does
  not read ASP.NET Core routing, model binding or OpenAPI output, and it does not
  prove that the implementation enforces a documented range at runtime. See
  [diagnostic examples](docs/diagnostic-examples.md#sp0061).

- SP0061 now also compares documentation with runtime guards, with
  DataAnnotations `Range` on handler parameters and properties, and with
  OpenAPI 3 parameter constraints.
- New analyzer rules SP0062 (OpenAPI disagrees), SP0063 (runtime validation not
  documented), and SP0064 (a model-proposed claim awaits review). The documentation
  check runs under the advisory profile too, because it reports only.
- The review sidecar, `*.sharpproof-claims.json`, is the only source of claims.
  A local or hosted model proposes each claim from documentation text, and a
  person accepts it before it is checked. Proposals and ambiguous entries are
  reported as awaiting review, and rejected entries are ignored.

### Packages and requirements

- One reference is the whole setup. `SharpProof` brings the contract API
  (`SharpProof.Attributes`), the analyzers, the MSBuild integration, the worker
  and the pinned Z3 solver through `SharpProof.Verifier`. The package graph is
  `SharpProof -> SharpProof.Verifier -> SharpProof.Attributes`, all at one
  version.
- Verification is strict by default: a build fails when a selected claim is
  refuted, is not proven, or depends on a declared assumption. There is one
  exception: a call-precondition claim that only runs out of time does not
  fail the build. It is counted as an unchecked call, so a passing strict
  build does not prove it. The `advisory` and `off` profiles are explicit
  opt-outs.
- Verification stays with the project that references the package. A project
  that references a verified library, or a package that depends on SharpProof,
  gets the contract API but does not inherit strict verification, the worker
  run or the SDK requirement.
- Full verification needs .NET SDK 10.0.100 or newer and runs on Windows, macOS
  and glibc Linux, each on x64 and ARM64. Windows solver payloads link the C++
  runtime statically, so no Visual C++ redistributable is needed. musl Linux is
  not supported. Analyzer-only use needs SDK 9.0.300 or newer. The application
  can target an older framework; see
  [the support matrix](docs/preview-support.md).
- Setup problems are reported as `SPB` errors that name the value or host that
  was detected; [build errors](docs/build-errors.md) lists them.
- The optional developer packages are `SharpProof.Tool` (the `dotnet sharpproof`
  command), `SharpProof.Templates` (`dotnet new sharpproof` and
  `sharpproof-workspace`) and `SharpProof.CodeFixes` (editor actions).
- The release workflow smoke-tests the packed packages on Windows and macOS and
  attests package provenance before publishing. The consumer container image
  that the templates pin is built from the same tooling image as the packages.

### Contract API

- Contracts are ordinary C# calls in a method's prologue: `Contract.Requires`,
  `Ensures`, `Assume`, `Result`, `Old` and `ValueAtReturn`. They are compiled
  out of the binary and add no runtime checks.
- `Contract.ValueAtReturn(out x)` names an out parameter's final value in a
  postcondition. A method with out parameters can have its postconditions
  verified when its body touches no memory and makes no call. A store to one
  out parameter forgets what was known about the others, and counts as a write
  to argument state for effect claims.
- Closed attributes state common conditions: `[NonNull]`, `[Positive]` and
  `[InRange]` on parameters and returns.
- Effect contracts: `[EnforcePure]`, `[EffectContract]`, `[ZeroAllocations]`,
  `[DoesNotThrow]`, `[AllowedExceptions]` and `[AllowedCapabilities]`.
- `[ResourceUpperBound]` declares upper bounds on loop-body entries, array
  allocations, allocated elements and allocated bytes.
- `[ContractFor]` companions attach contracts to members you do not own.
  A companion member can also declare `[EnforcePure]`, `[ZeroAllocations]`,
  `[AllowedCapabilities]`, `[DoesNotThrow]` and `[AllowedExceptions]` for its
  target; `[EffectContract]` and `[ResourceUpperBound]` there are an error
  (SPCF0011). `[SharpProofTrusted]` and `[SharpProofSuppress]` record a reviewed
  assumption or a reporting choice; neither is proof.
- Attribute constructors and properties reject unknown flag bits, and
  exception-type arrays are copied on the way in and out.

### Verification

- Each claim ends as `Proven`, `Refuted` with a replayable counterexample, or
  `Unknown` with a typed reason. Code outside the modeled subset is reported
  as incomplete, never as proven.
- Call preconditions are checked at the call site, as claims of the caller:
  - calls within a project check the callee's `Requires`;
  - calls into a project reference built in the same build check the clauses
    that project exports, when they read only parameters;
  - calls into other assemblies check the callee's closed parameter attributes
    and the `Requires` of a `[ContractFor]` companion the caller declares.

  A library's own `Contract.Requires` is compiled out of its binary and is not
  checked across a package boundary. Calls that cannot be checked are counted
  in the build summary, and nothing is assumed after them.
- Purity, effect, allocation, capability and exception claims account for type
  and module initializers. For purity and capability claims, a type
  initializer that only builds fresh values counts as effect-free. Allocation,
  effect-contract and resource-bound claims still count what such an
  initializer allocates and stay `Unknown`. Any other initializer leaves the
  claim `Unknown` with a reason that names it.
- Enum values are analyzed as their underlying integer: comparisons, `&`,
  `|`, `^`, `~` and conversions, including checked conversions that
  overflow. Addition, subtraction, `++` and `--` are analyzed for enums
  over `int`, `uint`, `long` and `ulong`. Arithmetic on narrower enums and
  enum boxing are still `Unknown`.
- Nullable value types over a `bool`, an integer, an enum or a modeled
  readonly struct are analyzed: `HasValue`, `Value`, `GetValueOrDefault`,
  `??`, null tests, lifted comparisons and integer arithmetic, widening
  conversions and patterns such as `n is int v`, along with `++`, `--`,
  compound assignment, narrowing conversions, the three-valued `bool?` `&`
  and `|`, boxing, `Equals` against `null` or a boxed value, and
  `GetHashCode` for `int`, `uint` and `bool`. Reading `Value` when there is
  none, and `ToString` of a non-`bool` value, stay unknown calls, so they are
  not proven pure. `GetValueOrDefault(fallback)` and `Equals(object)` read the
  receiver after the argument, as C# does: a local or parameter that the
  argument assigned is read as assigned, and any other place passed by
  reference, such as `(b ? ref x : ref y)`, is unknown when the argument may
  store. Before, the receiver was read first, so such an argument could leave a
  false claim `Proven`.
- Objects carry runtime types. Allocations and boxes in the analyzed code
  record their exact type, so `is T`, `as T`, type patterns such as
  `obj is Foo f`, unboxing, downcasts, enum boxing and `Equals(object)` are
  analyzed for them. A value whose allocation the code does not show, such
  as a parameter, keeps an unknown runtime type and is never refuted from a
  guessed one.
- A call to a virtual member is analyzed like a non-virtual one when the
  code fixes its target: a `base.` call, a sealed override or a member of a
  sealed type, or a receiver whose static type is sealed.
- `[EnforcePure]` can prove a method that calls itself, when it has no
  `Requires`: the purity check assumes the recursive call is pure, by
  induction on recursion depth. Other checks still treat the call as unknown.
- Calls to source methods with `ref` and `out` parameters are analyzed when
  each such argument is a local or parameter of the caller, passed once, and
  the call is outside any `try` block of the caller. Before, such calls kept
  the whole caller `Unknown`.
- A method can pass its own `ref`, `out` or `in` parameter on to a source
  method, which then stores through the same reference. Calls to source
  methods with `in` parameters are analyzed when each `in` argument is a value,
  a local or by-value parameter of the caller passed once by reference, or a
  `readonly` field read outside constructors. Fields and array elements passed
  by `ref`, `out` or `in` still keep the caller `Unknown`.
- Calls to generic source methods with delegate parameters, such as
  `Apply<T>(Func<T, bool> f, T x)` called with a `Func<int, bool>`, are
  analyzed: the method's body is inlined as for any other non-virtual source
  call. Before, such calls kept the whole caller `Unknown`. Invoking the
  delegate is still an unknown call.
- Calls to generic source methods, and to members of generic source types,
  whose type parameter is instantiated with `string`, `object`, an array or a
  struct are analyzed, such as `Id<T>(T x)` called with a `string`. The type
  parameter takes that type in the inlined body. Before, such calls kept the
  whole caller `Unknown`. `Nullable<T>` instantiations still do.
- A source call whose inlined body runs out of the lowering work budget
  becomes an unknown call, after its `Requires` is checked, instead of
  leaving the whole caller `Unknown`. Such a call may do anything, so it does
  not help purity or exception claims; claims that do not depend on the call
  can now be proved.
- An empty collection expression `[]` whose target is `List<T>`,
  `HashSet<T>` or `Dictionary<TKey, TValue>` is analyzed as `new T()`, in a
  body or a field initializer.
- Values of source `readonly struct` types are analyzed: construction,
  including target-typed `new(...)` and constructors chained with `: this(...)`,
  `default`, field and property reads, instance members and user-defined
  operators. Purity, capability and postcondition claims over them can be
  proved. A body that builds such a value keeps allocation, effect-contract
  and resource-bound claims `Unknown`, because the model allocates it and the
  CLR does not.
- Values of mutable source structs are analyzed the same way, with C#'s copy
  semantics. A store into a field or auto-property of a local or by-value
  parameter, including `+=` and `++`, changes only that variable, and so does
  a mutating member called on it: the callee works on a copy of `this` that
  the caller assigns back on normal return. A copy, element or box made
  earlier keeps the old value. Mutations through a field of an object, an
  array element, a `ref` local, a struct field of a struct, an assignment to
  `this`, or a mutating call inside a `try` block keep the method `Unknown`,
  as do stores and mutating calls on the analyzed member's own `this`, which
  is its caller's storage.
- An instance member of a modeled struct called on a local or parameter sees
  what its arguments did to that variable: C# passes the variable by
  reference, so the callee's `this` is read once the arguments have run.
  Before, it was read before them. A struct held elsewhere, such as a field of
  a local struct, is also passed by reference but is read before the
  arguments, so the member's `this` is unknown when an argument may store:
  anything but reads and built-in operators, such as a call, an assignment or
  `new`. A copy C# makes first, and a `readonly` field outside constructors and
  `init` accessors, are unaffected. Before, an argument that replaced the
  struct could leave a false claim `Proven`.
- A class or struct constructor chained with `: this(...)` is inlined: the
  other constructor runs on the same object, with its field initializers,
  then the rest of this one. Instance field initializers no longer count as
  effects, so `new` of a class with them can be proved pure.
- `new` can inline source base constructors in classes without a destructor. The class's
  own field initializers run before the base constructor's arguments, then
  the base class's initializers and body run before the class's body. A
  virtual call on the base constructor's receiver or a metadata base class
  other than `object` leaves the construction unknown.
- A readonly static, or a static get-only auto-property, whose type's
  initializer runs to completion at analysis time holds the value that run
  left, when it is a `bool`, an integer, an enum, `null` or a `readonly
  struct` of those, such as NodaTime's `LocalTime.Midnight`. Code the
  initializer itself runs still sees an unknown value.
- Effect claims cover methods with their own `ref` or `out` parameters of a
  scalar, reference or type-parameter type, such as `bool TryParse(string s, out int value)`.
  The argument may be a field, an element or a variable passed twice, so each
  store to one is a write to argument state that forgets memory and the other
  by-reference parameters. Before, such methods were `Unknown` for every claim
  except a postcondition on a single scalar `out` parameter.
- A type pattern that declares a `string` or array variable from an object,
  such as `o is string s`, made the whole run fail: the frontend wrote a cast
  that the manifest reader then rejected. The pattern's variable is now
  unmodeled, as `as` already was, so that method stays `Unknown`. The artifact
  encoder also leaves out any callable whose program the worker cannot read,
  instead of writing a manifest no worker accepts.
- A call into another assembly may take `out` arguments, such as
  `int.TryParse(s, out var v)` or `d.TryGetValue(k, out var v)`, when each
  names a local or parameter of the caller passed once, outside every `try`
  region: on normal return the variable holds an unknown value. A handler
  could otherwise see a value the callee stored before it threw. Before,
  such calls kept the whole method from lowering.
- More patterns are exact:
  - `x is null` and `x is not null` over a type-parameter value;
  - string constant patterns such as `s is "." or ","` (false for `null`);
  - `not` around a declaration or type pattern, such as `b is not Paragraph p`;
  - the empty property pattern `{ }`, as in `b.Parent is not { } parent`.
  A type or property pattern whose input already converts to the matched
  type is a null test. In a build that is not optimized, `is null` on a
  `T` that may be a value type boxes it, so allocation claims stay
  conservative there. NodaTime methods that check their arguments with
  `Preconditions.CheckNotNull` now lower; three in the OSS corpus are
  refuted for purity, since a `null` argument throws.
- A target-typed `switch` expression or `?:` over class values with no
  common type, such as `i switch { 0 => token, 1 => block, _ => null }`
  returning their base class, keeps the chosen reference. Before, the
  conversion of the merged value to its own type was refused, so the method
  did not lower.
- A body that reads a readonly static holding an object no code can change,
  such as `static readonly object Int64_0 = 0L;` or
  `static readonly object TrueObject = true;`, now lowers. The static's own
  initializer must store null, a constant string, a boxed constant or
  `new object()`, nothing else in its type may store into it, and its type's
  initializer must be admitted. The read is not an ambient read, so
  `value ? TrueObject : FalseObject` can be proven pure. Before, any such read
  left the method `Unknown`. The object itself is not modeled: unboxing it or
  a postcondition about it stays `Unknown`. Statics holding arrays, class
  instances or a library call's result, such as `Task.CompletedTask` or
  `Task.FromResult(0)`, still abstain.
- `s[i]` on a string, with an `int` index, faults exactly on a null string or
  an index outside `[0, s.Length)`. Before, a guarded read such as
  `s.Length > 0 ? s[0] : ' '` was `Unknown` under `DoesNotThrow`, because the
  catalog let the call throw for any index. The character's value is still
  unknown.
- Interpolated strings converted to `string` are modeled, including enum,
  floating-point, `decimal`, date and time, nullable, struct and reference
  holes, and alignment or format clauses on holes other than `string`, `char`
  and `bool`. Before, any interpolation left the body unsupported. With
  only `string` holes the value is the same `String.Concat` as the equivalent
  `+` chain. Otherwise it is a fresh non-null string of unknown content, so
  `$"line-{n}"` can be proved not to throw. An integer hole formats through
  the ambient culture, an ambient read that keeps `EnforcePure` `Unknown` and
  that the ambient-culture assumption now also covers; a reference hole's
  `ToString` is an unknown call. `char` and `bool` holes are culture-free, so
  `$"{c}={flag}"` can be proved pure. Ref-like holes and handler conversions
  stay unsupported.
- A `new` of a source class whose constructor the lowerer does not expand
  now runs that constructor as an unknown call, as one of a class with source
  base classes already did. That covers a class whose instance initializers
  cannot be run apart from the constructor body, such as a generic class or
  one with a field-like event, and a class's primary constructor, which has no
  body to expand. Before, such a `new` left the body unsupported. The object
  and the call's effects are unknown, so `EnforcePure` and allocation claims
  stay `Unknown`; other claims can now be proved. A class whose type
  initializer has an effect is still not constructed.
- A body may read any static field of a source type whose initializer is
  admitted, such as a cache built from a fresh `List<T>` or a mutable static
  given a constant. Before, any static of a type with an initializer, outside
  the known-value and immutable-value rules, left the body unsupported. The
  value is unknown and the read is a read of static state, so `EnforcePure`
  stays `Unknown`; other claims can now be proved.
- Calls inside async methods are checked against their callees' `Requires`,
  as calls in ordinary methods are. Before, each such call was counted as
  unchecked. A violation reached only after an unknown await stays `Unknown`,
  as after any unknown call.
- On an async method, `[DoesNotThrow]` states that the returned task never
  faults or is canceled, and `[AllowedExceptions]` bounds the exceptions it
  can hold. Both are proved when no exception can leave the body and refuted
  by a replayed throw; after an unknown await they stay `Unknown`. Before,
  both were `Unknown` on every async method.
- Awaiting `Task.CompletedTask`, `Task.FromResult(x)`, `ValueTask.CompletedTask`,
  `ValueTask.FromResult(x)` or `new ValueTask<T>(x)` is the value itself: the
  task is already complete, so the await does not suspend. A call to a source
  async method that is not awaited, such as `return InnerAsync(x);` in a
  method returning `Task`, runs that method's body; its exceptions fault the
  returned task instead of reaching the caller, and the task itself is
  unknown.
- `async` methods returning `Task`, `Task<T>`, `ValueTask` or `ValueTask<T>`
  are analyzed. Before, every claim on one was `Unknown` at its signature.
  `[EnforcePure]`, `[AllowedCapabilities]` and `[EffectContract]` describe the
  whole operation the call starts, including the part after a suspension. An
  awaited call to a source async method runs that method's body in place; any
  other `await` is an unknown call. An exception that leaves the body faults
  the returned task and may later run `UnobservedTaskException` handlers, so
  it counts as an unknown call. The returned task is a possible allocation,
  so `[ZeroAllocations]` is never proved. `Ensures` and resource bounds stay
  `Unknown`.
  The bodies of `async void` methods and async iterators, custom builders and
  async instance methods of a struct stay unsupported. See SEMANTICS.md, "Async methods".
- A `return` inside a `try`, `using` or `lock` region now converts its value
  to the method's declared result type, as other returns do. Before, a
  widened or generic value there stopped the whole project's analysis with
  "The assigned value does not match the target type".
- A body may read a static auto-property of such a type, with or without a
  setter, under the same rule. Before, its getter was an unknown call that
  left the body unsupported. Boxing a `T?` whose value does not lower, such as
  the result of a user-defined conversion, is now approximated as the boxed
  object; before, inside a `try` block it stopped the whole run with an
  internal type error.
- A body may also store into, increment or compound-assign a mutable static
  of a source class whose initializer is admitted, such as `s_count++` next
  to a cached `List<T>`. Before, such a write left the body unsupported. The
  write is a write of static state, so `EnforcePure` is refuted for a plain
  store or a discarded `int` increment; other claims can now be proved.
  Readonly, volatile and `[ThreadStatic]` statics stay unsupported.
  An increment or compound assignment of any supported static, such as
  `s_total += x`, is also lowered in a type with no initializer. An
  increment or compound assignment through a property, static or instance,
  is read as its backing field only when both accessors are automatic;
  before, a C# 14 `field`-backed property with a custom getter and an
  automatic setter skipped the getter.
- `typeof(X)` is a value. It has no effect, cannot throw, allocates nothing
  and does not run `X`'s type initializer, so a method that passes
  `typeof(X)` to a helper can be proved pure. Before, any `typeof` left the
  body unsupported. Which `Type` object it yields is not modeled: neither its
  identity nor that it is non-null is proven.
- A static initializer may store `Array.Empty<T>()`: it returns one cached
  zero-length array per `T` and runs no code of `T`, so it counts as making
  fresh values, as `new T[0]` does.
- Built-in integer conversions to `float`, `double` and `decimal`, and
  widening from `float` to `double`, give opaque values. This lets forwarding
  helpers such as Humanizer's `Seconds(this int s) => Seconds((double)s)`
  reach the callee's existing proof rules. Stores to admitted class fields
  also accept these values and record the write.
- Target-typed `default` and `default!` count as effect-free values in type
  initialization, including in constructors of cached generic objects.
- Reads of admitted readonly caches can return an opaque sealed source object
  built from constants, default values and deferred delegate arguments.
- A store of a reference or a `readonly struct` value into an array the
  method allocated and then returned, such as
  `var a = new string[1]; a[0] = "x"; return a;`, was refuted as a write to
  the caller's state. It is now `Unknown`; a store into an array the caller
  passed in is still refuted.
- A constructor's assignments to its own readonly fields and get-only
  auto-properties are modeled, so a value read back from an object built by such
  a constructor is known. Before, immutable objects built this way could not be
  proved pure, and postconditions about their fields stayed `Unknown`.
- A method that calls another method of its own type is analyzed through that
  call even when the type has a static initializer. The initializer is
  accounted for once, at the calling method's entry.
- The default API table specifies common framework members, including calendar
  and time-of-day getters and comparisons on `DateTime`, `DateOnly`, `TimeOnly`
  and `TimeSpan`.
- The default API table (version 13) also specifies `List<T>.Clear`,
  `Dictionary<TKey, TValue>.Clear` and `string.CompareOrdinal(string, string)`.
  A guarded `list.Clear()` can now be proven not to throw, and
  `string.CompareOrdinal` is pure and allocates nothing. `Clear`
  writes its receiver and forgets what the body knew about the collection's
  contents. Members that consult the element or key comparer, such as
  `List<T>.Contains`, `Dictionary` `ContainsKey` and `TryGetValue`, or call
  `ToString` on elements, such as `string.Join`, stay unspecified because they
  can run user code.
- A type initializer that is a closed computation no longer blocks its
  callers. SharpProof runs such an initializer at analysis time: constants,
  validating constructors and helpers, loops, exact integer arithmetic and
  `BigInteger` bounds, with floating-point and `decimal` results only stored.
  When it finishes, it never throws and has no effect a body can observe, so
  calls and constructions in its type are inlined and the type's own members
  are admitted at entry. One that allocates is admitted only by claims that
  ignore allocation. This opens NodaTime's `Duration`, `Instant`, `Offset` and
  `LocalTime` arithmetic.
- A type initializer that fills its readonly statics with new framework
  collections counts as one that only builds fresh values, so purity and
  capability claims accept it and callers in other types inline its type's
  members. That covers `List`, `Queue`, `Stack`, `Dictionary`, `HashSet` and
  `ConcurrentDictionary` built empty, with a constant capacity, or with
  `StringComparer.Ordinal` or `OrdinalIgnoreCase`, and collection initializers
  whose keys are distinct constant integers, characters, strings, enums or
  `bool` values, such as Humanizer's ordinal tables. A comparer from source, a
  culture comparer, keys of other types and repeated `Add` keys still leave the
  claim `Unknown`, and a body that reads such a collection still reads state
  other code can change. A target-typed `new(...)` in an initializer is now
  admitted like the explicit form.
- A type initializer may store into its own type's mutable statics, such as
  `static int State = 1;` or a static constructor that fills a
  `private static Dictionary<,>` it may later replace. Nothing reads such a
  static before the initializer finishes, so purity and capability claims
  accept the store, and callers in other types inline the type's members.
  The store counts as fresh values, so allocation, effect-contract and
  resource-bound claims stay `Unknown`, and a body's read of the static is
  still an ambient read. `[ThreadStatic]` statics and static events still
  make the initializer an entry effect.
- A type initializer may construct an instance of a class derived from a
  source base class, such as a `static readonly Instance = new Derived();`
  singleton. The constructors down the chain, written `: base(arguments)` or
  implicit, must each only store into the new instance, and each base class's
  own initializer must be admitted. Before, any class whose base was not
  `object` made its constructing initializer an entry effect. A base
  constructor that stores into a virtual auto-property still does.
- More type initializers count as effect-free, so their types' statics can be
  read and their members inlined. `string.Empty` and `Environment.NewLine`
  are constants. Fresh values now include `typeof(X)` of a core-library type
  or a source type that always loads (no explicit layout, field offsets or
  fixed buffers, no value-type field cycle, a loadable base chain and type
  arguments that meet their constraints), empty array collection expressions,
  `decimal` constants, `StringComparer.Ordinal` and `OrdinalIgnoreCase` as
  values, `Type.EmptyTypes`, `Enumerable.Empty<T>()`, `new IdnMapping()`,
  `SearchValues.Create` over a constant string, a parameterless
  `ConcurrentQueue<T>`, `Dictionary` and `HashSet` initializers keyed by
  distinct `typeof` operands, and reads of another admitted type's get-only
  static auto-properties whose getters are not synchronized. Each framework
  member is bound by identity, so a referenced lookalike type does not
  qualify. A closed-computation initializer may run
  floating-point arithmetic, unchecked conversions from `float` and `double`,
  and `Math.Ceiling`, `Floor`, `Truncate`, `Round`, `Abs` and `Sqrt`, which
  never throw, so Humanizer's `ByteSize` bounds no longer block its members.
  Culture comparers, checked conversions, conversions to `decimal`, branches
  on floating-point values and other framework calls stay entry effects.
- A product of a widened input, such as `days * TicksPerDay` with an `int`
  `days`, is checked as the same term a postcondition writes for it. A widened
  input plus or minus a constant, such as `(days + 1) * TicksPerDay`, is
  checked as the widened input plus that constant, with the wrap of the
  narrow sum accounted for. A contract that restates such a product no longer
  runs out of solver budget.
- Iterator methods, which use `yield`, are analyzed. Calling one runs none of
  its body: the call creates and returns a new enumerator, and the body,
  argument checks included, runs only as the result is enumerated. So a claim
  on an iterator, or on code that calls one, describes that call alone:
  `[EnforcePure]` and `[DoesNotThrow]` can be proved, while `[ZeroAllocations]`
  is refuted, because every call allocates. Before, such methods were
  `Unknown`, and a call to one was an unknown call that could do anything.
  Enumerating the result is still an unknown call, and an iterator
  with `Requires`, `Ensures` or `Assume` stays `Unknown`, since its clauses
  would describe the enumeration.
- Lambdas and anonymous methods converted to a delegate are analyzed, so a
  method that returns, stores or passes one, such as NodaTime's pattern
  handler factories, no longer stays `Unknown` for that alone. Creating the
  delegate runs none of its body, so `[EnforcePure]` and `[DoesNotThrow]` can
  be proved however the body behaves. A capturing lambda allocates a new
  delegate each time, so `[ZeroAllocations]` is refuted when one is reached;
  a non-capturing one reuses a delegate the compiler caches, and a closure
  frame is allocated where a captured variable's scope begins, so those leave
  allocation claims `Unknown`. Invoking the delegate is still an unknown call.
  A lambda is refused when it, or any other lambda or local function in the
  method, writes a variable it captures, passes it by reference or calls a
  mutating member of a captured struct, since an invocation the method cannot
  see would then change the method's own variables. Expression trees, lambdas
  that call local functions and lambdas capturing a constructor's `this` stay
  `Unknown`.
- `throw new NotSupportedException()` and `throw new NotImplementedException()`,
  the bodies of stub methods, are modeled like `new InvalidOperationException()`:
  the constructor looks up its message in runtime resources, under a runtime
  lock. With `SharpProofTrustExceptionMessages` a stub, or a method that throws
  one behind a guard, can now be proved pure. Without it, the lock refutes an
  effect claim on such a method, as for the other modeled constructors. Before,
  both constructors were unknown calls, so these claims stayed `Unknown` even
  with the property.
- A refuted contract is reported as SP0051 at the clause or call and fails the
  build under every verifier policy. SP0047 reports incomplete analysis and
  SP0048 a declared assumption; each links to its documentation.
- Results are written under `obj/<Configuration>/<TargetFramework>/SharpProof`
  as a request, a result and a compiler manifest. The worker result records
  solver work and time per verified callable.
- On Windows the project must be on a fixed local NTFS volume. Paths may
  contain a tilde; only 8.3 short names are rejected. ReFS volumes, including
  Dev Drives, are not supported.
- Protocol 49, manifest 9, cache 72, compiler artifact 61, default API table
  version 13.

### Resource bounds

- Loop-entry, array-allocation, element and byte bounds are proved as
  constants or linear functions of a named input size. Shapes the model does
  not cover are `Unknown`.
- A nightly runtime oracle generates methods and fails if a compiled method
  exceeds a bound that was proved.
- A nightly performance gate verifies a pinned corpus and fails when total
  solver work rises more than 25% above its reference.

### Developer tools

- `tooling library-build` builds the whole pinned NodaTime source as a user
  project through the packed package, with a purity claim on every method,
  and reports build time, compiler manifest size against the 32 MiB limit and
  claim outcomes. The nightly lane runs it.
- `dotnet new sharpproof` and `sharpproof-workspace` generate a starter that
  builds cleanly. The default `native` variant verifies on the build machine;
  `container` verifies in a pinned Linux image with retained evidence and a
  comparison workflow; `portable` runs the analyzers only.
- `dotnet sharpproof init` plans the same three setups for an existing project
  and writes nothing without `--apply`. `doctor` checks a project's setup,
  `explain` and `compare` read stored evidence, and `export-test` writes an
  NUnit regression for a refuted postcondition.
- The reusable consumer workflow compares each run with the run for its exact
  base commit. It reports regressions by default and can enforce them. A
  first baseline is created only by an explicit manual run.
