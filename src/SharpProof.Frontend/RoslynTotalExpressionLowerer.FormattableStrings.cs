namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue LowerFormattableString(IConversionOperation operation, IInterpolatedStringOperation text,
        IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        text = RepositoryParameterGuard.NotNull(text, nameof(text));
        var factory = (_context.Compilation ?? operation.SemanticModel?.Compilation)!
            .GetTypeByMetadataName("System.Runtime.CompilerServices.FormattableStringFactory");
        if (!AllowOpaqueCalls || ShadowCallSkeleton || factory == null)
        { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
        var values = ImmutableArray.CreateBuilder<IrTerm>();
        foreach (var hole in text.Parts.OfType<IInterpolationOperation>())
        {
            Spend?.Invoke();
            if (hole.Expression.Type is not { } type || CSharpOperationSemantics.HoleKind(type) == null)
            { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
            var value = LowerBodyValue(hole.Expression, block, depth + 1);
            if (!value.Classification.IsExact)
            { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
            block = value.Continuation;
            values.Add(value.Value);
        }
        var create = factory.GetMembers("Create").OfType<IMethodSymbol>().Single();
        block = EmitOpaqueCall(operation, create, values.ToImmutable(), block, null, IrOpaqueCallEffects.All).Continuation;
        var created = _context.Temporary(_context.Type(operation.Type!));
        _builder!.Havoc(block, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, created);
        return new(_factory.Variable(created), block, FrontendSubsetClassification.Exact);
    }
}
