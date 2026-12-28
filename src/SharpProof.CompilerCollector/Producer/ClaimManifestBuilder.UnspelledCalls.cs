// This census runs only in the build-time compiler collector.
namespace SharpProof.CompilerCollector;

// Calls the source does not spell: operators and conversions, and the members
// C# calls for a statement or pattern, such as Dispose or Deconstruct.
internal sealed partial class ClaimManifestBuilder
{
    private static readonly ImmutableHashSet<string> s_patternMemberNames = ImmutableHashSet.Create(StringComparer.Ordinal,
        "Add", "AppendFormatted", "AppendLiteral", "Cast", "Count", "Current", "Deconstruct", "Dispose", "DisposeAsync",
        "GetAsyncEnumerator", "GetAwaiter", "GetEnumerator", "GetResult", "GroupBy", "GroupJoin", "IsCompleted", "Join",
        "Length", "MoveNext", "MoveNextAsync", "OrderBy", "OrderByDescending", "Select", "SelectMany", "Slice", "ThenBy",
        "ThenByDescending", "Where");

    private static bool MayBeCalledUnspelled(IMethodSymbol method)
    {
        return method.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion ||
            method.AssociatedSymbol is IPropertySymbol { IsIndexer: true } ||
            s_patternMemberNames.Contains(method.AssociatedSymbol?.Name ?? method.Name) ||
            method.MethodKind == MethodKind.Constructor && method.ContainingType.GetAttributes()
                .Any(static attribute => attribute.AttributeClass?.Name == "InterpolatedStringHandlerAttribute");
    }

    // The methods an operation calls beyond those CallsPrecondition reads.
    private static IEnumerable<IMethodSymbol> UnspelledCallees(IOperation operation, SemanticModel model)
    {
        IEnumerable<IMethodSymbol?> callees = operation switch
        {
            IUnaryOperation unary => [unary.OperatorMethod],
            IIncrementOrDecrementOperation step => [step.OperatorMethod],
            ICompoundAssignmentOperation compound =>
                [compound.OperatorMethod, compound.InConversion.MethodSymbol, compound.OutConversion.MethodSymbol],
            IConversionOperation conversion => [conversion.OperatorMethod],
            IImplicitIndexerReferenceOperation indexer => [.. Accessors(indexer.LengthSymbol), .. Accessors(indexer.IndexerSymbol)],
            IListPatternOperation list => [.. Accessors(list.LengthSymbol), .. Accessors(list.IndexerSymbol)],
            ISlicePatternOperation slice => Accessors(slice.SliceSymbol),
            IRecursivePatternOperation pattern => Accessors(pattern.DeconstructSymbol),
            IUsingOperation use => Disposers(use.Resources),
            IUsingDeclarationOperation use => Disposers(use.DeclarationGroup),
            ICollectionExpressionOperation { Elements.IsEmpty: false, Type: { } collection } =>
                collection.GetMembers("Add").OfType<IMethodSymbol>(),
            IForEachLoopOperation { Syntax: CommonForEachStatementSyntax loop } => ForEachCallees(model, loop),
            IDeconstructionAssignmentOperation { Syntax: AssignmentExpressionSyntax assignment } =>
                Deconstructors(model.GetDeconstructionInfo(assignment)),
            IAwaitOperation { Syntax: AwaitExpressionSyntax awaited } => AwaitCallees(model.GetAwaitExpressionInfo(awaited)),
            _ => []
        };
        return callees.OfType<IMethodSymbol>();
    }

    private static IEnumerable<IMethodSymbol?> Accessors(ISymbol? member)
    {
        return member is IPropertySymbol property ? [property.GetMethod, property.SetMethod] : [member as IMethodSymbol];
    }

    private static IEnumerable<IMethodSymbol> Disposers(IOperation resources)
    {
        var types = resources is IVariableDeclarationGroupOperation group
            ? group.Declarations.SelectMany(static declaration => declaration.Declarators)
                .Select(static declarator => (ITypeSymbol?)declarator.Symbol.Type)
            : [resources.Type];
        foreach (var type in types)
        {
            for (var current = type; current != null; current = current.BaseType)
            {
                foreach (var method in current.GetMembers("Dispose").Concat(current.GetMembers("DisposeAsync")).OfType<IMethodSymbol>())
                { yield return method; }
            }
        }
    }

    private static IEnumerable<IMethodSymbol?> ForEachCallees(SemanticModel model, CommonForEachStatementSyntax loop)
    {
        var info = model.GetForEachStatementInfo(loop);
        IEnumerable<IMethodSymbol?> callees =
        [
            info.GetEnumeratorMethod, info.MoveNextMethod, info.CurrentProperty?.GetMethod, info.DisposeMethod,
            info.ElementConversion.MethodSymbol, info.CurrentConversion.MethodSymbol
        ];
        return loop is ForEachVariableStatementSyntax deconstructing
            ? callees.Concat(Deconstructors(model.GetDeconstructionInfo(deconstructing))) : callees;
    }

    private static IEnumerable<IMethodSymbol?> Deconstructors(DeconstructionInfo info)
    {
        return new[] { info.Method, info.Conversion?.MethodSymbol }.Concat(info.Nested.SelectMany(Deconstructors));
    }

    private static IEnumerable<IMethodSymbol?> AwaitCallees(AwaitExpressionInfo info)
    {
        return [info.GetAwaiterMethod, info.IsCompletedProperty?.GetMethod, info.GetResultMethod];
    }
}
