namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private IrBlockId PrimitiveRuntimeInitialization(IOperation operation, IMethodSymbol method,
        ImmutableArray<IrTerm> arguments, string readiness, IrBlockId block)
    {
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var source = _factory.GetOperationInfo(_context.Site(operation)).SourceSpan;
        var site = _factory.CreateOperation(readiness, source);
        var initialize = _context.Temporary(_factory.BooleanType);
        _builder!.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, initialize);
        var effects = _builder.CreateBlock("primitive:framework-initialization");
        var initialized = _builder.CreateBlock("primitive:initialized");
        _builder.Branch(block, site, _factory.Variable(initialize), effects, initialized);
        var member = OpaqueCallMember(method, arguments, _factory.BooleanType, out var display);
        _builder.CallSnapshot(effects, _context.OpaqueCallSite(operation, IrOpaqueCallEffects.All & ~IrOpaqueCallEffects.Writes,
            display + ":primitive-runtime-initialization"), null, member, null, arguments);
        _builder.Write(effects, site, IrWriteRegion.Static);
        _builder.Allocate(effects, site, _factory.ObjectType);
        _builder.Goto(effects, site, initialized);
        var fails = _context.Temporary(_factory.BooleanType);
        _builder.Havoc(initialized, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, fails);
        return ApplyRule(operation, new TotalScalarRule(_factory.Boolean(true),
            [new(IrExceptionKind.Unknown, _factory.Variable(fails))], FrontendSubsetClassification.Exact), initialized).Continuation;
    }

    private IrBlockId IntegralConvertOverflowEffects(IInvocationOperation invocation, ImmutableArray<IrTerm> arguments, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var site = _context.Site(invocation);
        var effects = IrOpaqueCallSite.WithCapabilities(IrOpaqueCallEffects.All | IrOpaqueCallEffects.ReadsAmbient, int.MaxValue);
        var member = OpaqueCallMember(invocation.TargetMethod, arguments, _factory.BooleanType, out var display);
        _builder!.CallSnapshot(block, _context.OpaqueCallSite(invocation, effects, display + ":overflow-resource"), null, member, null, arguments);
        var source = _factory.GetOperationInfo(site).SourceSpan;
        var ancillary = _factory.CreateOperation("framework-integral-convert-overflow-ancillary", source);
        var mayThrow = _context.Temporary(_factory.BooleanType);
        _builder.Havoc(block, ancillary, IrHavocKind.Variables, IrHavocOrigin.Approximation, mayThrow);
        block = ApplyRule(invocation, new TotalScalarRule(_factory.Boolean(true),
            [new(IrExceptionKind.Unknown, _factory.Variable(mayThrow))], FrontendSubsetClassification.Exact), block).Continuation;
        _builder.Allocate(block, site, _factory.ObjectType);
        return block;
    }

    private TotalBodyValue? IntegralConvertBody(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var method = invocation.TargetMethod;
        if (ShadowCallSkeleton || !CSharpOperationSemantics.IsIntegralConvert(method))
        { return null; }
        var argument = LowerBodyValue(invocation.Arguments.Single().Value, block, depth + 1);
        if (!argument.Classification.IsExact)
        { return Approximate(invocation, argument.Continuation, argument.Classification.Abstention); }
        var arguments = ImmutableArray.Create(argument.Value);
        if (MetadataCallee?.Invoke(method) is { } preconditions)
        { MetadataPreconditions!(invocation, preconditions, arguments, argument.Continuation); }
        var readiness = IrOpaqueCallSite.IntegralConvertInitialization(method.Parameters[0].Type.SpecialType.ToString());
        block = PrimitiveRuntimeInitialization(invocation, method, arguments, readiness, argument.Continuation);
        var converted = CSharpOperationSemantics.IntegralConvert(_factory, argument.Value, _context.Type(method.ReturnType));
        return ApplyClassifiedRule(invocation, converted, block,
            beforeThrow: thrown => IntegralConvertOverflowEffects(invocation, arguments, thrown));
    }
}
