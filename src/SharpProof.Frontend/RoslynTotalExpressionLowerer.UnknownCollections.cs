using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

// A collection expression the exact models do not cover, in the body being
// verified: its elements run in the order written, and what the compiler builds
// from them is a value the model does not know.
//
// An array, or an interface, for which the compiler picks the type (a List<T>, an
// array or a type of its own), is normally fresh. Empty spreads can share
// a cached array. Each element is handed to an
// unknown call that writes, so a reference it holds escapes into that object. A
// class runs its constructor as an unknown call first, then one unknown call per
// element for Add. A spread is one unknown call after its operand: enumerating it
// runs code the model does not see. A builder method is one unknown call that
// takes every value. Nothing is known of the contents, and nothing of the type
// the compiler picked.
//
// `[]` of a class declared here is `new T()`, so it is admitted where that
// constructor may run as an unknown call.
//
// A callee keeps its earlier handling, an unknown call: the worker cannot replay
// a counterexample about some of these values.
internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? UnknownCollection(ICollectionExpressionOperation collection, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (AdmittedUnknownCollection(collection) is not { } shape)
        { return null; }
        var type = _context.Type(collection.Type);
        var target = _context.Temporary(type);
        var result = _factory.Variable(target);
        var values = ImmutableArray.CreateBuilder<IrTerm>(collection.Elements.Length);
        // The object exists before its elements run, and every step that fills it is given it, so nothing is known of
        // what it holds: a new array's zeroes and a new object's fields do not survive.
        if (shape != UnknownCollectionShape.Builder)
        { _builder!.Allocate(block, _context.Site(collection), type, target, CompilerCollectionLength(collection, block)); }
        if (shape == UnknownCollectionShape.Class)
        { block = CollectionStep(collection, "construct", [result], IrOpaqueCallEffects.All, block); }
        foreach (var element in collection.Elements)
        {
            var spread = element as ISpreadOperation;
            var operand = spread?.Operand ?? element;
            var lowered = operand is IConversionOperation boxing && CSharpOperationSemantics.IsImplicitOpaqueBoxing(boxing, _context.Compilation)
                ? LowerOpaqueBoxing(operand, boxing, block, depth)
                : LowerBodyValue(CSharpOperationSemantics.OpaqueArgument(operand), block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(collection, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
            values.Add(lowered.Value);
            // A store into an array the compiler makes asks as any store does.
            if (spread == null && operand.Type is { } stored && StoreAsksObject(stored, operand, exactArray: true))
            { block = AskObject(operand, lowered.Value, block); }
            if (spread != null)
            { block = CollectionStep(collection, "spread", [lowered.Value], IrOpaqueCallEffects.All, block); }
            if (shape == UnknownCollectionShape.Class)
            { block = CollectionStep(collection, "add", [result, lowered.Value], IrOpaqueCallEffects.All, block); }
            else if (shape == UnknownCollectionShape.Compiler)
            { block = CollectionStep(collection, "store", [result, lowered.Value], IrOpaqueCallEffects.Writes, block); }
        }
        if (shape == UnknownCollectionShape.Builder)
        {
            block = CollectionStep(collection, "build", values.ToImmutable(), IrOpaqueCallEffects.All, block);
            _builder!.Havoc(block, _context.Site(collection), IrHavocKind.Variables, IrHavocOrigin.Approximation, target);
        }
        // A store into the new array, whose value is not kept, forgets its contents.
        else if (collection.Type is IArrayTypeSymbol)
        {
            ElementWrite(block, _context.FreshWriteSite(collection), result);
            if (collection.Elements.All(static element => element is ISpreadOperation))
            {
                // An empty enumeration can reuse an array across evaluations.
                // Keep the construction effects, but do not promise fresh identity.
                var possibleCache = _context.Temporary(type);
                _builder!.Havoc(block, _context.Site(collection), IrHavocKind.Variables, IrHavocOrigin.Approximation, possibleCache);
                var shared = _factory.Variable(possibleCache);
                return new(_factory.Conditional(_factory.Binary(IrBinaryOperator.Equal, shared, _factory.Null(type)), result, shared),
                    block, FrontendSubsetClassification.Exact);
            }
        }
        return new(result, block, FrontendSubsetClassification.Exact);
    }

    private bool AdmittedValueArray(IArrayCreationOperation creation)
    {
        return AllowOpaqueCalls && RootBody?.Invoke() != false && InConstructionInitializer?.Invoke() != true &&
            CSharpOperationSemantics.IsSupportedValueArrayInitializer(creation);
    }

    // An initializer of an array of struct or type-parameter elements, lowered
    // as the collection expression `[a, b]` of the same array is.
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

    private UnknownCollectionShape? AdmittedUnknownCollection(ICollectionExpressionOperation collection)
    {
        return AllowOpaqueCalls && RootBody?.Invoke() != false && InConstructionInitializer?.Invoke() != true ? CollectionShape(collection) : null;
    }

    // An array's length is its element count unless a spread adds to it.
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

    // One unknown step of building a collection. A step that may run code can
    // also throw.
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

    private static readonly ImmutableArray<string> s_addCollections = ["System.Collections.Generic.List`1",
        "System.Collections.Generic.HashSet`1", "System.Collections.Generic.SortedSet`1", "System.Collections.ObjectModel.Collection`1",
        "System.Collections.ObjectModel.ObservableCollection`1"];

    private enum UnknownCollectionShape
    {
        // The compiler picks how to build an array or an interface.
        Compiler,
        // A framework class: its constructor, then Add for each element.
        Class,
        // A framework [CollectionBuilder] method.
        Builder
    }

    private UnknownCollectionShape? CollectionShape(ICollectionExpressionOperation collection)
    {
        // The empty arrays EmptyCollection models keep their handling.
        if (collection.Type is not { } type || !CSharpOperationSemantics.IsValueDomain(type) || !ElementsKeepOrder(collection) ||
            CSharpOperationSemantics.EmptyCollectionElement(collection) != null)
        { return null; }
        if (type is IArrayTypeSymbol array)
        {
            // An array that Task.WhenAll takes belongs to the fork-join analysis.
            // The array is a reference whatever it holds, so a struct or type-parameter element is as unknown as
            // any other. An array of arrays has no reference domain.
            return array.IsSZArray && CSharpOperationSemantics.IsReferenceDomain(array) &&
                !(collection.Parent is IArgumentOperation { Parent: IInvocationOperation invocation } && IsForkJoinJoin(invocation.TargetMethod))
                ? UnknownCollectionShape.Compiler : null;
        }
        // A type declared in this compilation has code whose contracts an
        // unknown call would not check.
        if (type is not INamedTypeSymbol named || !named.DeclaringSyntaxReferences.IsEmpty)
        { return type is INamedTypeSymbol source ? SourceCollectionShape(collection, source) : null; }
        if (named.TypeKind == TypeKind.Interface)
        { return IsFrameworkCollectionInterface(named) ? UnknownCollectionShape.Compiler : null; }
        var construct = collection.ConstructMethod;
        return construct is not { DeclaringSyntaxReferences.IsEmpty: true } || IsSharpProofApi(construct.ContainingNamespace) ||
                MetadataCallee?.Invoke(construct) != null ? null
            : construct.MethodKind != MethodKind.Constructor
                ? construct.IsStatic && construct.Parameters.Length == 1 ? UnknownCollectionShape.Builder : null
            // Which Add the compiler calls is not exposed, so elements need a class whose own Add it is.
            : named.TypeKind == TypeKind.Class && (construct.Parameters.IsEmpty || IsEmptyBrackets(collection) && TakesNoWrittenArgument(construct)) &&
                (collection.Elements.IsEmpty || IsFrameworkAddCollection(named))
                ? UnknownCollectionShape.Class : null;
    }

    // Only the constructor of a class declared here runs, as `new T()` does, and
    // that construction is admitted first.
    private UnknownCollectionShape? SourceCollectionShape(ICollectionExpressionOperation collection, INamedTypeSymbol type)
    {
        return type.TypeKind == TypeKind.Class && IsEmptyBrackets(collection) &&
            collection.ConstructMethod is { MethodKind: MethodKind.Constructor } declared && TakesNoWrittenArgument(declared) &&
            _factory.GetTypeInfo(_context.Type(type)).Kind == IrTypeKind.Reference &&
            SourceCollectionConstruction?.Invoke(declared) == true
            ? UnknownCollectionShape.Class : null;
    }

    // `[with(...)]` has no element either, but it passes arguments.
    private static bool IsEmptyBrackets(ICollectionExpressionOperation collection)
    {
        return collection.Syntax is CollectionExpressionSyntax { Elements.Count: 0 };
    }

    // The compiler passes only defaults and an empty `params` array.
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
        return s_addCollections.Any(name => SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, _context.Compilation!.GetTypeByMetadataName(name))) &&
            type.GetMembers("Add").OfType<IMethodSymbol>().All(add => MetadataCallee?.Invoke(add) == null);
    }

    // A spread runs code no element conversion or enumerator of this compilation
    // is part of. The compiler may evaluate what follows a spread before it
    // enumerates it, so what follows one must be free of effects and faults.
    private static bool ElementsKeepOrder(ICollectionExpressionOperation collection)
    {
        var spread = false;
        foreach (var element in collection.Elements)
        {
            var operand = element is ISpreadOperation unrolled ? unrolled.Operand : element;
            if (spread && !IsPlainRead(operand))
            { return false; }
            if (element is ISpreadOperation current)
            {
                spread = true;
                if (current.ElementConversion.IsUserDefined || !IsFrameworkSequence(current.Operand.Type))
                { return false; }
            }
        }
        return true;
    }

    private static bool IsPlainRead(IOperation operation)
    {
        while (operation is IConversionOperation { OperatorMethod: null, Conversion: { IsUserDefined: false } conversion } converted &&
            (conversion.IsIdentity || conversion.IsReference))
        { operation = converted.Operand; }
        return operation.ConstantValue.HasValue || operation is ILocalReferenceOperation or IParameterReferenceOperation or
            IFlowCaptureReferenceOperation or IFieldReferenceOperation { Instance: null or IInstanceReferenceOperation };
    }

    private static bool IsFrameworkSequence(ITypeSymbol? type)
    {
        return type is IArrayTypeSymbol ||
            type is INamedTypeSymbol named && named.DeclaringSyntaxReferences.IsEmpty &&
            (named.SpecialType == SpecialType.System_Collections_IEnumerable ||
                named.AllInterfaces.Any(static implemented => implemented.SpecialType == SpecialType.System_Collections_IEnumerable));
    }
}
