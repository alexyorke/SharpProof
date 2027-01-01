namespace SharpProof.Frontend;

using Microsoft.CodeAnalysis.CSharp.Syntax;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue StringAppend(ICompoundAssignmentOperation operation, IrVarId target, IrBlockId block, int depth,
        IFlowCaptureReferenceOperation? capturedTarget)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(target.IsDefault, nameof(target));
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        var oldSource = capturedTarget == null ? target : _context.Capture(capturedTarget.Id, capturedTarget.Type);
        var old = Capture(operation, new(_factory.Variable(oldSource), block, FrontendSubsetClassification.Exact));
        var result = AppendStringValue(operation, old.Value, old.Continuation, depth);
        if (!result.Classification.IsExact)
        { return result; }
        var mutation = _builder!.Assign(result.Continuation, _context.Site(operation), target, result.Value);
        _builder.Write(result.Continuation, mutation.Operation, IrWriteRegion.Local);
        return result;
    }

    private TotalBodyValue ConcatenationOperand(ImmutableArray<IOperation> leaves, int index, IrBlockId block, int depth, bool deferred)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.RequireInitialized(leaves.IsDefault, nameof(leaves), "Array must be initialized.");
        var leaf = leaves[index];
        if (CSharpOperationSemantics.FormattedConcatenationOperand(leaf) is not { } operand)
        { return LowerBodyValue(leaf, block, depth + 1); }
        var kind = CSharpOperationSemantics.HoleKind(operand.Type!) ?? InterpolationPart.Value;
        var (method, effects) = kind == InterpolationPart.Boolean ? default :
            FormattingCall(kind, operand.Type!, _context.Compilation ?? leaf.SemanticModel?.Compilation);
        if (effects != IrOpaqueCallEffects.None && (method == null || !AllowOpaqueCalls || ShadowCallSkeleton))
        { return Approximate(leaf, block, FrontendAbstention.UnsupportedInvocationShape); }

        // A primitive formatter cannot run user code or fault before a later operand.
        var type = CompilerIdentityBridge.GetNullableUnderlyingType(operand.Type) ?? operand.Type;
        if (method != null && !CSharpOperationSemantics.IsScalar(type) && !CSharpOperationSemantics.IsFloatingPoint(type) &&
            (deferred || !leaves.Skip(index + 1).All(IsUnaffectedByCalls)))
        { return Approximate(leaf, block, FrontendAbstention.UnsupportedControlFlow); }
        var value = LowerBodyValue(operand, block, depth + 1);
        if (!value.Classification.IsExact)
        { return value; }
        block = value.Continuation;
        if (method != null)
        { block = EmitOpaqueCall(leaf, method, [value.Value], block, null, effects).Continuation; }
        var text = _context.Temporary(_factory.StringType);
        _builder!.Havoc(block, _context.Site(leaf), IrHavocKind.Variables, IrHavocOrigin.Approximation, text);
        return new(_factory.Variable(text), block, FrontendSubsetClassification.Exact);
    }

    private static bool IsUnaffectedByCalls(IOperation operation)
    {
        while (operation is IConversionOperation { OperatorMethod: null, IsImplicit: true } conversion)
        { operation = conversion.Operand; }
        if (operation.ConstantValue.HasValue || operation is IInstanceReferenceOperation)
        { return true; }
        ISymbol? symbol = operation switch
        {
            ILocalReferenceOperation { Local.RefKind: RefKind.None } local => local.Local,
            IParameterReferenceOperation { Parameter.RefKind: RefKind.None } parameter => parameter.Parameter,
            _ => null
        };
        if (symbol == null ||
            symbol.DeclaringSyntaxReferences.Any(static reference => reference.GetSyntax() is ParameterSyntax { Parent.Parent: TypeDeclarationSyntax }))
        { return false; }
        return !operation.Syntax.AncestorsAndSelf().OfType<MemberDeclarationSyntax>().First().DescendantNodes()
            .Where(static node => node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or QueryExpressionSyntax)
            .SelectMany(static function => function.DescendantNodes().OfType<IdentifierNameSyntax>())
            .Any(name => name.Identifier.ValueText == symbol.Name);
    }
}
