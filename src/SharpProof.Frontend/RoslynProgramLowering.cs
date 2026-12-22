using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

// Entry points that lower one callable body under its TotalLoweringContext.
internal static class RoslynProgramLowering
{
    private const int EnlargedBudget = 8;

    // Newest first. Each expands callees that were unknown calls before, which
    // can use up work or reach an operation that does not lower. A body that
    // bound one and is not exact is lowered again with it refused throughout,
    // which is how it lowered before that admission.
    private static readonly CalleeExtension[] s_newest =
    [
        CalleeExtension.Deconstruction, CalleeExtension.TupleLiteral, CalleeExtension.UnmodeledStructRead, CalleeExtension.FieldGetterBody, CalleeExtension.UnknownInitializer,
        CalleeExtension.LongConcatenation, CalleeExtension.ExpandedParams, CalleeExtension.AsyncDisposal,
        CalleeExtension.PatternInitializer
    ];

    private static readonly CalleeExtension[] s_retryStages =
    [
        CalleeExtension.FrameworkInitializer,
        CalleeExtension.FrameworkInitializer | CalleeExtension.Interpolation,
        CalleeExtension.FrameworkInitializer | CalleeExtension.Interpolation | CalleeExtension.Lock,
        CalleeExtension.FrameworkInitializer | CalleeExtension.Interpolation | CalleeExtension.Lock | CalleeExtension.PrimaryParameter,
        CalleeExtension.All
    ];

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

