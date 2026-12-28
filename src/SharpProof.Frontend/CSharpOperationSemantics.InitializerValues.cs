namespace SharpProof.Frontend;

// Framework values a type initializer may store without an effect a body can
// observe. Each is read or made by framework code that calls no user code,
// reads no culture or other ambient state, and cannot throw except by running
// out of memory.
//
// - `string.Empty` is the empty string. The runtime sets it before any
//   managed code runs, so reading it runs no initializer and allocates
//   nothing.
// - `Environment.NewLine` returns a string literal of the platform build.
// - `Enumerable.Empty<T>()` returns one cached empty sequence per T, made by
//   a framework initializer that runs no code of T.
// - `Type.EmptyTypes` is a zero-length array that the framework initializer
//   of Type makes, together with its other constants and filter delegates.
// - `StringComparer.Ordinal` and `OrdinalIgnoreCase` return comparers that
//   their framework initializer makes (see the collection rules).
// - `new IdnMapping()` runs an empty constructor. Its culture-independent
//   settings are plain fields; only GetAscii and GetUnicode consult
//   normalization data, and the initializer calls neither.
// - `SearchValues.Create(ReadOnlySpan<char>)` over a constant string only
//   reads those characters and builds a lookup object. The implicit
//   conversion from a non-null string to a span cannot throw. Which
//   implementation it picks depends on the characters and on the hardware,
//   never on state a program can change.
// - `TimeSpan.FromDays`, `FromHours`, `FromMinutes`, `FromSeconds` and
//   `FromMilliseconds` of a constant of at most one million in magnitude
//   build a value from arithmetic. That bound is far inside the range of
//   every unit, so none of them overflows, and a constant is never NaN.
// - `new AsyncLocal<T>()`, `new ConditionalWeakTable<TKey, TValue>()`,
//   `new ThreadLocal<T>([factory][, bool])`,
//   `new SemaphoreSlim(initial[, maximum])` over constants that the
//   constructor accepts, `new UTF8Encoding(bool[, bool])` and
//   `new Lazy<T>(factory[, bool or LazyThreadSafetyMode constant])` only
//   store their arguments in a new object. A `Lazy<T>` or `ThreadLocal<T>`
//   runs its factory on its first `Value`, which a body decides, not the
//   initializer.
// - `CultureInfo.InvariantCulture` returns the runtime's read-only,
//   culture-independent CultureInfo singleton.
// - `TimeSpan.Zero`/`MinValue`/`MaxValue`, `DateTime.MinValue`/`MaxValue`/
//   `UnixEpoch`, `DateTimeOffset.MinValue`/`MaxValue`/`UnixEpoch`,
//   `Guid.Empty` and `CancellationToken.None` read fixed framework sentinels
//   that never consult the clock, random state or ambient state.
// - `GC.AllocateUninitializedArray<T>(length, false)` over a bounded
//   non-negative constant length allocates a fresh array without pinning or
//   running any code of T.
//
// Each member is bound by identity, not by name: its type must be the one the
// compilation resolves for that metadata name, which is none when two
// references declare it, and must come from a framework assembly. A
// referenced assembly that declares its own System.Environment, say, makes
// the name ambiguous, and the value stays an entry effect.
//
// SharpProof.Worker.Tests' TypeInitializerEffectTests and
// SharpProof.Frontend.Tests' TypeInitializerAdmissionTests record these.
internal static partial class CSharpOperationSemantics
{
    private const int MaximumSearchValuesLength = 1 << 16;

    // The largest magnitude of a `TimeSpan` factory argument that is admitted.
    private const double MaximumTimeSpanUnits = 1_000_000;
    private const string DateTimeOffsetConstructor = "M:System.DateTimeOffset.#ctor(System.Int32,System.Int32,System.Int32,System.Int32,System.Int32,System.Int32,System.TimeSpan)";

