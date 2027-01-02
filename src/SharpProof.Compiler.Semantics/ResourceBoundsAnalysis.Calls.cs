namespace SharpProof.Compiler.Semantics;

internal sealed partial class ResourceBoundsAnalysis
{
    private static IOperation RepeatedStringCount(IObjectCreationOperation creation)
    {
        return creation.Arguments.Single(static argument => argument.Parameter!.Ordinal == 1).Value;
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
                var value = argument.Value is IObjectCreationOperation creation && CSharpOperationSemantics.IsRepeatedCharacterStringCreation(creation)
                    ? RepeatedStringCount(creation) : argument.Value;
                _argumentBounds.Add(method.Parameters[formal.Ordinal], Size(value, charged: true));
            }
            return body(cost);
        }
        finally
        {
            _activeMethods.Remove(method);
            foreach (var parameter in method.Parameters)
            {
                _argumentBounds.Remove(parameter);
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
        if (target.DeclaringSyntaxReferences.Length != 1 ||
            target.DeclaringSyntaxReferences[0].GetSyntax(_cancellation) is not MethodDeclarationSyntax declaration ||
            !_compilation.SyntaxTrees.Contains(declaration.SyntaxTree))
        { return Unknown("MissingCalleeBody"); }
        if (HasEffectfulTypeInitialization(_compilation, target.ContainingType, _cancellation))
        { return Unknown("CallTypeInitializationUnknown"); }
        var model = Frontend.Host.CompilationModelProvider.GetSemanticModel(_compilation, declaration.SyntaxTree);
        var body = declaration.Body is { } block ? model.GetOperation(block, _cancellation) :
            declaration.ExpressionBody is { } arrow ? model.GetOperation(arrow.Expression, _cancellation) : null;
        if (body is null)
        { return Unknown("MissingCalleeBody"); }
        return WithSourceActivation(target, invocation.Instance, invocation.Arguments, depth,
            inputs => inputs.Add(CallableBody(target, body, depth + 1)));
    }
}
