namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static bool IsRepeatedCharacterStringCreation(IObjectCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation is
        {
            Type.SpecialType: SpecialType.System_String, Initializer: null,
            Constructor: { DeclaringSyntaxReferences.IsEmpty: true, Parameters.Length: 2 }, Arguments.Length: 2
        } &&
            creation.Constructor.Parameters[0] is { Type.SpecialType: SpecialType.System_Char, RefKind: RefKind.None } &&
            creation.Constructor.Parameters[1] is { Type.SpecialType: SpecialType.System_Int32, RefKind: RefKind.None } &&
            creation.Arguments.Single(argument => argument.Parameter?.Ordinal == 0)
                .Value.ConstantValue is { HasValue: true, Value: char character } && !char.IsSurrogate(character);
    }

    internal static bool IsSupportedArrayDimensionType(ITypeSymbol? type)
    {
        return type?.SpecialType is SpecialType.System_Int32 or SpecialType.System_UInt32 or
            SpecialType.System_Int64 or SpecialType.System_UInt64;
    }

    internal static bool IsSupportedArrayCreation(IArrayCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation is { Type: IArrayTypeSymbol { IsSZArray: true }, DimensionSizes.Length: 1 } &&
            IsReferenceDomain(creation.Type) &&
            (creation.Initializer == null
                ? IsSupportedArrayDimensionType(creation.DimensionSizes[0].Type)
                : creation.DimensionSizes[0].Type?.SpecialType == SpecialType.System_Int32 &&
                    creation.DimensionSizes[0].ConstantValue is { HasValue: true, Value: int length } &&
                    length == creation.Initializer.ElementValues.Length &&
                    creation.Initializer.ElementValues.All(IsConstantArrayElement));
    }

    internal static bool IsSupportedRectangularArrayInitializer(IArrayCreationOperation creation, bool allowOpaque = false)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        if (creation is not { Type: IArrayTypeSymbol { Rank: >= 2 } array, Initializer: { } initializer } ||
            creation.DimensionSizes.Length != array.Rank || !IsReferenceDomain(array))
        { return false; }
        var bytesPerElement = TryGetRectangularArrayElementWidth(array.ElementType, out var width) ? width : 8;
        var limit = 0x7FEFFFFFL / bytesPerElement;
        var dimensions = new int[array.Rank];
        long total = 1;
        for (var i = 0; i < array.Rank; i++)
        {
            if (creation.DimensionSizes[i].ConstantValue is not { HasValue: true, Value: int length } || length < 0)
            { return false; }
            dimensions[i] = length;
            if (length != 0 && total > limit / length)
            { return false; }
            total *= length;
        }
        var numeric = IsScalar(array.ElementType) || IsFloatingPoint(array.ElementType);
        var admittedOpaque = allowOpaque && IsValueDomain(array.ElementType);
        return MatchesDimension(initializer, 0);

        bool MatchesDimension(IArrayInitializerOperation current, int depth)
        {
            if (current.ElementValues.Length != dimensions[depth])
            { return false; }
            if (depth == array.Rank - 1)
            {
                return current.ElementValues.All(element =>
                    (SymbolEqualityComparer.Default.Equals(element.Type, array.ElementType) ||
                        element.Type == null && element.ConstantValue is { HasValue: true, Value: null }) &&
                    (numeric || admittedOpaque || IsConstantArrayElement(element)));
            }
            return current.ElementValues.All(nested =>
                nested is IArrayInitializerOperation nestedInitializer && MatchesDimension(nestedInitializer, depth + 1));
        }
    }

    internal static bool IsSupportedElementwiseArrayInitializer(IArrayCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation is { Type: IArrayTypeSymbol array, DimensionSizes.Length: 1, Initializer: { } initializer } &&
            creation.DimensionSizes[0].Type?.SpecialType == SpecialType.System_Int32 &&
            creation.DimensionSizes[0].ConstantValue is { HasValue: true, Value: int length } &&
            length == initializer.ElementValues.Length && IsElementwiseArray(array, initializer.ElementValues);
    }

    internal static bool IsSupportedReferenceArrayInitializer(IArrayCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation is { Type: IArrayTypeSymbol array, DimensionSizes.Length: 1, Initializer: { } initializer } &&
            creation.DimensionSizes[0].Type?.SpecialType == SpecialType.System_Int32 &&
            creation.DimensionSizes[0].ConstantValue is { HasValue: true, Value: int length } &&
            length == initializer.ElementValues.Length && IsReferenceElementArray(array, initializer.ElementValues);
    }

    internal static bool IsSupportedValueArrayInitializer(IArrayCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation is { Type: IArrayTypeSymbol { IsSZArray: true } array, DimensionSizes.Length: 1, Initializer: { } initializer } &&
            creation.DimensionSizes[0].Type?.SpecialType == SpecialType.System_Int32 &&
            creation.DimensionSizes[0].ConstantValue is { HasValue: true, Value: int length } &&
            length == initializer.ElementValues.Length && IsReferenceDomain(array) &&
            (array.ElementType is ITypeParameterSymbol { IsReferenceType: false } ||
                array.ElementType.TypeKind == TypeKind.Struct);
    }

    internal static bool IsSupportedReferenceArrayCollection(ICollectionExpressionOperation collection)
    {
        collection = RepositoryParameterGuard.NotNull(collection, nameof(collection));
        return collection.Type is IArrayTypeSymbol array && collection.ConstructMethod == null &&
            !collection.Elements.IsEmpty && IsReferenceElementArray(array, collection.Elements);
    }

    private static bool IsReferenceElementArray(IArrayTypeSymbol array, ImmutableArray<IOperation> elements)
    {
        return IsVectorValue(array) && (IsReferenceDomain(array.ElementType) || IsAdmittedArray(array.ElementType)) &&
            elements.All(element => element is not ISpreadOperation &&
                (SymbolEqualityComparer.Default.Equals(element.Type, array.ElementType) ||
                    element.Type == null && element.ConstantValue is { HasValue: true, Value: null }));
    }

    internal static bool IsSupportedElementwiseArrayCollection(ICollectionExpressionOperation collection)
    {
        collection = RepositoryParameterGuard.NotNull(collection, nameof(collection));
        return collection.Type is IArrayTypeSymbol array && collection.ConstructMethod == null &&
            !collection.Elements.IsEmpty && IsElementwiseArray(array, collection.Elements);
    }

    private static bool IsElementwiseArray(IArrayTypeSymbol array, ImmutableArray<IOperation> elements)
    {
        return array.IsSZArray &&
            (IsScalar(array.ElementType) || IsFloatingPoint(array.ElementType) ||
                IsPointerType(array.ElementType) ||
                array.ElementType.SpecialType == SpecialType.System_DateTime ||
                CompilerIdentityBridge.GetNullableUnderlyingType(array.ElementType) is { IsUnmanagedType: true }) &&
            IsReferenceDomain(array) &&
            elements.All(element => element is not ISpreadOperation &&
                SymbolEqualityComparer.Default.Equals(element.Type, array.ElementType));
    }

    internal static bool TryGetRectangularArrayElementWidth(ITypeSymbol element, out int bytes)
    {
        element = RepositoryParameterGuard.NotNull(element, nameof(element));
        var underlying = CompilerIdentityBridge.GetNullableUnderlyingType(element);
        var value = underlying ?? element;
        if (!value.IsReferenceType && !IsScalar(value) && !IsFloatingPoint(value) && !IsPointerType(value))
        {
            bytes = 0;
            return false;
        }
        bytes = value.SpecialType == SpecialType.System_Decimal ? 16 : 8;
        if (underlying != null)
        { bytes += 8; }
        return true;
    }

    private static IOperation UnwrapCollectionConversion(IOperation operation)
    {
        if (operation is IConversionOperation { OperatorMethod: null, IsTryCast: false, Operand: ICollectionExpressionOperation converted } conversion &&
            !conversion.Conversion.IsUserDefined && SymbolEqualityComparer.Default.Equals(conversion.Type, converted.Type))
        { operation = converted; }
        return operation;
    }

    internal static IMethodSymbol? EmptyCollectionConstructor(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        operation = UnwrapCollectionConversion(operation);
        return operation is ICollectionExpressionOperation
        {
            Elements.IsEmpty: true, Type: INamedTypeSymbol { TypeKind: TypeKind.Class } type,
            ConstructMethod: IMethodSymbol { MethodKind: MethodKind.Constructor, IsStatic: false, Parameters.IsEmpty: true } constructor
        } && SymbolEqualityComparer.Default.Equals(constructor.ContainingType, type) ? constructor : null;
    }

    internal static IMethodSymbol? EmptyCreationConstructor(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation is IObjectCreationOperation { Initializer: null, Constructor: { } constructor }
            ? constructor : EmptyCollectionConstructor(operation);
    }

    internal static ITypeSymbol? EmptyCollectionElement(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        operation = UnwrapCollectionConversion(operation);
        if (operation is not ICollectionExpressionOperation { Elements.IsEmpty: true, ConstructMethod: null, Type: { } target })
        { return null; }
        return target switch
        {
            IArrayTypeSymbol { IsSZArray: true } array => array.ElementType,
            INamedTypeSymbol { TypeKind: TypeKind.Interface, TypeArguments.Length: 1 } named when named.OriginalDefinition.SpecialType is
                SpecialType.System_Collections_Generic_IEnumerable_T or SpecialType.System_Collections_Generic_IReadOnlyCollection_T or
                SpecialType.System_Collections_Generic_IReadOnlyList_T => named.TypeArguments[0],
            _ => null
        };
    }

    internal static bool IsSupportedConstantArrayCollection(ICollectionExpressionOperation collection)
    {
        collection = RepositoryParameterGuard.NotNull(collection, nameof(collection));
        return collection.Type is IArrayTypeSymbol { IsSZArray: true } && collection.ConstructMethod == null &&
            !collection.Elements.IsEmpty && IsReferenceDomain(collection.Type) &&
            collection.Elements.All(IsConstantArrayElement);
    }

    private static bool IsConstantArrayElement(IOperation element)
    {
        return element is not ISpreadOperation &&
            (element.ConstantValue.HasValue &&
                (IsScalar(element.Type) || element.ConstantValue.Value == null &&
                    (element.Type == null || IsReferenceDomain(element.Type) || IsPointerType(element.Type)) ||
                    element.Type?.SpecialType == SpecialType.System_String && element.ConstantValue.Value is string text &&
                    Utf16WellFormedness.IsWellFormed(text)) ||
                element is IConversionOperation
                {
                    OperatorMethod: null, IsTryCast: false, Conversion.IsUserDefined: false,
                    Operand: ILiteralOperation { ConstantValue: { HasValue: true, Value: null } }
                } && IsPointerType(element.Type));
    }

    internal static bool IsStringConcatenation(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation is IBinaryOperation
        {
            OperatorKind: BinaryOperatorKind.Add, OperatorMethod: null, IsLifted: false,
            Type.SpecialType: SpecialType.System_String,
            LeftOperand.Type.SpecialType: SpecialType.System_String,
            RightOperand.Type.SpecialType: SpecialType.System_String
        };
    }

    internal static IOperation? FormattedConcatenationOperand(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        var operand = operation is IConversionOperation
        {
            OperatorMethod: null, IsImplicit: true, Type.SpecialType: SpecialType.System_Object
        } boxed ? boxed.Operand : operation;
        return operand.Type is null or { SpecialType: SpecialType.System_String } ? null : operand;
    }

    internal static bool IsEmittedConcatenation(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        if (operation is not IBinaryOperation
            {
                OperatorKind: BinaryOperatorKind.Add, OperatorMethod: null, IsLifted: false,
                Type.SpecialType: SpecialType.System_String
            } binary)
        { return false; }
        return IsStringConcatenation(binary) ||
            binary.LeftOperand.Type?.SpecialType == SpecialType.System_String && FormattedConcatenationOperand(binary.RightOperand) != null ||
            binary.RightOperand.Type?.SpecialType == SpecialType.System_String && FormattedConcatenationOperand(binary.LeftOperand) != null;
    }

    internal static bool IsStringAppend(ICompoundAssignmentOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation is
        {
            OperatorKind: BinaryOperatorKind.Add, OperatorMethod: null, IsLifted: false,
            Type.SpecialType: SpecialType.System_String, Target.Type.SpecialType: SpecialType.System_String
        };
    }

    internal static bool IsConcatenationOperand(SyntaxNode syntax)
    {
        syntax = RepositoryParameterGuard.NotNull(syntax, nameof(syntax));
        var parent = UnwrappedParent(syntax);
        return parent?.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.AddExpression) == true ||
            parent?.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.AddAssignmentExpression) == true;
    }

    internal static bool IsLeftmostConcatenationOperand(SyntaxNode syntax)
    {
        syntax = RepositoryParameterGuard.NotNull(syntax, nameof(syntax));
        var current = syntax;
        var parent = UnwrappedParent(current);
        while (parent is Microsoft.CodeAnalysis.CSharp.Syntax.BinaryExpressionSyntax binary &&
            binary.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.AddExpression))
        {
            if (!binary.Left.Span.Contains(current.Span))
            { return false; }
            current = binary;
            parent = UnwrappedParent(current);
        }
        return parent?.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.AddAssignmentExpression) == true ||
            parent is not Microsoft.CodeAnalysis.CSharp.Syntax.InterpolationSyntax;
    }

    internal static bool IsSplicedHole(SyntaxNode syntax, Compilation? compilation)
    {
        syntax = RepositoryParameterGuard.NotNull(syntax, nameof(syntax));
        if (UnwrappedParent(syntax) is not Microsoft.CodeAnalysis.CSharp.Syntax.InterpolationSyntax
            { Parent: Microsoft.CodeAnalysis.CSharp.Syntax.InterpolatedStringExpressionSyntax text })
        { return false; }
        return compilation == null ||
            Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, text.SyntaxTree).GetOperation(text) is
                IInterpolatedStringOperation interpolated && StringOnlyInterpolationOperands(interpolated) is { IsDefault: false };
    }

    private static SyntaxNode? UnwrappedParent(SyntaxNode syntax)
    {
        syntax = RepositoryParameterGuard.NotNull(syntax, nameof(syntax));
        var parent = syntax.Parent;
        while (parent is Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax or
            Microsoft.CodeAnalysis.CSharp.Syntax.CastExpressionSyntax or
            Microsoft.CodeAnalysis.CSharp.Syntax.CheckedExpressionSyntax ||
            parent?.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.SuppressNullableWarningExpression) == true)
        { parent = parent!.Parent; }
        return parent;
    }

    private static bool IsStringIdentityConversion(IOperation operation)
    {
        return operation is IConversionOperation
        {
            OperatorMethod: null, IsTryCast: false, Conversion.IsIdentity: true,
            Type.SpecialType: SpecialType.System_String
        };
    }

    internal static IOperation? IdentityCastConcatenation(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        var current = operation;
        while (IsStringIdentityConversion(current))
        { current = ((IConversionOperation)current).Operand; }
        return !ReferenceEquals(current, operation) && IsSplicedConcatenation(current) && !current.ConstantValue.HasValue
            ? current : null;
    }

    internal static bool IsSplicedConcatenation(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return IsEmittedConcatenation(operation) ||
            operation is IInterpolatedStringOperation interpolated && StringOnlyInterpolationOperands(interpolated) is { IsDefault: false };
    }

    internal static bool IsStringOnlyInterpolationHole(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        var current = operation;
        while (current.Parent is { } parent && IsStringIdentityConversion(parent))
        { current = parent; }
        return current.Parent is IInterpolationOperation { Parent: IInterpolatedStringOperation interpolated } &&
            StringOnlyInterpolationOperands(interpolated) is { IsDefault: false };
    }

    internal static IrTerm StringConcatenationAllocates(IrFactory factory, ImmutableArray<IrTerm> operands)
    {

        RepositoryParameterGuard.RequireInitialized(operands.IsDefault, nameof(operands), "Array must be initialized.");
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        IrTerm seen = factory.Boolean(false);
        IrTerm allocates = factory.Boolean(false);
        foreach (var operand in operands)
        {
            var nonempty = factory.Binary(IrBinaryOperator.GreaterThan, factory.Length(operand),
                factory.Integer(factory.IntegerType, 0));
            allocates = factory.Binary(IrBinaryOperator.OrElse, allocates,
                factory.Binary(IrBinaryOperator.AndAlso, seen, nonempty));
            seen = factory.Binary(IrBinaryOperator.OrElse, seen, nonempty);
        }
        return allocates;
    }

    internal static bool HasBaseFinalizer(IMethodSymbol method, CancellationToken cancellationToken)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        if (method.ContainingType.SpecialType == SpecialType.System_Object)
        { return false; }
        var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        for (var ancestor = method.ContainingType.BaseType; ancestor != null; ancestor = ancestor.BaseType)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ancestor.SpecialType == SpecialType.System_Object)
            { return !ancestor.DeclaringSyntaxReferences.IsEmpty; }
            if (ancestor.TypeKind != TypeKind.Class || !seen.Add(ancestor) ||
                ancestor.DeclaringSyntaxReferences.IsEmpty ||
                !SymbolEqualityComparer.Default.Equals(ancestor.ContainingAssembly, method.ContainingAssembly) ||
                ancestor.GetMembers().Any(static member => member is IMethodSymbol { MethodKind: MethodKind.Destructor } or
                    IMethodSymbol { Name: "Finalize", IsStatic: false, Parameters.IsEmpty: true }))
            { return true; }
        }
        return true;
    }

    private static bool IsPrimaryConstructorDeclaration(Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax declaration)
    { return declaration.ParameterList != null; }

    internal static bool IsPrimaryConstructor(IMethodSymbol constructor, CancellationToken cancellationToken)
    {
        constructor = RepositoryParameterGuard.NotNull(constructor, nameof(constructor));
        return constructor is { MethodKind: MethodKind.Constructor, IsStatic: false,
            ContainingType: { TypeKind: TypeKind.Class or TypeKind.Struct },
            DeclaringSyntaxReferences.Length: 1 } &&
            constructor.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax declaration &&
            IsPrimaryConstructorDeclaration(declaration);
    }

    private static bool HasOnlyConstructorDeclarations(IMethodSymbol constructor, CancellationToken cancellationToken)
    {
        return constructor.DeclaringSyntaxReferences.All(reference =>
            reference.GetSyntax(cancellationToken) is Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax);
    }

    internal static bool IsUnmodeledStructConstructor(IMethodSymbol constructor, CancellationToken cancellationToken)
    {
        constructor = RepositoryParameterGuard.NotNull(constructor, nameof(constructor));
        if (constructor is not { MethodKind: MethodKind.Constructor, IsStatic: false, IsExtern: false } ||
            constructor.ContainingType is not { TypeKind: TypeKind.Struct } type ||
            IsModeledStruct(type))
        { return false; }
        return HasOnlyConstructorDeclarations(constructor, cancellationToken);
    }

    // Declared type syntax for admission walks that only ask whether some
    // declaration matches. Callers that must reject non-type declaration
    // syntax keep their own loop (see IsDirectObjectConstructor).
    private static IEnumerable<Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax> TypeDeclarations(
        INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax(cancellationToken) is Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax declaration)
            { yield return declaration; }
        }
    }

    internal static bool HasInstanceMemberInitializer(INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return TypeDeclarations(type, cancellationToken)
            .Any(static declaration => HasInstanceMemberInitializer(declaration.Members));
    }

    private static bool HasInstanceMemberInitializer(SyntaxList<Microsoft.CodeAnalysis.CSharp.Syntax.MemberDeclarationSyntax> members)
    { return ClassifyMemberInitializers(members).AnyInstance; }

    // One walk classifies member initializers for every admission question:
    // whether any instance initializer exists, whether any instance
    // initializer is non-pure, and whether any static field/property
    // initializer exists. Event-field initializers are always non-pure
    // instance initializers; static event initializers count for neither
    // question.
    private static (bool AnyInstance, bool AnyNonPureInstance, bool AnyStatic) ClassifyMemberInitializers(
        SyntaxList<Microsoft.CodeAnalysis.CSharp.Syntax.MemberDeclarationSyntax> members)
    {
        var anyInstance = false;
        var anyNonPureInstance = false;
        var anyStatic = false;
        foreach (var member in members)
        {
            switch (member)
            {
                case Microsoft.CodeAnalysis.CSharp.Syntax.FieldDeclarationSyntax field:
                    if (field.Modifiers.Any(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StaticKeyword))
                    {
                        if (field.Declaration.Variables.Any(static variable => variable.Initializer != null))
                        { anyStatic = true; }
                    }
                    else if (!field.Modifiers.Any(Microsoft.CodeAnalysis.CSharp.SyntaxKind.ConstKeyword))
                    {
                        foreach (var variable in field.Declaration.Variables)
                        {
                            if (variable.Initializer is { } initializer)
                            {
                                anyInstance = true;
                                if (!IsPureInitializerExpression(initializer.Value))
                                { anyNonPureInstance = true; }
                            }
                        }
                    }
                    break;
                case Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax property
                    when property.Initializer != null:
                    if (property.Modifiers.Any(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StaticKeyword))
                    { anyStatic = true; }
                    else
                    {
                        anyInstance = true;
                        if (!IsPureInitializerExpression(property.Initializer.Value))
                        { anyNonPureInstance = true; }
                    }
                    break;
                case Microsoft.CodeAnalysis.CSharp.Syntax.EventFieldDeclarationSyntax eventField
                    when !eventField.Modifiers.Any(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StaticKeyword):
                    foreach (var variable in eventField.Declaration.Variables)
                    {
                        if (variable.Initializer != null)
                        { anyInstance = true; anyNonPureInstance = true; }
                    }
                    break;
            }
        }
        return (anyInstance, anyNonPureInstance, anyStatic);
    }

    // A constant instance initializer evaluates no code and reads no state,
    // so for a beforefieldinit class (a single implicit static constructor
    // driven by static field/property initializers) it does not stop a
    // constructor from being plain. Anything else
    // (member reads, calls, lambdas, event stores) keeps the rejection.
    // The scoping matters: root-constructor paths also read
    // IsPlainConstructor, and they must keep harvesting every initializer.
    private static bool IsPureInitializerAllowanceShape(INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        return type.TypeKind == TypeKind.Class &&
            type.StaticConstructors.Length == 1 && type.StaticConstructors[0].IsImplicitlyDeclared &&
            HasStaticFieldOrPropertyInitializer(type, cancellationToken);
    }

    private static bool HasStaticFieldOrPropertyInitializer(INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        return TypeDeclarations(type, cancellationToken)
            .Any(static declaration => HasStaticFieldOrPropertyInitializer(declaration.Members));
    }

    private static bool HasStaticFieldOrPropertyInitializer(SyntaxList<Microsoft.CodeAnalysis.CSharp.Syntax.MemberDeclarationSyntax> members)
    { return ClassifyMemberInitializers(members).AnyStatic; }

    private static bool IsPureInitializerExpression(Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax expression)
    {
        return expression switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax => true,
            Microsoft.CodeAnalysis.CSharp.Syntax.DefaultExpressionSyntax => true,
            Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax parenthesized =>
                IsPureInitializerExpression(parenthesized.Expression),
            Microsoft.CodeAnalysis.CSharp.Syntax.PrefixUnaryExpressionSyntax unary
                when unary.OperatorToken.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.MinusToken) ||
                    unary.OperatorToken.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PlusToken) =>
                IsPureInitializerExpression(unary.Operand),
            _ => false
        };
    }

    internal static bool IsUserDefinedRecordCopyConstructor(IMethodSymbol constructor)
    {
        constructor = RepositoryParameterGuard.NotNull(constructor, nameof(constructor));
        return !constructor.IsImplicitlyDeclared && IsRecordCopyConstructor(constructor);
    }

    internal static bool IsSynthesizedRecordCopyConstructor(IMethodSymbol constructor)
    {
        constructor = RepositoryParameterGuard.NotNull(constructor, nameof(constructor));
        return constructor.IsImplicitlyDeclared && IsRecordCopyConstructor(constructor);
    }

    private static bool IsRecordCopyConstructor(IMethodSymbol constructor)
    {
        return constructor.OriginalDefinition is
        {
            MethodKind: MethodKind.Constructor, IsStatic: false,
            ContainingType: { IsRecord: true, TypeKind: TypeKind.Class } recordType,
            Parameters.Length: 1
        } definition &&
            definition.Parameters[0].RefKind == RefKind.None &&
            SymbolEqualityComparer.Default.Equals(definition.Parameters[0].Type, recordType);
    }

    internal static bool IsPlainConstructor(IMethodSymbol constructor, CancellationToken cancellationToken, bool allowSourceBase = false)
    {
        constructor = RepositoryParameterGuard.NotNull(constructor, nameof(constructor));
        return IsDirectObjectConstructor(constructor, false, cancellationToken, allowSourceBase) && !ChainsToThis(constructor, cancellationToken);
    }

    internal static bool IsDirectObjectConstructor(IMethodSymbol constructor, bool includeInitializers, CancellationToken cancellationToken,
        bool allowSourceBase = false, bool allowMetadataBase = false)
    {
        if (constructor is not { MethodKind: MethodKind.Constructor, IsStatic: false } ||
            constructor.ContainingType is not { TypeKind: TypeKind.Class } and not { TypeKind: TypeKind.Struct } ||
            constructor.ContainingType is { TypeKind: TypeKind.Struct } && !IsModeledStruct(constructor.ContainingType))
        { return false; }
        var type = constructor.ContainingType;
        var chainsToThis = includeInitializers && ChainsToThis(constructor, cancellationToken);
        var recordCopy = allowMetadataBase && IsUserDefinedRecordCopyConstructor(constructor);
        // A secondary constructor delegates all initializers and base
        // construction to the primary constructor on the same receiver.
        if (chainsToThis &&
            (type is { TypeKind: TypeKind.Class, IsRecord: false } || allowMetadataBase && type.TypeKind == TypeKind.Struct) &&
            TypeDeclarations(type, cancellationToken).Any(IsPrimaryConstructorDeclaration))
        { return true; }
        // A positional record's declared constructor either delegates to this(...)
        // or is a user-defined copy constructor that skips member initializers.
        if (includeInitializers && allowMetadataBase && type is { TypeKind: TypeKind.Class, IsRecord: true } &&
            (chainsToThis || recordCopy) &&
            HasOnlyConstructorDeclarations(constructor, cancellationToken) &&
            TypeDeclarations(type, cancellationToken).Any(static declaration =>
                declaration is Microsoft.CodeAnalysis.CSharp.Syntax.RecordDeclarationSyntax &&
                IsPrimaryConstructorDeclaration(declaration)) &&
            HasBaseChain(type, cancellationToken, allowMetadataBase))
        { return true; }
        var sourceBase = type.TypeKind == TypeKind.Class && type.BaseType?.SpecialType != SpecialType.System_Object;
        if (sourceBase && !includeInitializers && !allowSourceBase ||
            (sourceBase || type is { IsRecord: true, TypeKind: TypeKind.Class }) && !HasBaseChain(type, cancellationToken, allowMetadataBase) ||
            type.IsRecord && constructor.IsImplicitlyDeclared && !constructor.Parameters.IsEmpty)
        { return false; }
        var positional = includeInitializers && type is { IsRecord: true, IsGenericType: false } &&
            (type.TypeKind == TypeKind.Class || type.IsReadOnly) && !sourceBase && type.DeclaringSyntaxReferences.Length == 1;
        foreach (var reference in constructor.DeclaringSyntaxReferences)
        {
            var node = reference.GetSyntax(cancellationToken);
            if (positional && node is Microsoft.CodeAnalysis.CSharp.Syntax.RecordDeclarationSyntax record &&
                IsPrimaryConstructorDeclaration(record))
            { continue; }
            if (node is not Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax syntax ||
                syntax.Initializer is { } initializer && HasBaseConstructorInitializer(syntax) &&
                initializer.ArgumentList.Arguments.Count != 0 && !sourceBase)
            { return false; }
        }
        bool? pureInitializerShape = null;
        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax(cancellationToken) is not Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax declaration ||
                IsPrimaryConstructorDeclaration(declaration) && !positional && !recordCopy)
            { return false; }
            var (anyInitializer, anyNonPureInitializer, _) = ClassifyMemberInitializers(declaration.Members);
            if (IsPrimaryConstructorDeclaration(declaration) && !recordCopy && anyInitializer ||
                !includeInitializers && ((pureInitializerShape ??= IsPureInitializerAllowanceShape(type, cancellationToken))
                    ? anyNonPureInitializer
                    : anyInitializer))
            { return false; }
        }
        return true;
    }

    internal static bool HasSourceBaseChain(INamedTypeSymbol type, CancellationToken cancellationToken)
    { return HasBaseChain(type, cancellationToken, allowMetadataBase: false); }

    // A declared constructor's graph retains the call to its metadata base.
    // Implicit construction and initializer evaluation still require source
    // because they walk the chain without that call in the graph.
    private static bool HasBaseChain(INamedTypeSymbol type, CancellationToken cancellationToken, bool allowMetadataBase)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        if (HasFinalizer(type))
        { return false; }
        var depth = 0;
        for (var ancestor = type.BaseType; ancestor is not { SpecialType: SpecialType.System_Object }; ancestor = ancestor.BaseType)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ancestor is not { TypeKind: TypeKind.Class } || ++depth > 16 || HasFinalizer(ancestor))
            { return false; }
            var sameAssembly = SymbolEqualityComparer.Default.Equals(ancestor.ContainingAssembly, type.ContainingAssembly);
            if (allowMetadataBase && !sameAssembly && ancestor.DeclaringSyntaxReferences.IsEmpty)
            { continue; }
            if (!sameAssembly || ancestor.DeclaringSyntaxReferences.IsEmpty)
            { return false; }
            foreach (var reference in ancestor.DeclaringSyntaxReferences)
            {
                // A declared constructor retains the call to the primary
                // base in its graph. Implicit chains still need plain bases.
                if (reference.GetSyntax(cancellationToken) is not Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax declaration ||
                    IsPrimaryConstructorDeclaration(declaration) && !allowMetadataBase)
                { return false; }
            }
        }
        return true;

        static bool HasFinalizer(INamedTypeSymbol candidate)
        { return candidate.GetMembers().Any(static member => member is IMethodSymbol { MethodKind: MethodKind.Destructor }); }
    }

    internal static bool TryImplicitBaseConstructor(INamedTypeSymbol type, CancellationToken cancellationToken,
        out IMethodSymbol? constructor, bool allowMetadataBase = false)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        constructor = null;
        if (type.TypeKind != TypeKind.Class || type.BaseType is not { } baseType)
        { return false; }
        if (baseType.SpecialType == SpecialType.System_Object)
        { return true; }
        if (!HasBaseChain(type, cancellationToken, allowMetadataBase))
        { return false; }
        foreach (var candidate in baseType.InstanceConstructors)
        {
            if (candidate.Parameters.IsEmpty)
            {
                if (constructor != null || candidate.DeclaredAccessibility == Accessibility.Private)
                { return false; }
                constructor = candidate;
            }
            else if (candidate.Parameters.All(static parameter => parameter.IsOptional || parameter.IsParams))
            { return false; }
        }
        return constructor != null;
    }

    internal static bool ConstructorDispatchesOnThis(IMethodSymbol constructor, Compilation? compilation, CancellationToken cancellationToken)
    {
        constructor = RepositoryParameterGuard.NotNull(constructor, nameof(constructor));
        for (var depth = 0; depth < 16; depth++)
        {
            if (constructor.IsImplicitlyDeclared)
            { return false; }
            if (compilation == null || constructor.DeclaringSyntaxReferences.Length != 1 ||
                constructor.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not { } syntax ||
                !compilation.ContainsSyntaxTree(syntax.SyntaxTree) ||
                Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, syntax.SyntaxTree).GetOperation(syntax, cancellationToken) is not { } body)
            { return true; }
            IMethodSymbol? chained = null;
            foreach (var operation in body.Descendants())
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (operation)
                {
                    case IInvocationOperation { Instance: IInstanceReferenceOperation, TargetMethod.MethodKind: MethodKind.Constructor } call:
                        if (SymbolEqualityComparer.Default.Equals(call.TargetMethod.ContainingType, constructor.ContainingType))
                        { chained = call.TargetMethod; }
                        break;
                    case IOperation dispatchedOperation when IsVirtualThisDispatch(dispatchedOperation):
                        return true;
                    case IPropertyReferenceOperation { Instance: IInstanceReferenceOperation receiver, Property: var property }
                        when (property.IsVirtual || property.IsAbstract || property.IsOverride) && !IsBaseAccess(receiver):
                        return true;
                    case IEventReferenceOperation { Instance: IInstanceReferenceOperation receiver, Event: var accessed }
                        when (accessed.IsVirtual || accessed.IsAbstract || accessed.IsOverride) && !IsBaseAccess(receiver):
                        return true;
                }
            }
            if (chained == null)
            { return false; }
            constructor = chained;
        }
        return true;

        static bool IsVirtualThisDispatch(IOperation operation)
        {
            return operation is
                IInvocationOperation { Instance: IInstanceReferenceOperation, IsVirtual: true } or
                IMethodReferenceOperation { Instance: IInstanceReferenceOperation, IsVirtual: true };
        }

        static bool IsBaseAccess(IOperation receiver)
        { return receiver.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.BaseExpressionSyntax; }
    }

    // Syntactic chain classification for callers that already hold the single
    // declared constructor syntax. Unlike ChainsToThis, these carry no struct
    // guard: a struct : this() delegating to the implicit parameterless
    // constructor still counts as a this-chain here.
    internal static bool HasThisConstructorInitializer(
        Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax declaration)
    {
        declaration = RepositoryParameterGuard.NotNull(declaration, nameof(declaration));
        return declaration.Initializer?.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.ThisConstructorInitializer) == true;
    }

    internal static bool HasBaseConstructorInitializer(
        Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax declaration)
    {
        declaration = RepositoryParameterGuard.NotNull(declaration, nameof(declaration));
        return declaration.Initializer?.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.BaseConstructorInitializer) == true;
    }

    internal static bool ChainsToThis(IMethodSymbol constructor, CancellationToken cancellationToken)
    {
        constructor = RepositoryParameterGuard.NotNull(constructor, nameof(constructor));
        return constructor.MethodKind == MethodKind.Constructor && constructor.DeclaringSyntaxReferences.Any(reference =>
            reference.GetSyntax(cancellationToken) is Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax declaration &&
            HasThisConstructorInitializer(declaration) &&
            !(constructor.ContainingType.TypeKind == TypeKind.Struct && declaration.Initializer!.ArgumentList.Arguments.Count == 0 &&
                constructor.ContainingType.InstanceConstructors.All(static other => !other.Parameters.IsEmpty || other.IsImplicitlyDeclared)));
    }

    internal static bool IsChainedConstructorCall(IInvocationOperation invocation, IMethodSymbol owner, TotalLoweringContext? context = null)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        // Roslyn saves this before evaluating a branching initializer argument.
        return invocation.TargetMethod.MethodKind == MethodKind.Constructor && owner.MethodKind == MethodKind.Constructor &&
            (invocation.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } ||
                invocation.Instance is IFlowCaptureReferenceOperation capture && context?.IsThisCapture(capture.Id) == true) &&
            (SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.ContainingType, owner.ContainingType) ||
                IsSourceBaseConstructorCall(invocation.TargetMethod, owner.ContainingType));
    }

    internal static bool IsSourceBaseConstructorCall(IMethodSymbol target, INamedTypeSymbol? type)
    {
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
        return type is { TypeKind: TypeKind.Class, BaseType: { SpecialType: not SpecialType.System_Object } baseType } &&
            target.MethodKind == MethodKind.Constructor && !target.IsStatic &&
            SymbolEqualityComparer.Default.Equals(target.ContainingType, baseType) &&
            SymbolEqualityComparer.Default.Equals(baseType.ContainingAssembly, type.ContainingAssembly) &&
            !baseType.DeclaringSyntaxReferences.IsEmpty;
    }

    internal static bool IsObjectConstructorCall(IOperation? operation)
    {
        return operation is IInvocationOperation
        {
            TargetMethod: { MethodKind: MethodKind.Constructor, ContainingType.SpecialType: SpecialType.System_Object },
            Arguments.Length: 0
        };
    }

    internal static bool IsCoreObjectCreation(IObjectCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation is
        {
            Type.SpecialType: SpecialType.System_Object,
            Constructor.Parameters.Length: 0, Arguments.Length: 0, Initializer: null
        } &&
            creation.Constructor.DeclaringSyntaxReferences.Length == 0;
    }

    internal static bool IsInterpolatedStringHandler(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol { TypeKind: TypeKind.Struct } named &&
            named.GetAttributes().Any(static attribute => attribute.AttributeClass is
            {
                MetadataName: "InterpolatedStringHandlerAttribute",
                ContainingNamespace:
                {
                    Name: "CompilerServices",
                    ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
                }
            });
    }

    internal static bool IsOpaqueStructCreation(IObjectCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation is { Type: { IsValueType: true, TypeKind: TypeKind.Struct } type, Constructor: { } constructor } &&
            (!type.IsRefLikeType || IsInterpolatedStringHandler(type) ||
                constructor.Parameters.All(static parameter => parameter.RefKind == RefKind.None &&
                    IsValueDomain(parameter.Type) && !IsPointerType(parameter.Type))) &&
            constructor.DeclaringSyntaxReferences.IsEmpty && type.DeclaringSyntaxReferences.IsEmpty && IsOpaqueDomain(type) &&
            type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T;
    }

    internal static bool IsImplicitDefaultStructCreation(IObjectCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation is
        {
            Type: { IsValueType: true, TypeKind: TypeKind.Struct } type,
            Constructor.IsImplicitlyDeclared: true,
            Arguments.IsEmpty: true
        } && creation.Initializer is not { Initializers.IsEmpty: false } &&
            IsOpaqueDomain(type) && !IsModeledStruct(type) &&
            type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T;
    }

    internal static bool IsOpaqueStringCreation(IObjectCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation is
        {
            Type.SpecialType: SpecialType.System_String,
            Initializer: null,
            Constructor: { DeclaringSyntaxReferences.IsEmpty: true } constructor
        } && constructor.Parameters.All(static parameter => parameter.RefKind == RefKind.None &&
            IsValueDomain(parameter.Type) && !IsPointerType(parameter.Type));
    }

    internal static bool IsTargetTypedStructCreation(IConversionOperation conversion)
    {
        conversion = RepositoryParameterGuard.NotNull(conversion, nameof(conversion));
        return conversion is { OperatorMethod: null, Operand: IObjectCreationOperation { Type: { IsValueType: true, TypeKind: TypeKind.Struct } type } } &&
            IsOpaqueDomain(type) && !IsModeledStruct(type) &&
            type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T &&
            IsTargetTypedCreation(conversion);
    }

    internal static bool IsUnmodeledStructConstruction(IObjectCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation is { Type: { } type, Constructor: { } constructor } &&
            IsUnmodeledSourceStruct(type) && IsByValueSourceConstructor(constructor, creation.Arguments);
    }

    internal static bool IsByValueSourceConstructor(IMethodSymbol constructor, ImmutableArray<IArgumentOperation> arguments)
    {
        return constructor is { MethodKind: MethodKind.Constructor, DeclaringSyntaxReferences.IsEmpty: false } &&
            constructor.Parameters.All(static parameter => parameter.RefKind == RefKind.None) &&
            !arguments.IsDefault && arguments.All(static argument => argument.ArgumentKind != ArgumentKind.ParamArray);
    }

    internal static bool IsDelegatingOpaqueStructConstructor(IMethodSymbol constructor, CancellationToken cancellationToken)
    {
        return constructor is { MethodKind: MethodKind.Constructor, IsStatic: false, IsImplicitlyDeclared: false } &&
            IsUnmodeledSourceStruct(constructor.ContainingType) && ChainsToThis(constructor, cancellationToken);
    }

    internal static bool IsUnmodeledSourceStruct(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return type is { IsValueType: true, IsRefLikeType: false, TypeKind: TypeKind.Struct } &&
            !type.DeclaringSyntaxReferences.IsEmpty && IsOpaqueDomain(type) && !IsModeledStruct(type) &&
            type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T;
    }

    internal static bool IsExplicitDelegateCreation(IDelegateCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return !creation.IsImplicit && IsNamedDelegateType(creation.Type) &&
            creation.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.ObjectCreationExpressionSyntax &&
            creation.Target is IMethodReferenceOperation
            {
                Method: { MethodKind: MethodKind.Ordinary, Arity: 0, ContainingType.Arity: 0 }
            } target &&
            !IsDispatched(target.Method) &&
            (target is { Instance: null, Method: { IsStatic: true } } &&
                IsUnboundMethodGroup(creation, target.Method) ||
                target is { Instance.Type.IsReferenceType: true } &&
                IsOrdinaryInstanceMethod(target.Method));
    }

    internal static bool IsStaticExplicitDelegateCreation(IDelegateCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation.Target is IMethodReferenceOperation { Instance: null, Method: { IsStatic: true } } &&
            IsExplicitDelegateCreation(creation);
    }

    private static bool IsUnboundMethodGroup(IDelegateCreationOperation creation, IMethodSymbol method)
    {
        return !method.IsExtensionMethod || creation.Type is INamedTypeSymbol delegateType &&
            delegateType.DelegateInvokeMethod?.Parameters.Length == method.Parameters.Length;
    }

    internal static IOperation? ClosedExtensionReceiver(IDelegateCreationOperation creation, Compilation? compilation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        if (compilation == null || creation.Type is not INamedTypeSymbol { DelegateInvokeMethod: { } invoke } ||
            creation.Target is not IMethodReferenceOperation
            {
                Instance: null, Method: { IsExtensionMethod: true, IsStatic: true, ReducedFrom: null } method
            } reference || method.Parameters.Length != invoke.Parameters.Length + 1 ||
            method.Parameters[0] is not { RefKind: RefKind.None, Type.IsReferenceType: true } ||
            !compilation.ContainsSyntaxTree(reference.Syntax.SyntaxTree))
        { return null; }

        var model = Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, reference.Syntax.SyntaxTree);
        return model.GetOperation(reference.Syntax) is IMethodReferenceOperation { Instance: { } receiver } original &&
            SymbolEqualityComparer.Default.Equals(method, original.Method) && IsReferenceDomain(receiver.Type) &&
            IsAdmittedExtensionReceiver(receiver, depth: 0)
            ? receiver : null;
    }

    private static bool IsAdmittedExtensionReceiver(IOperation receiver, int depth)
    {
        if (depth > 8)
        { return false; }
        return receiver switch
        {
            IParameterReferenceOperation or ILocalReferenceOperation or IInstanceReferenceOperation or
                IFieldReferenceOperation or IPropertyReferenceOperation or IInvocationOperation or
                IObjectCreationOperation or IArrayElementReferenceOperation or IArrayCreationOperation or
                ILiteralOperation => true,
            IParenthesizedOperation parenthesized => IsAdmittedExtensionReceiver(parenthesized.Operand, depth + 1),
            IConversionOperation { ConstantValue: { HasValue: true, Value: null } } => true,
            IConversionOperation { OperatorMethod: null, IsTryCast: false } conversion =>
                IsAdmittedExtensionReceiver(conversion.Operand, depth + 1),
            IConditionalOperation { IsRef: false, WhenFalse: { } whenFalse } conditional =>
                IsAdmittedExtensionReceiver(conditional.WhenTrue, depth + 1) &&
                IsAdmittedExtensionReceiver(whenFalse, depth + 1),
            ICoalesceOperation coalesce => IsReferenceDomain(coalesce.Value.Type) &&
                IsReferenceDomain(coalesce.WhenNull.Type) &&
                IsAdmittedExtensionReceiver(coalesce.Value, depth + 1) &&
                IsAdmittedExtensionReceiver(coalesce.WhenNull, depth + 1),
            _ => false
        };
    }

    internal static bool IsInstanceMethodGroupConversion(IDelegateCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return IsNamedDelegateType(creation.Type) &&
            creation.Target is IMethodReferenceOperation
            {
                Instance: { Type: { IsReferenceType: true } receiverType } receiver,
                Method: { } method
            } &&
            !method.IsStatic &&
            (method.MethodKind == MethodKind.DelegateInvoke && receiverType.TypeKind == TypeKind.Delegate ||
                IsOrdinaryInstanceMethod(method) && !IsDispatched(method) &&
                    (receiver is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } ||
                        IsMethodGroupReceiverKind(receiverType)));
    }

    internal static bool IsValueTypeMethodGroupConversion(IDelegateCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return IsNamedDelegateType(creation.Type) &&
            creation.Target is IMethodReferenceOperation
            {
                Instance: { Type: { IsValueType: true, IsRefLikeType: false } receiverType },
                Method: { } method
            } &&
            IsOrdinaryInstanceMethod(method) &&
            receiverType.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T;
    }

    internal static bool IsStaticMethodGroupConversion(IDelegateCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return !IsExplicitDelegateCreation(creation) &&
            IsNamedDelegateType(creation.Type) &&
            creation.Target is IMethodReferenceOperation
            {
                Instance: null,
                Method: { MethodKind: MethodKind.Ordinary or MethodKind.LocalFunction, IsStatic: true, ReducedFrom: null } method
            } &&
            IsUnboundMethodGroup(creation, method);
    }

    internal static bool IsNamedDelegateType(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol { TypeKind: TypeKind.Delegate };
    }

    internal static bool IsObjectCreationDelegateConversion(IDelegateCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation is
            {
                Type: { TypeKind: TypeKind.Delegate },
                Syntax: Microsoft.CodeAnalysis.CSharp.Syntax.BaseObjectCreationExpressionSyntax
            } &&
            SymbolEqualityComparer.Default.Equals(creation.Type, creation.Target.Type);
    }

    internal static TotalScalarRule DelegateReceiver(IrFactory factory, IrTerm receiver, IrExceptionKind exception, IrTerm? mayCheckNull = null)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        receiver = RepositoryParameterGuard.NotNull(receiver, nameof(receiver));
        var isNull = factory.Binary(IrBinaryOperator.Equal, receiver, factory.Null(receiver.Type));
        var fails = mayCheckNull == null ? isNull : factory.Binary(IrBinaryOperator.AndAlso, isNull, mayCheckNull);
        return new(receiver,
            [new(exception, fails)],
            FrontendSubsetClassification.Exact);
    }

    internal static bool DelegateValueIsErased(IDelegateCreationOperation creation, Compilation? compilation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        if (compilation == null)
        { return false; }
        return IsDropped(ErasureValue(creation.Syntax, climbWrappers: false), compilation);
    }

    internal static bool BoxMayBeErased(IOperation boxing, Compilation? compilation)
    {
        boxing = RepositoryParameterGuard.NotNull(boxing, nameof(boxing));
        return compilation != null && boxing is IConversionOperation &&
            IsDropped(ErasureValue(boxing.Syntax, climbWrappers: true), compilation);
    }

    // Parenthesized wrappers always climb; the wider wrappers (casts, binary
    // and pattern expressions, and a conditional's branches) climb only for
    // boxing erasure, never for delegate erasure.
    private static SyntaxNode ErasureValue(SyntaxNode value, bool climbWrappers)
    {
        while (value.Parent is { } parent &&
            (parent is Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax ||
                climbWrappers && (parent is Microsoft.CodeAnalysis.CSharp.Syntax.CastExpressionSyntax or
                    Microsoft.CodeAnalysis.CSharp.Syntax.BinaryExpressionSyntax or
                    Microsoft.CodeAnalysis.CSharp.Syntax.IsPatternExpressionSyntax ||
                    parent is Microsoft.CodeAnalysis.CSharp.Syntax.ConditionalExpressionSyntax conditional &&
                        conditional.Condition != value)))
        { value = parent; }
        return value;
    }

    private static bool IsDropped(SyntaxNode value, Compilation compilation)
    {
        var model = Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, value.SyntaxTree);
        ILocalSymbol? local = null;
        if (value.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax assignment &&
            assignment.Right == value && assignment.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionStatementSyntax &&
            model.GetOperation(assignment) is ISimpleAssignmentOperation { IsRef: false } store)
        {
            if (store.Target is IDiscardOperation)
            { return true; }
            local = (store.Target as ILocalReferenceOperation)?.Local;
        }
        else if (value.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.EqualsValueClauseSyntax { Parent: Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclaratorSyntax declaration })
        { local = model.GetDeclaredSymbol(declaration) as ILocalSymbol; }

        if (model.Compilation.Options.OptimizationLevel != OptimizationLevel.Release ||
            local is not { RefKind: RefKind.None, ContainingSymbol: IMethodSymbol owner } ||
            owner.DeclaringSyntaxReferences.Length != 1 ||
            model.GetOperation(owner.DeclaringSyntaxReferences[0].GetSyntax()) is not { } body)
        { return false; }
        foreach (var reference in body.Descendants().OfType<ILocalReferenceOperation>())
        {
            if (!SymbolEqualityComparer.Default.Equals(reference.Local, local))
            { continue; }
            if (!(reference.Parent is ISimpleAssignmentOperation { IsRef: false } write &&
                ReferenceEquals(write.Target, reference) &&
                write.Syntax.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionStatementSyntax))
            { return false; }
            for (var ancestor = reference.Parent; ancestor != null && ancestor != body; ancestor = ancestor.Parent)
            {
                if (ancestor is IAnonymousFunctionOperation or ILocalFunctionOperation)
                { return false; }
            }
        }
        return true;
    }

    internal static bool DelegateValueEscapesDirectly(IDelegateCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation.Syntax.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ReturnStatementSyntax or
            Microsoft.CodeAnalysis.CSharp.Syntax.ArrowExpressionClauseSyntax;
    }

    internal static bool IsScalarBoxing(IConversionOperation conversion)
    {
        conversion = RepositoryParameterGuard.NotNull(conversion, nameof(conversion));
        return conversion.Type?.SpecialType == SpecialType.System_Object && IsScalar(conversion.Operand.Type) && !IsEnum(conversion.Operand.Type) &&
            conversion.OperatorMethod == null && conversion.Conversion.Exists && !conversion.IsTryCast;
    }

    // A creation stored in a local that is itself returned (through the
    // same value-conveying wrappers as a direct return) cannot be erased
    // by Release emission either: the returned reference is a read, so
    // the creation and its receiver check are emitted exactly like the
    // direct-return case. References inside nested anonymous or local
    // functions do not count (their returns are not the owner's), and a
    // store to anything but a local (field, discard) is not a local hop.
    internal static bool DelegateValueEscapesThroughLocal(IDelegateCreationOperation creation, Compilation? compilation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        if (compilation == null)
        { return false; }
        var model = Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, creation.Syntax.SyntaxTree);
        ILocalSymbol? local;
        var value = creation.Syntax;
        while (true)
        {
            switch (UnwrappedParent(value))
            {
                case Microsoft.CodeAnalysis.CSharp.Syntax.EqualsValueClauseSyntax
                { Parent: Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclaratorSyntax declaration }:
                    local = model.GetDeclaredSymbol(declaration) as ILocalSymbol;
                    break;
                case Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax assignment
                    when assignment.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.SimpleAssignmentExpression) &&
                        assignment.Right.Span.Contains(value.Span):
                    local = model.GetOperation(assignment) is ISimpleAssignmentOperation { IsRef: false } store
                        ? (store.Target as ILocalReferenceOperation)?.Local
                        : null;
                    break;
                case Microsoft.CodeAnalysis.CSharp.Syntax.ConditionalExpressionSyntax conditional
                    when !conditional.Condition.Span.Contains(value.Span):
                case Microsoft.CodeAnalysis.CSharp.Syntax.BinaryExpressionSyntax binary
                    when binary.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.CoalesceExpression) ||
                        binary.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.AsExpression):
                    value = UnwrappedParent(value)!;
                    continue;
                default:
                    return false;
            }
            break;
        }
        if (local is not { RefKind: RefKind.None, ContainingSymbol: IMethodSymbol owner } ||
            owner.DeclaringSyntaxReferences.Length != 1 ||
            model.GetOperation(owner.DeclaringSyntaxReferences[0].GetSyntax()) is not { } body)
        { return false; }
        foreach (var reference in body.Descendants().OfType<ILocalReferenceOperation>())
        {
            if (!SymbolEqualityComparer.Default.Equals(reference.Local, local))
            { continue; }
            if (reference.Parent is ISimpleAssignmentOperation { IsRef: false } write &&
                ReferenceEquals(write.Target, reference))
            { continue; }
            var insideNestedFunction = false;
            for (var ancestor = reference.Parent; ancestor != null && ancestor != body; ancestor = ancestor.Parent)
            {
                if (ancestor is IAnonymousFunctionOperation or ILocalFunctionOperation)
                { insideNestedFunction = true; break; }
            }
            if (!insideNestedFunction && SyntaxConveysValueToReturn(reference.Syntax))
            { return true; }
        }
        return false;
    }

    private static bool SyntaxConveysValueToReturn(SyntaxNode value)
    {
        while (UnwrappedParent(value) is { } parent)
        {
            switch (parent)
            {
                case Microsoft.CodeAnalysis.CSharp.Syntax.ReturnStatementSyntax or
                    Microsoft.CodeAnalysis.CSharp.Syntax.ArrowExpressionClauseSyntax:
                    return true;
                case Microsoft.CodeAnalysis.CSharp.Syntax.ConditionalExpressionSyntax conditional
                    when !conditional.Condition.Span.Contains(value.Span):
                case Microsoft.CodeAnalysis.CSharp.Syntax.BinaryExpressionSyntax binary
                    when binary.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.CoalesceExpression) ||
                        binary.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.AsExpression):
                case Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax assignment
                    when assignment.Right.Span.Contains(value.Span):
                    value = parent;
                    break;
                default:
                    return false;
            }
        }
        return false;
    }
}