    private static readonly ImmutableHashSet<string> InitializerValueConstructors = ImmutableHashSet.Create(StringComparer.Ordinal,
        "M:System.Collections.BitArray.#ctor(System.Int32)",
        "M:System.Collections.BitArray.#ctor(System.Int32,System.Boolean)",
        "M:System.Threading.AsyncLocal`1.#ctor",
        "M:System.Runtime.CompilerServices.ConditionalWeakTable`2.#ctor",
        "M:System.Threading.ThreadLocal`1.#ctor",
        "M:System.Threading.ThreadLocal`1.#ctor(System.Boolean)",
        "M:System.Threading.ThreadLocal`1.#ctor(System.Func{`0})",
        "M:System.Threading.ThreadLocal`1.#ctor(System.Func{`0},System.Boolean)",
        "M:System.Threading.SemaphoreSlim.#ctor(System.Int32)",
        "M:System.Threading.SemaphoreSlim.#ctor(System.Int32,System.Int32)",
        "M:System.Text.UTF8Encoding.#ctor(System.Boolean)",
        "M:System.Text.UTF8Encoding.#ctor(System.Boolean,System.Boolean)",
        "M:System.Lazy`1.#ctor(System.Func{`0})",
        "M:System.Lazy`1.#ctor(System.Func{`0},System.Boolean)",
        "M:System.Lazy`1.#ctor(System.Func{`0},System.Threading.LazyThreadSafetyMode)",
        "M:System.Version.#ctor(System.Int32,System.Int32)",
        "M:System.Version.#ctor(System.Int32,System.Int32,System.Int32)",
        "M:System.Version.#ctor(System.Int32,System.Int32,System.Int32,System.Int32)",
        "M:System.DateTime.#ctor(System.Int64)",
        "M:System.DateTime.#ctor(System.Int64,System.DateTimeKind)",
        "M:System.DateTime.#ctor(System.Int32,System.Int32,System.Int32)",
        "M:System.DateTime.#ctor(System.Int32,System.Int32,System.Int32,System.Int32,System.Int32,System.Int32)",
        "M:System.DateTime.#ctor(System.Int32,System.Int32,System.Int32,System.Int32,System.Int32,System.Int32,System.DateTimeKind)",
        "M:System.DateTime.#ctor(System.Int32,System.Int32,System.Int32,System.Int32,System.Int32,System.Int32,System.Int32)",
        "M:System.DateTime.#ctor(System.Int32,System.Int32,System.Int32,System.Int32,System.Int32,System.Int32,System.Int32,System.DateTimeKind)",
        DateTimeOffsetConstructor,
        "M:System.Version.#ctor(System.String)",
        "M:System.Net.Http.HttpMethod.#ctor(System.String)",
        "M:System.Net.Http.HttpRequestOptionsKey`1.#ctor(System.String)",
        "M:System.Text.RegularExpressions.Regex.#ctor(System.String)",
        "M:System.Text.RegularExpressions.Regex.#ctor(System.String,System.Text.RegularExpressions.RegexOptions)",
        "M:System.Text.RegularExpressions.Regex.#ctor(System.String,System.Text.RegularExpressions.RegexOptions,System.TimeSpan)");

    private const string SearchValuesCreate = "M:System.Buffers.SearchValues.Create(System.ReadOnlySpan{System.Char})";
    private const string AllocateUninitializedArray = "M:System.GC.AllocateUninitializedArray``1(System.Int32,System.Boolean)";
    private const int MaximumUninitializedByteArrayLength = 1 << 19;
    private const int MaximumUninitializedElementCount = 1 << 16;

