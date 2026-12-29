using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

internal static class RoslynProgramLowering
{
    private const int BudgetScale = 8;

    public static FrontendProgramLoweringResult LowerCandidate(ControlFlowGraph graph, TotalLoweringContext context)
    {
        context = RepositoryParameterGuard.NotNull(context, nameof(context));
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        return LowerCandidate(graph, context, default);
    }

    public static FrontendProgramLoweringResult LowerCandidate(ControlFlowGraph graph, TotalLoweringContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullGuard.NotNull(context, nameof(context));
        return new RoslynTotalProgramLowerer(context, cancellationToken).Lower(ArgumentNullGuard.NotNull(graph, nameof(graph)));
    }

    internal static FrontendProgramLoweringResult? LowerAutoAccessor(TotalLoweringContext context, AccessorDeclarationSyntax declaration)
    {
        ArgumentNullGuard.NotNull(context, nameof(context));
        ArgumentNullGuard.NotNull(declaration, nameof(declaration));
        if (declaration.Body != null || declaration.ExpressionBody != null || !context.HasScalarSignature ||
            CSharpOperationSemantics.HasSynchronizedEntry(context.Target) && !context.Target.IsStatic && context.Target.ContainingType.IsValueType ||
            context.Target.AssociatedSymbol is not IPropertySymbol property ||
            !property.ContainingType.GetMembers().OfType<IFieldSymbol>().Any(field =>
                SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, property)))
        { return null; }
        var getter = context.Target.MethodKind == MethodKind.PropertyGet;
        if (getter != (context.Result != null))
        { return null; }
        var factory = context.Factory;
        var builder = new IrProgramBuilder(factory);
        var block = builder.CreateBlock("entry");
        builder.SetEntry(block);
        var site = context.SyntaxSite(getter ? OperationKind.FieldReference : OperationKind.SimpleAssignment, declaration);
        var structural = factory.CreateOperation("candidate:auto-accessor");
        foreach (var binding in context.Inputs)
        {
            builder.Assign(block, structural, binding.Current, factory.Variable(binding.Entry));
            builder.Assign(block, structural, binding.PreState, factory.Variable(binding.Entry));
        }
        if (CSharpOperationSemantics.HasSynchronizedEntry(context.Target))
        {
            IrTerm receiver = !context.Target.IsStatic && context.Receiver is { } instance
                ? factory.Variable(instance.Current)
                : factory.Null(factory.ObjectType);
            builder.Lock(block, site, receiver);
        }
        if (getter)
        {
            var result = context.Result!.Value;
            var value = context.Temporary(factory.GetVariableInfo(result).Type);
            builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
            builder.Assign(block, site, result, factory.Variable(value));
            builder.Return(block, site, factory.Variable(result));
        }
        else
        {
            builder.Write(block, site, property.IsStatic ? IrWriteRegion.Static : IrWriteRegion.Field);
            builder.Return(block, site);
        }
        return new(builder.Build(), FrontendSubsetClassification.Exact, context.Variables, context.Captures, [], context.Origin);
    }

    internal static FrontendProgramLoweringResult LowerShadowSourceBody(ControlFlowGraph graph, TotalLoweringContext context,
        Func<IMethodSymbol, bool> preserveSourceCall, CancellationToken cancellationToken,
        Func<IMethodSymbol, TotalScalarCallModel?>? resolveScalarModel = null)
    {
        ArgumentNullGuard.NotNull(graph, nameof(graph));
        ArgumentNullGuard.NotNull(context, nameof(context));
        ArgumentNullGuard.NotNull(preserveSourceCall, nameof(preserveSourceCall));
        var calls = resolveScalarModel != null && graph.OriginalOperation.SemanticModel?.Compilation is { } compilation
            ? new TotalSourceCallSession(compilation, null, null, cancellationToken, resolveScalarModel) : null;
        return new RoslynTotalProgramLowerer(context, cancellationToken, calls,
            preserveSourceCall: preserveSourceCall).Lower(graph);
    }

    internal static FrontendProgramLoweringResult LowerCandidate(ControlFlowGraph graph, TotalLoweringContext context,
        Func<TotalLoweringContext, bool> prepareCallee, CancellationToken cancellationToken)
    {
        context = RepositoryParameterGuard.NotNull(context, nameof(context));
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        prepareCallee = RepositoryParameterGuard.NotNull(prepareCallee, nameof(prepareCallee));
        return LowerCandidate(graph, context, prepareCallee, null, cancellationToken);
    }

    internal static FrontendProgramLoweringResult LowerCandidate(ControlFlowGraph graph, TotalLoweringContext context,
        Func<TotalLoweringContext, bool> prepareCallee, ResolveTotalIlBody? resolveIl, CancellationToken cancellationToken,
        Func<IMethodSymbol, TotalScalarCallModel?>? resolveScalarModel = null,
        Func<TotalLoweringContext, TotalIlBody, bool>? prepareMetadata = null, bool opaqueCalls = false,
        Func<IMethodSymbol, IrOpaqueCallEffects?>? opaqueEffects = null, bool approximateElementReads = false,
        bool pinElementReads = false, bool stopAtFirstAbstention = false,
        Func<TotalLoweringContext, bool>? prepareMetadataCallee = null)
    {
        ArgumentNullGuard.NotNull(graph, nameof(graph));
        ArgumentNullGuard.NotNull(context, nameof(context));
        ArgumentNullGuard.NotNull(prepareCallee, nameof(prepareCallee));
        var compilation = graph.OriginalOperation.SemanticModel!.Compilation;
        var calls = CreateCalls(refusesExpansion: false, onlyPlainCalls: false);
        var lowerer = new RoslynTotalProgramLowerer(context, cancellationToken, calls)
        { StopAtFirstAbstention = stopAtFirstAbstention };
        var result = lowerer.Lower(graph);
        if (lowerer.FirstAbstentionWithinBudget)
        { context.FirstAbstentionObserver?.Invoke(result.Abstentions[0]); }
        if (result.IsExact || lowerer.AbstainedBeforeExpansion || !result.ConstructionLimitExceeded && !calls.BoundExpansion)
        { return result; }
        var unexpanded = LowerUnexpanded(onlyPlainCalls: false, RoslynTotalProgramLowerer.SecondPassCopyRoom, compactIr: result.ConstructionLimitExceeded);
        if (unexpanded.IsExact)
        { return unexpanded; }
        if (!result.ConstructionLimitExceeded)
        { return result; }
        var plain = LowerUnexpanded(onlyPlainCalls: true, copyRoom: 0, compactIr: true);
        return plain.IsExact ? plain : result;

        FrontendProgramLoweringResult LowerUnexpanded(bool onlyPlainCalls, int copyRoom, bool compactIr)
        {
            return new RoslynTotalProgramLowerer(context, cancellationToken, CreateCalls(refusesExpansion: true, onlyPlainCalls))
            { StopAtFirstAbstention = true, CopyRoom = copyRoom, CompactIr = compactIr }.Lower(graph);
        }

        TotalSourceCallSession CreateCalls(bool refusesExpansion, bool onlyPlainCalls)
        {
            return TotalSourceCallSession.CreatePrepared(compilation, prepareCallee, resolveIl,
                cancellationToken, resolveScalarModel, prepareMetadata, opaqueCalls: opaqueCalls,
                opaqueEffects: opaqueEffects, approximateElementReads: approximateElementReads, pinElementReads: pinElementReads,
                captureResourceLoopEntries: context.CaptureResourceLoopEntries, prepareMetadataCallee: prepareMetadataCallee,
                refusesExpansion: refusesExpansion, budgetScale: BudgetScale,
                unknownInitializerCalls: context.AdmitsUnknownInitializerCalls, refusesOnlyPlainCalls: onlyPlainCalls);
        }
    }
}
