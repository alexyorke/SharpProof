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

    internal static bool IsSupportedArrayCreation(IArrayCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation is { Type: IArrayTypeSymbol { IsSZArray: true }, DimensionSizes.Length: 1 } &&
            creation.DimensionSizes[0].Type?.SpecialType == SpecialType.System_Int32 && IsReferenceDomain(creation.Type) &&
            (creation.Initializer == null ||
                creation.DimensionSizes[0].ConstantValue is { HasValue: true, Value: int length } &&
                length == creation.Initializer.ElementValues.Length &&
                creation.Initializer.ElementValues.All(IsConstantArrayElement));
    }

    // Validate the shape before allocating. Only numeric elements may need
    // evaluation, since reference-valued stores could escape their contents.
    internal static bool IsSupportedRectangularArrayInitializer(IArrayCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        if (creation is not { Type: IArrayTypeSymbol { Rank: 2 } array, DimensionSizes.Length: 2, Initializer: { } initializer } ||
            !IsReferenceDomain(array) ||
            creation.DimensionSizes[0].ConstantValue is not { HasValue: true, Value: int rows } ||
            creation.DimensionSizes[1].ConstantValue is not { HasValue: true, Value: int columns } ||
            rows != initializer.ElementValues.Length || columns < 0 ||
            (long)rows * columns > 0x7FEFFFFF / (array.ElementType.SpecialType == SpecialType.System_Decimal ? 16 : 8))
        { return false; }
        var numeric = IsScalar(array.ElementType) || IsFloatingPoint(array.ElementType);
        return initializer.ElementValues.All(row =>
            row is IArrayInitializerOperation values && values.ElementValues.Length == columns &&
            values.ElementValues.All(element => SymbolEqualityComparer.Default.Equals(element.Type, array.ElementType) &&
                (numeric || IsConstantArrayElement(element))));
    }

    // C# allocates the array, then evaluates and stores each element in order.
    // Booleans, integers and enums have modeled values. Other stores record
    // effects only. No element can carry an object reference.
    internal static bool IsSupportedElementwiseArrayInitializer(IArrayCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation is { Type: IArrayTypeSymbol array, DimensionSizes.Length: 1, Initializer: { } initializer } &&
            creation.DimensionSizes[0].Type?.SpecialType == SpecialType.System_Int32 &&
            creation.DimensionSizes[0].ConstantValue is { HasValue: true, Value: int length } &&
            length == initializer.ElementValues.Length && IsElementwiseArray(array, initializer.ElementValues);
    }

    // An initializer of an array of class, interface, delegate, string or object
    // elements whose elements are not all constants: C# allocates the array,
    // then evaluates each element and stores it, in order. The array is exactly
    // the declared array type, so a store cannot be refused by array
    // covariance. Reads of its elements stay approximations.
    internal static bool IsSupportedReferenceArrayInitializer(IArrayCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation is { Type: IArrayTypeSymbol array, DimensionSizes.Length: 1, Initializer: { } initializer } &&
            creation.DimensionSizes[0].Type?.SpecialType == SpecialType.System_Int32 &&
            creation.DimensionSizes[0].ConstantValue is { HasValue: true, Value: int length } &&
            length == initializer.ElementValues.Length && IsReferenceElementArray(array, initializer.ElementValues);
    }

    // An initializer of an array of struct or type-parameter elements whose
    // elements are not all constants. Nullable elements are not included.
    internal static bool IsSupportedValueArrayInitializer(IArrayCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation is { Type: IArrayTypeSymbol { IsSZArray: true } array, DimensionSizes.Length: 1, Initializer: { } initializer } &&
            creation.DimensionSizes[0].Type?.SpecialType == SpecialType.System_Int32 &&
            creation.DimensionSizes[0].ConstantValue is { HasValue: true, Value: int length } &&
            length == initializer.ElementValues.Length && IsReferenceDomain(array) &&
            (array.ElementType is ITypeParameterSymbol { IsReferenceType: false } ||
                array.ElementType.TypeKind == TypeKind.Struct && array.ElementType.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T);
    }

    // The same for a collection expression without spreads, such as `[a, b]`,
    // of such an array.
    internal static bool IsSupportedReferenceArrayCollection(ICollectionExpressionOperation collection)
    {
        collection = RepositoryParameterGuard.NotNull(collection, nameof(collection));
        return collection.Type is IArrayTypeSymbol array && collection.ConstructMethod == null &&
            !collection.Elements.IsEmpty && IsReferenceElementArray(array, collection.Elements);
    }

    private static bool IsReferenceElementArray(IArrayTypeSymbol array, ImmutableArray<IOperation> elements)
    {
        return array.IsSZArray && IsReferenceDomain(array.ElementType) && IsReferenceDomain(array) &&
            elements.All(element => element is not ISpreadOperation &&
                SymbolEqualityComparer.Default.Equals(element.Type, array.ElementType));
    }

    // The same for a collection expression without spreads, such as `[a, b]`,
    // including nullable values whose underlying type is unmanaged.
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
                array.ElementType.SpecialType == SpecialType.System_DateTime ||
                GetNullableUnderlyingType(array.ElementType) is { IsUnmanagedType: true }) &&
            IsReferenceDomain(array) &&
            elements.All(element => element is not ISpreadOperation &&
                SymbolEqualityComparer.Default.Equals(element.Type, array.ElementType));
    }

    // Use an upper bound on element storage for the allocation limit. A nullable
    // value may need a presence flag and padding up to the alignment of its value.
    internal static bool TryGetRectangularArrayElementWidth(ITypeSymbol element, out int bytes)
    {
        element = RepositoryParameterGuard.NotNull(element, nameof(element));
        var underlying = GetNullableUnderlyingType(element);
        var value = underlying ?? element;
        if (!value.IsReferenceType && !IsScalar(value) && !IsFloatingPoint(value))
        {
            bytes = 0;
            return false;
        }
        bytes = value.SpecialType == SpecialType.System_Decimal ? 16 : 8;
        if (underlying != null)
        { bytes += 8; }
        return true;
    }

    // An empty collection expression `[]` whose target is a class with a
    // parameterless constructor, such as List<T>, HashSet<T> or
    // Dictionary<TKey, TValue>, runs that constructor and adds nothing: it
    // is `new T()`. Its identity conversion to the same type is the
    // expression. The constructor, or null for any other operation.
    internal static IMethodSymbol? EmptyCollectionConstructor(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        if (operation is IConversionOperation { OperatorMethod: null, IsTryCast: false, Operand: ICollectionExpressionOperation converted } conversion &&
            !conversion.Conversion.IsUserDefined && SymbolEqualityComparer.Default.Equals(conversion.Type, converted.Type))
        { operation = converted; }
        return operation is ICollectionExpressionOperation
        {
            Elements.IsEmpty: true, Type: INamedTypeSymbol { TypeKind: TypeKind.Class } type,
            ConstructMethod: IMethodSymbol { MethodKind: MethodKind.Constructor, IsStatic: false, Parameters.IsEmpty: true } constructor
        } && SymbolEqualityComparer.Default.Equals(constructor.ContainingType, type) ? constructor : null;
    }

    // The constructor that `new T(...)` without an initializer, or an empty
    // `[]`, runs; null for any other operation.
    internal static IMethodSymbol? EmptyCreationConstructor(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation is IObjectCreationOperation { Initializer: null, Constructor: { } constructor }
            ? constructor : EmptyCollectionConstructor(operation);
    }

    // The element type of the array an empty collection expression `[]` evaluates to, or null for any other operation. The
    // compiler returns the cached empty array of the element type, `Array.Empty<T>()`, for an array
    // target and for IEnumerable<T>, IReadOnlyCollection<T> and IReadOnlyList<T>, which hold an array
    // (EmptyCollectionRuntimeTests runs it). ICollection<T> and IList<T> hold a fresh List<T> and stay
    // with the operations the model does not lower. Its identity conversion to the same type is the
    // expression.
    internal static ITypeSymbol? EmptyCollectionElement(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        if (operation is IConversionOperation { OperatorMethod: null, IsTryCast: false, Operand: ICollectionExpressionOperation converted } conversion &&
            !conversion.Conversion.IsUserDefined && SymbolEqualityComparer.Default.Equals(conversion.Type, converted.Type))
        { operation = converted; }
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
        return element is not ISpreadOperation && element.ConstantValue.HasValue &&
            (IsScalar(element.Type) || element.ConstantValue.Value == null && (element.Type == null || IsReferenceDomain(element.Type)) ||
                element.Type?.SpecialType == SpecialType.System_String && element.ConstantValue.Value is string text &&
                Utf16WellFormedness.IsWellFormed(text));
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

    // The operand a concatenation formats: one that is not a string, seen
    // through the conversion to object the binder adds. Null for a string or a
    // null operand.
    internal static IOperation? FormattedConcatenationOperand(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        var operand = operation is IConversionOperation
        {
            OperatorMethod: null, IsImplicit: true, Type.SpecialType: SpecialType.System_Object
        } boxed ? boxed.Operand : operation;
        return operand.Type is null or { SpecialType: SpecialType.System_String } ? null : operand;
    }

    // A string `+`, over strings or with one operand the compiler formats.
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

    // Whether the compiler may flatten this expression into an enclosing `+`
    // or `+=` string concatenation. Parentheses, casts, `!`, checked and
    // unchecked do not stop it.
    internal static bool IsConcatenationOperand(SyntaxNode syntax)
    {
        syntax = RepositoryParameterGuard.NotNull(syntax, nameof(syntax));
        var parent = UnwrappedParent(syntax);
        return parent?.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.AddExpression) == true ||
            parent?.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.AddAssignmentExpression) == true;
    }

    // Whether the compiler flattens this expression into the concatenation of
    // an interpolation whose holes are all strings. A later hole with control
    // flow makes the control-flow graph capture the expression, away from that
    // parent, so syntax is read. Without a model it counts as flattened.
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

    // An explicit identity cast to string emits no code, so the compiler
    // flattens a concatenation beneath it into the enclosing chain.
    internal static IOperation? IdentityCastConcatenation(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        var current = operation;
        while (current is IConversionOperation
            {
                OperatorMethod: null, IsTryCast: false, Conversion.IsIdentity: true,
                Type.SpecialType: SpecialType.System_String
            } conversion)
        { current = conversion.Operand; }
        return !ReferenceEquals(current, operation) && IsSplicedConcatenation(current) && !current.ConstantValue.HasValue
            ? current : null;
    }

    // A string concatenation the compiler splices into an enclosing `+` chain:
    // a binary `+`, or an interpolated string whose parts are all strings.
    internal static bool IsSplicedConcatenation(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return IsEmittedConcatenation(operation) ||
            operation is IInterpolatedStringOperation interpolated && StringOnlyInterpolationOperands(interpolated) is { IsDefault: false };
    }

    // Whether an operand is a hole of a string-only interpolation, looking
    // through identity casts to string. The compiler splices such a hole into
    // the interpolation's concatenation, as it does a `+` operand.
    internal static bool IsStringOnlyInterpolationHole(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        var current = operation;
        while (current.Parent is IConversionOperation
            {
                OperatorMethod: null, IsTryCast: false, Conversion.IsIdentity: true,
                Type.SpecialType: SpecialType.System_String
            } cast)
        { current = cast; }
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
            // Total Length(null) is zero, matching String.Concat's treatment.
            var nonempty = factory.Binary(IrBinaryOperator.GreaterThan, factory.Length(operand),
                factory.Integer(factory.IntegerType, 0));
            allocates = factory.Binary(IrBinaryOperator.OrElse, allocates,
                factory.Binary(IrBinaryOperator.AndAlso, seen, nonempty));
            seen = factory.Binary(IrBinaryOperator.OrElse, seen, nonempty);
        }
        return allocates;
    }

    // A declaration with no instance initializers outside the body graph.
    // A graph caller can also run a source base call in that graph. The
    // ordinary plain-constructor check still requires a direct object base.
    internal static bool IsPlainConstructor(IMethodSymbol constructor, CancellationToken cancellationToken, bool allowSourceBase = false)
    {
        constructor = RepositoryParameterGuard.NotNull(constructor, nameof(constructor));
        return IsDirectObjectConstructor(constructor, false, cancellationToken, allowSourceBase) && !ChainsToThis(constructor, cancellationToken);
    }

    internal static bool IsDirectObjectConstructor(IMethodSymbol constructor, bool includeInitializers, CancellationToken cancellationToken,
        bool allowSourceBase = false)
    {
        if (constructor is not { MethodKind: MethodKind.Constructor, IsStatic: false } ||
            constructor.ContainingType is not { TypeKind: TypeKind.Class } and not { TypeKind: TypeKind.Struct } ||
            constructor.ContainingType is { TypeKind: TypeKind.Struct } && !IsModeledStruct(constructor.ContainingType))
        { return false; }
        var type = constructor.ContainingType;
        // A declared, non-copy record constructor with an object base runs
        // like an ordinary class constructor. Keep synthesized constructors,
        // constructor chains and instance initializers outside this path.
        if (type.IsRecord &&
            (constructor.IsImplicitlyDeclared || type.BaseType?.SpecialType != SpecialType.System_Object ||
             !HasSourceBaseChain(type, cancellationToken) || ChainsToThis(constructor, cancellationToken) ||
             constructor.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(constructor.Parameters[0].Type, type)))
        { return false; }
        // The body graph includes the base constructor call. A caller that
        // cannot run this class's initializers must still reject them below.
        var sourceBase = type.TypeKind == TypeKind.Class && type.BaseType?.SpecialType != SpecialType.System_Object;
        if (sourceBase && (!includeInitializers && !allowSourceBase || !HasSourceBaseChain(type, cancellationToken)))
        { return false; }
        // `: this(arguments)` runs another constructor of the same type on the
        // same object first, and `: base(arguments)` one of a source base
        // class; the body graph holds that call, which the lowerer inlines on
        // the receiver.
        foreach (var reference in constructor.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax(cancellationToken) is not Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax syntax ||
                syntax.Initializer is { } initializer &&
                !initializer.ThisOrBaseKeyword.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.ThisKeyword) &&
                initializer.ArgumentList.Arguments.Count != 0 && !sourceBase)
            { return false; }
        }
        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax(cancellationToken) is not Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax declaration ||
                declaration.ParameterList != null || (!includeInitializers || type.IsRecord) && HasInstanceMemberInitializer(declaration.Members))
            { return false; }
        }
        return true;

        static bool HasInstanceMemberInitializer(SyntaxList<Microsoft.CodeAnalysis.CSharp.Syntax.MemberDeclarationSyntax> members)
        {
            foreach (var member in members)
            {
                switch (member)
                {
                    case Microsoft.CodeAnalysis.CSharp.Syntax.FieldDeclarationSyntax field
                        when !field.Modifiers.Any(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StaticKeyword):
                        foreach (var variable in field.Declaration.Variables)
                        {
                            if (variable.Initializer != null)
                            { return true; }
                        }
                        break;
                    case Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax property
                        when !property.Modifiers.Any(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StaticKeyword) && property.Initializer != null:
                        return true;
                    case Microsoft.CodeAnalysis.CSharp.Syntax.EventFieldDeclarationSyntax eventField
                        when !eventField.Modifiers.Any(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StaticKeyword):
                        foreach (var variable in eventField.Declaration.Variables)
                        {
                            if (variable.Initializer != null)
                            { return true; }
                        }
                        break;
                }
            }
            return false;
        }
    }

    // Every base class of a class down to object is a class declared in the
    // same assembly, without a primary constructor or a finalizer and not a record. A
    // metadata base other than object runs a constructor whose body is not
    // available here.
    internal static bool HasSourceBaseChain(INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        if (HasFinalizer(type))
        { return false; }
        var depth = 0;
        for (var ancestor = type.BaseType; ancestor is not { SpecialType: SpecialType.System_Object }; ancestor = ancestor.BaseType)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ancestor is not { TypeKind: TypeKind.Class, IsRecord: false } || ++depth > 16 ||
                ancestor.DeclaringSyntaxReferences.IsEmpty ||
                !SymbolEqualityComparer.Default.Equals(ancestor.ContainingAssembly, type.ContainingAssembly) ||
                HasFinalizer(ancestor))
            { return false; }
            foreach (var reference in ancestor.DeclaringSyntaxReferences)
            {
                if (reference.GetSyntax(cancellationToken) is not Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax { ParameterList: null })
                { return false; }
            }
        }
        return true;

        static bool HasFinalizer(INamedTypeSymbol candidate)
        { return candidate.GetMembers().Any(static member => member is IMethodSymbol { MethodKind: MethodKind.Destructor }); }
    }

    // The base constructor an implicitly declared constructor of a class
    // runs: `base()` binds the base class's parameterless constructor when no
    // other one can be called without arguments. Null when the base is
    // object, whose constructor does nothing; false when the base is not a
    // source class or the call is not that one.
    internal static bool TryImplicitBaseConstructor(INamedTypeSymbol type, CancellationToken cancellationToken, out IMethodSymbol? constructor)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        constructor = null;
        if (type.TypeKind != TypeKind.Class || type.BaseType is not { } baseType)
        { return false; }
        if (baseType.SpecialType == SpecialType.System_Object)
        { return true; }
        if (!HasSourceBaseChain(type, cancellationToken))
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

    // A constructor that can run on an object of a more derived class, or a
    // constructor it chains to with `: this(arguments)`, dispatches a virtual
    // member of `this`. Such a call runs the most derived override, which
    // the declaration does not show. A `base.` access does not dispatch.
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
                    case IInvocationOperation { Instance: IInstanceReferenceOperation, IsVirtual: true }:
                    case IMethodReferenceOperation { Instance: IInstanceReferenceOperation, IsVirtual: true }:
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

        static bool IsBaseAccess(IOperation receiver)
        { return receiver.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.BaseExpressionSyntax; }
    }

    // A constructor declared `: this(arguments)` that runs another declared
    // constructor. Instance field and property initializers run in that one,
    // not in this one. A struct's `: this()` to its implicit parameterless
    // constructor only zeroes the value, so this constructor still runs the
    // initializers after it.
    internal static bool ChainsToThis(IMethodSymbol constructor, CancellationToken cancellationToken)
    {
        constructor = RepositoryParameterGuard.NotNull(constructor, nameof(constructor));
        return constructor.MethodKind == MethodKind.Constructor && constructor.DeclaringSyntaxReferences.Any(reference =>
            reference.GetSyntax(cancellationToken) is Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax { Initializer: { } initializer } &&
            initializer.ThisOrBaseKeyword.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.ThisKeyword) &&
            !(constructor.ContainingType.TypeKind == TypeKind.Struct && initializer.ArgumentList.Arguments.Count == 0 &&
                constructor.ContainingType.InstanceConstructors.All(static other => !other.Parameters.IsEmpty || other.IsImplicitlyDeclared)));
    }

    // The call a `: this(arguments)` initializer makes: another constructor
    // of the type under construction, on the object under construction; or
    // the call a `: base(arguments)` initializer, written or implicit, makes
    // to a constructor of a source base class. C# has no other way to call a
    // constructor on `this`.
    internal static bool IsChainedConstructorCall(IInvocationOperation invocation, IMethodSymbol owner)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        return invocation is
        {
            TargetMethod.MethodKind: MethodKind.Constructor,
            Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }
        } && owner.MethodKind == MethodKind.Constructor &&
            (SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.ContainingType, owner.ContainingType) ||
                IsSourceBaseConstructorCall(invocation.TargetMethod, owner.ContainingType));
    }

    // A constructor of the direct base class of a class, declared in the
    // same assembly.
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

    // A struct marked with [InterpolatedStringHandler] (such as
    // StringBuilder.AppendInterpolatedStringHandler).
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

    // `new S(arguments)` of a struct that comes from metadata: the framework's
    // `DateTime`, `KeyValuePair<,>` and `ValueTask<T>`, or a metadata ref struct
    // whose constructor takes only by-value value-domain parameters (such as
    // `Span<T>(T[])`, `ReadOnlySpan<T>(T[], int, int)`,
    // `ExecutionContextSuppressor()` or an interpolated string handler). A ref
    // struct constructor with `ref`, `in`, `out` or pointer parameters stays
    // closed so it cannot alias caller locals or raw memory, and a nullable has
    // its own model.
    internal static bool IsOpaqueStructCreation(IObjectCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation is { Type: { IsValueType: true, TypeKind: TypeKind.Struct } type, Constructor: { } constructor } &&
            (!type.IsRefLikeType || IsInterpolatedStringHandler(type) ||
                constructor.Parameters.All(static parameter => parameter.RefKind == RefKind.None && IsValueDomain(parameter.Type))) &&
            constructor.DeclaringSyntaxReferences.IsEmpty && type.DeclaringSyntaxReferences.IsEmpty && IsOpaqueDomain(type) &&
            type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T;
    }

    // `new S()` for a struct without a declared parameterless constructor emits
    // only `initobj S`: it zeroes the value, runs no user code or type
    // initializer, allocates nothing and never throws, like `default(S)`.
    // Modeled structs use `null` in `InlineSourceConstruction`, and
    // `Nullable<T>` has its own model.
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

    // `new string(...)` with by-value, value-domain parameters (excluding raw
    // pointer overloads): may return `string.Empty` without allocating or
    // allocate a fresh string, and may throw.
    internal static bool IsOpaqueStringCreation(IObjectCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation is
        {
            Type.SpecialType: SpecialType.System_String,
            Initializer: null,
            Constructor: { DeclaringSyntaxReferences.IsEmpty: true } constructor
        } && constructor.Parameters.All(static parameter => parameter.RefKind == RefKind.None && IsValueDomain(parameter.Type));
    }

    // A target-typed `new(...)` of a non-modeled struct other than
    // `Nullable<T>`: unwraps the identity conversion so the inner creation
    // lowers through the struct creation paths.
    internal static bool IsTargetTypedStructCreation(IConversionOperation conversion)
    {
        conversion = RepositoryParameterGuard.NotNull(conversion, nameof(conversion));
        return conversion is { OperatorMethod: null, Operand: IObjectCreationOperation { Type: { IsValueType: true, TypeKind: TypeKind.Struct } type } } &&
            IsOpaqueDomain(type) && !IsModeledStruct(type) &&
            type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T &&
            IsTargetTypedCreation(conversion);
    }

    // `new S(arguments)` of a source struct that the IR does not model: one
    // of its fields has a type the IR has no value for, or it is generic. Its
    // declared constructor cannot be inlined, because a store into such a
    // struct is not modeled, so it is an unknown call that builds an unknown
    // value, as for a struct from metadata.
    internal static bool IsUnmodeledStructConstruction(IObjectCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation is { Type: { } type, Constructor: { } constructor } &&
            !constructor.DeclaringSyntaxReferences.IsEmpty && constructor.Parameters.All(static parameter => parameter.RefKind == RefKind.None) &&
            creation.Arguments.All(static argument => argument.ArgumentKind != ArgumentKind.ParamArray) &&
            IsUnmodeledSourceStruct(type);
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
        // Explicit construction creates a fresh delegate. Method-group and
        // lambda conversions can reuse compiler-generated cached instances.
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return !creation.IsImplicit && creation.Type?.TypeKind == TypeKind.Delegate &&
            creation.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.ObjectCreationExpressionSyntax &&
            creation.Target is IMethodReferenceOperation
            {
                Method: { MethodKind: MethodKind.Ordinary, Arity: 0, ContainingType.Arity: 0 }
            } target &&
            (target is { Instance: null, Method: { IsStatic: true, IsAbstract: false, IsVirtual: false } } &&
                IsUnboundMethodGroup(creation, target.Method) ||
                target is { Instance.Type.IsReferenceType: true, Method: { IsStatic: false, IsVirtual: false, IsOverride: false, IsAbstract: false } });
    }

    // A closed extension group has one fewer parameter than its static target.
    // Roslyn's CFG omits its receiver even for an explicit delegate constructor.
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
                Instance: null, Method: { IsExtensionMethod: true, IsStatic: true, IsExtern: false, ReducedFrom: null } method
            } reference || method.Parameters.Length != invoke.Parameters.Length + 1 ||
            method.Parameters[0] is not { RefKind: RefKind.None, Type.IsReferenceType: true } ||
            !compilation.ContainsSyntaxTree(reference.Syntax.SyntaxTree))
        { return null; }

        var model = Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, reference.Syntax.SyntaxTree);
        // Recover the bound receiver from the original operation. Only admit
        // expressions that can be evaluated without a separate CFG branch.
        return model.GetOperation(reference.Syntax) is IMethodReferenceOperation { Instance: { } receiver } original &&
            SymbolEqualityComparer.Default.Equals(method, original.Method) && IsReferenceDomain(receiver.Type) &&
            receiver is IParameterReferenceOperation or ILocalReferenceOperation or IInstanceReferenceOperation or
                IFieldReferenceOperation or IPropertyReferenceOperation or IInvocationOperation or
                IConversionOperation { ConstantValue: { HasValue: true, Value: null } }
            ? receiver : null;
    }

    // A conversion of `M`, `this.M` or `value.M` to a delegate, explicit or not,
    // for an ordinary non-dispatched instance method, generic or not, of the
    // compilation or not, on a receiver of a reference type. The compiler
    // builds a new delegate over the receiver each time, as it does for
    // `new D(value.M)`, and the delegate constructor rejects a null receiver.
    internal static bool IsInstanceMethodGroupConversion(IDelegateCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation.Type is INamedTypeSymbol { TypeKind: TypeKind.Delegate } &&
            creation.Target is IMethodReferenceOperation
            {
                Instance: { Type: { IsReferenceType: true } receiverType } receiver,
                Method: { MethodKind: MethodKind.Ordinary, IsStatic: false, IsExtern: false, IsAbstract: false, IsVirtual: false, IsOverride: false }
            } &&
            (receiver is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } ||
                receiverType.TypeKind is TypeKind.Class or TypeKind.Array or TypeKind.TypeParameter);
    }

    // A direct conversion of a static method group or static local function to
    // a delegate. The target is an ordinary static method (including static
    // abstract or static virtual interface members) or a static local function,
    // generic or not, of the compilation or of another assembly, and the
    // conversion names no receiver. An extension method is admitted only
    // unbound: `value.Method` closes the delegate over the value, and the control
    // flow graph's method reference no longer shows it. The compiler may reuse a
    // delegate that an earlier evaluation cached, so the conversion's value is an
    // unknown reference that this evaluation may have allocated. The method's
    // body runs only when the delegate is invoked.
    internal static bool IsStaticMethodGroupConversion(IDelegateCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return !IsExplicitDelegateCreation(creation) &&
            creation.Type is INamedTypeSymbol { TypeKind: TypeKind.Delegate } &&
            creation.Target is IMethodReferenceOperation
            {
                Instance: null,
                Method: { MethodKind: MethodKind.Ordinary or MethodKind.LocalFunction, IsStatic: true, IsExtern: false, ReducedFrom: null } method
            } &&
            IsUnboundMethodGroup(creation, method);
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
        SyntaxNode value = creation.Syntax;
        while (value.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax parenthesized)
        { value = parenthesized; }
        return IsDropped(value, compilation);
    }

    // Whether the compiler may leave out a boxing conversion, because what
    // it feeds is never read: `_ = (object)x;` or `var b = (object)x == null;`
    // with an unread `b` emits no `box`. The expressions climbed here are
    // those that only pass on or compare the box.
    internal static bool BoxMayBeErased(IOperation boxing, Compilation? compilation)
    {
        boxing = RepositoryParameterGuard.NotNull(boxing, nameof(boxing));
        SyntaxNode value = boxing.Syntax;
        while (value.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax or
                Microsoft.CodeAnalysis.CSharp.Syntax.CastExpressionSyntax or
                Microsoft.CodeAnalysis.CSharp.Syntax.BinaryExpressionSyntax or
                Microsoft.CodeAnalysis.CSharp.Syntax.IsPatternExpressionSyntax ||
            value.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ConditionalExpressionSyntax conditional && conditional.Condition != value)
        { value = value.Parent; }
        return compilation != null && boxing is IConversionOperation && IsDropped(value, compilation);
    }

    // Whether this value is only discarded or stored where nothing reads it.
    private static bool IsDropped(SyntaxNode value, Compilation compilation)
    {
        var model = Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, value.SyntaxTree);
        ILocalSymbol? local = null;
        if (value.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax assignment &&
            assignment.Right == value && assignment.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionStatementSyntax &&
            model.GetOperation(assignment) is ISimpleAssignmentOperation { IsRef: false } store)
        {
            // An explicit discard omits construction in Debug and Release.
            if (store.Target is IDiscardOperation)
            { return true; }
            local = (store.Target as ILocalReferenceOperation)?.Local;
        }
        else if (value.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.EqualsValueClauseSyntax { Parent: Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclaratorSyntax declaration })
        { local = model.GetDeclaredSymbol(declaration) as ILocalSymbol; }

        // Release can discard an unobserved local's standalone stores. A read,
        // ref use, capture or assignment whose value escapes keeps construction.
        // Debug retains user locals even when they are never read.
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
            // Even a write-only capture becomes an observable closure-field store.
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
}
