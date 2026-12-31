namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    private const int MaximumSearchValuesLength = 1 << 16;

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
        "M:System.Guid.#ctor(System.String)",
        "M:System.Guid.#ctor(System.Int32,System.Int16,System.Int16,System.Byte,System.Byte,System.Byte,System.Byte,System.Byte,System.Byte,System.Byte,System.Byte)",
        "M:System.Guid.#ctor(System.UInt32,System.UInt16,System.UInt16,System.Byte,System.Byte,System.Byte,System.Byte,System.Byte,System.Byte,System.Byte,System.Byte)",
        "M:System.Version.#ctor(System.String)",
        "M:System.Net.Http.HttpMethod.#ctor(System.String)",
        "M:System.Net.Http.HttpRequestOptionsKey`1.#ctor(System.String)",
        "M:System.Net.Mime.ContentType.#ctor(System.String)",
        "M:System.Text.RegularExpressions.Regex.#ctor(System.String)",
        "M:System.Text.RegularExpressions.Regex.#ctor(System.String,System.Text.RegularExpressions.RegexOptions)",
        "M:System.Text.RegularExpressions.Regex.#ctor(System.String,System.Text.RegularExpressions.RegexOptions,System.TimeSpan)");

    private const string SearchValuesCreate = "M:System.Buffers.SearchValues.Create(System.ReadOnlySpan{System.Char})";
    private const string AllocateUninitializedArray = "M:System.GC.AllocateUninitializedArray``1(System.Int32,System.Boolean)";
    private const int MaximumUninitializedByteArrayLength = 1 << 19;
    private const int MaximumUninitializedElementCount = 1 << 16;

    internal static InitializationEffect? FrameworkInitializerValue(IOperation value)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        var compilation = value.SemanticModel?.Compilation;
        switch (value)
        {
            case IFieldReferenceOperation { Instance: null, Field: { IsStatic: true, Name: "Empty" } field }
                when IsBoundFrameworkType(field.ContainingType, "System.String", compilation):
                return InitializationEffect.None;
            case IPropertyReferenceOperation { Instance: null, Property: { IsStatic: true, Name: "NewLine" } property }
                when IsBoundFrameworkType(property.ContainingType, "System.Environment", compilation):
                return InitializationEffect.None;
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
            case IPropertyReferenceOperation
            {
                Instance.ConstantValue: { HasValue: true, Value: string },
                Arguments.IsEmpty: true,
                Property: { IsStatic: false, Name: "Length", ContainingType.SpecialType: SpecialType.System_String }
            }:
                return InitializationEffect.None;
            case IPropertyReferenceOperation
            {
                Instance: IFieldReferenceOperation { Instance: null, Field: { IsStatic: true } dateField },
                Arguments.IsEmpty: true,
                Property: { IsStatic: false, Name: "Date" } dateProperty
            } when IsBoundFrameworkType(dateProperty.ContainingType, "System.DateTime", compilation) &&
                IsFrameworkSentinelField(dateField, compilation):
                return InitializationEffect.None;
            case IPropertyReferenceOperation { Instance: null, Arguments.IsEmpty: true, Property: { IsStatic: true, Name: "CompletedTask" } property }
                when IsBoundFrameworkType(property.ContainingType, "System.Threading.Tasks.Task", compilation):
                return InitializationEffect.FreshValues;
            case IPropertyReferenceOperation { Instance: null, Arguments.IsEmpty: true, Property: { IsStatic: true, Name: "CompletedTask" } property }
                when IsBoundFrameworkType(property.ContainingType, "System.Threading.Tasks.ValueTask", compilation):
                return InitializationEffect.None;
            case IPropertyReferenceOperation { Instance: null, Arguments.IsEmpty: true, Property: { IsStatic: true, Name: "Default" } property }
                when IsBoundFrameworkType(property.ContainingType, "System.Threading.Tasks.TaskScheduler", compilation):
                return InitializationEffect.FreshValues;
            case IPropertyReferenceOperation
            {
                Instance: null, Arguments.IsEmpty: true,
                Property: { IsStatic: true, Name: "Get" or "Post" or "Put" or "Delete" or "Head" or "Options" or "Trace" or "Patch" or "Connect" } property
            } when IsBoundFrameworkType(property.ContainingType, "System.Net.Http.HttpMethod", compilation):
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

    internal static InitializationEffect? ExtendedFrameworkValue(IOperation value)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        var compilation = value.SemanticModel?.Compilation;
        return value is IInvocationOperation { Instance: null } call && (IsConstantTimeSpan(call, compilation) ||
            IsConstantTaskResult(call, compilation) || IsZeroTaskDelay(call, compilation))
            ? InitializationEffect.FreshValues : null;
    }

    private static bool IsZeroTaskDelay(IInvocationOperation invocation, Compilation? compilation)
    {
        return invocation.TargetMethod is { IsStatic: true, Name: "Delay", Parameters.Length: 1 } method &&
            method.Parameters[0].Type.SpecialType == SpecialType.System_Int32 &&
            invocation.Arguments.Length == 1 &&
            invocation.Arguments[0] is { ArgumentKind: ArgumentKind.Explicit, Parameter.RefKind: RefKind.None, Value.ConstantValue: { HasValue: true, Value: 0 } } &&
            IsBoundFrameworkType(method.ContainingType, "System.Threading.Tasks.Task", compilation);
    }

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

    private static bool IsConstantTaskResult(IInvocationOperation invocation, Compilation? compilation)
    {
        return invocation.TargetMethod is { IsStatic: true, Name: "FromResult", TypeArguments.Length: 1 } method &&
            method.TypeArguments[0].SpecialType != SpecialType.None && invocation.Arguments.Length == 1 &&
            invocation.Arguments[0] is { ArgumentKind: ArgumentKind.Explicit, Parameter.RefKind: RefKind.None, Value.ConstantValue.HasValue: true } &&
            IsBoundFrameworkType(method.ContainingType, "System.Threading.Tasks.Task", compilation);
    }

    private static bool IsSmallNumber(Optional<object?> constant)
    {
        return constant.HasValue && constant.Value is int or long or double or float &&
            Math.Abs(Convert.ToDouble(constant.Value, System.Globalization.CultureInfo.InvariantCulture)) <= MaximumTimeSpanUnits;
    }

    internal static bool IsFrameworkValueCreation(IObjectCreationOperation creation, out INamedTypeSymbol? type,
        out ImmutableArray<IOperation> delegates)
    { return IsFrameworkValueCreation(creation, creation.SemanticModel?.Compilation, out type, out delegates); }

    internal static bool IsFrameworkValueCreation(IObjectCreationOperation creation, Compilation? compilation,
        out INamedTypeSymbol? type, out ImmutableArray<IOperation> delegates)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        compilation ??= creation.SemanticModel?.Compilation;
        type = creation.Type as INamedTypeSymbol;
        delegates = ImmutableArray<IOperation>.Empty;
        if (creation.Initializer != null || creation.Constructor is not { } constructor || type == null ||
            constructor.OriginalDefinition.GetDocumentationCommentId() is not { } id || !InitializerValueConstructors.Contains(id))
        { return false; }
        if (id.StartsWith("M:System.Text.RegularExpressions.Regex.", StringComparison.Ordinal))
        { return IsBoundRegex(type, compilation) && IsConstantRegex(creation); }
        if (!IsBoundFrameworkType(type, MetadataFullName(type.OriginalDefinition), compilation) ||
            !creation.Arguments.All(static argument => argument is { ArgumentKind: ArgumentKind.Explicit, Parameter.RefKind: RefKind.None }))
        { return false; }
        var stored = ImmutableArray.CreateBuilder<IOperation>();
        var counts = new List<int>();
        var numbers = new List<long>();
        var texts = new List<string>();
        foreach (var argument in creation.Arguments)
        {
            var parameter = argument.Parameter!;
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
            var accepted = parameter.Type.TypeKind == TypeKind.Enum ? constant is 0 or 1 or 2
                : parameter.Type.SpecialType == SpecialType.System_Boolean ? constant is bool
                : parameter.Type.SpecialType == SpecialType.System_Int64 ? constant is int or long
                : parameter.Type.SpecialType == SpecialType.System_String ? constant is string
                : parameter.Type.SpecialType is SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Byte or SpecialType.System_UInt32
                    ? constant is short or ushort or byte or uint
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
        if (id.StartsWith("M:System.Threading.SemaphoreSlim", StringComparison.Ordinal) &&
            (counts[0] < 0 || counts.Count == 2 && (counts[1] < 1 || counts[0] > counts[1])))
        { return false; }
        delegates = stored.ToImmutable();
        return true;
    }

    private static bool NumbersAreAccepted(string id, List<long> numbers)
    {
        if (id.StartsWith("M:System.Collections.BitArray.", StringComparison.Ordinal))
        { return numbers.Count == 1 && numbers[0] >= 0 && numbers[0] <= MaximumUninitializedElementCount; }
        if (id.StartsWith("M:System.Version.", StringComparison.Ordinal))
        { return numbers.All(static number => number >= 0); }
        if (id != DateTimeOffsetConstructor && !id.StartsWith("M:System.DateTime.", StringComparison.Ordinal))
        { return true; }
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

    private static bool TextsAreAccepted(string id, List<string> texts)
    {
        if (texts.Count == 0)
        { return true; }
        if (id.StartsWith("M:System.Version.", StringComparison.Ordinal))
        {
            var parts = texts[0].Split('.');
            return parts.Length is >= 2 and <= 4 && parts.All(static part => part.Length is >= 1 and <= 9 && part.All(static c => c is >= '0' and <= '9'));
        }
        if (id.StartsWith("M:System.Guid.", StringComparison.Ordinal))
        { return Guid.TryParse(texts[0], out _); }
        if (id.StartsWith("M:System.Net.Http.HttpMethod.", StringComparison.Ordinal))
        { return texts[0].Length > 0 && texts[0].All(static c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' || "!#$%&'*+-.^_`|~".IndexOf(c) >= 0); }
        if (id.StartsWith("M:System.Net.Mime.ContentType.", StringComparison.Ordinal))
        { return IsMediaTypeText(texts[0]); }
        return true;
    }

    private static bool IsMediaTypeText(string text)
    {
        var parts = text.Split(';');
        var essence = parts[0].Trim().Split('/');
        if (essence.Length != 2 || essence.Any(static part => !IsToken(part.Trim())))
        { return false; }
        return parts.Skip(1).All(static part =>
        {
            var separator = part.IndexOf('=');
            return separator > 0 && IsToken(part.Substring(0, separator).Trim()) && part.Substring(separator + 1).Trim().Length > 0;
        });

        static bool IsToken(string value)
        {
            return value.Length > 0 && value.All(static c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' || "!#$%&'*+-.^_`|~".IndexOf(c) >= 0);
        }
    }

    private const long MaximumDateTimeTicks = 3155378975999999999L;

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

    private const int AdmittedRegexOptions = 1 | 2 | 4 | 8 | 16 | 512;

    private static bool IsBoundRegex(ITypeSymbol? type, Compilation? compilation)
    {
        return IsBoundNamedType(type, "System.Text.RegularExpressions.Regex", compilation, IsFrameworkOrRegexSymbol);
    }

    private static bool IsFrameworkOrRegexSymbol(INamedTypeSymbol bound)
    {
        return IsFrameworkSymbol(bound) ||
            bound.ContainingAssembly.Identity is { Name: "System.Text.RegularExpressions" } identity &&
            identity.PublicKeyToken.SequenceEqual(MicrosoftToken);
    }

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

    private static bool IsConstantSpan(IOperation value, Compilation? compilation)
    {
        return value is IConversionOperation { Operand.ConstantValue: { HasValue: true, Value: string { Length: <= MaximumSearchValuesLength } } } &&
            IsStringSpan(value, compilation);
    }

    internal static bool IsStringSpan(IOperation value, Compilation? compilation)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        return value is IConversionOperation
        {
            Operand.Type.SpecialType: SpecialType.System_String,
            Type: INamedTypeSymbol { Arity: 1 } span
        } conversion && conversion.Conversion.IsImplicit &&
            span.TypeArguments[0].SpecialType == SpecialType.System_Char && IsBoundFrameworkType(span, "System.ReadOnlySpan`1", compilation) &&
            (conversion.OperatorMethod is null || conversion.OperatorMethod is { Name: "op_Implicit" } method &&
                IsBoundFrameworkType(method.ContainingType, "System.String", compilation));
    }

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
            "InfiniteTimeSpan" => IsBoundFrameworkType(field.ContainingType, "System.Threading.Timeout", compilation),
            "InfiniteMatchTimeout" => IsBoundRegex(field.ContainingType, compilation),
            "Any" or "Loopback" or "Broadcast" or "None" or "IPv6Any" or "IPv6Loopback" or "IPv6None" =>
                IsBoundFrameworkType(field.ContainingType, "System.Net.IPAddress", compilation),
            _ => false
        };
    }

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

    internal static bool IsBoundFrameworkType(ITypeSymbol? type, string metadataName, Compilation? compilation)
    {
        metadataName = RepositoryParameterGuard.NotNull(metadataName, nameof(metadataName));
        return IsBoundNamedType(type, metadataName, compilation, IsFrameworkSymbol);
    }

    private static bool IsBoundNamedType(ITypeSymbol? type, string metadataName, Compilation? compilation,
        Func<INamedTypeSymbol, bool> boundPredicate)
    {
        return type is INamedTypeSymbol named &&
            compilation?.GetTypeByMetadataName(metadataName) is { DeclaringSyntaxReferences.IsEmpty: true } bound &&
            SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, bound) &&
            boundPredicate(bound);
    }

    private static string MetadataFullName(INamedTypeSymbol type)
    {
        var name = type.MetadataName;
        for (var space = type.ContainingNamespace; space is { IsGlobalNamespace: false }; space = space.ContainingNamespace)
        { name = space.Name + "." + name; }
        return name;
    }

    internal static bool IsFrameworkEncodingExtensions(INamedTypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return type is
        {
            Name: "EncodingExtensions", ContainingType: null,
            ContainingAssembly.Name: "System.Memory",
            ContainingNamespace: { Name: "Text", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
        } && IsFrameworkSymbol(type);
    }

    internal static bool IsFrameworkTaskFacade(INamedTypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return type is
        {
            Name: "Task", TypeKind: TypeKind.Class, ContainingType: null,
            ContainingAssembly.Name: "System.Threading.Tasks",
            ContainingNamespace:
            {
                Name: "Tasks",
                ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
            }
        } && IsFrameworkSymbol(type);
    }

    internal static bool IsFrameworkAsyncVoidBuilder(INamedTypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return type is
        {
            Name: "AsyncVoidMethodBuilder",
            Arity: 0,
            TypeKind: TypeKind.Struct,
            ContainingType: null,
            ContainingAssembly.Name: "System.Threading.Tasks",
            ContainingNamespace:
            {
                Name: "CompilerServices",
                ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
            }
        } && IsFrameworkSymbol(type);
    }

    internal static bool IsFrameworkSymbol(ISymbol symbol)
    {
        symbol = RepositoryParameterGuard.NotNull(symbol, nameof(symbol));
        if (!symbol.DeclaringSyntaxReferences.IsEmpty)
        { return false; }
        var identity = symbol.ContainingAssembly.Identity;
        return identity.Name switch
        {
            "System.Private.CoreLib" => identity.PublicKeyToken.SequenceEqual(CoreLibToken),
            "mscorlib" or "System.IO.Compression.Brotli" => identity.PublicKeyToken.SequenceEqual(EcmaToken),
            "System.Threading.Thread" when symbol is INamedTypeSymbol thread && MetadataFullName(thread) == identity.Name =>
                identity.PublicKeyToken.SequenceEqual(MicrosoftToken),
            "System.Runtime.CompilerServices.Unsafe" when symbol is INamedTypeSymbol unsafeType && MetadataFullName(unsafeType) == identity.Name =>
                identity.PublicKeyToken.SequenceEqual(MicrosoftToken),
            "System.Runtime" or "System.Linq" or "System.Collections" or "System.Collections.Concurrent" or "System.Threading" or "System.Net.Http" or
                "System.Net.Primitives" or "System.Threading.Tasks" or
                "System.Text.Encoding.Extensions" =>
                identity.PublicKeyToken.SequenceEqual(MicrosoftToken),
            "System.Memory" or "System.Net.Mail" or "System.Text.Json" or "netstandard" => identity.PublicKeyToken.SequenceEqual(NetStandardToken),
            "System.ValueTuple" when symbol is INamedTypeSymbol
            {
                Name: "ValueTuple",
                ContainingType: null,
                ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true }
            } => identity.PublicKeyToken.SequenceEqual(NetStandardToken),
            _ => false
        };
    }
}
