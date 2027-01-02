using System.Runtime.CompilerServices;

namespace SharpProof.Frontend;

internal static class CompilerIdentityBridge
{
    internal static bool IsClosedSealedReferenceType(ITypeSymbol type, CancellationToken cancellationToken)
    {
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsSealed: true, IsStatic: false, SpecialType: SpecialType.None })
        { return false; }
        return IsClosedReferenceType(type, cancellationToken);
    }

    internal static bool IsClosedReferenceType(ITypeSymbol type, CancellationToken cancellationToken)
    {
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsStatic: false, SpecialType: SpecialType.None })
        { return false; }
        var remainingWork = 4096;
        var visited = ImmutableDictionary.CreateBuilder<ITypeSymbol, bool>(SymbolEqualityComparer.Default);
        bool Closed(ITypeSymbol current, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (current.TypeKind == TypeKind.Error || depth > 64 || --remainingWork < 0)
            { return false; }
            if (visited.TryGetValue(current, out var closed))
            { return closed; }
            if (current is IArrayTypeSymbol array)
            { closed = Closed(array.ElementType, depth + 1); }
            else
            {
                closed = current is INamedTypeSymbol named && !named.IsUnboundGenericType &&
                    named.TypeArguments.All(argument => Closed(argument, depth + 1)) &&
                    (named.ContainingType == null || Closed(named.ContainingType, depth + 1));
            }
            visited[current] = closed;
            return closed;
        }
        return Closed(type, 0);
    }

    public static IrIdentityId InternSymbol(
        IrFactory factory,
        ISymbol symbol)
    {
        factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        symbol = ArgumentNullGuard.NotNull(symbol, nameof(symbol));

        if (symbol is ITypeSymbol type)
        { return InternType(factory, type); }

        return factory.InternExternalIdentity<ISymbol>(
            symbol,
            SymbolEqualityComparer.Default);
    }

    public static IrIdentityId InternType(
        IrFactory factory,
        ITypeSymbol type)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return factory.InternExternalIdentity<ITypeSymbol>(type, RuntimeTypeComparer.Instance);
    }

    internal static bool? DerivesAtRuntime(ITypeSymbol? type, ITypeSymbol? ancestor)
    {
        if (ancestor == null)
        { return false; }
        var incomplete = false;
        for (var current = type; current != null; current = current.BaseType)
        {
            if (RuntimeTypeComparer.Compare(current, ancestor, out var limited))
            { return true; }
            incomplete |= limited;
        }
        return incomplete ? null : false;
    }

    internal static bool SameRuntimeType(ITypeSymbol left, ITypeSymbol right)
    {
        left = ArgumentNullGuard.NotNull(left, nameof(left));
        right = ArgumentNullGuard.NotNull(right, nameof(right));
        var same = RuntimeTypeComparer.Compare(left, right, out var incomplete);
        return same || incomplete;
    }

    private sealed class RuntimeTypeComparer : IEqualityComparer<ITypeSymbol>
    {
        internal static readonly RuntimeTypeComparer Instance = new();
        public bool Equals(ITypeSymbol? left, ITypeSymbol? right)
        { return Compare(left, right, out _); }

        internal static bool Compare(ITypeSymbol? left, ITypeSymbol? right, out bool incomplete)
        {
            var remaining = 4096;
            var limited = false;
            bool Equal(ITypeSymbol? a, ITypeSymbol? b, int depth)
            {
                // Identical instances are equal under the default comparer
                // too; answering here keeps a bucket scan from paying a
                // full structural comparison for a repeated intern.
                if (ReferenceEquals(a, b))
                { return true; }
                if (SymbolEqualityComparer.Default.Equals(a, b))
                { return true; }
                if (a == null || b == null)
                { return false; }
                if (depth > 64 || --remaining < 0)
                { limited = true; return false; }
                if (a is INamedTypeSymbol { IsTupleType: true, TupleUnderlyingType: { } firstTuple })
                { a = firstTuple; }
                if (b is INamedTypeSymbol { IsTupleType: true, TupleUnderlyingType: { } secondTuple })
                { b = secondTuple; }
                if (a.TypeKind == TypeKind.Dynamic && b.SpecialType == SpecialType.System_Object ||
                    b.TypeKind == TypeKind.Dynamic && a.SpecialType == SpecialType.System_Object)
                { return true; }
                if (a is IArrayTypeSymbol firstArray && b is IArrayTypeSymbol secondArray)
                { return firstArray.Rank == secondArray.Rank && firstArray.IsSZArray == secondArray.IsSZArray && Equal(firstArray.ElementType, secondArray.ElementType, depth + 1); }
                if (a is IPointerTypeSymbol firstPointer && b is IPointerTypeSymbol secondPointer)
                { return Equal(firstPointer.PointedAtType, secondPointer.PointedAtType, depth + 1); }
                if (a is IFunctionPointerTypeSymbol firstFunctionPointer && b is IFunctionPointerTypeSymbol secondFunctionPointer)
                {
                    // Function pointers carry no named identity to compare by
                    // original definition, so (like data pointers above) the
                    // runtime type is exactly its signature: calling
                    // convention, unmanaged convention types as a multiset,
                    // and each parameter/return ref-kind + type. GetHashCode
                    // below hashes these identical sub-steps.
                    var firstSignature = firstFunctionPointer.Signature;
                    var secondSignature = secondFunctionPointer.Signature;
                    if (firstSignature.CallingConvention != secondSignature.CallingConvention ||
                        firstSignature.IsVararg != secondSignature.IsVararg ||
                        firstSignature.RefKind != secondSignature.RefKind ||
                        firstSignature.Parameters.Length != secondSignature.Parameters.Length ||
                        firstSignature.UnmanagedCallingConventionTypes.Length !=
                            secondSignature.UnmanagedCallingConventionTypes.Length ||
                        !Equal(firstSignature.ReturnType, secondSignature.ReturnType, depth + 1))
                    { return false; }
                    for (var index = 0; index < firstSignature.Parameters.Length; index++)
                    {
                        var firstParameter = firstSignature.Parameters[index];
                        var secondParameter = secondSignature.Parameters[index];
                        if (firstParameter.RefKind != secondParameter.RefKind ||
                            !Equal(firstParameter.Type, secondParameter.Type, depth + 1))
                        { return false; }
                    }
                    var matched = new bool[secondSignature.UnmanagedCallingConventionTypes.Length];
                    foreach (var convention in firstSignature.UnmanagedCallingConventionTypes)
                    {
                        var found = false;
                        for (var index = 0; index < secondSignature.UnmanagedCallingConventionTypes.Length; index++)
                        {
                            if (!matched[index] &&
                                Equal(convention, secondSignature.UnmanagedCallingConventionTypes[index], depth + 1))
                            {
                                matched[index] = true;
                                found = true;
                                break;
                            }
                        }
                        if (!found)
                        { return false; }
                    }
                    return true;
                }
                if (a is not INamedTypeSymbol first || b is not INamedTypeSymbol second ||
                    !SymbolEqualityComparer.Default.Equals(first.OriginalDefinition, second.OriginalDefinition) ||
                    first.TypeArguments.Length != second.TypeArguments.Length || !Equal(first.ContainingType, second.ContainingType, depth + 1))
                { return false; }
                for (var index = 0; index < first.TypeArguments.Length; index++)
                {
                    if (!Equal(first.TypeArguments[index], second.TypeArguments[index], depth + 1))
                    { return false; }
                }
                return true;
            }
            var result = Equal(left, right, 0);
            incomplete = limited;
            return result;
        }

        public int GetHashCode(ITypeSymbol type)
        {
            type = ArgumentNullGuard.NotNull(type, nameof(type));
            var remaining = 4096;
            return HashType(type, 0, ref remaining);
        }

        // Hashes exactly the sub-steps Compare compares for every type kind:
        // tuple unwrapping, dynamic/object equivalence, array rank + SZ-ness
        // + element type, pointer pointee type, function-pointer signature,
        // and named original definition + containing type + type arguments.
        // Equal types therefore hash equally. The shared remaining-work
        // budget mirrors Compare's, so deeply nested types cannot explode
        // the walk; exhaustion is deterministic for structurally equal types.
        private static int HashType(ITypeSymbol type, int depth, ref int remaining)
        {
            type = ArgumentNullGuard.NotNull(type, nameof(type));
            if (depth > 64 || --remaining < 0)
            { return (int)TypeKind.FunctionPointer; }
            if (type is INamedTypeSymbol { IsTupleType: true, TupleUnderlyingType: { } tuple })
            { type = tuple; }
            if (type.TypeKind == TypeKind.Dynamic || type.SpecialType == SpecialType.System_Object)
            { return (int)SpecialType.System_Object; }
            return type switch
            {
                INamedTypeSymbol named => HashNamed(named, depth, ref remaining),
                IArrayTypeSymbol array => HashArray(array, depth, ref remaining),
                IPointerTypeSymbol pointer => unchecked(((int)TypeKind.Pointer * 31) +
                    HashType(pointer.PointedAtType, depth + 1, ref remaining)),
                IFunctionPointerTypeSymbol functionPointer => HashFunctionPointer(functionPointer.Signature, depth, ref remaining),
                _ => SymbolEqualityComparer.Default.GetHashCode(type)
            };
        }

        private static int HashNamed(INamedTypeSymbol named, int depth, ref int remaining)
        {
            var hash = SymbolEqualityComparer.Default.GetHashCode(named.OriginalDefinition);
            hash = unchecked((hash * 31) +
                (named.ContainingType == null ? 0 : HashType(named.ContainingType, depth + 1, ref remaining)));
            foreach (var argument in named.TypeArguments)
            {
                hash = unchecked((hash * 31) + HashType(argument, depth + 1, ref remaining));
            }
            return hash;
        }

        private static int HashArray(IArrayTypeSymbol array, int depth, ref int remaining)
        {
            // Mix every jagged dimension iteratively, avoiding recursion for
            // the array chain while charging each nested array to the budget.
            var hash = (int)TypeKind.Array;
            var current = array;
            while (current.ElementType is IArrayTypeSymbol nested)
            {
                hash = unchecked(hash * 31 + current.Rank * 2 + (current.IsSZArray ? 1 : 0));
                if (--remaining < 0)
                { return unchecked(hash * 31 + (int)TypeKind.FunctionPointer); }
                current = nested;
            }
            hash = unchecked(hash * 31 + current.Rank * 2 + (current.IsSZArray ? 1 : 0));
            return unchecked(hash * 31 + HashType(current.ElementType, depth + 1, ref remaining));
        }

        // Hashes exactly the sub-steps Compare's function-pointer case
        // compares: convention, vararg, return ref-kind + type, parameter
        // ref-kinds + types, and convention types as an order-insensitive
        // sum. Equal function pointers therefore hash equally.
        private static int HashFunctionPointer(IMethodSymbol signature, int depth, ref int remaining)
        {
            var hash = (int)TypeKind.FunctionPointer;
            hash = unchecked((hash * 31) + (int)signature.CallingConvention);
            hash = unchecked((hash * 31) + (signature.IsVararg ? 1 : 0));
            hash = unchecked((hash * 31) + (int)signature.RefKind);
            hash = unchecked((hash * 31) + HashType(signature.ReturnType, depth + 1, ref remaining));
            foreach (var parameter in signature.Parameters)
            {
                hash = unchecked((hash * 31) + (int)parameter.RefKind);
                hash = unchecked((hash * 31) + HashType(parameter.Type, depth + 1, ref remaining));
            }
            var conventions = 0;
            foreach (var convention in signature.UnmanagedCallingConventionTypes)
            {
                conventions = unchecked(conventions + HashType(convention, depth + 1, ref remaining));
            }
            hash = unchecked((hash * 31) + signature.UnmanagedCallingConventionTypes.Length);
            return unchecked((hash * 31) + conventions);
        }
    }

    internal static IrIdentityId InternOperation(
        IrFactory factory,
        IOperation operation,
        ISymbol? symbol,
        bool isPure)
    {
        factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        operation = ArgumentNullGuard.NotNull(operation, nameof(operation));

        if (symbol != null)
        {
            return InternSymbol(factory, symbol);
        }

        if (isPure)
        {
            return factory.InternExternalIdentity(
                CreateSemanticOperationIdentity(factory, operation),
                OperationSemanticIdentityComparer.Instance);
        }

        return factory.InternExternalIdentity(
            operation,
            ReferenceComparer<IOperation>.Instance);
    }

    internal static bool IsIntrinsicSequenceLength(
        IPropertyReferenceOperation property)
    {
        if (property.Instance == null ||
            !property.Arguments.IsDefaultOrEmpty)
        {
            return false;
        }

        var definition = property.Property.OriginalDefinition;
        if (definition is not
            {
                IsStatic: false,
                IsIndexer: false,
                GetMethod: not null,
                SetMethod: null,
                Parameters.IsEmpty: true
            })
        {
            return false;
        }

        if (property.Instance.Type?.SpecialType ==
            SpecialType.System_String)
        {
            return definition.ContainingType.SpecialType ==
                    SpecialType.System_String &&
                definition.MetadataName == "Length" &&
                definition.Type.SpecialType == SpecialType.System_Int32;
        }

        if (property.Instance.Type is not IArrayTypeSymbol)
        {
            return false;
        }

        return definition.ContainingType.SpecialType ==
            SpecialType.System_Array &&
            (definition.MetadataName == "Length" &&
             definition.Type.SpecialType == SpecialType.System_Int32 ||
             definition.MetadataName == "LongLength" &&
             definition.Type.SpecialType == SpecialType.System_Int64);
    }

    internal static bool IsSupportedValueDomain(ITypeSymbol? type)
    {
        if (type is IArrayTypeSymbol array)
        {
            return IsSupportedValueDomain(array.ElementType);
        }
        if (type == null || type.TypeKind == TypeKind.Error)
        {
            return false;
        }
        if (type.TypeKind is TypeKind.TypeParameter || CSharpOperationSemantics.IsPointerType(type))
        {
            return false;
        }
        if (type.IsReferenceType)
        {
            return true;
        }
        return type.SpecialType == SpecialType.System_Boolean ||
            CSharpOperationSemantics.IsSupportedInteger(type.SpecialType);
    }

    internal static ITypeSymbol? GetNullableUnderlyingType(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol
        {
            OriginalDefinition.SpecialType: SpecialType.System_Nullable_T,
            TypeArguments.Length: 1
        } nullable
            ? nullable.TypeArguments[0]
            : null;
    }

    private static OperationSemanticIdentity CreateSemanticOperationIdentity(
        IrFactory factory,
        IOperation operation)
    {
        var binary = operation as IBinaryOperation;
        var unary = operation as IUnaryOperation;
        var conversion = operation as IConversionOperation;
        return new(
            operation.Kind,
            operation.Type == null
                ? default
                : InternType(factory, operation.Type),
            operation switch
            {
                ITypeOfOperation typeOf =>
                    InternType(factory, typeOf.TypeOperand),
                ISizeOfOperation sizeOf =>
                    InternType(factory, sizeOf.TypeOperand),
                _ => default
            },
            binary?.OperatorKind,
            unary?.OperatorKind,
            (operation as IInstanceReferenceOperation)?.ReferenceKind,
            binary?.IsChecked ?? unary?.IsChecked ?? conversion?.IsChecked ?? false,
            binary?.IsLifted ?? unary?.IsLifted ?? false,
            conversion?.IsTryCast ?? false,
            UnsupportedConstantIdentity(operation));
    }

    private static string? UnsupportedConstantIdentity(IOperation operation)
    {
        if (!operation.ConstantValue.HasValue)
        {
            return null;
        }
        return operation.ConstantValue.Value switch
        {
            null => "N",
            IFormattable formattable => "V:" + formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            object value => "V:" + value.ToString()
        };
    }

    private static readonly ConditionalWeakTable<ISymbol, string> s_symbolDisplays = new();

    public static string CreateSymbolDisplay(ISymbol? symbol)
    {
        if (symbol == null)
        {
            return "<operation>";
        }
        if (s_symbolDisplays.TryGetValue(symbol, out var cached))
        {
            return cached;
        }
        var created = AssemblyIdentity(symbol.ContainingAssembly) + "::" + SymbolReference(symbol);
        return s_symbolDisplays.GetValue(symbol, _ => created);
    }

    private static readonly ConditionalWeakTable<ITypeSymbol, string> s_typeDisplays = new();

    public static string CreateTypeDisplay(ITypeSymbol? type)
    {
        if (type == null)
        {
            return "<no-type>";
        }
        if (s_typeDisplays.TryGetValue(type, out var cached))
        {
            return cached;
        }
        var created = AssemblyIdentity(type.ContainingAssembly) + "::" + TypeReference(type);
        return s_typeDisplays.GetValue(type, _ => created);
    }

    private static string AssemblyIdentity(IAssemblySymbol? assembly)
    {
        return assembly?.Identity.ToString() ?? "<no-assembly>";
    }

    private static string SymbolReference(ISymbol symbol)
    {
        return CreateReference(
            symbol,
            DocumentationCommentId.CreateDeclarationId);
    }

    private static string TypeReference(ITypeSymbol type)
    {
        if (type is IPointerTypeSymbol pointer)
        {
            return CreateTypeDisplay(pointer.PointedAtType) + "*";
        }
        if (type is IFunctionPointerTypeSymbol functionPointer)
        {
            var signature = functionPointer.Signature;
            var conventions = signature.UnmanagedCallingConventionTypes.IsEmpty
                ? string.Empty
                : "[" + string.Join(",", signature.UnmanagedCallingConventionTypes
                    .Select(CreateTypeDisplay).OrderBy(static name => name, StringComparer.Ordinal)) + "]";
            var parameters = string.Join(",", signature.Parameters.Select(static parameter =>
                (parameter.RefKind == RefKind.None ? string.Empty : parameter.RefKind + " ") +
                CreateTypeDisplay(parameter.Type)));
            var returnPrefix = signature.RefKind == RefKind.None ? string.Empty : signature.RefKind + " ";
            return "delegate*:" + signature.CallingConvention + conventions + "<" + parameters +
                (parameters.Length == 0 ? string.Empty : ",") + returnPrefix + CreateTypeDisplay(signature.ReturnType) + ">";
        }
        if (type is IArrayTypeSymbol array &&
            (ContainsPointerOrFunctionPointer(array.ElementType) ||
                DocumentationCommentId.CreateReferenceId(array) is not { Length: > 0 }))
        {
            return CreateTypeDisplay(array.ElementType) + "[" + new string(',', array.Rank - 1) + "]";
        }
        return CreateReference(
            type,
            DocumentationCommentId.CreateReferenceId);
    }

    private static bool ContainsPointerOrFunctionPointer(ITypeSymbol type)
    {
        return type switch
        {
            _ when CSharpOperationSemantics.IsPointerType(type) => true,
            IArrayTypeSymbol array => ContainsPointerOrFunctionPointer(array.ElementType),
            INamedTypeSymbol named => named.TypeArguments.Any(ContainsPointerOrFunctionPointer) ||
                named.ContainingType != null && ContainsPointerOrFunctionPointer(named.ContainingType),
            _ => false
        };
    }

    private static string CreateReference<T>(
        T symbol,
        Func<T, string?> createId)
        where T : ISymbol
    {
        ArgumentNullGuard.NotNull(symbol, nameof(symbol));
        return createId(symbol) is { Length: > 0 } id
            ? id
            : FallbackReference(symbol);
    }

    private static string FallbackReference(ISymbol symbol)
    {
        var owner = symbol.ContainingSymbol;
        var prefix = owner switch
        {
            null => string.Empty,
            IAssemblySymbol assembly => assembly.Identity.ToString(),
            ITypeSymbol type => TypeReference(type),
            _ => SymbolReference(owner)
        };
        return prefix + "/" + symbol.Kind + ":" + symbol.MetadataName;
    }

    private readonly struct OperationSemanticIdentity(
        OperationKind kind,
        IrIdentityId type,
        IrIdentityId typeOperand,
        BinaryOperatorKind? binaryOperator,
        UnaryOperatorKind? unaryOperator,
        InstanceReferenceKind? instanceReference,
        bool isChecked, bool isLifted, bool isTryCast, string? constantIdentity)
    {
        private readonly (
            OperationKind, IrIdentityId, IrIdentityId,
            BinaryOperatorKind?, UnaryOperatorKind?,
            InstanceReferenceKind?, bool, bool, bool, string?) _value =
            (kind, type, typeOperand, binaryOperator, unaryOperator,
             instanceReference, isChecked, isLifted, isTryCast, constantIdentity);

        internal bool HasSameValue(OperationSemanticIdentity other)
        {
            return _value.Equals(other._value);
        }

        internal int ValueHashCode()
        {
            return _value.GetHashCode();
        }
    }
    private sealed class OperationSemanticIdentityComparer : IEqualityComparer<OperationSemanticIdentity>
    {
        internal static readonly OperationSemanticIdentityComparer Instance = new();

        public bool Equals(OperationSemanticIdentity left, OperationSemanticIdentity right)
        {
            return left.HasSameValue(right);
        }

        public int GetHashCode(OperationSemanticIdentity value)
        {
            return value.ValueHashCode();
        }
    }

}

internal sealed class ReferenceComparer<T> : IEqualityComparer<T>
    where T : class
{
    internal static ReferenceComparer<T> Instance { get; } = new();

    public bool Equals(T? x, T? y)
    {
        return ReferenceEquals(x, y);
    }

    public int GetHashCode(T obj)
    {
        obj = RepositoryParameterGuard.NotNull(obj, nameof(obj));
        return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }
}
