using System.Collections.Concurrent;
using SharpProof.Frontend.Host;

namespace SharpProof.Compiler.Semantics;

// The one Total IR body lowering behind the compiler's claims and the
// analyzer's advisories. Source callees are inlined with their Requires, and
// opaque calls carry the effects their API specification declares.
internal static class TotalBodyLowering
{
    internal const int MaximumWork = 4096;

    internal static AccessorDeclarationSyntax? AutoAccessor(SyntaxNode declaration)
    { declaration = RepositoryParameterGuard.NotNull(declaration, nameof(declaration)); return declaration is AccessorDeclarationSyntax { Body: null, ExpressionBody: null } accessor ? accessor : null; }

    internal static FrontendProgramLoweringResult Lower(Compilation compilation, ControlFlowGraph graph,
        TotalLoweringContext context, CancellationToken cancellationToken, ResolveTotalIlBody? resolveIl = null,
        Func<IMethodSymbol, TotalScalarCallModel?>? resolveScalarModel = null,
        Func<INamedTypeSymbol, bool>? initializationFree = null,
        Func<TotalLoweringContext, TotalIlBody, bool>? prepareMetadata = null, bool opaqueCalls = false, bool stopAtFirstAbstention = false,
        Func<TotalLoweringContext, bool>? prepareMetadataCallee = null)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        context = RepositoryParameterGuard.NotNull(context, nameof(context));
        if (!opaqueCalls)
        {
            return LowerOnce(compilation, graph, context, resolveIl, resolveScalarModel,
                initializationFree, prepareMetadata, opaqueCalls: false, approximateElementReads: false,
                pinElementReads: false, stopAtFirstAbstention, prepareMetadataCallee, cancellationToken);
        }
        // Every read is captured where it executes in a single pass so mutating
        // bodies never re-lower; fall back to unpinned only if pinning pushed a
        // non-mutating body past the construction limit.
        var lowering = LowerOnce(compilation, graph, context, resolveIl, resolveScalarModel,
            initializationFree, prepareMetadata, opaqueCalls: true, approximateElementReads: false,
            pinElementReads: true, stopAtFirstAbstention, prepareMetadataCallee, cancellationToken);
        if (lowering.IsExact || !lowering.ConstructionLimitExceeded)
        { return lowering; }
        var unpinned = LowerOnce(compilation, graph, context, resolveIl, resolveScalarModel,
            initializationFree, prepareMetadata, opaqueCalls: true, approximateElementReads: false,
            pinElementReads: false, stopAtFirstAbstention, prepareMetadataCallee, cancellationToken);
        return unpinned.IsExact && (!MutatesElements(unpinned.Program) ||
            !ReadsElements(context.Factory, BodyTerms(unpinned.Program)))
            ? unpinned : lowering;
    }

    private sealed class LoweringServices
    {
        private LoweringServices(Compilation compilation)
        {
            compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
            ApiSpecs = new ApiSpecResolver(ApiSpecTable.Default).Resolve(compilation);
            Contracts = new ExternalEffectResolver(compilation, ApiSpecs);
            InvocationEmission = new InvocationEmissionPolicy(compilation);
            Selections = ContractSelectionInventory.ForCompilation(compilation);
        }

        internal ResolvedApiSpecTable ApiSpecs { get; }
        internal ExternalEffectResolver Contracts { get; }
        internal InvocationEmissionPolicy InvocationEmission { get; }
        internal ContractSelectionInventory Selections { get; }

        internal static LoweringServices Create(Compilation compilation)
        {
            compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
            return new(compilation);
        }
    }

    private static readonly ConditionalWeakTable<Compilation, LoweringServices> s_loweringServices = new();

    // Whether each source callee without clauses has a body of at most MaximumWork operations.
    private static readonly ConditionalWeakTable<Compilation, ConcurrentDictionary<SyntaxNode, bool>> s_boundedDeclarations = new();

    private static bool IsBoundedDeclaration(Compilation compilation, SyntaxNode syntax, CancellationToken cancellationToken)
    {
        return CompilationModelProvider.GetSemanticModel(compilation, syntax.SyntaxTree).GetOperation(syntax, cancellationToken) is { } operation &&
            operation.DescendantsAndSelf().Take(MaximumWork + 1).Count() <= MaximumWork;
    }

    private static FrontendProgramLoweringResult LowerOnce(Compilation compilation, ControlFlowGraph graph,
        TotalLoweringContext context, ResolveTotalIlBody? resolveIl,
        Func<IMethodSymbol, TotalScalarCallModel?>? resolveScalarModel, Func<INamedTypeSymbol, bool>? initializationFree,
        Func<TotalLoweringContext, TotalIlBody, bool>? prepareMetadata, bool opaqueCalls, bool approximateElementReads,
        bool pinElementReads, bool stopAtFirstAbstention, Func<TotalLoweringContext, bool>? prepareMetadataCallee,
        CancellationToken cancellationToken)
    {
        var services = s_loweringServices.GetValue(compilation, static value => LoweringServices.Create(value));
        var apiSpecs = services.ApiSpecs;
        var contracts = services.Contracts;
        var invocationEmission = services.InvocationEmission;
        // Every frame shares this lowering's factory, and total binding keeps
        // no per-call state, so one binder serves all inlined callees.
        TotalContractBinder? binder = null;
        return RoslynProgramLowering.LowerCandidate(graph, context, frame =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (initializationFree != null && !initializationFree(frame.Target.ContainingType))
            { return false; }
            // A class's primary constructor, or a compiler-implemented property
            // accessor, has no body, so no Requires, and runs only as an
            // unknown call here. One with contract attributes is not called.
            if (frame.Target is { MethodKind: MethodKind.Constructor, DeclaringSyntaxReferences.Length: 1 } &&
                frame.Target.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is TypeDeclarationSyntax { ParameterList: not null })
            {
                if (services.Selections.Select(frame.Target) != ContractSelectionFeatures.None)
                { return false; }
                frame.SourceCallPreconditions = [];
                return true;
            }
            if (frame.Target is { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet, DeclaringSyntaxReferences.Length: 1 } &&
                frame.Target.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is AccessorDeclarationSyntax { Body: null, ExpressionBody: null } or ParameterSyntax)
            {
                if (!frame.Target.GetAttributes().IsEmpty || frame.Target.Parameters.Any(static parameter => !parameter.GetAttributes().IsEmpty) ||
                    frame.Target.MethodKind == MethodKind.PropertySet && frame.Target.AssociatedSymbol is { } property && !property.GetAttributes().IsEmpty)
                { return false; }
                frame.SourceCallPreconditions = [];
                return true;
            }
            var contracts = (binder ??= new TotalContractBinder(compilation, context.Factory)).BindTotalCalleeRequires(frame,
                cancellationToken: cancellationToken);
            if (!contracts.IsSuccess || frame.Target.DeclaringSyntaxReferences.Length != 1)
            { return false; }
            frame.SourceCallPreconditions = [.. contracts.Clauses.Where(clause => clause.Kind == BoundContractKind.Requires)
                .Select(clause => new TotalSourcePrecondition(clause.Value, clause.SafeCondition, clause.SourceOperation))];
            // A native import has no body to scan for specification calls.
            if (frame.Target.IsExtern)
            { return true; }
            var syntax = SourceBodyGraphs.Declaration(frame.Target, frame.Target.DeclaringSyntaxReferences[0], cancellationToken);
            if (!frame.HasSpecificationCalls)
            {
                // Without a clause there is no call to look for, only the
                // body's size, which every call of the callee asks again.
                if (!s_boundedDeclarations.GetValue(compilation, static _ => new()).GetOrAdd(syntax, declaration => IsBoundedDeclaration(compilation, declaration, cancellationToken)))
                { return false; }
                frame.DiscardSpecificationAssumptions();
                return true;
            }
            var operation = CompilationModelProvider.GetSemanticModel(compilation, syntax.SyntaxTree)
                .GetOperation(syntax, cancellationToken);
            if (operation == null)
            { return false; }
            var pending = new Stack<IOperation>();
            pending.Push(operation);
            var remaining = MaximumWork;
            while (pending.Count != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (--remaining < 0)
                { return false; }
                var current = pending.Pop();
                if (current is IInvocationOperation invocation && frame.IsSpecificationOperation(current))
                {
                    if (!invocationEmission.IsElided(current))
                    { frame.RestoreSpecificationCall(invocation); }
                    // Emitted calls and their arguments use ordinary body
                    // lowering. Elided arguments do not execute. Neither case
                    // imports callee proof assumptions into the caller.
                    continue;
                }
                foreach (var child in current.ChildOperations)
                { pending.Push(child); }
            }
            frame.DiscardSpecificationAssumptions();
            return true;
        }, resolveIl == null ? null : (method, token) => method is null ? throw new System.ArgumentNullException(nameof(method)) : (TrustedContractEffects(contracts, method) == null ? resolveIl(method, token) : null),
            cancellationToken,
            method => ResolveScalarModel(method, context.Factory, apiSpecs) ?? resolveScalarModel?.Invoke(method),
            prepareMetadata, opaqueCalls, method => OpaqueEffects(contracts, apiSpecs, method), approximateElementReads, pinElementReads, stopAtFirstAbstention,
            prepareMetadataCallee);
    }

    internal static TotalScalarCallModel? ResolveScalarModel(IMethodSymbol method, IrFactory factory, ResolvedApiSpecTable apiSpecs)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        if (CSharpOperationSemantics.IsStringEqualsCall(method))
        {
            return new TotalScalarCallModel(2, arguments => arguments.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(arguments)) : (new TotalScalarRule(
                factory.Binary(IrBinaryOperator.StringEquals, arguments[0], arguments[1]), [], FrontendSubsetClassification.Exact)));
        }
        if (!apiSpecs.TryGet(method, out var spec))
        { return null; }
        return spec.Template.Target.DocumentationCommentId switch
        {
            "M:System.Math.Abs(System.Int32)" =>
                new TotalScalarCallModel(1, arguments => arguments.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(arguments)) : (CSharpOperationSemantics.Int32MathAbs(factory, arguments[0])), exceptionResourceEffects: true),
            "M:System.Array.Empty``1" when CSharpOperationSemantics.IsReferenceDomain(method.ReturnType) =>
                new TotalScalarCallModel(0, _ => CSharpOperationSemantics.ArrayEmpty(factory,
                    new RoslynTypeMapper(factory).GetTypeId(method.ReturnType)), effects: IrOpaqueCallEffects.Allocates),
            "M:System.String.Concat(System.String,System.String)" =>
                new TotalScalarCallModel(2, arguments => arguments.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(arguments)) : (CSharpOperationSemantics.StringConcat(factory,
                    arguments[0], arguments[1])), stringConcatenation: true),
            _ => null
        };
    }

    // What a call may do: a trusted complete effect contract bounds it, then
    // an API specification; a call with neither may do anything.
    private static IrOpaqueCallEffects? OpaqueEffects(ExternalEffectResolver contracts, ResolvedApiSpecTable specs,
        IMethodSymbol method)
    {
        if (TrustedContractEffects(contracts, method) is { } trusted)
        { return trusted; }
        if (!specs.TryGet(method, out var spec))
        { return null; }
        return ApiSpecEffects(spec.Template.Facets);
    }

    internal static IrOpaqueCallEffects ApiSpecEffects(ApiSpecFacets facets)
    {
        facets = RepositoryParameterGuard.NotNull(facets, nameof(facets));
        var declared = facets.Effects.Effects;
        if ((declared & SpecEffect.Unknown) != 0)
        { return IrOpaqueCallEffects.All; }
        var effects = IrOpaqueCallEffects.None;
        if (facets.Throws.Behavior != SpecThrowBehavior.DoesNotThrow)
        { effects |= IrOpaqueCallEffects.Throws; }
        if (facets.Allocation.Behavior != SpecAllocationBehavior.None)
        { effects |= IrOpaqueCallEffects.Allocates; }
        if ((declared & (SpecEffect.WritesReceiverState | SpecEffect.WritesArgumentState | SpecEffect.WritesAmbientState | SpecEffect.InputOutput)) != 0)
        { effects |= IrOpaqueCallEffects.Writes; }
        if ((declared & SpecEffect.Synchronization) != 0)
        { effects |= IrOpaqueCallEffects.Synchronizes; }
        if ((declared & (SpecEffect.ReadsReceiverState | SpecEffect.ReadsArgumentState | SpecEffect.ReadsAmbientState | SpecEffect.InputOutput)) != 0)
        { effects |= IrOpaqueCallEffects.Reads; }
        if ((declared & SpecEffect.ReadsAmbientState) != 0)
        { effects |= IrOpaqueCallEffects.ReadsAmbient; }
        if ((declared & SpecEffect.InputOutput) != 0)
        { effects |= IrOpaqueCallEffects.InputOutput; }
        if ((declared & SpecEffect.NativeCode) != 0)
        { effects |= IrOpaqueCallEffects.NativeCode; }
        if ((declared & SpecEffect.Reflection) != 0)
        { effects |= IrOpaqueCallEffects.Reflection; }
        if ((declared & SpecEffect.Nondeterminism) != 0)
        { effects |= IrOpaqueCallEffects.Nondeterminism; }
        return effects;
    }

    // A trusted complete contract is a metadata callee's boundary: its
    // implementation is not inlined.
    private static IrOpaqueCallEffects? TrustedContractEffects(ExternalEffectResolver contracts, IMethodSymbol method)
    {
        var contract = contracts.ResolveContract(method);
        return contract.Kind == EffectContractResolutionKind.Valid ||
            contract is { Kind: EffectContractResolutionKind.Incomplete, Summary.AnalysisIncompleteReason: EffectAnalysisIncompleteReason.CallPreconditionNotProven } &&
            !HasParameterContracts(method)
            ? ContractEffects(EffectSummaryProjector.Project(contract.Summary)) : null;
    }

    // A metadata contract that is not declared precondition-free holds when
    // the callee's preconditions do; one without parameter contracts has none.
    private static bool HasParameterContracts(IMethodSymbol method)
    {
        return method.Parameters.SelectMany(parameter => parameter.GetAttributes()).Any(attribute =>
            attribute.AttributeClass?.ContainingNamespace is { Name: "Attributes", ContainingNamespace: { Name: "SharpProof", ContainingNamespace.IsGlobalNamespace: true } });
    }

    private static IrOpaqueCallEffects ContractEffects(EffectProjection declared)
    {
        const EffectContractKind Writes = EffectContractKind.WritesReceiverState | EffectContractKind.WritesArgumentState |
            EffectContractKind.WritesCapturedState | EffectContractKind.WritesStaticState | EffectContractKind.WritesAmbientState;
        const EffectContractKind Reads = EffectContractKind.ReadsReceiverState | EffectContractKind.ReadsArgumentState |
            EffectContractKind.ReadsCapturedState | EffectContractKind.ReadsStaticState | EffectContractKind.ReadsAmbientState;
        var effects = IrOpaqueCallEffects.None;
        foreach (var (kind, call) in ImmutableArray.Create(
            (EffectContractKind.Throws, IrOpaqueCallEffects.Throws), (EffectContractKind.Allocates, IrOpaqueCallEffects.Allocates),
            (Writes, IrOpaqueCallEffects.Writes), (Reads, IrOpaqueCallEffects.Reads),
            (EffectContractKind.ReadsAmbientState | EffectContractKind.ReadsStaticState | EffectContractKind.ReadsCapturedState,
                IrOpaqueCallEffects.ReadsAmbient),
            (EffectContractKind.Synchronizes, IrOpaqueCallEffects.Synchronizes),
            (EffectContractKind.UsesNondeterminism, IrOpaqueCallEffects.Nondeterminism),
            (EffectContractKind.UsesNativeCode, IrOpaqueCallEffects.NativeCode),
            (EffectContractKind.UsesReflection, IrOpaqueCallEffects.Reflection)))
        {
            if ((declared.Effects & kind) != 0)
            { effects |= call; }
        }
        return IrOpaqueCallSite.WithCapabilities(effects, (int)declared.Capabilities);
    }

    // An element read is a pure term evaluated where it is used, which is
    // only right while nothing writes elements in between: neither an element
    // store nor an opaque call, which may write any array. Entry preconditions
    // see the initial arrays.
    internal static bool MutatesElements(IrProgram program)
    {
        program = RepositoryParameterGuard.NotNull(program, nameof(program));
        return program.Blocks.SelectMany(block => block.Instructions).Any(instruction =>
            instruction is IrCallInstruction { Receiver: null, Target: null } or
                IrWriteInstruction { Region: IrWriteRegion.Element or IrWriteRegion.Field or IrWriteRegion.Parameter });
    }

    internal static IEnumerable<IrTerm> BodyTerms(IrProgram program)
    { program = RepositoryParameterGuard.NotNull(program, nameof(program)); return program.Blocks.SelectMany(block => block.Instructions).SelectMany(IrInstructionFacts.ReadTerms); }

    internal static bool ReadsElements(IrFactory factory, IEnumerable<IrTerm> terms)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        terms = RepositoryParameterGuard.NotNull(terms, nameof(terms));
        var pending = ImmutableStack<IrTerm>.Empty;
        foreach (var term in terms)
        { pending = pending.Push(term); }
        while (!pending.IsEmpty)
        {
            var current = pending.Peek();
            pending = pending.Pop();
            switch (current)
            {
                // IrFactory.SequenceAccess admits sequence types, never strings.
                case IrSequenceAccessTerm access:
                    _ = factory.GetTypeInfo(access.Sequence.Type);
                    return true;
                case IrOpaqueTerm:
                    return true;
                case IrUnaryTerm unary:
                    pending = pending.Push(unary.Operand);
                    break;
                case IrBinaryTerm binary:
                    pending = pending.Push(binary.Left);
                    pending = pending.Push(binary.Right);
                    break;
                case IrConditionalTerm conditional:
                    pending = pending.Push(conditional.Condition);
                    pending = pending.Push(conditional.WhenTrue);
                    pending = pending.Push(conditional.WhenFalse);
                    break;
                case IrCastTerm cast:
                    pending = pending.Push(cast.Operand);
                    break;
                case IrLengthTerm length:
                    pending = pending.Push(length.Value);
                    break;
                case IrTypeTestTerm test:
                    pending = pending.Push(test.Value);
                    break;
            }
        }
        return false;
    }
}
