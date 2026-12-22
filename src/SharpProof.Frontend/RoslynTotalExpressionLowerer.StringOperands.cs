namespace SharpProof.Frontend;

using Microsoft.CodeAnalysis.CSharp.Syntax;

// A `+` or `+=` on a string whose other operand is not a string. The compiler
// calls that value's ToString (or boxes it for String.Concat, which calls it),
// and concatenates the text, with null as empty. So the operand is a string of
// unknown content, after the call an interpolation hole of the same type makes.
// The compilers differ in when the call runs: as each operand is evaluated, or
// after all of them. A call that can run user code or throw is therefore
// admitted only when every later operand reads the same value either way.
// `+=` is the concatenation of the old value, read first, with the operands of
// the right-hand side.
internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue StringAppend(ICompoundAssignmentOperation operation, IrVarId target, IrBlockId block, int depth,
        IFlowCaptureReferenceOperation? capturedTarget)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(target.IsDefault, nameof(target));
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        if (!AdmitExtension(CalleeExtension.StringBuilding))
        { return Approximate(operation, block, FrontendAbstention.UnsupportedMutation); }
        var oldSource = capturedTarget == null ? target : _context.Capture(capturedTarget.Id, capturedTarget.Type);
        var old = Capture(operation, new(_factory.Variable(oldSource), block, FrontendSubsetClassification.Exact));
        var leaves = ImmutableArray.CreateBuilder<IOperation>();
        var handled = CollectSplicedOperands(operation.Value, depth, leaves);
        var result = ConcatenateLeaves(operation, leaves.ToImmutable(), old.Continuation, depth, false, handled, old.Value);
        if (!result.Classification.IsExact)
        { return result; }
        var mutation = _builder!.Assign(result.Continuation, _context.Site(operation), target, result.Value);
        _builder.Write(result.Continuation, mutation.Operation, IrWriteRegion.Local);
        return result;
    }

    // The value a concatenation operand contributes. A string operand is
    // lowered as any other value.
    private TotalBodyValue ConcatenationOperand(ImmutableArray<IOperation> leaves, int index, IrBlockId block, int depth, bool deferred)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.RequireInitialized(leaves.IsDefault, nameof(leaves), "Array must be initialized.");
        var leaf = leaves[index];
        if (CSharpOperationSemantics.FormattedConcatenationOperand(leaf) is not { } operand)
        { return LowerBodyValue(leaf, block, depth + 1); }
        if (CSharpOperationSemantics.HoleKind(operand.Type!) is not { } kind || !AdmitExtension(CalleeExtension.StringBuilding))
        { return Approximate(leaf, block, FrontendAbstention.UnsupportedOperationKind); }
        var calls = kind is not (InterpolationPart.String or InterpolationPart.Boolean);
        if (calls && (!AllowOpaqueCalls || ShadowCallSkeleton))
        { return Approximate(leaf, block, FrontendAbstention.UnsupportedInvocationShape); }
        // Char and integer formatting run no user code and cannot throw.
        if (calls && kind is not (InterpolationPart.Character or InterpolationPart.Integer) &&
            (deferred || !leaves.Skip(index + 1).All(IsUnaffectedByCalls)))
        { return Approximate(leaf, block, FrontendAbstention.UnsupportedControlFlow); }
        var value = LowerBodyValue(operand, block, depth + 1);
        if (!value.Classification.IsExact || kind == InterpolationPart.String)
        { return value; }
        block = value.Continuation;
        if (calls)
        {
            var compilation = (_context.Compilation ?? leaf.SemanticModel?.Compilation)!;
            var format = kind switch
            {
                InterpolationPart.Reference or InterpolationPart.Value =>
                    ParameterlessToString(compilation.GetSpecialType(SpecialType.System_Object)),
                InterpolationPart.Formatted => FormattedToString(operand.Type!, compilation),
                _ => ParameterlessToString(operand.Type!)
            };
            var effects = kind switch
            {
                InterpolationPart.Reference or InterpolationPart.Value => IrOpaqueCallEffects.All,
                InterpolationPart.Character => IrOpaqueCallEffects.Allocates,
                _ => IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.ReadsAmbient | IrOpaqueCallEffects.Allocates
            };
            block = EmitOpaqueCall(leaf, format!, [value.Value], block, null, effects).Continuation;
        }
        var text = _context.Temporary(_factory.StringType);
        _builder!.Havoc(block, _context.Site(leaf), IrHavocKind.Variables, IrHavocOrigin.Approximation, text);
        return new(_factory.Variable(text), block, FrontendSubsetClassification.Exact);
    }

    // A constant, `this`, or a local or parameter that no call can assign: not
    // a reference, not a primary constructor's parameter and not named in a
    // lambda, local function or query of the member.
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
