namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static TotalScalarRule ArrayEmpty(IrFactory factory, IrTypeId type)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        return Exact(factory.EmptyArray(type));
    }

    internal static TotalScalarRule StringConcat(IrFactory factory, IrTerm left, IrTerm right)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        left = RepositoryParameterGuard.NotNull(left, nameof(left));
        right = RepositoryParameterGuard.NotNull(right, nameof(right));
        return Exact(factory.RewriteBinary(IrBinaryOperator.StringConcat, left, right));
    }

    internal static bool IsFrameworkTupleType(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol { IsTupleType: true, TupleElements.Length: >= 2 } tuple &&
            IsFrameworkTupleConstruction(tuple);
    }

    internal static bool IsReferenceDomain(ITypeSymbol? type)
    {
        return type?.SpecialType is SpecialType.System_Object or SpecialType.System_String ||
            type?.TypeKind is TypeKind.Class or TypeKind.Interface or TypeKind.Delegate ||
            type is IArrayTypeSymbol array && array.ElementType is not IArrayTypeSymbol &&
                (IsValueDomainOrDynamic(array.ElementType));
    }

    internal static IConversionOperation? ReferenceUpcast(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation is IConversionOperation
        {
            IsTryCast: false, OperatorMethod: null,
            Conversion: { IsReference: true, IsImplicit: true },
            Type: { TypeKind: TypeKind.Class or TypeKind.Interface, SpecialType: not (SpecialType.System_String or SpecialType.System_Object) },
            Operand.Type: { } operandType
        } conversion &&
            (operandType is { TypeKind: TypeKind.Class or TypeKind.Interface or TypeKind.Delegate, SpecialType: not SpecialType.System_String } ||
                operandType is IArrayTypeSymbol && (IsReferenceDomain(operandType) || IsNestedVector(operandType)))
            ? conversion : null;
    }

    internal static IConversionOperation? ReferenceDowncast(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation is IConversionOperation
        {
            IsTryCast: false, OperatorMethod: null,
            Conversion: { IsReference: true, IsImplicit: false },
            Type: { TypeKind: TypeKind.Class or TypeKind.Interface, SpecialType: not SpecialType.System_Object },
            Operand.Type: { TypeKind: TypeKind.Class or TypeKind.Interface, SpecialType: not SpecialType.System_String }
        } conversion ? conversion : null;
    }

    internal static TotalScalarRule ReferenceDowncast(IrFactory factory, IrTypeId type, IrTerm operand, IrTerm fits)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        fits = RepositoryParameterGuard.NotNull(fits, nameof(fits));
        operand = RepositoryParameterGuard.NotNull(operand, nameof(operand));
        if (factory.GetTypeInfo(type).Kind is not (IrTypeKind.Reference or IrTypeKind.String) ||
            factory.GetTypeInfo(operand.Type).Kind != IrTypeKind.Reference || !factory.CanCast(type, operand))
        { return Fail(factory, FrontendAbstention.UnsupportedType); }
        var fails = factory.Binary(IrBinaryOperator.AndAlso,
            factory.Binary(IrBinaryOperator.NotEqual, operand, factory.Null(operand.Type)), factory.Unary(IrUnaryOperator.Not, fits));
        return new(factory.Cast(type, operand), [new(IrExceptionKind.InvalidCast, fails)], FrontendSubsetClassification.Exact);
    }

    internal static bool SharesValueDomain(ITypeSymbol constructed, ITypeSymbol declared)
    {
        constructed = RepositoryParameterGuard.NotNull(constructed, nameof(constructed));
        declared = RepositoryParameterGuard.NotNull(declared, nameof(declared));
        return SymbolEqualityComparer.Default.Equals(constructed, declared) ||
            IsBridgedReference(constructed) && IsBridgedReference(declared);

        static bool IsBridgedReference(ITypeSymbol type)
        {
            return type.TypeKind is TypeKind.Class or TypeKind.Interface or TypeKind.Delegate or TypeKind.TypeParameter &&
                type.SpecialType is not (SpecialType.System_String or SpecialType.System_Object);
        }
    }

    internal static IOperation OpaqueArgument(IOperation value)
    {
        if (value is not IConversionOperation { IsImplicit: true, OperatorMethod: null, Conversion.IsImplicit: true } conversion)
        { return value; }
        return conversion.Conversion.IsReference ? conversion.Operand : value;
    }

    internal static bool IsImplicitOpaqueBoxing(IConversionOperation conversion, Compilation? compilation)
    {
        if (conversion is not
            {
                IsImplicit: true, IsTryCast: false, OperatorMethod: null,
                Conversion: { Exists: true, IsIdentity: false, IsImplicit: true, IsReference: false, IsUserDefined: false },
                Type: { IsReferenceType: true, TypeKind: TypeKind.Class or TypeKind.Interface or TypeKind.Dynamic } target,
                Operand.Type: { IsReferenceType: false } source
            } || !IsOpaqueDomain(source) ||
            compilation is not Microsoft.CodeAnalysis.CSharp.CSharpCompilation csharp)
        { return false; }
        var classifiedTarget = target.TypeKind == TypeKind.Dynamic ? csharp.ObjectType : target;
        return csharp.ClassifyConversion(source, classifiedTarget).IsBoxing;
    }

    internal static bool IsValueDomain(ITypeSymbol? type)
    {
        return IsScalar(type) || IsReferenceDomain(type) || IsOpaqueDomain(type);
    }

    internal static bool IsValueDomainOrDynamic(ITypeSymbol? type)
    {
        return IsValueDomain(type) || type?.TypeKind == TypeKind.Dynamic;
    }

    // Projecting an address models evaluation of the location and its effects.
    // The pointee need not be representable as a value result.
    internal static bool IsAdmittedReferenceReturnType(ITypeSymbol? type)
    {
        return IsValueDomainOrDynamic(type) || IsAdmittedArray(type);
    }

    internal static bool IsPointerType(ITypeSymbol? type)
    {
        return type?.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer;
    }

    // Data pointers only: function pointers support invocation, not dereference,
    // indexing, arithmetic, or increment, so those gates must not widen to them.
    internal static bool IsDataPointerType(ITypeSymbol? type)
    {
        return type?.TypeKind is TypeKind.Pointer;
    }

    // Syntax counterpart of IsPointerType: the two type-syntax forms that
    // declare a data or function pointer. Admission scans that refuse
    // pointer-typed declarations share this pair.
    internal static bool IsPointerTypeSyntax(SyntaxNode node)
    {
        node = RepositoryParameterGuard.NotNull(node, nameof(node));
        return node is Microsoft.CodeAnalysis.CSharp.Syntax.PointerTypeSyntax or
            Microsoft.CodeAnalysis.CSharp.Syntax.FunctionPointerTypeSyntax;
    }

    internal static bool IsOpaqueDomain(ITypeSymbol? type)
    {
        return type is ITypeParameterSymbol ||
            IsPointerType(type) ||
            type is { IsValueType: true, TypeKind: TypeKind.Struct or TypeKind.Enum } && !IsScalar(type);
    }

    internal static IOperation? OpaqueTypeTestOperand(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return OpaqueTypeTest(operation)?.Operand;
    }

    internal static ITypeSymbol? OpaqueTypeTestedType(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return OpaqueTypeTest(operation)?.TestedType;
    }

    private static (IOperation Operand, ITypeSymbol? TestedType)? OpaqueTypeTest(IOperation operation)
    {
        return operation switch
        {
            IIsTypeOperation { ValueOperand.Type: ITypeParameterSymbol } test =>
                (test.ValueOperand, test.TypeOperand),
            IIsPatternOperation
            {
                Pattern: ITypePatternOperation pattern,
                Value.Type: ITypeParameterSymbol
            } test => (test.Value, pattern.MatchedType),
            IIsPatternOperation
            {
                Pattern: IDeclarationPatternOperation { DeclaredSymbol: null } pattern,
                Value.Type: ITypeParameterSymbol
            } test => (test.Value, pattern.MatchedType),
            _ => null
        };
    }

    internal static bool OpaqueTypeTestMayAllocate(IOperation operation, Compilation? compilation, Action? spend = null)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        var test = OpaqueTypeTest(operation);
        if (test?.Operand.Type is not ITypeParameterSymbol { IsReferenceType: false } operandType ||
            test.Value.TestedType is not { } testedType)
        { return false; }
        if (compilation is not Microsoft.CodeAnalysis.CSharp.CSharpCompilation csharp ||
            csharp.Options.OptimizationLevel != OptimizationLevel.Release &&
                csharp.ClassifyConversion(operandType, testedType) is { IsImplicit: true, IsBoxing: true })
        { return true; }
        var remainingWork = 4096;
        var visited = ImmutableDictionary.CreateBuilder<ITypeSymbol, bool>(SymbolEqualityComparer.Default);
        bool ContainsOpenType(ITypeSymbol current, int depth)
        {
            spend?.Invoke();
            if (current is ITypeParameterSymbol || current.TypeKind == TypeKind.Error || depth > 64 || --remainingWork < 0)
            { return true; }
            if (visited.TryGetValue(current, out var open))
            { return open; }
            visited[current] = true;
            open = current switch
            {
                IArrayTypeSymbol array => ContainsOpenType(array.ElementType, depth + 1),
                INamedTypeSymbol named => named.IsUnboundGenericType ||
                    named.TypeArguments.Any(argument => ContainsOpenType(argument, depth + 1)) ||
                    named.ContainingType != null && ContainsOpenType(named.ContainingType, depth + 1),
                { TypeKind: TypeKind.Dynamic } => false,
                _ => true
            };
            visited[current] = open;
            return open;
        }
        return testedType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T ||
            ContainsOpenType(testedType, 0);
    }

    internal static IrTerm DefaultValue(IrFactory factory, IrTypeId id)
    {
        if (id.IsDefault)
        {
            throw new System.ArgumentException("The id ID must be initialized.", nameof(id));
        }
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        return factory.GetTypeInfo(id).Kind switch
        {
            IrTypeKind.Boolean => factory.Boolean(false),
            IrTypeKind.Integer => factory.Integer(id, 0),
            _ => factory.Null(id)
        };
    }

    internal static bool IsLength(IPropertyReferenceOperation property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        var receiver = property.Instance;
        return (IsReferenceDomain(receiver?.Type) || IsJaggedReference(receiver) ||
                receiver is IFieldReferenceOperation field && IsStaticFieldValue(field.Field) ||
                receiver is IArrayCreationOperation creation && IsVectorValue(creation.Type)) &&
            receiver?.Type is not IArrayTypeSymbol { IsSZArray: false } &&
            CompilerIdentityBridge.IsIntrinsicSequenceLength(property);
    }

    internal static bool IsObjectReferenceEquals(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        // Identity, not the simple name: Object.Equals(object, object) has the
        // identical static bool(object, object) signature (dotnet/runtime
        // f9324eef: System/Object.cs:53 vs ReferenceEquals at :67), so only the
        // fully-qualified documentation identity distinguishes the two.
        return IsFrameworkStaticBoolCall(method,
            "M:System.Object.ReferenceEquals(System.Object,System.Object)",
            SpecialType.System_Object, SpecialType.System_Object, parameterCount: 2);
    }

    internal static bool IsStringNullOrEmptyCall(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        // Identity, not the simple name: String.IsNullOrWhiteSpace(string) has
        // the identical static bool(string) signature (System/String.cs:503 vs :508).
        return IsFrameworkStaticBoolCall(method,
            "M:System.String.IsNullOrEmpty(System.String)",
            SpecialType.System_String, SpecialType.System_String, parameterCount: 1);
    }

    private static bool IsFrameworkStaticBoolCall(IMethodSymbol method, string documentationId,
        SpecialType containingType, SpecialType parameterType, int parameterCount)
    {
        return method.IsStatic && method.OriginalDefinition.GetDocumentationCommentId() == documentationId && method.Arity == 0 &&
            method.ReturnType.SpecialType == SpecialType.System_Boolean &&
            method.ContainingType.SpecialType == containingType && IsFrameworkCollectionMember(method) &&
            method.Parameters.Length == parameterCount &&
            method.Parameters.All(parameter => parameter.RefKind == RefKind.None &&
                parameter.Type.SpecialType == parameterType);
    }

    internal static bool IsStringEqualsCall(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return IsStringEqualsShape(method, isStatic: true, parameterCount: 2);
    }

    internal static bool IsStringInstanceEqualsCall(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return IsStringEqualsShape(method, isStatic: false, parameterCount: 1);
    }

    private static bool IsStringEqualsShape(IMethodSymbol method, bool isStatic, int parameterCount)
    {
        // Identity, not the simple name: instance bool(string) also matches
        // Contains/StartsWith/EndsWith(string), and static bool(string, string)
        // also matches the equality operators (System/String.Comparison.cs:726,
        // :728 in dotnet/runtime f9324eef, vs Equals at :609 and :670), so
        // signature alone is ambiguous.
        return method.IsStatic == isStatic &&
            method.OriginalDefinition.GetDocumentationCommentId() == (isStatic
                ? "M:System.String.Equals(System.String,System.String)"
                : "M:System.String.Equals(System.String)") &&
            method.ReturnType.SpecialType == SpecialType.System_Boolean &&
            method.ContainingType.SpecialType == SpecialType.System_String &&
            method.Parameters.Length == parameterCount &&
            method.Parameters.All(static parameter => parameter.RefKind == RefKind.None &&
                parameter.Type.SpecialType == SpecialType.System_String);
    }

    internal static TotalScalarRule StringInstanceEquals(IrFactory factory, IrTerm receiver, IrTerm argument)
    {
        argument = RepositoryParameterGuard.NotNull(argument, nameof(argument));
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        receiver = RepositoryParameterGuard.NotNull(receiver, nameof(receiver));
        return new(factory.Binary(IrBinaryOperator.StringEquals, receiver, argument),
            [new(IrExceptionKind.NullReference, factory.Binary(IrBinaryOperator.Equal, receiver, factory.Null(receiver.Type)))],
            FrontendSubsetClassification.Exact);
    }

    internal static (IOperation Left, IOperation Right) EqualityOperands(IBinaryOperation operation)
    {
        if (operation.OperatorMethod != null || operation.IsLifted ||
            operation.OperatorKind is not (BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals))
        { return (operation.LeftOperand, operation.RightOperand); }
        IOperation Unwrap(IOperation operand)
        {
            return operand is IConversionOperation { IsImplicit: true, OperatorMethod: null } conversion &&
                (conversion.Type?.SpecialType == SpecialType.System_Object && conversion.Conversion.IsReference &&
                    (IsReferenceDomain(conversion.Operand.Type) || conversion.Operand.ConstantValue is { HasValue: true, Value: null }) ||
                 conversion.Type is IPointerTypeSymbol { PointedAtType.SpecialType: SpecialType.System_Void } &&
                    !conversion.Conversion.IsUserDefined && !conversion.IsTryCast &&
                    (IsPointerType(conversion.Operand.Type) ||
                        conversion.Operand is ILiteralOperation { ConstantValue: { HasValue: true, Value: null } }))
                ? conversion.Operand : operand;
        }
        var left = Unwrap(operation.LeftOperand);
        var right = Unwrap(operation.RightOperand);
        var leftReference = IsReferenceDomain(left.Type) || IsPointerType(left.Type);
        var rightReference = IsReferenceDomain(right.Type) || IsPointerType(right.Type);
        var sameReferences = leftReference && rightReference && SymbolEqualityComparer.Default.Equals(left.Type, right.Type);
        var referenceAndNull = leftReference && right.ConstantValue is { HasValue: true, Value: null } ||
            rightReference && left.ConstantValue is { HasValue: true, Value: null };
        return sameReferences || referenceAndNull ? (left, right) : (operation.LeftOperand, operation.RightOperand);
    }

    internal static bool IsTargetTypedCreation(IConversionOperation conversion)
    {
        conversion = RepositoryParameterGuard.NotNull(conversion, nameof(conversion));
        return conversion.Operand is IObjectCreationOperation or IDelegateCreationOperation or IFlowCaptureReferenceOperation &&
            Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetConversion(conversion).IsObjectCreation &&
            SymbolEqualityComparer.Default.Equals(conversion.Type, conversion.Operand.Type);
    }

    private static bool IsTargetTypedBranch(IConversionOperation conversion)
    {
        var kind = Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetConversion(conversion);
        return (kind.IsSwitchExpression || kind.IsConditionalExpression) &&
            SymbolEqualityComparer.Default.Equals(conversion.Type, conversion.Operand.Type);
    }

    private static TotalScalarRule? ReferenceRule(IrFactory factory, IOperation operation, ImmutableArray<IrTerm> operands)
    {
        if (operation is IArrayElementReferenceOperation access)
        { return ArrayReadRule(factory, access, operands); }
        if (operation is IPropertyReferenceOperation property && IsLength(property))
        {
            var receiver = operands[0];
            var length = factory.Length(receiver);
            return new(property.Type?.SpecialType == SpecialType.System_Int64
                    ? factory.Cast(factory.GetOrCreateIntegerType(64, true), length) : length,
                [new(IrExceptionKind.NullReference, factory.Binary(IrBinaryOperator.Equal, receiver, factory.Null(receiver.Type)))],
                FrontendSubsetClassification.Exact);
        }
        if (operation is IConversionOperation { OperatorMethod: null } structConversion && IsModeledStruct(operation.Type) &&
            (structConversion.Conversion.IsIdentity || IsTargetTypedCreation(structConversion)) &&
            operands[0].Type == new RoslynTypeMapper(factory).GetTypeId(operation.Type))
        { return Exact(operands[0]); }
        if (operation is IConversionOperation pointerConversion && IsPointerType(operation.Type))
        {
            var target = new RoslynTypeMapper(factory).GetTypeId(operation.Type);
            if (pointerConversion.OperatorMethod == null && !pointerConversion.Conversion.IsUserDefined && !pointerConversion.IsTryCast)
            {
                if (operands[0] is IrNullTerm &&
                    (pointerConversion.Operand.Type == null || IsPointerType(pointerConversion.Operand.Type)))
                { return Exact(factory.Null(target)); }
                if ((pointerConversion.Conversion.IsIdentity || IsTargetTypedBranch(pointerConversion)) && operands[0].Type == target)
                { return Exact(operands[0]); }
                if (IsPointerType(pointerConversion.Operand.Type) && factory.CanCast(target, operands[0]))
                { return Exact(factory.Cast(target, operands[0])); }
            }
            return Fail(factory, FrontendAbstention.UnsupportedOperationKind);
        }
        if (operation is IConversionOperation conversion && (IsReferenceDomain(operation.Type) || IsAdmittedArray(operation.Type)))
        {
            var target = new RoslynTypeMapper(factory).GetTypeId(operation.Type);
            if (conversion.OperatorMethod == null && (operands[0] is IrNullTerm &&
                    !IsModeledStruct(conversion.Operand.Type) ||
                    (conversion.Conversion.IsIdentity || IsTargetTypedCreation(conversion) || IsTargetTypedBranch(conversion)) && operands[0].Type == target))
            {
                return Exact(operands[0] is IrNullTerm ? factory.Null(target) : operands[0]);
            }
            if (target == factory.ObjectType && conversion is
                { OperatorMethod: null, Conversion: { IsImplicit: true, IsReference: true } } &&
                factory.GetTypeInfo(operands[0].Type).Kind is IrTypeKind.Reference or IrTypeKind.Sequence or IrTypeKind.String)
            { return Exact(factory.Cast(target, operands[0])); }
            return Fail(factory, FrontendAbstention.UnsupportedOperationKind);
        }
        if (operation is IBinaryOperation binary && operands.Length == 2 &&
            factory.GetTypeInfo(operands[0].Type).Kind is IrTypeKind.Reference or IrTypeKind.Sequence or IrTypeKind.String)
        {
            var left = operands[0];
            var right = operands[1];
            if (left is IrNullTerm && left.Type != right.Type)
            { left = factory.Null(right.Type); }
            if (right is IrNullTerm && left.Type != right.Type)
            { right = factory.Null(left.Type); }
            if (IsUnmodeledDelegateEquality(binary) && left is not IrNullTerm && right is not IrNullTerm)
            { return Fail(factory, FrontendAbstention.UnsupportedOperationKind); }
            if (!binary.IsLifted && left is not IrNullTerm && right is not IrNullTerm &&
                binary.OperatorKind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals &&
                binary.LeftOperand.Type?.SpecialType == SpecialType.System_String &&
                binary.RightOperand.Type?.SpecialType == SpecialType.System_String &&
                factory.GetTypeInfo(left.Type).Kind == IrTypeKind.String && left.Type == right.Type)
            {
                var equal = factory.Binary(IrBinaryOperator.StringEquals, left, right);
                return Exact(binary.OperatorKind == BinaryOperatorKind.Equals ? equal : factory.Unary(IrUnaryOperator.Not, equal));
            }
            if (binary.IsLifted || left.Type != right.Type ||
                binary.OperatorKind is not (BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals) ||
                factory.GetTypeInfo(left.Type).Kind == IrTypeKind.String &&
                    left is not IrNullTerm && right is not IrNullTerm ||
                binary.OperatorMethod != null && binary.OperatorMethod.ContainingType.SpecialType != SpecialType.System_String ||
                ComparesComputedStrings(factory, left, right))
            {
                return Fail(factory, FrontendAbstention.UnsupportedOperationKind);
            }
            if (binary.LeftOperand.Type?.SpecialType is SpecialType.System_Single or SpecialType.System_Double ||
                binary.RightOperand.Type?.SpecialType is SpecialType.System_Single or SpecialType.System_Double)
            { return Fail(factory, FrontendAbstention.UnsupportedType); }
            return Exact(factory.Binary(binary.OperatorKind == BinaryOperatorKind.Equals ? IrBinaryOperator.Equal : IrBinaryOperator.NotEqual,
                left, right));
        }
        return null;
    }

    internal static bool ComparesComputedStrings(IrFactory factory, IrTerm left, IrTerm right)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        left = RepositoryParameterGuard.NotNull(left, nameof(left));
        right = RepositoryParameterGuard.NotNull(right, nameof(right));
        return left is not IrNullTerm && right is not IrNullTerm && (IsComputed(left) || IsComputed(right));

        bool IsComputed(IrTerm operand)
        {
            return operand.Type != factory.StringType && CarriesConcat(operand);
        }

        static bool CarriesConcat(IrTerm term)
        {
            return term switch
            {
                IrBinaryTerm { Operator: IrBinaryOperator.StringConcat } => true,
                IrCastTerm cast => CarriesConcat(cast.Operand),
                IrConditionalTerm choice => CarriesConcat(choice.WhenTrue) || CarriesConcat(choice.WhenFalse),
                _ => false
            };
        }
    }

    internal static bool IsUnmodeledDelegateEquality(IBinaryOperation binary)
    {
        binary = RepositoryParameterGuard.NotNull(binary, nameof(binary));
        return binary.OperatorKind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals &&
            IsDelegateEqualityOperand(binary.LeftOperand.Type) && IsDelegateEqualityOperand(binary.RightOperand.Type) &&
            binary.LeftOperand.ConstantValue is not { HasValue: true, Value: null } &&
            binary.RightOperand.ConstantValue is not { HasValue: true, Value: null };
    }

    private static bool IsDelegateEqualityOperand(ITypeSymbol? type)
    {
        return type?.TypeKind == TypeKind.Delegate ||
            type?.SpecialType is SpecialType.System_Delegate or SpecialType.System_MulticastDelegate;
    }
}
