using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

// `sb.Append($"...")` and `sb.AppendLine($"...")` (with or without an
// IFormatProvider) bind to System.Text.StringBuilder's interpolated string
// handler overloads. Roslyn's control-flow graph lowers the handler into a
// captured `AppendInterpolatedStringHandler` construction, a sequence of
// `AppendLiteral` and `AppendFormatted` calls in exact source order (already
// lowered as opaque calls), and finally `sb.Append(ref handler)` or
// `sb.AppendLine(ref handler)` passing that ephemeral capture by `ref`.
internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? LowerStringBuilderHandlerCreation(IObjectCreationOperation creation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            creation.Constructor is not { } constructor || creation.Initializer != null ||
            !CSharpOperationSemantics.IsBoundFrameworkType(creation.Type,
                "System.Text.StringBuilder+AppendInterpolatedStringHandler", _context.Compilation) ||
            constructor.Parameters.Any(static parameter => parameter.RefKind != RefKind.None))
        { return null; }

        var values = ImmutableArray.CreateBuilder<IrTerm>(creation.Arguments.Length);
        foreach (var argument in creation.Arguments)
        {
            var lowered = LowerBodyValue(CSharpOperationSemantics.OpaqueArgument(argument.Value), block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(creation, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
            values.Add(lowered.Value);
        }

        // The 4-parameter overload takes an IFormatProvider? and calls
        // provider.GetFormat(typeof(ICustomFormatter)), which runs user code.
        if (constructor.Parameters.Length > 3)
        {
            block = EmitOpaqueCall(creation, constructor, values.MoveToImmutable(), block, null,
                IrOpaqueCallEffects.All).Continuation;
        }
        return Capture(creation, new(Unknown(creation, block, _context.Type(creation.Type)), block,
            FrontendSubsetClassification.Exact));
    }

    private TotalBodyValue? LowerStringBuilderInterpolation(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var method = invocation.TargetMethod;
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            invocation.Instance == null || method.IsStatic ||
            method.Name is not ("Append" or "AppendLine") ||
            !CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Text.StringBuilder", _context.Compilation) ||
            !SymbolEqualityComparer.Default.Equals(method.ReturnType, method.ContainingType) ||
            method.Parameters.Length is not (1 or 2) ||
            invocation.Arguments.Length != method.Parameters.Length)
        { return null; }

        var handlerOrdinal = method.Parameters.Length - 1;
        var handlerParam = method.Parameters[handlerOrdinal];
        if (handlerParam.RefKind != RefKind.Ref ||
            !CSharpOperationSemantics.IsBoundFrameworkType(handlerParam.Type,
                "System.Text.StringBuilder+AppendInterpolatedStringHandler", _context.Compilation) ||
            method.Parameters.Length == 2 && (method.Parameters[0].RefKind != RefKind.None ||
                !CSharpOperationSemantics.IsBoundFrameworkType(method.Parameters[0].Type,
                    "System.IFormatProvider", _context.Compilation)))
        { return null; }

        var handlerArg = invocation.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == handlerOrdinal);
        if (handlerArg?.Value is not IFlowCaptureReferenceOperation)
        { return null; }
        var providerArg = method.Parameters.Length == 2
            ? invocation.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == 0)
            : null;

        var receiver = LowerBodyValue(invocation.Instance, block, depth + 1);
        receiver = Pin(invocation.Instance, receiver);
        block = receiver.Continuation;

        var args = ImmutableArray.CreateBuilder<IrTerm>(invocation.Arguments.Length + 1);
        args.Add(receiver.Value);
        if (providerArg != null)
        {
            var provider = LowerBodyValue(CSharpOperationSemantics.OpaqueArgument(providerArg.Value), block, depth + 1);
            block = provider.Continuation;
            args.Add(provider.Value);
        }
        var handler = LowerBodyValue(handlerArg.Value, block, depth + 1);
        block = handler.Continuation;
        args.Add(handler.Value);

        block = CheckReceiver(invocation, receiver.Value, block);
        block = EmitOpaqueCall(invocation, method, args.MoveToImmutable(), block, null,
            IrOpaqueCallEffects.All).Continuation;
        return Capture(invocation, new(receiver.Value, block, FrontendSubsetClassification.Exact));
    }
}