    // An auto-property accessor only reads or writes its backing field. The
    // read is an approximation: the IR does not model the field's value.
    internal static FrontendProgramLoweringResult? LowerAutoAccessor(TotalLoweringContext context, AccessorDeclarationSyntax declaration)
    {
        ArgumentNullGuard.NotNull(context, nameof(context));
        ArgumentNullGuard.NotNull(declaration, nameof(declaration));
        if (declaration.Body != null || declaration.ExpressionBody != null || !context.HasScalarSignature ||
            CSharpOperationSemantics.HasSynchronizedEntry(context.Target) ||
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
        // Roslyn retains the original semantic-model operation, including nested CFGs.
        var compilation = graph.OriginalOperation.SemanticModel!.Compilation;
        var bound = CalleeExtension.None;
        CalleeExtension? recover = null;
        var firstOnlyRefused = false;
        // Whether an earlier attempt stood in for the last one asked for.
        var stoodIn = false;
        // Every lowering tried for this body: what it refused, its budget and
        // what it bound, how it was run and what it returned.
        var tried = new List<(CalleeExtension Refused, int Budget, CalleeExtension Bound,
            (CalleeExtension Bound, bool RanOut)? Abstention, bool Stop, bool Recover,
            FrontendProgramLoweringResult Result, TotalSourceCallSession Calls)>();
        // A callee's store through the receiver of an object, and a callee's
        // target-typed creation with an initializer, are admitted only in the
        // first lowering, which admits everything. A body that is not exact
        // then goes down the ladder as it did before that admission, so it cannot
        // lose what the ladder gave it, and the admission adds one lowering to
        // its cost, not a second copy of the ladder.
        var first = LowerStaged(CalleeExtension.None);
        var expanded = first;
        if (!first.IsExact)
        {
            firstOnlyRefused = true;
            var before = LowerAsBefore(CalleeExtension.None, 0);
            expanded = before.IsExact ? before : first;
        }
        if (expanded.IsExact)
        { return expanded; }
        if ((bound & CalleeExtension.ExpandedCallee) != CalleeExtension.None)
        {
            var (unexpanded, _) = Attempt(CalleeExtension.ExpandedCallee, 1, true);
            if (!unexpanded.IsExact && unexpanded.ConstructionLimitExceeded)
            { (unexpanded, _) = Attempt(CalleeExtension.ExpandedCallee, EnlargedBudget, true); }
            if (unexpanded.IsExact)
            { return unexpanded; }
        }
        // Even with ordinary calls opaque, some calls (such as awaited
        // methods) still try their bodies. Give discarded bodies back to the
        // same bounded pool on a separate attempt, preserving every earlier
        // success and all the rules for when a call may be opaque.
        if (recover is { } extensions)
        {
            var (recovered, _) = Attempt(extensions, EnlargedBudget, true, recoverFallbacks: true);
            if (recovered.IsExact)
            { return recovered; }
        }
        // Keep every success with a precise ref/out writeback, including
        // successes that needed ordinary callees to run as unknown calls.
        if ((bound & CalleeExtension.ExpandedReferenceCallee) != CalleeExtension.None)
        {
            const CalleeExtension references = CalleeExtension.ExpandedReferenceCallee | CalleeExtension.ExpandedCallee;
            var (unknown, calls) = Attempt(references, EnlargedBudget, true);
            // Awaited callees can still expand on this retry. Keep its
            // previous result if widening arrays in them consumed the
            // remaining budget. Retry skips an equivalent attempt.
            if (!unknown.IsExact && (stoodIn || (calls.BoundExtensions & CalleeExtension.ArrayWidening) != 0))
            { unknown = Retry(references | CalleeExtension.ArrayWidening, EnlargedBudget) ?? unknown; }
            if (unknown.IsExact)
            { return unknown; }
        }
        if ((bound & CalleeExtension.ExpandedParamsCallee) != CalleeExtension.None)
        {
            var (unknown, _) = Attempt(CalleeExtension.ExpandedParamsCallee, EnlargedBudget, true);
            if (unknown.IsExact)
            { return unknown; }
            // A constructed call can need both its call-site types and
            // an implicit params array whose elements cannot be stored.
            if (Retry(CalleeExtension.ExpandedParamsCallee | CalleeExtension.ExpandedCallee, EnlargedBudget) is { } combined)
            { return combined; }
        }
        if ((bound & CalleeExtension.ExpandedRefLikeCallee) != CalleeExtension.None)
        {
            var (unknown, _) = Attempt(CalleeExtension.ExpandedRefLikeCallee | CalleeExtension.ExpandedReferenceCallee |
                CalleeExtension.ExpandedCallee, EnlargedBudget, true);
            if (unknown.IsExact)
            { return unknown; }
        }
        if ((bound & CalleeExtension.ExpandedReadOnlyCallee) != CalleeExtension.None)
        {
            var (unknown, _) = Attempt(CalleeExtension.ExpandedReadOnlyCallee | CalleeExtension.ExpandedRefLikeCallee |
                CalleeExtension.ExpandedReferenceCallee | CalleeExtension.ExpandedCallee, EnlargedBudget, true);
            if (unknown.IsExact)
            { return unknown; }
        }
        if ((bound & CalleeExtension.LocalFunctionReceiver) != CalleeExtension.None)
        {
            var (capturing, _) = Attempt(CalleeExtension.LocalFunctionReceiver, EnlargedBudget, true);
            if (capturing.IsExact)
            { return capturing; }
        }
        if ((bound & CalleeExtension.ExpandedValueTaskCallee) != CalleeExtension.None)
        {
            var (unknown, _) = Attempt(CalleeExtension.ExpandedValueTaskCallee | CalleeExtension.ExpandedCallee, EnlargedBudget, true);
            if (unknown.IsExact)
            { return unknown; }
        }
        if ((bound & CalleeExtension.ExpandedLocalFunction) != CalleeExtension.None)
        {
            var (unknown, _) = Attempt(CalleeExtension.ExpandedLocalFunction | CalleeExtension.ExpandedCallee, EnlargedBudget, true);
            if (unknown.IsExact)
            { return unknown; }
        }
        // The last resort: a body awaiting a source async callee that does not expand is lowered with those awaits unknown
        // calls.
        if ((bound & CalleeExtension.ExpandedAwaitedCallee) != CalleeExtension.None)
        {
            var (unknown, _) = Attempt(CalleeExtension.ExpandedAwaitedCallee, EnlargedBudget, true);
            if (unknown.IsExact)
            { return unknown; }
        }
        return expanded;

        FrontendProgramLoweringResult LowerAsBefore(CalleeExtension refused, int admission)
        {
            if (admission == s_newest.Length)
            { return LowerStaged(refused); }
            var newest = LowerAsBefore(refused, admission + 1);
            if (newest.IsExact || (bound & s_newest[admission]) == CalleeExtension.None)
            { return newest; }
            var previous = LowerAsBefore(refused | s_newest[admission], admission + 1);
            return previous.IsExact ? previous : newest;
        }

        FrontendProgramLoweringResult LowerStaged(CalleeExtension always)
        {
            var (lowered, calls) = Attempt(always, 1, stopAtFirstAbstention);
            // A callee that reads a value the IR does not model (a handler's
            // variable, a primary constructor's parameter), locks through the
            // reference assemblies, formats an interpolation hole of a struct, a
            // type parameter or a nullable, or lies in a type whose initializer
            // holds only framework values that store their arguments is expanded
            // where it used to be an unknown call,
            // and that expansion can leave a later call without the work it needs.
            // Lowering again with the newest of those refused in callees, and then
            // with each older one, gives back what the body lowered to before the
            // newest were admitted, so no body loses exactness.
            // A stand-in does not say whether this lowering would have run
            // out of work, so the retries are tried.
            if (lowered.IsExact || !(stoodIn || lowered.ConstructionLimitExceeded || calls.ConstructionLimitExceeded))
            { return lowered; }
            // The last stage refuses everything, so that a body that lowered
            // exactly before any of them were admitted still does.
            foreach (var refused in s_retryStages)
            {
                if (Retry(refused | always, 1) is { } retried)
                { return retried; }
            }
            // A body that still ran out of work is lowered once more with a budget
            // that many times as large, and the larger lowering is kept only if it
            // is exact, so no body that lowered exactly before can lose that. The
            // earlier measurements of a larger budget for every body lost exact
            // bodies, because a callee that falls back keeps the work it spent.
            return Retry(always, EnlargedBudget) ?? lowered;
        }

        // A retry counts only when it is exact, so it stops at its first
        // abstention. Refusing a feature changes nothing in a lowering that
        // never bound it, so a retry that only adds such features to an earlier
        // one would repeat it, and is not run. Nor is one that would reach an
        // earlier attempt's first abstention: lowering is deterministic, so a
        // retry that refuses all that attempt did, with at least its budget,
        // does what it did until it consults a feature it newly refuses, or
        // the attempt runs out of work.
        FrontendProgramLoweringResult? Retry(CalleeExtension refused, int budgetScale)
        {
            refused = Refusing(refused);
            if (tried.Exists(attempt => attempt.Budget == budgetScale && (attempt.Refused & ~refused) == CalleeExtension.None &&
                    (refused & ~attempt.Refused & attempt.Bound) == CalleeExtension.None) ||
                tried.Exists(attempt => ReachesAbstention(attempt.Refused, attempt.Budget, attempt.Abstention, refused, budgetScale)))
            { return null; }
            var (retried, _) = Attempt(refused, budgetScale, true);
            return retried.IsExact ? retried : null;
        }

        // Lowering is deterministic, so a lowering that refuses all an earlier
        // one did does what it did until it consults a feature it newly
        // refuses, or runs out of work. It runs out where the earlier one did
        // only with the same budget.
        static bool ReachesAbstention(CalleeExtension earlierRefused, int earlierBudget,
            (CalleeExtension Bound, bool RanOut)? abstention, CalleeExtension refused, int budgetScale)
        {
            return abstention is { } first && (first.RanOut ? earlierBudget == budgetScale : earlierBudget <= budgetScale) &&
                (earlierRefused & ~refused) == CalleeExtension.None &&
                (refused & ~earlierRefused & first.Bound) == CalleeExtension.None;
        }

        CalleeExtension Refusing(CalleeExtension refused)
        {
            return firstOnlyRefused ? refused | CalleeExtension.FirstLoweringOnly : refused;
        }

        (FrontendProgramLoweringResult Result, TotalSourceCallSession Calls) Attempt(CalleeExtension refused, int budgetScale,
            bool stop, bool recoverFallbacks = false)
        {
            // Lowering is deterministic, and a session records every feature it
            // consults and admits. An earlier attempt with the same budget and
            // stop that refused nothing this one does not, and never consulted
            // what this one refuses beyond it, ran exactly what this would run:
            // its result is this one's, and running it again would only repeat
            // the work. The lowering of a body that is not exact does this once
            // for the as-before lowering of its first attempt, and again for each
            // combination of the newest features that its callees never consulted.
            var effective = Refusing(refused);
            stoodIn = false;
            foreach (var earlier in tried)
            {
                if (earlier.Budget == budgetScale && earlier.Stop == stop && earlier.Recover == recoverFallbacks &&
                    (earlier.Refused & ~effective) == CalleeExtension.None &&
                    (effective & ~earlier.Refused & earlier.Bound) == CalleeExtension.None)
                { return (earlier.Result, earlier.Calls); }
                // Nor is one that would reach an earlier attempt's first
                // abstention, so cannot be exact: that attempt stands in for
                // it. What else it would have bound or approximated is lost,
                // which can name a body's blockers differently. Attempts that
                // report that abstention or a body to recover are run.
                if (!recoverFallbacks && !earlier.Recover && refused is not (CalleeExtension.None or CalleeExtension.ExpandedCallee) &&
                    ReachesAbstention(earlier.Refused, earlier.Budget, earlier.Abstention, effective, budgetScale))
                {
                    stoodIn = true;
                    return (earlier.Result, earlier.Calls);
                }
            }
            var calls = TotalSourceCallSession.CreatePrepared(compilation, prepareCallee, resolveIl,
                cancellationToken, resolveScalarModel, prepareMetadata, opaqueCalls: opaqueCalls,
                opaqueEffects: opaqueEffects, approximateElementReads: approximateElementReads, pinElementReads: pinElementReads,
                captureResourceLoopEntries: context.CaptureResourceLoopEntries, prepareMetadataCallee: prepareMetadataCallee,
                refuseCalleeExtensions: Refusing(refused), budgetScale: budgetScale,
                unknownInitializerCalls: context.AdmitsUnknownInitializerCalls, recoverFallbacks: recoverFallbacks);
            var lowerer = new RoslynTotalProgramLowerer(context, cancellationToken, calls) { StopAtFirstAbstention = stop };
            var result = lowerer.Lower(graph);
            if (refused == CalleeExtension.None && lowerer.FirstAbstention is { RanOut: false })
            { context.FirstAbstentionObserver?.Invoke(result.Abstentions[0]); }
            if (budgetScale == EnlargedBudget && refused is CalleeExtension.None or CalleeExtension.ExpandedCallee &&
                result.ConstructionLimitExceeded && calls.ConstructionLimitExceeded && calls.KeptFallbackWork)
            { recover = refused; }
            bound |= calls.BoundExtensions;
            tried.Add((effective, budgetScale, calls.BoundExtensions, lowerer.FirstAbstention, stop, recoverFallbacks, result, calls));
            return (result, calls);
        }
    }
}