    // The class of a framework value named above, or null for any other
    // operation.
    internal static InitializationEffect? FrameworkInitializerValue(IOperation value)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        var compilation = value.SemanticModel?.Compilation;
        switch (value)
        {
            case IFieldReferenceOperation { Instance: null, Field: { IsStatic: true, Name: "Empty" } field }
                when IsBoundFrameworkType(field.ContainingType, "System.String", compilation):
                return InitializationEffect.None;
            // The platform's line separator, a literal of the framework.
            case IPropertyReferenceOperation { Instance: null, Property: { IsStatic: true, Name: "NewLine" } property }
                when IsBoundFrameworkType(property.ContainingType, "System.Environment", compilation):
                return InitializationEffect.None;
            // One cached empty sequence per element type, as Array.Empty.
            case IInvocationOperation
            {
                Instance: null, Arguments.IsEmpty: true, TargetMethod: { Name: "Empty", IsGenericMethod: true, Parameters.IsEmpty: true } empty
            } when IsBoundFrameworkType(empty.ContainingType, "System.Linq.Enumerable", compilation):
                return InitializationEffect.FreshValues;
            case IFieldReferenceOperation { Instance: null, Field: { IsStatic: true, Name: "EmptyTypes" } field }
                when IsBoundFrameworkType(field.ContainingType, "System.Type", compilation):
                return InitializationEffect.FreshValues;
            case IPropertyReferenceOperation { Instance: null, Arguments.IsEmpty: true, Property: { IsStatic: true, Name: "InvariantCulture" } property }
                when IsBoundFrameworkType(property.ContainingType, "System.Globalization.CultureInfo", compilation):
                return InitializationEffect.FreshValues;
            case IPropertyReferenceOperation { Instance: null, Arguments.IsEmpty: true, Property: { IsStatic: true, Name: "None" } property }
                when IsBoundFrameworkType(property.ContainingType, "System.Threading.CancellationToken", compilation):
                return InitializationEffect.FreshValues;
            case IPropertyReferenceOperation { Instance: null, Arguments.IsEmpty: true, Property: { IsStatic: true, Name: "CompletedTask" } property }
                when IsBoundFrameworkType(property.ContainingType, "System.Threading.Tasks.Task", compilation):
                return InitializationEffect.FreshValues;
            case IFieldReferenceOperation { Instance: null, Field: { IsStatic: true } field }
                when IsFrameworkSentinelField(field, compilation):
                return InitializationEffect.FreshValues;
            case IPropertyReferenceOperation when OrdinalStringComparer(value) != null:
                return InitializationEffect.FreshValues;
            case IObjectCreationOperation { Initializer: null, Arguments.IsEmpty: true, Constructor: { Parameters.IsEmpty: true } constructor }
                when IsBoundFrameworkType(constructor.ContainingType, "System.Globalization.IdnMapping", compilation):
                return InitializationEffect.FreshValues;
            case IInvocationOperation { Instance: null, TargetMethod: { } method, Arguments.Length: 1 } invocation
                when IsBoundFrameworkType(method.ContainingType, "System.Buffers.SearchValues", compilation) &&
                    method.OriginalDefinition.GetDocumentationCommentId() == SearchValuesCreate &&
                    invocation.Arguments[0].ArgumentKind == ArgumentKind.Explicit && IsConstantSpan(invocation.Arguments[0].Value, compilation):
                return InitializationEffect.FreshValues;
            default:
                return null;
        }
    }

    // The framework values that only store their arguments, whose admission a
    // call into a type that holds them can leave to a retry: a constant
    // TimeSpan. The objects they construct are IsFrameworkValueCreation.
    internal static InitializationEffect? ExtendedFrameworkValue(IOperation value)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        var compilation = value.SemanticModel?.Compilation;
        return value is IInvocationOperation { Instance: null } call && (IsConstantTimeSpan(call, compilation) ||
            IsConstantTaskResult(call, compilation) || IsZeroTaskDelay(call, compilation))
            ? InitializationEffect.FreshValues : null;
    }

    // `Task.Delay(0)` returns the cached completed task without creating a
    // timer, consulting the clock, or throwing.
    private static bool IsZeroTaskDelay(IInvocationOperation invocation, Compilation? compilation)
    {
        return invocation.TargetMethod is { IsStatic: true, Name: "Delay", Parameters.Length: 1 } method &&
            method.Parameters[0].Type.SpecialType == SpecialType.System_Int32 &&
            invocation.Arguments.Length == 1 &&
            invocation.Arguments[0] is { ArgumentKind: ArgumentKind.Explicit, Parameter.RefKind: RefKind.None, Value.ConstantValue: { HasValue: true, Value: 0 } } &&
            IsBoundFrameworkType(method.ContainingType, "System.Threading.Tasks.Task", compilation);
    }

    // `TimeSpan.FromSeconds(30)`: a constant of modest size, and no other
    // argument but the zero defaults of a longer overload.
    private static bool IsConstantTimeSpan(IInvocationOperation invocation, Compilation? compilation)
    {
        if (invocation.TargetMethod is not { IsStatic: true, Name: "FromDays" or "FromHours" or "FromMinutes" or "FromSeconds" or "FromMilliseconds" } method ||
            invocation.Arguments.IsEmpty || !IsBoundFrameworkType(method.ContainingType, "System.TimeSpan", compilation))
        { return false; }
        for (var index = 0; index < invocation.Arguments.Length; index++)
        {
            var argument = invocation.Arguments[index];
            var admitted = argument.Parameter is { RefKind: RefKind.None } parameter && parameter.Ordinal == index && (index == 0
                ? argument.ArgumentKind == ArgumentKind.Explicit && IsSmallNumber(argument.Value.ConstantValue)
                : argument.ArgumentKind == ArgumentKind.DefaultValue && argument.Value.ConstantValue is { HasValue: true, Value: 0 or 0L });
            if (!admitted)
            { return false; }
        }
        return true;
    }

    // `Type.Namespace`, and `Name`, which `Type` inherits from `MemberInfo`. On the
    // runtime type that `typeof` returns they read the type's metadata.
    internal static bool IsTypeNameProperty(IPropertySymbol property, Compilation? compilation)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        return property.Name switch
        {
            "Namespace" => IsBoundFrameworkType(property.ContainingType, "System.Type", compilation),
            "Name" => IsBoundFrameworkType(property.ContainingType, "System.Type", compilation) ||
                IsBoundFrameworkType(property.ContainingType, "System.Reflection.MemberInfo", compilation),
            _ => false
        };
    }

    // `Task.FromResult(true)`: a completed task that stores a constant of a built-in
    // type, which only allocates.
    private static bool IsConstantTaskResult(IInvocationOperation invocation, Compilation? compilation)
    {
        return invocation.TargetMethod is { IsStatic: true, Name: "FromResult", TypeArguments.Length: 1 } method &&
            method.TypeArguments[0].SpecialType != SpecialType.None && invocation.Arguments.Length == 1 &&
            invocation.Arguments[0] is { ArgumentKind: ArgumentKind.Explicit, Parameter.RefKind: RefKind.None, Value.ConstantValue.HasValue: true } &&
            IsBoundFrameworkType(method.ContainingType, "System.Threading.Tasks.Task", compilation);
    }

    private static bool IsSmallNumber(Optional<object?> constant)
    {
        // Every admitted value converts to double exactly enough to compare with the bound.
        return constant.HasValue && constant.Value is int or long or double or float &&
            Math.Abs(Convert.ToDouble(constant.Value, System.Globalization.CultureInfo.InvariantCulture)) <= MaximumTimeSpanUnits;
    }

    // A framework object whose constructor only stores its arguments. type is
    // the object's constructed type; delegates receives the delegates it
    // stores, which the caller must still admit. Every other argument is a
    // constant that this checks against what the constructor accepts.
    internal static bool IsFrameworkValueCreation(IObjectCreationOperation creation, out INamedTypeSymbol? type,
        out ImmutableArray<IOperation> delegates)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        type = creation.Type as INamedTypeSymbol;
        delegates = ImmutableArray<IOperation>.Empty;
        if (creation.Initializer != null || creation.Constructor is not { } constructor || type == null ||
            constructor.OriginalDefinition.GetDocumentationCommentId() is not { } id || !InitializerValueConstructors.Contains(id))
        { return false; }
        if (id.StartsWith("M:System.Text.RegularExpressions.Regex.", StringComparison.Ordinal))
        { return IsBoundRegex(type, creation.SemanticModel?.Compilation) && IsConstantRegex(creation); }
        if (!IsBoundFrameworkType(type, MetadataFullName(type.OriginalDefinition), creation.SemanticModel?.Compilation) ||
            !creation.Arguments.All(static argument => argument is { ArgumentKind: ArgumentKind.Explicit, Parameter.RefKind: RefKind.None }))
        { return false; }
        var stored = ImmutableArray.CreateBuilder<IOperation>();
        var counts = new List<int>();
        var numbers = new List<long>();
        var texts = new List<string>();
        foreach (var argument in creation.Arguments)
        {
            var parameter = argument.Parameter!;
            // The zero offset preserves the checked date's tick range. Use
            // parameter order so a named argument cannot swap date components.
            if (id == DateTimeOffsetConstructor)
            {
                if (parameter.Ordinal != numbers.Count)
                { return false; }
                if (parameter.Ordinal == 6)
                {
                    if (argument.Value is not IFieldReferenceOperation { Instance: null, Field: { Name: "Zero" } offset } ||
                        !IsBoundFrameworkType(offset.ContainingType, "System.TimeSpan", creation.SemanticModel?.Compilation))
                    { return false; }
                    continue;
                }
            }
            if (parameter.Type.TypeKind == TypeKind.Delegate)
            {
                if (argument.Value is not IDelegateCreationOperation)
                { return false; }
                stored.Add(argument.Value);
                continue;
            }
            if (argument.Value.ConstantValue is not { HasValue: true, Value: var constant })
            { return false; }
            // A thread-safety mode is one of three values.
            var accepted = parameter.Type.TypeKind == TypeKind.Enum ? constant is 0 or 1 or 2
                : parameter.Type.SpecialType == SpecialType.System_Boolean ? constant is bool
                : parameter.Type.SpecialType == SpecialType.System_Int64 ? constant is int or long
                : parameter.Type.SpecialType == SpecialType.System_String ? constant is string
                : constant is int;
            if (!accepted)
            { return false; }
            if (constant is int count && parameter.Type.TypeKind != TypeKind.Enum)
            { counts.Add(count); }
            if (constant is string text)
            { texts.Add(text); }
            if (parameter.Type.TypeKind != TypeKind.Enum && constant is int or long)
            { numbers.Add(Convert.ToInt64(constant, System.Globalization.CultureInfo.InvariantCulture)); }
        }
        if (!NumbersAreAccepted(id, numbers) || !TextsAreAccepted(id, texts))
        { return false; }
        // A semaphore refuses a negative initial count, one above its maximum
        // and a maximum below one.
        if (id.StartsWith("M:System.Threading.SemaphoreSlim", StringComparison.Ordinal) &&
            (counts[0] < 0 || counts.Count == 2 && (counts[1] < 1 || counts[0] > counts[1])))
        { return false; }
        delegates = stored.ToImmutable();
        return true;
    }

    // What a Version or DateTime constructor accepts. Each refuses a value out
    // of range with an exception, so the constants must be in range: a Version
    // component is not negative; a DateTime is 0 to 3155378975999999999 ticks,
    // or a year 1 to 9999, a month 1 to 12, a day of that month, an hour 0 to
    // 23 and a minute and second 0 to 59 (a second of 60 would depend on the
    // operating system's leap-second support). The two kinds that name a time
    // zone are checked with the enumeration.
    private static bool NumbersAreAccepted(string id, List<long> numbers)
    {
        if (id.StartsWith("M:System.Collections.BitArray.", StringComparison.Ordinal))
        { return numbers.Count == 1 && numbers[0] >= 0 && numbers[0] <= MaximumUninitializedElementCount; }
        if (id.StartsWith("M:System.Version.", StringComparison.Ordinal))
        { return numbers.All(static number => number >= 0); }
        if (id != DateTimeOffsetConstructor && !id.StartsWith("M:System.DateTime.", StringComparison.Ordinal))
        { return true; }
        // Every other listed DateTime constructor takes ticks alone.
        if (numbers.Count is not (3 or 6 or 7))
        { return numbers.Count == 1 && numbers[0] >= 0 && numbers[0] <= MaximumDateTimeTicks; }
        var (year, month, day) = (numbers[0], numbers[1], numbers[2]);
        return year >= 1 && year <= 9999 && month >= 1 && month <= 12 && day >= 1 && day <= DaysInMonth((int)year, (int)month) &&
            (numbers.Count == 3 || numbers[3] >= 0 && numbers[3] <= 23 && numbers[4] >= 0 && numbers[4] <= 59 && numbers[5] >= 0 && numbers[5] <= 59 &&
                (numbers.Count == 6 || numbers[6] >= 0 && numbers[6] <= 999));

        static int DaysInMonth(int year, int month)
        {
            return month == 2 ? (year % 4 == 0 && (year % 100 != 0 || year % 400 == 0) ? 29 : 28)
                : month is 4 or 6 or 9 or 11 ? 30 : 31;
        }
    }

    // What a Version, HttpMethod or HttpRequestOptionsKey constructor accepts
    // of a string. A version text is two to four components of up to nine
    // digits, which every parser reads as an int. A method name is a non-empty
    // HTTP token: letters, digits and the symbols RFC 9110 allows. Any string
    // is a valid key, and the constant is not null.
    private static bool TextsAreAccepted(string id, List<string> texts)
    {
        if (texts.Count == 0)
        { return true; }
        if (id.StartsWith("M:System.Version.", StringComparison.Ordinal))
        {
            var parts = texts[0].Split('.');
            return parts.Length is >= 2 and <= 4 && parts.All(static part => part.Length is >= 1 and <= 9 && part.All(static c => c is >= '0' and <= '9'));
        }
        if (id.StartsWith("M:System.Net.Http.HttpMethod.", StringComparison.Ordinal))
        { return texts[0].Length > 0 && texts[0].All(static c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' || "!#$%&'*+-.^_`|~".IndexOf(c) >= 0); }
        return true;
    }

    // DateTime.MaxValue.Ticks.
    private const long MaximumDateTimeTicks = 3155378975999999999L;

    // `new Regex(pattern)`, with options and a match timeout: a constant pattern
    // that RegexPatternSubset accepts, options that select no other syntax, and a
    // constant timeout the constructor accepts. The constructor then only parses
    // the pattern into its own objects.
    //
    // One assumption covers every overload: the host does not set the
    // REGEX_DEFAULT_MATCH_TIMEOUT application context value to something invalid.
    // Regex's own type initializer reads it once, and an invalid value makes every
    // use of Regex in the process throw.
    private static bool IsConstantRegex(IObjectCreationOperation creation)
    {
        var compilation = creation.SemanticModel?.Compilation;
        foreach (var argument in creation.Arguments)
        {
            var accepted = argument is { ArgumentKind: ArgumentKind.Explicit, Parameter: { RefKind: RefKind.None } parameter } && parameter.Ordinal switch
            {
                0 => argument.Value.ConstantValue is { HasValue: true, Value: string pattern } && RegexPatternSubset.Accepts(pattern),
                1 => argument.Value.ConstantValue is { HasValue: true, Value: int options } && (options & ~AdmittedRegexOptions) == 0,
                _ => IsAcceptedMatchTimeout(argument.Value, compilation)
            };
            if (!accepted)
            { return false; }
        }
        return true;
    }

    // IgnoreCase, Multiline, ExplicitCapture, Compiled, Singleline and
    // CultureInvariant. The others change the syntax the pattern is read with,
    // or make the constructor refuse constructs.
    private const int AdmittedRegexOptions = 1 | 2 | 4 | 8 | 16 | 512;

    // The framework's Regex. Its own assembly is named here rather than with the
    // other framework assemblies, so that admitting it changes nothing else.
    private static bool IsBoundRegex(ITypeSymbol? type, Compilation? compilation)
    {
        return type is INamedTypeSymbol named &&
            compilation?.GetTypeByMetadataName("System.Text.RegularExpressions.Regex") is { DeclaringSyntaxReferences.IsEmpty: true } bound &&
            SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, bound) &&
            (IsFrameworkSymbol(bound) || bound.ContainingAssembly.Identity is { Name: "System.Text.RegularExpressions" } identity &&
                identity.PublicKeyToken.SequenceEqual(MicrosoftToken));
    }

    // An infinite timeout, or a constant TimeSpan of at least one millisecond and
    // at most int.MaxValue - 1 milliseconds.
    private static bool IsAcceptedMatchTimeout(IOperation value, Compilation? compilation)
    {
        if (value is IFieldReferenceOperation { Field: { IsStatic: true } field })
        {
            return field.Name == "InfiniteMatchTimeout" && IsBoundRegex(field.ContainingType, compilation) ||
                field.Name == "InfiniteTimeSpan" && IsBoundFrameworkType(field.ContainingType, "System.Threading.Timeout", compilation);
        }
        if (value is not IInvocationOperation { Instance: null } call || !IsConstantTimeSpan(call, compilation) ||
            call.Arguments[0].Value.ConstantValue.Value is not { } constant)
        { return false; }
        var unit = call.TargetMethod.Name switch
        {
            "FromDays" => 86_400_000d,
            "FromHours" => 3_600_000d,
            "FromMinutes" => 60_000d,
            "FromSeconds" => 1_000d,
            _ => 1d
        };
        var milliseconds = Convert.ToDouble(constant, System.Globalization.CultureInfo.InvariantCulture) * unit;
        return milliseconds >= 1 && milliseconds <= int.MaxValue - 1;
    }

    // `"..."` converted to ReadOnlySpan<char> by the framework conversion.
    private static bool IsConstantSpan(IOperation value, Compilation? compilation)
    {
        return value is IConversionOperation { Operand.ConstantValue: { HasValue: true, Value: string { Length: <= MaximumSearchValuesLength } } } &&
            IsStringSpan(value, compilation);
    }

    // A string converted to ReadOnlySpan<char> by the framework conversion,
    // whose characters nothing can write through the span.
    internal static bool IsStringSpan(IOperation value, Compilation? compilation)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        // Before C# 14 the conversion calls String's implicit operator; C# 14
        // makes it a built-in span conversion that the compiler emits as the
        // same call.
        return value is IConversionOperation
        {
            Operand.Type.SpecialType: SpecialType.System_String,
            Type: INamedTypeSymbol { Arity: 1 } span
        } conversion && conversion.Conversion.IsImplicit &&
            span.TypeArguments[0].SpecialType == SpecialType.System_Char && IsBoundFrameworkType(span, "System.ReadOnlySpan`1", compilation) &&
            (conversion.OperatorMethod is null || conversion.OperatorMethod is { Name: "op_Implicit" } method &&
                IsBoundFrameworkType(method.ContainingType, "System.String", compilation));
    }

    // Fixed framework sentinel fields that read no ambient state.
    private static bool IsFrameworkSentinelField(IFieldSymbol field, Compilation? compilation)
    {
        return field.Name switch
        {
            "Zero" => IsBoundFrameworkType(field.ContainingType, "System.TimeSpan", compilation),
            "MinValue" or "MaxValue" => IsBoundFrameworkType(field.ContainingType, "System.TimeSpan", compilation) ||
                IsBoundFrameworkType(field.ContainingType, "System.DateTime", compilation) ||
                IsBoundFrameworkType(field.ContainingType, "System.DateTimeOffset", compilation),
            "UnixEpoch" => IsBoundFrameworkType(field.ContainingType, "System.DateTime", compilation) ||
                IsBoundFrameworkType(field.ContainingType, "System.DateTimeOffset", compilation),
            "Empty" => IsBoundFrameworkType(field.ContainingType, "System.Guid", compilation),
            _ => false
        };
    }

    // `GC.AllocateUninitializedArray<T>(length)` (with `pinned: false`) for a
    // bounded non-negative constant length. Caller checks that `elementType` loads.
    internal static bool IsUninitializedArrayAllocation(IInvocationOperation invocation, out ITypeSymbol? elementType)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        elementType = null;
        var compilation = invocation.SemanticModel?.Compilation;
        if (invocation is not
            {
                Instance: null,
                Arguments.Length: 2,
                TargetMethod: { IsStatic: true, IsGenericMethod: true, TypeArguments.Length: 1 } method
            } || !IsBoundFrameworkType(method.ContainingType, "System.GC", compilation) ||
            method.OriginalDefinition.GetDocumentationCommentId() != AllocateUninitializedArray)
        { return false; }
        var lengthArg = invocation.Arguments[0];
        var pinnedArg = invocation.Arguments[1];
        var target = method.TypeArguments[0];
        var limit = target.SpecialType is SpecialType.System_Byte or SpecialType.System_SByte
            ? MaximumUninitializedByteArrayLength : MaximumUninitializedElementCount;
        if (lengthArg is not { ArgumentKind: ArgumentKind.Explicit, Parameter: { RefKind: RefKind.None, Ordinal: 0 }, Value.ConstantValue: { HasValue: true, Value: int length } } ||
            length < 0 || length > limit ||
            pinnedArg is not { ArgumentKind: ArgumentKind.DefaultValue or ArgumentKind.Explicit, Parameter: { RefKind: RefKind.None, Ordinal: 1 }, Value.ConstantValue: { HasValue: true, Value: false } })
        { return false; }
        elementType = target;
        return true;
    }

    // The framework type the compilation binds to metadataName.
    internal static bool IsBoundFrameworkType(ITypeSymbol? type, string metadataName, Compilation? compilation)
    {
        metadataName = RepositoryParameterGuard.NotNull(metadataName, nameof(metadataName));
        return type is INamedTypeSymbol named && compilation?.GetTypeByMetadataName(metadataName) is { } bound &&
            SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, bound) && IsFrameworkSymbol(bound);
    }

    // A top-level type's metadata name with its namespace.
    private static string MetadataFullName(INamedTypeSymbol type)
    {
        var name = type.MetadataName;
        for (var space = type.ContainingNamespace; space is { IsGlobalNamespace: false }; space = space.ContainingNamespace)
        { name = space.Name + "." + name; }
        return name;
    }

    // System.Console also defines an internal EncodingExtensions. Use the
    // selected symbol's assembly rather than a compilation-wide name lookup.
    internal static bool IsFrameworkEncodingExtensions(INamedTypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return type is { ContainingAssembly.Name: "System.Memory", ContainingType: null } &&
            MetadataFullName(type) == "System.Text.EncodingExtensions" && IsFrameworkSymbol(type);
    }

    internal static bool IsFrameworkTaskFacade(INamedTypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return type is { Name: "Task", TypeKind: TypeKind.Class, ContainingAssembly.Name: "System.Threading.Tasks" } &&
            IsFrameworkSymbol(type);
    }

    private static bool IsFrameworkSymbol(ISymbol symbol)
    {
        if (!symbol.DeclaringSyntaxReferences.IsEmpty)
        { return false; }
        var identity = symbol.ContainingAssembly.Identity;
        return identity.Name switch
        {
            "System.Private.CoreLib" => identity.PublicKeyToken.SequenceEqual(CoreLibToken),
            "mscorlib" or "System.IO.Compression.Brotli" => identity.PublicKeyToken.SequenceEqual(EcmaToken),
            // Reference packs declare Thread in its own assembly rather than CoreLib.
            "System.Threading.Thread" when symbol is INamedTypeSymbol thread && MetadataFullName(thread) == identity.Name =>
                identity.PublicKeyToken.SequenceEqual(MicrosoftToken),
            // The reference assemblies of AsyncLocal and SemaphoreSlim, and of
            // UTF8Encoding.
            "System.Runtime" or "System.Linq" or "System.Collections" or "System.Collections.Concurrent" or "System.Threading" or "System.Net.Http" or
                "System.Threading.Tasks" or
                "System.Text.Encoding.Extensions" =>
                identity.PublicKeyToken.SequenceEqual(MicrosoftToken),
            // netstandard and SearchValues' reference assembly.
            "System.Memory" or "System.Text.Json" or "netstandard" => identity.PublicKeyToken.SequenceEqual(NetStandardToken),
            _ => false
        };
    }
}
