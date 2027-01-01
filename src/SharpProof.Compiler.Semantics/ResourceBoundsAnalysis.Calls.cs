namespace SharpProof.Compiler.Semantics;

internal sealed partial class ResourceBoundsAnalysis
{
    private Bound? ArraySize(IOperation operation, bool charged = false)
    {
        operation = ArgumentNullGuard.NotNull(operation, nameof(operation));
        if (operation is IParameterReferenceOperation parameter && parameter.Parameter.Type is IArrayTypeSymbol)
        {
            return _arrayArguments.TryGetValue(parameter.Parameter, out var argument) ? argument :
                Bound.Parameter(parameter.Parameter, ResourceInputKind.ArrayLength);
        }
        if (charged && operation is IArrayCreationOperation { DimensionSizes.Length: 1, Initializer: null } array)
        { return Size(array.DimensionSizes[0]); }
        return null;
    }

    private Bound? StringSize(IOperation operation, bool charged = false)
    {
        operation = ArgumentNullGuard.NotNull(operation, nameof(operation));
        if (operation.Type?.SpecialType != SpecialType.System_String)
        { return null; }
        if (operation is IParameterReferenceOperation parameter)
        {
            return _stringArguments.TryGetValue(parameter.Parameter, out var argument) ? argument :
                Bound.Parameter(parameter.Parameter, ResourceInputKind.StringLength);
        }
        if (operation.ConstantValue is { HasValue: true } constant)
        { return constant.Value is string text ? Bound.Number(text.Length) : constant.Value is null ? Bound.Zero : null; }
        if (charged && operation is IObjectCreationOperation creation && CSharpOperationSemantics.IsRepeatedCharacterStringCreation(creation))
        {
            return Size(RepeatedStringCount(creation), charged);
        }
        return null;
    }

    private static IOperation RepeatedStringCount(IObjectCreationOperation creation)
    {
        return creation.Arguments.Single(static argument => argument.Parameter!.Ordinal == 1).Value;
    }

    private void BindArgumentBounds(IParameterSymbol parameter, IOperation value)
    {
        parameter = ArgumentNullGuard.NotNull(parameter, nameof(parameter));
        value = ArgumentNullGuard.NotNull(value, nameof(value));
        _scalarArguments.Add(parameter, Size(value, charged: true));
        _arrayArguments.Add(parameter, ArraySize(value, charged: true));
        _stringArguments.Add(parameter, StringSize(value, charged: true));
    }

    private Cost WithSourceActivation(IMethodSymbol method, IOperation? receiver,
        ImmutableArray<IArgumentOperation> arguments, int depth, Func<Cost, Cost> body)
    {
        // Evaluate all inputs in the caller before binding the new frame.
        // A receiver or argument can itself invoke the same member.
        var cost = receiver is null ? Cost.Zero : Visit(receiver, depth + 1);
        cost = cost.Add(Sequence(arguments.Select(static argument => argument.Value), depth));
        if (_unknown is not null)
        { return Cost.Zero; }
        _activeMethods.Add(method);
        try
        {
            foreach (var argument in arguments)
            {
                if (argument.Parameter is not { } formal || (uint)formal.Ordinal >= (uint)method.Parameters.Length)
                { return Unknown(method.MethodKind == MethodKind.Constructor ? "UnboundConstructorArgument" : "UnboundCallArgument"); }
                BindArgumentBounds(method.Parameters[formal.Ordinal], argument.Value);
            }
            return body(cost);
        }
        finally
        {
            _activeMethods.Remove(method);
            foreach (var parameter in method.Parameters)
            {
                _scalarArguments.Remove(parameter);
                _arrayArguments.Remove(parameter);
                _stringArguments.Remove(parameter);
            }
        }
    }

    private Cost Call(IInvocationOperation invocation, int depth)
    {
        invocation = ArgumentNullGuard.NotNull(invocation, nameof(invocation));
        if (_compilation is not null && (_resourceEmission ??= new CSharpInvocationEmissionPolicy(_compilation)).IsElided(invocation))
        { return Cost.Zero; }
        var target = invocation.TargetMethod;
        target = target.PartialImplementationPart ?? target;
        if (_activeMethods.Contains(target))
        { return Unknown("RecursiveCostUnknown"); }
        if (_compilation is null || target.DeclaringSyntaxReferences.IsEmpty)
        { return MetadataCall(invocation, depth); }
        if (invocation.IsVirtual || target.IsStatic != (invocation.Instance is null) ||
            !target.IsStatic && !target.ContainingType.IsReferenceType ||
            target.IsAsync || target.IsAbstract || target.IsExtern ||
            target.IsGenericMethod || target.ContainingType.IsGenericType || target.ReducedFrom is not null ||
            target.MethodKind != MethodKind.Ordinary || target.ReturnsByRef || target.ReturnsByRefReadonly ||
            (!target.ReturnsVoid && !SupportedType(target.ReturnType)) ||
            target.Parameters.Any(parameter => parameter.RefKind != RefKind.None || !SupportedType(parameter.Type)))
        { return Unknown("UnsupportedCall"); }
        if (HasStaticConstructors(target.ContainingType))
        { return Unknown("CallTypeInitializationUnknown"); }
        if (target.DeclaringSyntaxReferences.Length != 1 ||
            target.DeclaringSyntaxReferences[0].GetSyntax(_cancellation) is not MethodDeclarationSyntax declaration ||
            !_compilation.SyntaxTrees.Contains(declaration.SyntaxTree))
        { return Unknown("MissingCalleeBody"); }
        var model = Frontend.Host.CompilationModelProvider.GetSemanticModel(_compilation, declaration.SyntaxTree);
        var body = declaration.Body is { } block ? model.GetOperation(block, _cancellation) :
            declaration.ExpressionBody is { } arrow ? model.GetOperation(arrow.Expression, _cancellation) : null;
        if (body is null)
        { return Unknown("MissingCalleeBody"); }
        return WithSourceActivation(target, invocation.Instance, invocation.Arguments, depth,
            inputs => inputs.Add(CallableBody(target, body, depth + 1)));
    }
}
