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
//   `new SemaphoreSlim(initial[, maximum])` over constants that the
//   constructor accepts, `new UTF8Encoding(bool[, bool])` and
//   `new Lazy<T>(factory[, bool or LazyThreadSafetyMode constant])` only
//   store their arguments in a new object. A `Lazy<T>` runs its factory on
//   its first `Value`, which a body decides, not the initializer.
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

    private static readonly ImmutableHashSet<string> InitializerValueConstructors = ImmutableHashSet.Create(StringComparer.Ordinal,
        "M:System.Threading.AsyncLocal`1.#ctor",
        "M:System.Runtime.CompilerServices.ConditionalWeakTable`2.#ctor",
        "M:System.Threading.SemaphoreSlim.#ctor(System.Int32)",
        "M:System.Threading.SemaphoreSlim.#ctor(System.Int32,System.Int32)",
        "M:System.Text.UTF8Encoding.#ctor(System.Boolean)",
        "M:System.Text.UTF8Encoding.#ctor(System.Boolean,System.Boolean)",
        "M:System.Lazy`1.#ctor(System.Func{`0})",
        "M:System.Lazy`1.#ctor(System.Func{`0},System.Boolean)",
        "M:System.Lazy`1.#ctor(System.Func{`0},System.Threading.LazyThreadSafetyMode)");

    private const string SearchValuesCreate = "M:System.Buffers.SearchValues.Create(System.ReadOnlySpan{System.Char})";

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
        return value is IInvocationOperation { Instance: null } timeSpan && IsConstantTimeSpan(timeSpan, value.SemanticModel?.Compilation)
            ? InitializationEffect.FreshValues : null;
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
            if (argument.Parameter is not { RefKind: RefKind.None } parameter || parameter.Ordinal != index)
            { return false; }
            var admitted = index == 0
                ? argument.ArgumentKind == ArgumentKind.Explicit && IsSmallNumber(argument.Value.ConstantValue)
                : argument.ArgumentKind == ArgumentKind.DefaultValue && argument.Value.ConstantValue is { HasValue: true, Value: 0 or 0L };
            if (!admitted)
            { return false; }
        }
        return true;
    }

    private static bool IsSmallNumber(Optional<object?> constant)
    {
        return constant.HasValue && constant.Value switch
        {
            int number => Math.Abs((long)number) <= MaximumTimeSpanUnits,
            long number => number >= -(long)MaximumTimeSpanUnits && number <= (long)MaximumTimeSpanUnits,
            double number => Math.Abs(number) <= MaximumTimeSpanUnits,
            float number => Math.Abs(number) <= MaximumTimeSpanUnits,
            _ => false
        };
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
            constructor.OriginalDefinition.GetDocumentationCommentId() is not { } id || !InitializerValueConstructors.Contains(id) ||
            !IsBoundFrameworkType(type, MetadataFullName(type.OriginalDefinition), creation.SemanticModel?.Compilation))
        { return false; }
        var stored = ImmutableArray.CreateBuilder<IOperation>();
        var counts = new List<int>();
        foreach (var argument in creation.Arguments)
        {
            if (argument.ArgumentKind != ArgumentKind.Explicit || argument.Parameter is not { RefKind: RefKind.None } parameter)
            { return false; }
            if (parameter.Type.TypeKind == TypeKind.Delegate)
            {
                stored.Add(argument.Value);
                continue;
            }
            if (argument.Value.ConstantValue is not { HasValue: true, Value: var constant })
            { return false; }
            // A thread-safety mode is one of three values.
            var accepted = parameter.Type.TypeKind == TypeKind.Enum ? constant is 0 or 1 or 2
                : parameter.Type.SpecialType == SpecialType.System_Boolean ? constant is bool
                : constant is int;
            if (!accepted)
            { return false; }
            if (constant is int count && parameter.Type.TypeKind != TypeKind.Enum)
            { counts.Add(count); }
        }
        // A semaphore refuses a negative initial count, one above its maximum
        // and a maximum below one.
        if (id.StartsWith("M:System.Threading.SemaphoreSlim", StringComparison.Ordinal) &&
            (counts[0] < 0 || counts.Count == 2 && (counts[1] < 1 || counts[0] > counts[1])))
        { return false; }
        delegates = stored.ToImmutable();
        return true;
    }

    // `"..."` converted to ReadOnlySpan<char> by the framework conversion.
    private static bool IsConstantSpan(IOperation value, Compilation? compilation)
    {
        // Before C# 14 the conversion calls String's implicit operator; C# 14
        // makes it a built-in span conversion that the compiler emits as the
        // same call.
        return value is IConversionOperation
        {
            Operand.ConstantValue: { HasValue: true, Value: string { Length: <= MaximumSearchValuesLength } },
            Type: INamedTypeSymbol { Arity: 1 } span
        } conversion && conversion.Conversion.IsImplicit &&
            span.TypeArguments[0].SpecialType == SpecialType.System_Char && IsBoundFrameworkType(span, "System.ReadOnlySpan`1", compilation) &&
            (conversion.OperatorMethod is null || conversion.OperatorMethod is { Name: "op_Implicit" } method &&
                IsBoundFrameworkType(method.ContainingType, "System.String", compilation));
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

    private static bool IsFrameworkSymbol(ISymbol symbol)
    {
        if (!symbol.DeclaringSyntaxReferences.IsEmpty)
        { return false; }
        var identity = symbol.ContainingAssembly.Identity;
        return identity.Name switch
        {
            "System.Private.CoreLib" => identity.PublicKeyToken.SequenceEqual(CoreLibToken),
            "mscorlib" => identity.PublicKeyToken.SequenceEqual(EcmaToken),
            // The reference assemblies of AsyncLocal and SemaphoreSlim, and of
            // UTF8Encoding.
            "System.Runtime" or "System.Linq" or "System.Collections" or "System.Collections.Concurrent" or "System.Threading" or
                "System.Text.Encoding.Extensions" =>
                identity.PublicKeyToken.SequenceEqual(MicrosoftToken),
            // SearchValues' reference assembly.
            "System.Memory" => identity.PublicKeyToken.SequenceEqual(NetStandardToken),
            "netstandard" => identity.PublicKeyToken.SequenceEqual(NetStandardToken),
            _ => false
        };
    }
}
