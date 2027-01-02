namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue ConcatenationOperand(ImmutableArray<IOperation> leaves, int index, IrBlockId block, int depth, bool deferred,
        List<(IOperation Leaf, IMethodSymbol Method, IrTerm Argument, IrOpaqueCallEffects Effects, IrVarId Text)>? deferredCalls)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.RequireInitialized(leaves.IsDefault, nameof(leaves), "Array must be initialized.");
        var leaf = leaves[index];
        if (CSharpOperationSemantics.FormattedConcatenationOperand(leaf) is not { } operand) { return LowerBodyValue(leaf, block, depth + 1); }
        var kind = CSharpOperationSemantics.HoleKind(operand.Type!) ?? InterpolationPart.Value;
        var (method, effects) = kind == InterpolationPart.Boolean ? default :
            FormattingCall(kind, operand.Type!, _context.Compilation ?? leaf.SemanticModel?.Compilation);
        if (effects != IrOpaqueCallEffects.None && (method == null || !AllowOpaqueCalls || ShadowCallSkeleton))
        { return Approximate(leaf, block, FrontendAbstention.UnsupportedInvocationShape); }
        if (deferred && (effects & ~(IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.ReadsAmbient | IrOpaqueCallEffects.Allocates)) != 0)
        { return Approximate(leaf, block, FrontendAbstention.UnsupportedControlFlow); }
        var value = LowerBodyValue(operand, block, depth + 1);
        if (!value.Classification.IsExact) { return value; }
        block = value.Continuation;
        var text = _context.Temporary(_factory.StringType);
        if (method != null && deferredCalls != null)
        { deferredCalls.Add((leaf, method, Pin(leaf, value.Value, block), effects, text)); return new(_factory.Variable(text), block, FrontendSubsetClassification.Exact); }
        if (method != null) { block = EmitOpaqueCall(leaf, method, [value.Value], block, null, effects).Continuation; }
        _builder!.Havoc(block, _context.Site(leaf), IrHavocKind.Variables, IrHavocOrigin.Approximation, text);
        return new(_factory.Variable(text), block, FrontendSubsetClassification.Exact);
    }
}
