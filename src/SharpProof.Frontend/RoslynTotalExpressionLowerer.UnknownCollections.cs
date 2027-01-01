using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Frontend.Host;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? UnknownCollection(ICollectionExpressionOperation collection, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (AdmittedUnknownCollection(collection) is not { } plan)
        { return null; }
        var (shape, prefixLength) = plan;
        var type = _context.Type(collection.Type);
        var target = _context.Temporary(type);
        var result = _factory.Variable(target);
        if (shape == UnknownCollectionShape.DefaultStruct)
        {
            _builder!.Havoc(block, _context.Site(collection), IrHavocKind.Variables, IrHavocOrigin.Approximation, target);
            return new(result, block, FrontendSubsetClassification.Exact);
        }
        var values = ImmutableArray.CreateBuilder<IrTerm>(collection.Elements.Length);
        // Known-length lowering saves each operand through the last spread before reading
        // lengths, allocating the destination or iterating any spread.
        for (var index = 0; index < prefixLength; index++)
        {
            var element = collection.Elements[index];
            var lowered = LowerCollectionOperand(element, block, depth);
            if (!lowered.Classification.IsExact)
            { return Approximate(collection, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
            values.Add(Capture(element, lowered).Value);
        }
        for (var index = 0; index < prefixLength; index++)
        {
            if (collection.Elements[index] is ISpreadOperation { Operand.Type.IsReferenceType: true } spread)
            { block = CheckReceiver(spread.Operand, values[index], block); }
        }
        if (shape is UnknownCollectionShape.Compiler or UnknownCollectionShape.Class)
        { _builder!.Allocate(block, _context.Site(collection), type, target, CompilerCollectionLength(collection, block)); }
        if (shape == UnknownCollectionShape.Class)
        { block = CollectionStep(collection, "construct", [result], IrOpaqueCallEffects.All, block); }
        else if (shape == UnknownCollectionShape.Struct && collection.ConstructMethod is { IsImplicitlyDeclared: false })
        { block = CollectionStep(collection, "construct", [], IrOpaqueCallEffects.All, block); }
        var hasSpread = false;
        for (var index = 0; index < collection.Elements.Length; index++)
        {
            var element = collection.Elements[index];
            if (index >= prefixLength)
            {
                var lowered = LowerCollectionOperand(element, block, depth);
                if (!lowered.Classification.IsExact)
                { return Approximate(collection, lowered.Continuation, lowered.Classification.Abstention); }
                block = lowered.Continuation;
                values.Add(lowered.Value);
            }
            var value = values[index];
            if (element is ISpreadOperation)
            {
                hasSpread = true;
                block = CollectionStep(collection, "spread", [value], IrOpaqueCallEffects.All, block);
            }
            else if (element.Type is { } stored && StoreAsksObject(stored, element, exactArray: true))
            { block = AskObject(element, value, block); }
            if (shape == UnknownCollectionShape.Class)
            { block = CollectionStep(collection, "add", [result, value], IrOpaqueCallEffects.All, block); }
            else if (shape == UnknownCollectionShape.Struct)
            { block = CollectionStep(collection, "add", [value], IrOpaqueCallEffects.All, block); }
            else if (shape == UnknownCollectionShape.Compiler)
            { block = CollectionStep(collection, "store", [result, value], IrOpaqueCallEffects.Writes, block); }
        }
        if (shape == UnknownCollectionShape.Builder)
        {
            block = CollectionStep(collection, "build", values.ToImmutable(), IrOpaqueCallEffects.All, block);
            _builder!.Havoc(block, _context.Site(collection), IrHavocKind.Variables, IrHavocOrigin.Approximation, target);
        }
        else if (shape == UnknownCollectionShape.Span)
        {
            if (hasSpread)
            { block = CollectionStep(collection, "build", values.ToImmutable(), IrOpaqueCallEffects.All, block); }
            else if (values.Count != 0)
            { block = CollectionStep(collection, "span", values.ToImmutable(), IrOpaqueCallEffects.Allocates, block); }
            _builder!.Havoc(block, _context.Site(collection), IrHavocKind.Variables, IrHavocOrigin.Approximation, target);
        }
        else if (shape == UnknownCollectionShape.Struct)
        {
            _builder!.Havoc(block, _context.Site(collection), IrHavocKind.Variables, IrHavocOrigin.Approximation, target);
        }
        else if (collection.Type is IArrayTypeSymbol)
        {
            ElementWrite(block, _context.FreshWriteSite(collection), result);
            if (collection.Elements.All(static element => element is ISpreadOperation))
            {
                var possibleCache = _context.Temporary(type);
                _builder!.Havoc(block, _context.Site(collection), IrHavocKind.Variables, IrHavocOrigin.Approximation, possibleCache);
                var shared = _factory.Variable(possibleCache);
                return new(_factory.Conditional(_factory.Binary(IrBinaryOperator.Equal, shared, _factory.Null(type)), result, shared),
                    block, FrontendSubsetClassification.Exact);
            }
        }
        return new(result, block, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue LowerCollectionOperand(IOperation element, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var operand = element is ISpreadOperation spread ? spread.Operand : element;
        return operand is IConversionOperation boxing && CSharpOperationSemantics.IsImplicitOpaqueBoxing(boxing, _context.Compilation)
            ? LowerOpaqueBoxing(operand, boxing, block, depth)
            : LowerBodyValue(CSharpOperationSemantics.OpaqueArgument(operand), block, depth + 1);
    }

    private bool AdmittedValueArray(IArrayCreationOperation creation)
    {
        return AllowOpaqueCalls && RootBody?.Invoke() != false && InConstructionInitializer?.Invoke() != true &&
            creation.Type is IArrayTypeSymbol { ElementType: ITypeParameterSymbol { IsReferenceType: false } } &&
            CSharpOperationSemantics.IsSupportedElementwiseArrayInitializer(creation);
    }

    private TotalBodyValue UnknownValueArray(IArrayCreationOperation creation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var elements = creation.Initializer!.ElementValues;
        var type = _context.Type(creation.Type);
        var target = _context.Temporary(type);
        var result = _factory.Variable(target);
        _builder!.Allocate(block, _context.Site(creation), type, target, _factory.Integer(elements.Length));
        foreach (var element in elements)
        {
            var lowered = LowerBodyValue(CSharpOperationSemantics.OpaqueArgument(element), block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(creation, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
            if (element.Type is { } stored && StoreAsksObject(stored, element, exactArray: true))
            { block = AskObject(element, lowered.Value, block); }
            block = CollectionStep(creation, "store", [result, lowered.Value], IrOpaqueCallEffects.Writes, block);
        }
        ElementWrite(block, _context.FreshWriteSite(creation), result);
        return new(result, block, FrontendSubsetClassification.Exact);
    }

    private (UnknownCollectionShape Shape, int PrefixLength)? AdmittedUnknownCollection(ICollectionExpressionOperation collection)
    {
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            CollectionShape(collection) is not { } shape || SpreadPrefixLength(collection, shape) is not { } prefixLength)
        { return null; }
        return (shape, prefixLength);
    }

    private IrTerm? CompilerCollectionLength(ICollectionExpressionOperation collection, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (collection.Type is not IArrayTypeSymbol)
        { return null; }
        if (!collection.Elements.Any(static element => element is ISpreadOperation))
        { return _factory.Integer(collection.Elements.Length); }
        var length = _context.Temporary(_factory.IntegerType);
        _builder!.Havoc(block, _context.Site(collection), IrHavocKind.Variables, IrHavocOrigin.Approximation, length);
        return _factory.Binary(IrBinaryOperator.BitwiseAnd, _factory.Variable(length), _factory.Integer(int.MaxValue));
    }

    private IrBlockId CollectionStep(IOperation collection, string step, ImmutableArray<IrTerm> values,
        IrOpaqueCallEffects effects, IrBlockId block)
    {
        RepositoryParameterGuard.RequireInitialized(values.IsDefault, nameof(values), "Array must be initialized.");
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var display = "collection-expression:" + step + ":" + CompilerIdentityBridge.CreateSymbolDisplay(collection.Type!);
        var member = _factory.GetOrCreateMemberSnapshot(CompilerIdentityBridge.InternSymbol(_factory, collection.Type!),
            _context.Type(collection.Type), display, _factory.BooleanType, true, [.. values.Select(static value => value.Type)]);
        var site = _context.Site(collection);
        _builder!.CallSnapshot(block, _context.OpaqueCallSite(collection, effects, display), null, member, null, values);
        if ((effects & IrOpaqueCallEffects.Throws) == 0)
        { return block; }
        var throws = _context.Temporary(_factory.BooleanType);
        _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, throws);
        return ApplyRule(collection, new TotalScalarRule(_factory.Boolean(false),
            [new(IrExceptionKind.Unknown, _factory.Variable(throws))], FrontendSubsetClassification.Exact), block).Continuation;
    }

    private enum UnknownCollectionShape
    {
        Compiler,
        Class,
        Builder,
        Span,
        Struct,
        DefaultStruct
    }

    private UnknownCollectionShape? CollectionShape(ICollectionExpressionOperation collection)
    {
        if (collection.Type is not { } type || !CSharpOperationSemantics.IsValueDomain(type) ||
            CSharpOperationSemantics.EmptyCollectionElement(collection) != null)
        { return null; }
        if (type is IArrayTypeSymbol array)
        {
            return array.IsSZArray && CSharpOperationSemantics.IsReferenceDomain(array) &&
                !(collection.Parent is IArgumentOperation { Parent: IInvocationOperation invocation } && IsForkJoinJoin(invocation.TargetMethod))
                ? UnknownCollectionShape.Compiler : null;
        }
        if (type is not INamedTypeSymbol named || !named.DeclaringSyntaxReferences.IsEmpty)
        { return type is INamedTypeSymbol source ? SourceCollectionShape(collection, source) : null; }
        if (named.TypeKind == TypeKind.Interface)
        { return IsFrameworkCollectionInterface(named) ? UnknownCollectionShape.Compiler : null; }
        if (named.TypeKind == TypeKind.Struct && IsFrameworkSpan(named))
        { return UnknownCollectionShape.Span; }
        var construct = collection.ConstructMethod;
        if (construct == null)
        {
            return named.TypeKind == TypeKind.Struct && IsEmptyBrackets(collection)
                ? UnknownCollectionShape.DefaultStruct : null;
        }
        if (!construct.DeclaringSyntaxReferences.IsEmpty || IsSharpProofApi(construct.ContainingNamespace) ||
            MetadataCallee?.Invoke(construct) != null)
        { return null; }
        if (construct.MethodKind != MethodKind.Constructor)
        { return construct.IsStatic && construct.Parameters.Length == 1 ? UnknownCollectionShape.Builder : null; }
        if (named.TypeKind == TypeKind.Struct)
        {
            if (IsEmptyBrackets(collection) && TakesNoWrittenArgument(construct))
            { return construct.IsImplicitlyDeclared ? UnknownCollectionShape.DefaultStruct : UnknownCollectionShape.Struct; }
            return TakesNoWrittenArgument(construct) && HasMetadataAddCollection(named, collection)
                ? UnknownCollectionShape.Struct : null;
        }
        return named.TypeKind == TypeKind.Class && TakesNoWrittenArgument(construct) &&
            (IsEmptyBrackets(collection) || !collection.Elements.IsEmpty && (IsFrameworkAddCollection(named) || HasMetadataAddCollection(named, collection)))
            ? UnknownCollectionShape.Class : null;
    }

    private UnknownCollectionShape? SourceCollectionShape(ICollectionExpressionOperation collection, INamedTypeSymbol type)
    {
        if (collection.ConstructMethod is { MethodKind: MethodKind.Ordinary, IsStatic: true, Parameters.Length: 1 } builder &&
            builder.Parameters[0].RefKind == RefKind.None)
        {
            if (builder.DeclaringSyntaxReferences.IsEmpty)
            {
                return !IsSharpProofApi(builder.ContainingNamespace) && MetadataCallee?.Invoke(builder) == null
                    ? UnknownCollectionShape.Builder : null;
            }
            return SourceCollectionBuilder?.Invoke(builder, type) == true ? UnknownCollectionShape.Builder : null;
        }
        if (!IsEmptyBrackets(collection))
        { return null; }
        if (type.TypeKind == TypeKind.Struct)
        {
            if (collection.ConstructMethod is null or { IsImplicitlyDeclared: true })
            { return UnknownCollectionShape.DefaultStruct; }
            return collection.ConstructMethod is { MethodKind: MethodKind.Constructor } structCtor &&
                TakesNoWrittenArgument(structCtor) && SourceCollectionConstruction?.Invoke(structCtor) == true
                ? UnknownCollectionShape.Struct : null;
        }
        return type.TypeKind == TypeKind.Class &&
            collection.ConstructMethod is { MethodKind: MethodKind.Constructor } declared && TakesNoWrittenArgument(declared) &&
            _factory.GetTypeInfo(_context.Type(type)).Kind == IrTypeKind.Reference &&
            SourceCollectionConstruction?.Invoke(declared) == true
            ? UnknownCollectionShape.Class : null;
    }

    private bool IsFrameworkSpan(INamedTypeSymbol type)
    {
        var compilation = _context.Compilation;
        return type.Arity == 1 &&
            (CSharpOperationSemantics.IsBoundFrameworkType(type, "System.ReadOnlySpan`1", compilation) ||
                CSharpOperationSemantics.IsBoundFrameworkType(type, "System.Span`1", compilation));
    }

    private static bool IsEmptyBrackets(ICollectionExpressionOperation collection)
    {
        return collection.Syntax is CollectionExpressionSyntax { Elements.Count: 0 };
    }

    private static bool TakesNoWrittenArgument(IMethodSymbol constructor)
    {
        return constructor.Parameters.All(static parameter => parameter.RefKind == RefKind.None && (parameter.IsOptional || parameter.IsParams));
    }

    private static bool IsFrameworkCollectionInterface(INamedTypeSymbol type)
    {
        return type.OriginalDefinition.SpecialType is SpecialType.System_Collections_Generic_IEnumerable_T or
            SpecialType.System_Collections_Generic_ICollection_T or SpecialType.System_Collections_Generic_IList_T or
            SpecialType.System_Collections_Generic_IReadOnlyCollection_T or SpecialType.System_Collections_Generic_IReadOnlyList_T;
    }

    private bool IsFrameworkAddCollection(INamedTypeSymbol type)
    {
        if (type.TypeKind != TypeKind.Class || type.IsAbstract || type.Arity != 1 ||
            !type.DeclaringSyntaxReferences.IsEmpty ||
            !CSharpOperationSemantics.IsFrameworkAssembly(type.ContainingAssembly) ||
            !CSharpOperationSemantics.ImplementsFrameworkGenericInterface(type, "ICollection`1", 1))
        { return false; }
        var found = false;
        for (var current = type; current != null; current = current.BaseType)
        {
            foreach (var add in current.GetMembers("Add").OfType<IMethodSymbol>())
            {
                if (!add.IsStatic && add.DeclaredAccessibility == Accessibility.Public &&
                    add.Parameters.Length == 1 && add.Parameters[0].RefKind == RefKind.None)
                {
                    if (MetadataCallee?.Invoke(add) != null)
                    { return false; }
                    found = true;
                }
            }
        }
        return found;
    }

    private bool HasMetadataAddCollection(INamedTypeSymbol type, ICollectionExpressionOperation collection)
    {
        if (type.IsAbstract || !type.DeclaringSyntaxReferences.IsEmpty ||
            type.TypeKind is not (TypeKind.Class or TypeKind.Struct) ||
            _context.Compilation is not Microsoft.CodeAnalysis.CSharp.CSharpCompilation csharp)
        { return false; }
        var adds = ImmutableArray.CreateBuilder<IMethodSymbol>();
        for (var current = type; current != null; current = current.BaseType)
        {
            foreach (var add in current.GetMembers("Add").OfType<IMethodSymbol>())
            {
                if (!add.IsStatic && add.DeclaredAccessibility == Accessibility.Public &&
                    add.Parameters.Length == 1 && add.Parameters[0].RefKind == RefKind.None)
                {
                    if (!add.DeclaringSyntaxReferences.IsEmpty || IsSharpProofApi(add.ContainingNamespace) ||
                        MetadataCallee?.Invoke(add) != null)
                    { return false; }
                    adds.Add(add);
                }
            }
        }
        if (adds.Count == 0)
        { return false; }
        var methods = adds.ToImmutable();
        foreach (var element in collection.Elements)
        {
            if (element is ISpreadOperation)
            {
                if (!CSharpOperationSemantics.IsFrameworkAssembly(type.ContainingAssembly))
                { return false; }
                continue;
            }
            if (element.Type is { } elementType)
            {
                if (!methods.Any(add =>
                    add.IsGenericMethod && add.TypeParameters.Length == 1 &&
                        SymbolEqualityComparer.Default.Equals(add.Parameters[0].Type, add.TypeParameters[0]) ||
                    csharp.ClassifyConversion(elementType, add.Parameters[0].Type).IsImplicit))
                { return false; }
            }
            else if (element.ConstantValue is not { HasValue: true, Value: null } ||
                !methods.Any(static add => add.Parameters[0].Type.IsReferenceType ||
                    CompilerIdentityBridge.GetNullableUnderlyingType(add.Parameters[0].Type) != null))
            { return false; }
        }
        return true;
    }

    private int? SpreadPrefixLength(ICollectionExpressionOperation collection, UnknownCollectionShape shape)
    {
        // Roslyn uses an intermediate list for unknown lengths and limits the
        // known-length translation to three saved operands through the last spread.
        const int maximumSavedOperands = 3;
        var eager = shape == UnknownCollectionShape.Struct ||
            shape == UnknownCollectionShape.Class && !CSharpOperationSemantics.IsBoundFrameworkType(
                collection.Type, "System.Collections.Generic.List`1", _context.Compilation);
        var lastSpread = -1;
        var uncertainLength = false;
        var effectAfterSpread = false;
        var effectBeforeLastSpread = false;
        for (var index = 0; index < collection.Elements.Length; index++)
        {
            var element = collection.Elements[index];
            var operand = element is ISpreadOperation spreadElement ? spreadElement.Operand : element;
            if (lastSpread >= 0 && !IsPlainRead(operand))
            { effectAfterSpread = true; }
            if (element is not ISpreadOperation spread)
            { continue; }
            effectBeforeLastSpread = effectAfterSpread;
            var type = spread.Operand.Type;
            if (spread.ElementConversion.IsUserDefined || !IsFrameworkSequence(type))
            { return null; }
            lastSpread = index;
            if (type?.OriginalDefinition.SpecialType is SpecialType.System_Collections_Generic_IEnumerable_T or
                SpecialType.System_Collections_IEnumerable)
            { eager = true; }
            else if (!IsCountableSpread(type))
            { uncertainLength = true; }
        }
        if (effectAfterSpread && shape == UnknownCollectionShape.Span && MayElideReadOnlySpan(collection))
        { return null; }
        if (eager || lastSpread >= maximumSavedOperands)
        { return 0; }
        if (!uncertainLength)
        { return lastSpread + 1; }
        // An unknown count property can affect the order only before a later spread.
        return effectBeforeLastSpread ? null : 0;
    }

    private bool MayElideReadOnlySpan(ICollectionExpressionOperation collection)
    {
        // Release Roslyn can omit an unused read-only span initializer, including its operands.
        if (_context.Compilation is not { Options.OptimizationLevel: OptimizationLevel.Release } compilation ||
            !CSharpOperationSemantics.IsBoundFrameworkType(collection.Type, "System.ReadOnlySpan`1", compilation))
        { return false; }
        var parent = collection.Parent is IConversionOperation conversion ? conversion.Parent : collection.Parent;
        if (parent is ISimpleAssignmentOperation { Target: IDiscardOperation })
        { return true; }
        if (parent is not ISimpleAssignmentOperation { Target: ILocalReferenceOperation local })
        { return false; }
        if (collection.Syntax.FirstAncestorOrSelf<StatementSyntax>() is not { } statement)
        { return true; }
        var model = CompilationModelProvider.GetSemanticModel(compilation, statement.SyntaxTree);
        return RegionDataFlow.Analyze(model, statement) is not { Succeeded: true } flow ||
            !flow.ReadOutside.Contains(local.Local, SymbolEqualityComparer.Default) &&
            !flow.ReadInside.Contains(local.Local, SymbolEqualityComparer.Default);
    }

    private bool IsCountableSpread(ITypeSymbol? type)
    {
        return type is IArrayTypeSymbol { IsSZArray: true } ||
            type is INamedTypeSymbol named && (named.OriginalDefinition.SpecialType is
                SpecialType.System_String or SpecialType.System_Collections_Generic_ICollection_T or
                SpecialType.System_Collections_Generic_IList_T or SpecialType.System_Collections_Generic_IReadOnlyCollection_T or
                SpecialType.System_Collections_Generic_IReadOnlyList_T ||
                IsFrameworkSpan(named) || CSharpOperationSemantics.IsFrameworkSequenceType(named));
    }

    private static bool IsPlainRead(IOperation operation)
    {
        while (operation is IConversionOperation { OperatorMethod: null, Conversion: { IsUserDefined: false } conversion } converted &&
            (conversion.IsIdentity || conversion.IsReference))
        { operation = converted.Operand; }
        return operation.ConstantValue.HasValue || operation is ILocalReferenceOperation or IParameterReferenceOperation or
            IFlowCaptureReferenceOperation or IFieldReferenceOperation { Instance: null or IInstanceReferenceOperation };
    }

    private bool IsFrameworkSequence(ITypeSymbol? type)
    {
        return type is IArrayTypeSymbol ||
            type is INamedTypeSymbol named && named.DeclaringSyntaxReferences.IsEmpty &&
            (named.SpecialType == SpecialType.System_Collections_IEnumerable ||
                named.AllInterfaces.Any(static implemented => implemented.SpecialType == SpecialType.System_Collections_IEnumerable) ||
                IsFrameworkSpan(named));
    }
}
