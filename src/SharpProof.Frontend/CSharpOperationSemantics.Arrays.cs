namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    // The expanded string.Split(params ReadOnlySpan<char>) overload uses a
    // compiler-generated span. Explicit spans and other params collections
    // require their own storage and escape rules.
    internal static ICollectionExpressionOperation? ExpandedStringSeparators(IInvocationOperation invocation, Compilation? compilation)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        if (invocation is not
            {
                Instance.Type.SpecialType: SpecialType.System_String,
                TargetMethod:
                {
                    IsStatic: false, Name: "Split", ContainingType.SpecialType: SpecialType.System_String,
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

    // A by-value vector of vectors can carry an ordinary array identity and
    // length. Reading a row uses the existing conservative reference-element
    // rule. Managed references to the outer array remain outside this domain.
    internal static bool IsJaggedArrayInput(IParameterSymbol parameter)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        return parameter.RefKind == RefKind.None && IsJaggedVector(parameter.Type);
    }

    internal static bool IsJaggedVector(ITypeSymbol? type)
    {
        return type is IArrayTypeSymbol
        {
            IsSZArray: true,
            ElementType: IArrayTypeSymbol { IsSZArray: true, ElementType: not IArrayTypeSymbol } row
        } && IsReferenceDomain(row);
    }

    // Only a direct allocation or its single local binding can be a result.
    // The IR independently checks the allocation and every assignment.
    internal static bool HasFreshJaggedReturn(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        if (method is not { MethodKind: MethodKind.Ordinary, IsAsync: false, RefKind: RefKind.None } ||
            !IsJaggedVector(method.ReturnType) || method.DeclaringSyntaxReferences.Length != 1 ||
            method.Parameters.Any(parameter => parameter.RefKind != RefKind.None) ||
            method.DeclaringSyntaxReferences[0].GetSyntax() is not Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax declaration)
        { return false; }
        if (declaration.ExpressionBody != null)
        { return declaration.ExpressionBody.Expression is Microsoft.CodeAnalysis.CSharp.Syntax.ArrayCreationExpressionSyntax { Initializer: null }; }
        if (declaration.Body is not { Statements.Count: > 0 } body ||
            body.Statements[body.Statements.Count - 1] is not Microsoft.CodeAnalysis.CSharp.Syntax.ReturnStatementSyntax returned ||
            body.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ReturnStatementSyntax>().Take(2).Count() != 1)
        { return false; }
        if (returned.Expression is Microsoft.CodeAnalysis.CSharp.Syntax.ArrayCreationExpressionSyntax { Initializer: null })
        { return true; }
        return returned.Expression is Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax name &&
            body.Statements.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.LocalDeclarationStatementSyntax>()
                .SelectMany(statement => statement.Declaration.Variables)
                .Any(variable => variable.Identifier.ValueText == name.Identifier.ValueText &&
                    variable.Initializer?.Value is Microsoft.CodeAnalysis.CSharp.Syntax.ArrayCreationExpressionSyntax { Initializer: null });
    }

    internal static bool IsFreshJaggedResultLocal(ILocalSymbol local)
    {
        local = RepositoryParameterGuard.NotNull(local, nameof(local));
        return local.RefKind == RefKind.None && IsJaggedVector(local.Type) &&
            local.ContainingSymbol is IMethodSymbol owner && HasFreshJaggedReturn(owner) &&
            local.DeclaringSyntaxReferences.Length == 1 &&
            local.DeclaringSyntaxReferences[0].GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclaratorSyntax
            {
                Initializer.Value: Microsoft.CodeAnalysis.CSharp.Syntax.ArrayCreationExpressionSyntax { Initializer: null },
                Parent.Parent: Microsoft.CodeAnalysis.CSharp.Syntax.LocalDeclarationStatementSyntax { Parent: Microsoft.CodeAnalysis.CSharp.Syntax.BlockSyntax body }
            } && body.Statements[body.Statements.Count - 1] is Microsoft.CodeAnalysis.CSharp.Syntax.ReturnStatementSyntax
            {
                Expression: Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax name
            } && name.Identifier.ValueText == local.Name;
    }

    internal static bool IsJaggedResultExpression(IOperation? operation)
    {
        return operation is IInvocationOperation { TargetMethod.Name: ContractApiMetadata.ResultMethodName, Arguments.IsEmpty: true } &&
            IsJaggedVector(operation.Type);
    }

    // Only a declaration pattern provides the matched non-null sequence.
    // Arbitrary jagged locals and initializers remain outside the value domain.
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
            Parent: IPropertyReferenceOperation { Property.MetadataName: "Length" } or IIsNullOperation or IIsPatternOperation
        } && IsJaggedVector(conversion.Type);
    }

    internal static bool IsJaggedReference(IOperation? operation)
    {
        return operation switch
        {
            IParameterReferenceOperation parameter => IsJaggedArrayInput(parameter.Parameter),
            ILocalReferenceOperation local => IsJaggedPatternLocal(local.Local) || IsFreshJaggedResultLocal(local.Local),
            IConversionOperation conversion => IsJaggedObjectCast(conversion),
            IInvocationOperation invocation => IsJaggedResultExpression(invocation),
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

    // An element access on a single-dimensional array faults on a null array,
    // then on an index outside it. A multidimensional array's bounds are not
    // modeled; `outside` is then an approximated flag.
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

    // The BCL `string.this[int]` (`Chars`), which reads one UTF-16 unit.
    internal static bool IsStringCharsIndexer(IPropertySymbol property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        return property is
        {
            IsIndexer: true, IsStatic: false, MetadataName: "Chars", Parameters.Length: 1,
            Type.SpecialType: SpecialType.System_Char, ContainingType.SpecialType: SpecialType.System_String
        } &&
            property.Parameters[0] is { Type.SpecialType: SpecialType.System_Int32, RefKind: RefKind.None };
    }

    // Only the intrinsic string indexer with a literal ^1 has this exact
    // lowering: read Length, subtract one, then read Chars. Other Index and
    // Range operations remain outside the supported subset.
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
            indexer.LengthSymbol is IPropertySymbol
            {
                IsStatic: false, MetadataName: "Length", Parameters.Length: 0,
                ContainingType.SpecialType: SpecialType.System_String,
                Type.SpecialType: SpecialType.System_Int32
            } &&
            indexer.IndexerSymbol is IPropertySymbol
            {
                IsStatic: false, IsIndexer: true, MetadataName: "Chars", Parameters.Length: 1,
                ContainingType.SpecialType: SpecialType.System_String,
                Type.SpecialType: SpecialType.System_Char
            } chars && chars.Parameters[0].Type.SpecialType == SpecialType.System_Int32;
    }

    // Stores and approximated reads cover single- and multidimensional arrays
    // of value-domain elements with 8- to 32-bit integer indexes.
    internal static bool IsModeledElementAccess(IArrayElementReferenceOperation access)
    {
        access = RepositoryParameterGuard.NotNull(access, nameof(access));
        return access.ArrayReference.Type is IArrayTypeSymbol array && array.Rank == access.Indices.Length &&
            IsValueDomain(array.ElementType) && access.Indices.All(index =>
                index.Type?.SpecialType is SpecialType.System_Int32 or SpecialType.System_Int16 or SpecialType.System_SByte or
                    SpecialType.System_Byte or SpecialType.System_UInt16 or SpecialType.System_Char or SpecialType.System_UInt32);
    }

    internal static bool ArrayStoreNeedsCompatibility(ITypeSymbol element)
    {
        if (element.IsValueType)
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

    // The owned array value and fault algebra is independent of compiler-shape admission.
    internal static TotalScalarRule ArrayReadScalar(IrFactory factory, IrTerm receiver, IrTerm index)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        index = RepositoryParameterGuard.NotNull(index, nameof(index));
        receiver = RepositoryParameterGuard.NotNull(receiver, nameof(receiver));
        var info = factory.GetTypeInfo(index.Type);
        if (info.Kind != IrTypeKind.Integer || info.Width is not (8 or 16 or 32 or 64))
        { return Fail(factory, FrontendAbstention.UnsupportedType); }
        // Long/ulong indexing inserts native-width conversions whose overflow
        // can precede even the null check. Source evidence does not bind that
        // execution architecture, so keep those indexes closed.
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
        // The bounds guard precedes the unsigned-to-signed reinterpretation.
        var narrow = index.Type == factory.IntegerType ? index : factory.Cast(factory.IntegerType, index);
        return new(factory.SequenceAccess(receiver, narrow),
            [new(IrExceptionKind.NullReference, factory.Binary(IrBinaryOperator.Equal, receiver, factory.Null(receiver.Type))),
             new(IrExceptionKind.IndexOutOfRange, outside)], FrontendSubsetClassification.Exact);
    }

    // Whether the receiver of a field or element store is state this body
    // created and still holds alone: a new object or array, or a local that
    // only ever holds them and is only dereferenced. A constructor that lets
    // `this` escape makes its object observable. The control flow graph may
    // capture the receiver and carries no semantic model, so the receiver is
    // found from its syntax.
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

        // A pattern, catch or foreach variable is bound to an object that
        // something else already holds. Only a local of a declaration
        // statement gets every value from its initializer and assignments.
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
