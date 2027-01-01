namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalProgramLowerer
{
    private enum BclGuardKind
    {
        ThrowIfNull,
        ValueComparison,
        ThrowIfNullOrEmpty,
        ThrowIfNullOrWhiteSpace,
        ObjectDisposedThrowIf
    }

    private TotalBodyValue? InlineBclGuardCall(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        var method = invocation.TargetMethod;
        if (invocation.Instance != null || !method.IsStatic || !method.ReturnsVoid ||
            _context.Compilation is not { } compilation ||
            invocation.Arguments.Length != method.Parameters.Length ||
            method.Parameters.Any(static parameter => parameter.RefKind != RefKind.None) ||
            TryMatchBclGuard(method, compilation, out var comparison) is not { } guardKind)
        { return null; }

        if (guardKind == BclGuardKind.ThrowIfNull && !IsReferenceGuardArgument(invocation))
        { return null; }

        var preconditions = _expressions.MetadataCallee?.Invoke(method);
        var bound = ImmutableArray.CreateBuilder<IrTerm>(method.Parameters.Length);
        bound.Count = method.Parameters.Length;
        foreach (var argument in invocation.Arguments)
        {
            var ordinal = argument.Parameter!.Ordinal;
            if (preconditions == null && guardKind == BclGuardKind.ObjectDisposedThrowIf && ordinal == 1 && argument.Value is ITypeOfOperation)
            {
                bound[ordinal] = _context.Factory.Null(_context.Factory.ObjectType);
                continue;
            }
            var lowered = _expressions.LowerBodyValue(argument.Value, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return lowered; }
            block = lowered.Continuation;
            var captured = _context.Temporary(lowered.Value.Type);
            _builder.Assign(block, _context.Site(argument), captured, lowered.Value);
            bound[ordinal] = _context.Factory.Variable(captured);
        }

        var values = bound.MoveToImmutable();
        if (preconditions != null)
        { RecordMetadataCallPreconditions(invocation, preconditions, values, block); }
        var core = compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly;
        var factory = _context.Factory;
        switch (guardKind)
        {
            case BclGuardKind.ThrowIfNull:
                block = EmitBclGuardThrow(invocation, values,
                    factory.Binary(IrBinaryOperator.Equal, values[0], factory.Null(values[0].Type)),
                    core.GetTypeByMetadataName("System.ArgumentNullException")!, block);
                break;
            case BclGuardKind.ValueComparison:
                var left = values[0];
                var right = values.Length == 2 ? factory.Integer(left.Type, 0) : values[1];
                var negate = comparison == IrBinaryOperator.NotEqual;
                var relation = negate ? IrBinaryOperator.Equal : comparison;
                var failure = factory.Binary(left.Type == factory.StringType ? IrBinaryOperator.StringEquals : relation, left, right);
                if (negate)
                { failure = factory.Unary(IrUnaryOperator.Not, failure); }
                block = EmitBclGuardThrow(invocation, values, failure, method.ContainingType, block);
                break;
            case BclGuardKind.ThrowIfNullOrEmpty:
                block = EmitBclGuardThrow(invocation, values,
                    factory.Binary(IrBinaryOperator.Equal, values[0], factory.Null(values[0].Type)),
                    core.GetTypeByMetadataName("System.ArgumentNullException")!, block);
                block = EmitBclGuardThrow(invocation, values,
                    factory.Binary(IrBinaryOperator.Equal, factory.Length(values[0]), factory.Integer(0)),
                    core.GetTypeByMetadataName("System.ArgumentException")!, block);
                break;
            case BclGuardKind.ThrowIfNullOrWhiteSpace:
                block = EmitBclGuardThrow(invocation, values,
                    factory.Binary(IrBinaryOperator.Equal, values[0], factory.Null(values[0].Type)),
                    core.GetTypeByMetadataName("System.ArgumentNullException")!, block);
                block = EmitBclGuardThrow(invocation, values,
                    factory.Binary(IrBinaryOperator.Equal, factory.Length(values[0]), factory.Integer(0)),
                    core.GetTypeByMetadataName("System.ArgumentException")!, block);
                if (invocation.Arguments.First(static arg => arg.Parameter?.Ordinal == 0).Value.ConstantValue is { HasValue: true, Value: string literal })
                {
                    block = EmitBclGuardThrow(invocation, values, factory.Boolean(string.IsNullOrWhiteSpace(literal)),
                        core.GetTypeByMetadataName("System.ArgumentException")!, block);
                    break;
                }
                var allWhiteSpace = _context.Temporary(factory.BooleanType);
                _builder.Havoc(block, _context.Site(invocation), IrHavocKind.Variables, IrHavocOrigin.Approximation, allWhiteSpace);
                block = EmitBclGuardThrow(invocation, values,
                    factory.Variable(allWhiteSpace),
                    core.GetTypeByMetadataName("System.ArgumentException")!, block);
                break;
            default:
                block = EmitBclGuardThrow(invocation, values,
                    values[0],
                    core.GetTypeByMetadataName("System.ObjectDisposedException")!, block);
                break;
        }

        return new(factory.Boolean(false), block, FrontendSubsetClassification.Exact);
    }

    private static bool IsReferenceGuardArgument(IInvocationOperation invocation)
    {
        var guarded = invocation.Arguments.First(static argument => argument.Parameter?.Ordinal == 0).Value;
        while (guarded is IConversionOperation { IsImplicit: true, OperatorMethod: null, Conversion.IsReference: true } conversion)
        { guarded = conversion.Operand; }
        if (guarded is IConversionOperation { Operand.Type.IsValueType: true })
        { return false; }
        return guarded.Type is null || guarded.Type.IsReferenceType;
    }

    private static BclGuardKind? TryMatchBclGuard(IMethodSymbol method, Compilation compilation, out IrBinaryOperator comparison)
    {
        comparison = default;
        if (CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.ArgumentNullException", compilation) &&
            method.Name == "ThrowIfNull" && method.Arity == 0 && method.Parameters.Length == 2 &&
            method.Parameters[0].Type.SpecialType == SpecialType.System_Object &&
            method.Parameters[1].Type.SpecialType == SpecialType.System_String)
        { return BclGuardKind.ThrowIfNull; }

        if (CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.ArgumentOutOfRangeException", compilation) &&
            method.Arity == 1 && method.Parameters.Length is 2 or 3 &&
            method.Parameters[method.Parameters.Length - 1].Type.SpecialType == SpecialType.System_String)
        {
            var relation = (method.Parameters.Length, method.Name) switch
            {
                (2, "ThrowIfZero") or (3, "ThrowIfEqual") => IrBinaryOperator.Equal,
                (2, "ThrowIfNegative") or (3, "ThrowIfLessThan") => IrBinaryOperator.LessThan,
                (2, "ThrowIfNegativeOrZero") or (3, "ThrowIfLessThanOrEqual") => IrBinaryOperator.LessThanOrEqual,
                (3, "ThrowIfGreaterThan") => IrBinaryOperator.GreaterThan,
                (3, "ThrowIfGreaterThanOrEqual") => IrBinaryOperator.GreaterThanOrEqual,
                (3, "ThrowIfNotEqual") => IrBinaryOperator.NotEqual,
                _ => (IrBinaryOperator?)null
            };
            var type = method.TypeArguments[0];
            var equality = method.Parameters.Length == 3 && relation is IrBinaryOperator.Equal or IrBinaryOperator.NotEqual;
            if (relation is not { } operation ||
                method.Parameters.Take(method.Parameters.Length - 1).Any(parameter => !SymbolEqualityComparer.Default.Equals(parameter.Type, type)) ||
                !CSharpOperationSemantics.IsComparisonIntegerType(type) &&
                    !(equality && type.SpecialType is SpecialType.System_Boolean or SpecialType.System_String))
            { return null; }
            comparison = operation;
            return BclGuardKind.ValueComparison;
        }

        if (CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.ArgumentException", compilation) &&
            method.Arity == 0 && method.Parameters.Length == 2 &&
            method.Parameters[0].Type.SpecialType == SpecialType.System_String &&
            method.Parameters[1].Type.SpecialType == SpecialType.System_String)
        {
            if (method.Name == "ThrowIfNullOrEmpty")
            { return BclGuardKind.ThrowIfNullOrEmpty; }
            if (method.Name == "ThrowIfNullOrWhiteSpace")
            { return BclGuardKind.ThrowIfNullOrWhiteSpace; }
        }

        if (CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.ObjectDisposedException", compilation) &&
            method.Arity == 0 && method.Parameters.Length == 2 &&
            method.Parameters[0].Type.SpecialType == SpecialType.System_Boolean)
        { return method.Name == "ThrowIf" ? BclGuardKind.ObjectDisposedThrowIf : null; }

        return null;
    }

    private IrBlockId EmitBclGuardThrow(IInvocationOperation invocation, ImmutableArray<IrTerm> boundArguments,
        IrTerm condition, INamedTypeSymbol exceptionType, IrBlockId block)
    {
        var thrown = _builder.CreateBlock("guard:throw");
        var normal = _builder.CreateBlock("guard:normal");
        var site = _context.ThrowSite(invocation, exceptionType, exact: true);
        (_explicitThrowTypes ??= [])[site] = (exceptionType, true);
        _builder.Branch(block, site, condition, thrown, normal);
        var exceptionObject = _context.Temporary(_context.Type(exceptionType));
        _builder.Allocate(thrown, site, _context.Type(exceptionType), exceptionObject);
        var initKind = exceptionType.Name switch
        {
            "ArgumentNullException" => "ArgumentNullName",
            "ArgumentOutOfRangeException" => "ArgumentRangeName",
            "ObjectDisposedException" => "ObjectDisposedName",
            _ => "Argument"
        };
        var initSite = _context.Factory.CreateOperation(
            IrOpaqueCallSite.ExceptionInitialization(initKind),
            _context.Factory.GetOperationInfo(site).SourceSpan);
        var initialize = _context.Temporary(_context.Factory.BooleanType);
        _builder.Havoc(thrown, initSite, IrHavocKind.Variables, IrHavocOrigin.Approximation, initialize);
        var runtime = _builder.CreateBlock("guard:ambient-initialization");
        var ready = _builder.CreateBlock("guard:ready");
        _builder.Branch(thrown, initSite, _context.Factory.Variable(initialize), runtime, ready);
        var initialized = _expressions.ScalarExceptionResourceEffects(invocation, boundArguments, runtime);
        _builder.Goto(initialized, initSite, ready);
        _builder.Throw(ready, site, IrExceptionKind.Explicit,
            _expressions.ExceptionTarget?.Invoke(IrExceptionKind.Explicit, site) ?? _ordinaryExceptionalExit);
        return normal;
    }
}
