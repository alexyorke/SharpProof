namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalProgramLowerer
{
    private enum BclGuardKind
    {
        ThrowIfNull,
        ThrowIfZero,
        ThrowIfNegative,
        ThrowIfNegativeOrZero,
        ThrowIfLessThan,
        ThrowIfLessThanOrEqual,
        ThrowIfGreaterThan,
        ThrowIfGreaterThanOrEqual,
        ThrowIfEqual,
        ThrowIfNotEqual,
        ThrowIfNullOrEmpty,
        ThrowIfNullOrWhiteSpace,
        ObjectDisposedThrowIf
    }

    // Models core .NET guard helpers (`ArgumentNullException.ThrowIfNull`,
    // `ArgumentOutOfRangeException.ThrowIf*`, `ArgumentException.ThrowIfNullOr*`,
    // and `ObjectDisposedException.ThrowIf`) with exact normal-path invariants
    // and faithful throw-path effects and exception types.
    private TotalBodyValue? InlineBclGuardCall(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        var method = invocation.TargetMethod;
        if (invocation.Instance != null || !method.IsStatic || !method.ReturnsVoid ||
            _context.Compilation is not { } compilation ||
            invocation.Arguments.Length != method.Parameters.Length ||
            method.Parameters.Any(static parameter => parameter.RefKind != RefKind.None) ||
            TryMatchBclGuard(method, compilation) is not { } guardKind)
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
            bound[ordinal] = lowered.Value;
            block = lowered.Continuation;
            if (preconditions != null)
            {
                // Bind the argument at evaluation time, before a later argument
                // can write to storage read by the caller's companion.
                var captured = _context.Temporary(lowered.Value.Type);
                _builder.Assign(block, _context.Site(argument), captured, lowered.Value);
                bound[ordinal] = _context.Factory.Variable(captured);
            }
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
            case BclGuardKind.ThrowIfZero:
                block = EmitBclGuardThrow(invocation, values,
                    factory.Binary(IrBinaryOperator.Equal, values[0], factory.Integer(values[0].Type, 0)),
                    core.GetTypeByMetadataName("System.ArgumentOutOfRangeException")!, block);
                break;
            case BclGuardKind.ThrowIfNegative:
                block = EmitBclGuardThrow(invocation, values,
                    factory.Binary(IrBinaryOperator.LessThan, values[0], factory.Integer(values[0].Type, 0)),
                    core.GetTypeByMetadataName("System.ArgumentOutOfRangeException")!, block);
                break;
            case BclGuardKind.ThrowIfNegativeOrZero:
                block = EmitBclGuardThrow(invocation, values,
                    factory.Binary(IrBinaryOperator.LessThanOrEqual, values[0], factory.Integer(values[0].Type, 0)),
                    core.GetTypeByMetadataName("System.ArgumentOutOfRangeException")!, block);
                break;
            case BclGuardKind.ThrowIfLessThan:
                block = EmitBclGuardThrow(invocation, values,
                    factory.Binary(IrBinaryOperator.LessThan, values[0], values[1]),
                    core.GetTypeByMetadataName("System.ArgumentOutOfRangeException")!, block);
                break;
            case BclGuardKind.ThrowIfLessThanOrEqual:
                block = EmitBclGuardThrow(invocation, values,
                    factory.Binary(IrBinaryOperator.LessThanOrEqual, values[0], values[1]),
                    core.GetTypeByMetadataName("System.ArgumentOutOfRangeException")!, block);
                break;
            case BclGuardKind.ThrowIfGreaterThan:
                block = EmitBclGuardThrow(invocation, values,
                    factory.Binary(IrBinaryOperator.GreaterThan, values[0], values[1]),
                    core.GetTypeByMetadataName("System.ArgumentOutOfRangeException")!, block);
                break;
            case BclGuardKind.ThrowIfGreaterThanOrEqual:
                block = EmitBclGuardThrow(invocation, values,
                    factory.Binary(IrBinaryOperator.GreaterThanOrEqual, values[0], values[1]),
                    core.GetTypeByMetadataName("System.ArgumentOutOfRangeException")!, block);
                break;
            case BclGuardKind.ThrowIfEqual:
                block = EmitBclGuardThrow(invocation, values,
                    factory.Binary(IrBinaryOperator.Equal, values[0], values[1]),
                    core.GetTypeByMetadataName("System.ArgumentOutOfRangeException")!, block);
                break;
            case BclGuardKind.ThrowIfNotEqual:
                block = EmitBclGuardThrow(invocation, values,
                    factory.Binary(IrBinaryOperator.NotEqual, values[0], values[1]),
                    core.GetTypeByMetadataName("System.ArgumentOutOfRangeException")!, block);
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

    private static BclGuardKind? TryMatchBclGuard(IMethodSymbol method, Compilation compilation)
    {
        if (CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.ArgumentNullException", compilation) &&
            method.Name == "ThrowIfNull" && method.Arity == 0 && method.Parameters.Length == 2 &&
            method.Parameters[0].Type.SpecialType == SpecialType.System_Object &&
            method.Parameters[1].Type.SpecialType == SpecialType.System_String)
        { return BclGuardKind.ThrowIfNull; }

        if (CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.ArgumentOutOfRangeException", compilation) &&
            method.Arity == 1 && method.Parameters.Length is 2 or 3 &&
            method.Parameters[method.Parameters.Length - 1].Type.SpecialType == SpecialType.System_String)
        {
            var typeArg = method.TypeArguments[0];
            var isInteger = CSharpOperationSemantics.IsComparisonIntegerType(typeArg);
            var isEqualityScalar = isInteger || typeArg.SpecialType == SpecialType.System_Boolean;
            return (method.Parameters.Length, method.Name) switch
            {
                (2, "ThrowIfZero") when isInteger => BclGuardKind.ThrowIfZero,
                (2, "ThrowIfNegative") when isInteger => BclGuardKind.ThrowIfNegative,
                (2, "ThrowIfNegativeOrZero") when isInteger => BclGuardKind.ThrowIfNegativeOrZero,
                (3, "ThrowIfLessThan") when isInteger => BclGuardKind.ThrowIfLessThan,
                (3, "ThrowIfLessThanOrEqual") when isInteger => BclGuardKind.ThrowIfLessThanOrEqual,
                (3, "ThrowIfGreaterThan") when isInteger => BclGuardKind.ThrowIfGreaterThan,
                (3, "ThrowIfGreaterThanOrEqual") when isInteger => BclGuardKind.ThrowIfGreaterThanOrEqual,
                (3, "ThrowIfEqual") when isEqualityScalar => BclGuardKind.ThrowIfEqual,
                (3, "ThrowIfNotEqual") when isEqualityScalar => BclGuardKind.ThrowIfNotEqual,
                _ => null
            };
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
