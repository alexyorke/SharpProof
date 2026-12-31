namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static ICollectionExpressionOperation? ExpandedStringSeparators(IInvocationOperation invocation, Compilation? compilation)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        if (invocation is not
            {
                Instance.Type.SpecialType: SpecialType.System_String,
                TargetMethod:
                {
                    IsStatic: false, ContainingType.SpecialType: SpecialType.System_String,
                    ReturnType: IArrayTypeSymbol { IsSZArray: true, ElementType.SpecialType: SpecialType.System_String }
                } method,
                Arguments.Length: 1
            } || !IsFrameworkCollectionMember(method) ||
            method.GetDocumentationCommentId() != "M:System.String.Split(System.ReadOnlySpan{System.Char})")
        { return null; }
        return invocation.Arguments[0] is
        {
            ArgumentKind: ArgumentKind.ParamCollection, Parameter: { IsParams: true, RefKind: RefKind.None },
            Value: ICollectionExpressionOperation { Type: INamedTypeSymbol { TypeArguments.Length: 1 } span } separators
        } && span.TypeArguments[0].SpecialType == SpecialType.System_Char &&
            IsBoundFrameworkType(span, "System.ReadOnlySpan`1", compilation) &&
            separators.Elements.All(static element => element.Type?.SpecialType == SpecialType.System_Char && element is not ISpreadOperation)
            ? separators : null;
    }

    // The nine public System.String span overloads (String.Manipulation.cs in
    // dotnet/runtime f9324eef: Concat :88/:390, Format :490/:532/:635,
    // Join :739/:764/:853/:876) are the only framework methods matching the
    // shape below, so documentation identity replaces the simple-name check.
    internal static (IArgumentOperation Argument, ICollectionExpressionOperation Collection)? ExpandedStringStaticSpanArgument(
        IInvocationOperation invocation, Compilation? compilation)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        if (invocation is not
            {
                Instance: null,
                TargetMethod:
                {
                    IsStatic: true,
                    ContainingType.SpecialType: SpecialType.System_String,
                    ReturnType.SpecialType: SpecialType.System_String
                } method
            } || !IsFrameworkCollectionMember(method) ||
            method.GetDocumentationCommentId() is not (
                "M:System.String.Concat(System.ReadOnlySpan{System.Object})" or
                "M:System.String.Concat(System.ReadOnlySpan{System.String})" or
                "M:System.String.Format(System.String,System.ReadOnlySpan{System.Object})" or
                "M:System.String.Format(System.IFormatProvider,System.String,System.ReadOnlySpan{System.Object})" or
                "M:System.String.Format(System.IFormatProvider,System.Text.CompositeFormat,System.ReadOnlySpan{System.Object})" or
                "M:System.String.Join(System.Char,System.ReadOnlySpan{System.String})" or
                "M:System.String.Join(System.String,System.ReadOnlySpan{System.String})" or
                "M:System.String.Join(System.Char,System.ReadOnlySpan{System.Object})" or
                "M:System.String.Join(System.String,System.ReadOnlySpan{System.Object})") ||
            method.Parameters.IsEmpty || invocation.Arguments.Length != method.Parameters.Length ||
            method.Parameters[method.Parameters.Length - 1] is not
            {
                RefKind: RefKind.None,
                Type: INamedTypeSymbol { TypeArguments.Length: 1 } span
            } ||
            span.TypeArguments[0].SpecialType is not (SpecialType.System_String or SpecialType.System_Object) ||
            !IsBoundFrameworkType(span, "System.ReadOnlySpan`1", compilation))
        { return null; }

        var spanOrdinal = method.Parameters.Length - 1;
        return invocation.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == spanOrdinal) is
        {
            ArgumentKind: ArgumentKind.ParamCollection or ArgumentKind.Explicit
        } spanArgument &&
            (spanArgument.Value is IConversionOperation
            {
                OperatorMethod: null, IsTryCast: false, Operand: ICollectionExpressionOperation converted
            } ? converted : spanArgument.Value) is ICollectionExpressionOperation elements &&
            elements.Elements.All(static element => element is not ISpreadOperation) &&
            invocation.Arguments.All(argument => argument == spanArgument ||
                argument.Parameter is { RefKind: RefKind.None } &&
                argument.ArgumentKind is ArgumentKind.Explicit or ArgumentKind.DefaultValue)
            ? (spanArgument, elements) : null;
    }

    internal static bool IsArrayResize(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return method.Name == "Resize" && method.ContainingType.SpecialType == SpecialType.System_Array &&
            method.IsStatic && method.ReturnsVoid && method.TypeArguments.Length == 1 && method.Parameters.Length == 2 &&
            method.Parameters[0] is { RefKind: RefKind.Ref, Type: IArrayTypeSymbol { IsSZArray: true } array } &&
            SymbolEqualityComparer.Default.Equals(array.ElementType, method.TypeArguments[0]) &&
            method.Parameters[1] is { RefKind: RefKind.None, Type.SpecialType: SpecialType.System_Int32 } &&
            IsFrameworkCollectionMember(method);
    }

    // Admits managed array types outside IsReferenceDomain: multi-level jagged
    // arrays up to the portable type depth, mixed rectangular/jagged arrays, and
    // arrays whose leaf element is in the value domain or dynamic.
    internal static bool IsAdmittedArray(ITypeSymbol? type)
    {
        if (type is not IArrayTypeSymbol array || IsReferenceDomain(array))
        { return false; }
        var depth = 1;
        ITypeSymbol current = array;
        while (current is IArrayTypeSymbol nested)
        {
            if (++depth > IrTypeInfo.MaximumDepth)
            { return false; }
            current = nested.ElementType;
        }
        return IsValueDomainOrDynamic(current);
    }

    internal static bool IsJaggedArrayInput(IParameterSymbol parameter)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        return parameter.RefKind == RefKind.None && IsAdmittedArray(parameter.Type);
    }

    internal static bool IsVectorValue(ITypeSymbol? type)
    {
        return type is IArrayTypeSymbol { IsSZArray: true } && (IsReferenceDomain(type) || IsAdmittedArray(type));
    }

    // Element and field reads stay limited to vectors at every level.
    internal static bool IsNestedVector(ITypeSymbol? type)
    {
        return type is IArrayTypeSymbol { ElementType: IArrayTypeSymbol } && IsAdmittedArray(type) && IsVectorChain(type);
    }

    private static bool IsVectorChain(ITypeSymbol type)
    {
        while (type is IArrayTypeSymbol { IsSZArray: true } array)
        {
            if (array.ElementType is not IArrayTypeSymbol)
            { return IsReferenceDomain(array); }
            type = array.ElementType;
        }
        return false;
    }

    internal static bool IsJaggedVector(ITypeSymbol? type)
    {
        return type is IArrayTypeSymbol
        {
            IsSZArray: true,
            ElementType: IArrayTypeSymbol { IsSZArray: true, ElementType: not IArrayTypeSymbol } row
        } && IsReferenceDomain(row);
    }

    // The mapper, artifact reader and verifier represent SZ jagged arrays
    // as nested sequences and non-SZ arrays as opaque references. Passing
    // one by value copies its outer reference.
    internal static bool HasJaggedReturn(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return !method.IsAsync && method.RefKind == RefKind.None && IsAdmittedArray(method.ReturnType);
    }

    internal static bool IsNestedVectorLocal(ILocalSymbol local)
    {
        local = RepositoryParameterGuard.NotNull(local, nameof(local));
        return local.RefKind == RefKind.None &&
            (IsNestedVector(local.Type) ||
                local.ContainingSymbol is IMethodSymbol owner && IsAdmittedArray(local.Type) &&
                    (HasJaggedReturn(owner) && SymbolEqualityComparer.Default.Equals(local.Type, owner.ReturnType) ||
                        !owner.IsAsync && owner.Parameters.Any(parameter =>
                            parameter.RefKind is RefKind.Ref or RefKind.Out &&
                            SymbolEqualityComparer.Default.Equals(parameter.Type, local.Type))));
    }

    internal static bool IsMixedArrayType(ITypeSymbol? type)
    {
        if (type is not IArrayTypeSymbol { ElementType: IArrayTypeSymbol })
        { return false; }
        var depth = 1;
        while (type is IArrayTypeSymbol array)
        {
            if (++depth > IrTypeInfo.MaximumDepth)
            { return false; }
            if (array.ElementType is not IArrayTypeSymbol)
            { return IsValueDomainOrDynamic(array.ElementType); }
            type = array.ElementType;
        }
        return false;
    }

    internal static bool IsMixedArrayLocal(ILocalSymbol local)
    {
        local = RepositoryParameterGuard.NotNull(local, nameof(local));
        return local.RefKind == RefKind.None && IsMixedArrayType(local.Type);
    }

    internal static bool IsJaggedResultExpression(IOperation? operation)
    {
        return operation is IInvocationOperation { TargetMethod.Name: ContractApiMetadata.ResultMethodName, Arguments.IsEmpty: true } &&
            IsAdmittedArray(operation.Type);
    }

    internal static bool IsJaggedPatternLocal(ILocalSymbol local)
    {
        local = RepositoryParameterGuard.NotNull(local, nameof(local));
        return local.RefKind == RefKind.None && IsJaggedVector(local.Type) &&
            local.DeclaringSyntaxReferences.Length == 1 &&
            local.DeclaringSyntaxReferences[0].GetSyntax().Parent is Microsoft.CodeAnalysis.CSharp.Syntax.DeclarationPatternSyntax;
    }

    internal static bool IsJaggedObjectCast(IConversionOperation conversion)
    {
        conversion = RepositoryParameterGuard.NotNull(conversion, nameof(conversion));
        return conversion is
        {
            Operand.Type.SpecialType: SpecialType.System_Object,
            OperatorMethod: null,
            Conversion: { IsReference: true, IsImplicit: false },
            Parent: IPropertyReferenceOperation { Property.MetadataName: "Length" or "LongLength" } or IIsNullOperation or IIsPatternOperation
        } && IsJaggedVector(conversion.Type);
    }

    internal static bool IsJaggedReference(IOperation? operation)
    {
        return operation switch
        {
            IParameterReferenceOperation parameter => IsAdmittedArray(parameter.Parameter.Type),
            IArrayElementReferenceOperation element => IsNestedVector(element.Type) && IsModeledElementAccess(element),
            IFieldReferenceOperation field => IsNestedVectorField(field.Field),
            IFlowCaptureReferenceOperation capture => IsNestedVector(capture.Type) || IsMixedArrayType(capture.Type),
            ILocalReferenceOperation local => IsJaggedPatternLocal(local.Local) || IsNestedVectorLocal(local.Local) || IsMixedArrayLocal(local.Local) ||
                local.Local.RefKind != RefKind.None && (IsNestedVector(local.Local.Type) || IsMixedArrayType(local.Local.Type)),
            IConversionOperation conversion => IsJaggedObjectCast(conversion),
            IInvocationOperation invocation => HasJaggedReturn(invocation.TargetMethod),
            IPropertyReferenceOperation property => property.Property.GetMethod is { } getter && HasJaggedReturn(getter),
            _ => false
        };
    }

    internal static bool IsArrayClear(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return method.Name == "Clear" && method.ContainingType.SpecialType == SpecialType.System_Array && method.IsStatic && method.ReturnsVoid &&
            IsFrameworkCollectionMember(method) && method.GetDocumentationCommentId() is
                "M:System.Array.Clear(System.Array)" or "M:System.Array.Clear(System.Array,System.Int32,System.Int32)";
    }

    internal static IOperation? TypedArrayClearReceiver(IInvocationOperation invocation)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        if (!IsArrayClear(invocation.TargetMethod))
        { return null; }
        var receiver = invocation.Arguments.Single(argument => argument.Parameter!.Ordinal == 0).Value;
        while (receiver is IConversionOperation { OperatorMethod: null } conversion &&
            (conversion.Conversion.IsIdentity || conversion.Conversion is { IsReference: true, IsImplicit: true }))
        { receiver = conversion.Operand; }
        return receiver.Type is IArrayTypeSymbol { IsSZArray: true } array && IsValueDomain(array.ElementType) ? receiver : null;
    }

    internal static TotalScalarRule ElementGuard(IrFactory factory, IrTerm receiver, IrTerm? index, IrTerm? outside)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        receiver = RepositoryParameterGuard.NotNull(receiver, nameof(receiver));
        var isNull = factory.Binary(IrBinaryOperator.Equal, receiver, factory.Null(receiver.Type));
        if (index == null)
        {
            return new(factory.Boolean(true), [new(IrExceptionKind.NullReference, isNull),
                new(IrExceptionKind.IndexOutOfRange, outside ?? throw new ArgumentNullException(nameof(outside)))], FrontendSubsetClassification.Exact);
        }
        var info = factory.GetTypeInfo(index.Type);
        if (info.Kind != IrTypeKind.Integer || info.Width is not (8 or 16 or 32))
        { return Fail(factory, FrontendAbstention.UnsupportedType); }
        if (info.Width < 32)
        { index = factory.Cast(factory.IntegerType, index); }
        var length = factory.Length(receiver);
        var limit = index.Type == length.Type ? length : factory.Cast(index.Type, length);
        var beyond = factory.Binary(IrBinaryOperator.GreaterThanOrEqual, index, limit);
        if (factory.GetTypeInfo(index.Type).Signed)
        {
            beyond = factory.Binary(IrBinaryOperator.OrElse,
                factory.Binary(IrBinaryOperator.LessThan, index, factory.Integer(index.Type, 0L)), beyond);
        }
        return new(factory.Boolean(true), [new(IrExceptionKind.NullReference, isNull),
            new(IrExceptionKind.IndexOutOfRange, beyond)], FrontendSubsetClassification.Exact);
    }

    internal static bool IsStringCharsIndexer(IPropertySymbol property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        return IsStringCharsShape(property) && property.Parameters[0].RefKind == RefKind.None;
    }

    // Structural match for System.String's sole indexer: the pinned runtime
    // type (System.Private.CoreLib) has exactly one indexer, whose metadata
    // name is Chars, so containing type + char element + Int32 index already
    // identify it without the metadata-name literal.
    private static bool IsStringCharsShape(IPropertySymbol property)
    {
        return property is
        {
            IsIndexer: true, IsStatic: false, Parameters.Length: 1,
            Type.SpecialType: SpecialType.System_Char, ContainingType.SpecialType: SpecialType.System_String
        } && property.Parameters[0].Type.SpecialType == SpecialType.System_Int32;
    }

    internal static bool IsLastStringIndex(IImplicitIndexerReferenceOperation indexer)
    {
        indexer = RepositoryParameterGuard.NotNull(indexer, nameof(indexer));
        return indexer.Instance.Type?.SpecialType == SpecialType.System_String &&
            indexer.Type?.SpecialType == SpecialType.System_Char &&
            indexer.Argument is IUnaryOperation
            {
                OperatorKind: UnaryOperatorKind.Hat, OperatorMethod: null,
                Operand.ConstantValue: { HasValue: true, Value: 1 }
            } &&
            // LengthSymbol is the named role Roslyn supplies for the string
            // length (metadata name Length on System.String in
            // System.Private.CoreLib); the shape below identifies it.
            indexer.LengthSymbol is IPropertySymbol
            {
                IsStatic: false, Parameters.Length: 0,
                ContainingType.SpecialType: SpecialType.System_String,
                Type.SpecialType: SpecialType.System_Int32
            } &&
            indexer.IndexerSymbol is IPropertySymbol chars && IsStringCharsShape(chars);
    }

    internal static bool IsModeledElementAccess(IArrayElementReferenceOperation access)
    {
        access = RepositoryParameterGuard.NotNull(access, nameof(access));
        return IsElementAccessShape(access,
            static array => IsValueDomainOrDynamic(array.ElementType) ||
                IsNestedVector(array) || IsMixedArrayType(array),
            static type => IsModeledIndexType(type));
    }

    // Shared array-element shape: the array type's rank matches the index
    // count, and both the element and every index type are admitted.
    private static bool IsElementAccessShape(IArrayElementReferenceOperation access,
        Func<IArrayTypeSymbol, bool> admitsElement, Func<ITypeSymbol?, bool> admitsIndex)
    {
        return access.ArrayReference.Type is IArrayTypeSymbol array && array.Rank == access.Indices.Length &&
            admitsElement(array) && access.Indices.All(index => admitsIndex(index.Type));
    }

    internal static bool IsModeledVectorElementAccess(IArrayElementReferenceOperation access)
    {
        access = RepositoryParameterGuard.NotNull(access, nameof(access));
        return access.ArrayReference.Type is IArrayTypeSymbol { IsSZArray: true } && IsModeledElementAccess(access);
    }

    // Framework ref arguments additionally admit wide indices over value-domain
    // or nested-vector elements; modeled access (narrow indices, dynamic or
    // mixed elements) is included unchanged.
    internal static bool IsFrameworkElementAccess(IArrayElementReferenceOperation access)
    {
        access = RepositoryParameterGuard.NotNull(access, nameof(access));
        return IsModeledElementAccess(access) ||
            IsElementAccessShape(access,
                static array => IsValueDomain(array.ElementType) || IsNestedVector(array),
                static type => IsModeledIndexType(type) ||
                    type?.SpecialType is SpecialType.System_Int64 or SpecialType.System_UInt64 or
                        SpecialType.System_IntPtr or SpecialType.System_UIntPtr);
    }

    private static bool IsModeledIndexType(ITypeSymbol? type)
    {
        return type?.SpecialType is SpecialType.System_Int32 or SpecialType.System_Int16 or SpecialType.System_SByte or
            SpecialType.System_Byte or SpecialType.System_UInt16 or SpecialType.System_Char or SpecialType.System_UInt32;
    }

    internal static bool ArrayStoreNeedsCompatibility(ITypeSymbol element)
    {
        // Array types are sealed, but a nested row can still be a covariant
        // view. The runtime may require a narrower element at the leaf.
        while (element is IArrayTypeSymbol array)
        { element = array.ElementType; }
        if (element.IsValueType || IsPointerType(element))
        { return false; }
        if (!element.IsSealed)
        { return true; }
        if (element is not INamedTypeSymbol { TypeKind: TypeKind.Delegate } named)
        { return false; }
        for (INamedTypeSymbol? current = named; current != null; current = current.ContainingType)
        {
            if (current.OriginalDefinition.TypeParameters.Any(parameter => parameter.Variance != VarianceKind.None))
            { return true; }
        }
        return false;
    }

    private static TotalScalarRule ArrayReadRule(IrFactory factory, IArrayElementReferenceOperation access, ImmutableArray<IrTerm> operands)
    {
        if (access.Indices.Length != 1 || access.ArrayReference.Type is not IArrayTypeSymbol { IsSZArray: true } array ||
            !IsScalar(array.ElementType) || operands.Length != 2)
        { return Fail(factory, FrontendAbstention.UnsupportedOperationKind); }
        var receiver = operands[0];
        var index = operands[1];
        return ArrayReadScalar(factory, receiver, index);
    }

    internal static TotalScalarRule ArrayReadScalar(IrFactory factory, IrTerm receiver, IrTerm index)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        index = RepositoryParameterGuard.NotNull(index, nameof(index));
        receiver = RepositoryParameterGuard.NotNull(receiver, nameof(receiver));
        var info = factory.GetTypeInfo(index.Type);
        if (info.Kind != IrTypeKind.Integer || info.Width is not (8 or 16 or 32 or 64))
        { return Fail(factory, FrontendAbstention.UnsupportedType); }
        if (info.Width == 64)
        { return Fail(factory, FrontendAbstention.UnsupportedOperationKind); }
        if (info.Width < 32)
        { index = factory.Cast(factory.IntegerType, index); }
        var length = factory.Length(receiver);
        var limit = index.Type == length.Type ? length : factory.Cast(index.Type, length);
        var outside = factory.Binary(IrBinaryOperator.GreaterThanOrEqual, index, limit);
        if (factory.GetTypeInfo(index.Type).Signed)
        {
            outside = factory.Binary(IrBinaryOperator.OrElse,
                factory.Binary(IrBinaryOperator.LessThan, index, factory.Integer(index.Type, 0L)), outside);
        }
        var narrow = index.Type == factory.IntegerType ? index : factory.Cast(factory.IntegerType, index);
        return new(factory.SequenceAccess(receiver, narrow),
            [new(IrExceptionKind.NullReference, factory.Binary(IrBinaryOperator.Equal, receiver, factory.Null(receiver.Type))),
             new(IrExceptionKind.IndexOutOfRange, outside)], FrontendSubsetClassification.Exact);
    }

    internal static bool IsFreshReceiver(SyntaxNode receiver, Compilation? compilation)
    {
        while (receiver is Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax parenthesized)
        { receiver = parenthesized.Expression; }
        if (compilation == null || !compilation.ContainsSyntaxTree(receiver.SyntaxTree))
        { return false; }
        var model = Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, receiver.SyntaxTree);
        if (receiver is Microsoft.CodeAnalysis.CSharp.Syntax.BaseObjectCreationExpressionSyntax or
            Microsoft.CodeAnalysis.CSharp.Syntax.ArrayCreationExpressionSyntax)
        { return IsFreshCreation(model.GetOperation(receiver), model); }
        if (receiver is not Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax name ||
            model.GetSymbolInfo(name).Symbol is not ILocalSymbol { RefKind: RefKind.None } local ||
            local.ContainingSymbol is not IMethodSymbol owner ||
            !IsDeclaredByDeclarator(local) ||
            owner.DeclaringSyntaxReferences.Length != 1 ||
            model.GetOperation(owner.DeclaringSyntaxReferences[0].GetSyntax()) is not { } root)
        { return false; }
        foreach (var operation in root.DescendantsAndSelf())
        {
            switch (operation)
            {
                case IVariableDeclaratorOperation declarator when SymbolEqualityComparer.Default.Equals(declarator.Symbol, local):
                    if (declarator.Initializer != null && !IsFreshCreation(declarator.Initializer.Value, model))
                    { return false; }
                    break;
                case ILocalReferenceOperation use when SymbolEqualityComparer.Default.Equals(use.Local, local):
                    if (!IsContainedUse(use, model) || InNestedFunction(use, root))
                    { return false; }
                    break;
            }
        }
        return true;

        static bool IsDeclaredByDeclarator(ILocalSymbol local)
        {
            return local.DeclaringSyntaxReferences.Length == 1 &&
                local.DeclaringSyntaxReferences[0].GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclaratorSyntax declarator &&
                declarator.Parent?.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.LocalDeclarationStatementSyntax or
                    Microsoft.CodeAnalysis.CSharp.Syntax.ForStatementSyntax or Microsoft.CodeAnalysis.CSharp.Syntax.UsingStatementSyntax;
        }

        static bool IsContainedUse(ILocalReferenceOperation use, SemanticModel model)
        {
            return use.Parent switch
            {
                IArrayElementReferenceOperation element => element.ArrayReference == use,
                IFieldReferenceOperation field => field.Instance == use,
                IPropertyReferenceOperation { Property.Name: "Length" } length => length.Instance == use,
                IConversionOperation
                {
                    OperatorMethod: null, Conversion: { IsReference: true, IsImplicit: true },
                    Parent: IArgumentOperation { Parameter.Ordinal: 0, Parent: IInvocationOperation clear }
                } => IsArrayClear(clear.TargetMethod),
                ISimpleAssignmentOperation assignment => assignment.Target == use && IsFreshCreation(assignment.Value, model),
                _ => false
            };
        }

        static bool InNestedFunction(IOperation use, IOperation root)
        {
            for (var current = use.Parent; current != null && current != root; current = current.Parent)
            {
                if (current is IAnonymousFunctionOperation or ILocalFunctionOperation)
                { return true; }
            }
            return false;
        }
    }

    private static bool IsFreshCreation(IOperation? value, SemanticModel model)
    {
        return value switch
        {
            IArrayCreationOperation => true,
            IObjectCreationOperation { Constructor: { } constructor } => constructor.IsImplicitlyDeclared ||
                constructor.DeclaringSyntaxReferences.Length == 1 &&
                constructor.DeclaringSyntaxReferences[0].SyntaxTree == model.SyntaxTree &&
                model.GetOperation(constructor.DeclaringSyntaxReferences[0].GetSyntax()) is { } body &&
                body.Descendants().OfType<IInstanceReferenceOperation>().All(static receiver =>
                    receiver.Parent is IFieldReferenceOperation field && field.Instance == receiver ||
                    IsObjectConstructorCall(receiver.Parent)),
            _ => false
        };
    }
}
