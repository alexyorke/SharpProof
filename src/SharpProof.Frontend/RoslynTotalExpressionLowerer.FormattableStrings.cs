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
        var effects = CSharpOperationSemantics.IsFrameworkSymbol(factory)
            ? IrOpaqueCallEffects.Allocates
            : IrOpaqueCallEffects.All;
        foreach (var hole in text.Parts.OfType<IInterpolationOperation>())
        {
            Spend?.Invoke();
            if (hole.Expression.Type is not { } type || CSharpOperationSemantics.HoleKind(type) is not { } kind)
            { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
            if (kind is not (InterpolationPart.String or InterpolationPart.Character or InterpolationPart.Boolean or
                InterpolationPart.Integer or InterpolationPart.Formatted))
            { effects = IrOpaqueCallEffects.All; }
            var value = LowerBodyValue(hole.Expression, block, depth + 1);
            if (!value.Classification.IsExact)
            { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
            block = value.Continuation;
            values.Add(value.Value);
        }
        // Structural selection: the factory's single static (string, object[])
        // creation method, identified by signature rather than by name. It is
        // the only Create on FormattableStringFactory (dotnet/runtime f9324eef:
        // System/Runtime/CompilerServices/FormattableStringFactory.cs:17).
        var create = factory.GetMembers().OfType<IMethodSymbol>().Single(static method =>
            method.IsStatic && !method.IsGenericMethod && method.Parameters.Length == 2 &&
            method.Parameters[0].Type.SpecialType == SpecialType.System_String &&
            method.Parameters[1].Type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Object });
        block = EmitOpaqueCall(operation, create, values.ToImmutable(), block, null, effects).Continuation;
        var created = _context.Temporary(_context.Type(operation.Type!));
        _builder!.Havoc(block, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, created);
        return new(_factory.Variable(created), block, FrontendSubsetClassification.Exact);
    }
}
