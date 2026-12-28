namespace SharpProof.CompilerCollector;

// Independent admission for the same discovered target. A legacy failure is
// preserved and does not suppress exact typed candidate evidence.
internal static class CompilerTotalCallableLowerer
{
    internal static Dictionary<SyntaxTree, string> BuildDocumentMap(Compilation compilation,
        ImmutableArray<CompilerSyntaxTreeSnapshot> capturedTrees)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        RepositoryParameterGuard.ThrowIfMissing(capturedTrees.IsDefault, nameof(capturedTrees));
        var trees = compilation.SyntaxTrees.ToImmutableArray();
        var documents = new Dictionary<SyntaxTree, string>(trees.Length);
        for (var ordinal = 0; ordinal < trees.Length; ordinal++)
        {
            var tree = trees[ordinal] ?? throw new ArgumentNullException(nameof(compilation));
            documents.Add(tree, capturedTrees[ordinal].Path);
        }
        return documents;
    }

    internal static CompilerTotalEntryPreparation? PrepareEntry(Compilation compilation,
        ManifestCallableTarget target, ImmutableArray<CompilerSyntaxTreeSnapshot> capturedTrees, CancellationToken cancellationToken,
        Dictionary<SyntaxTree, string>? documents = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
        RepositoryParameterGuard.ThrowIfMissing(capturedTrees.IsDefault, nameof(capturedTrees));
        if (target.Declaration is not MethodDeclarationSyntax and not { Language: LanguageNames.VisualBasic } || target.SemanticModel == null ||
            target.Method.Parameters.Length > CompilerArtifactLimits.MaximumInstructions)
        { return null; }
        RequireCapturedTrees(compilation, capturedTrees);
        var documentMap = documents ?? BuildDocumentMap(compilation, capturedTrees);
        var factory = new IrFactory(singleThreaded: true);
        var context = new TotalLoweringContext(factory, target.Method, tree => documentMap[tree]) { AdmitsAsync = true };
        context.ModelReceiver();
        context.ModelExtensionReceiver();
        if (target.Method.IsAsync && ResourceForkJoinPlan.TryCreate(target.Method, compilation, cancellationToken) != null)
        {
            // An owned scalar entry for resource projection only. This does not
            // admit an async functional body or bypass any source contract.
            var runtimeAssumptions = CompilerTaskRuntimePremiseCollector.VerifiedManifestAssumptionIds(target.Method,
                target.Entry.CallableId, target.Entry.Assumptions, cancellationToken);
            if (ResourceForkJoinPlan.TryCreate(target.Method, compilation, cancellationToken) is not { ConfiguredAwait: true } ||
                !target.Claims.IsEmpty || target.EffectClaims.IsEmpty ||
                target.EffectClaims.Any(static claim => !claim.HasValidConstraint || claim.Entry.EffectContractKind != WorkerEffectContractKind.ResourceUpperBound) ||
                runtimeAssumptions is null ||
                target.Entry.Assumptions.Any(assumption => assumption.Kind != WorkerAssumptionKind.TrustedBoundary &&
                    !(assumption.Kind == WorkerAssumptionKind.UserAssume && runtimeAssumptions.Contains(assumption.Id))))
            { return null; }
            factory.EnableThreadSafety();
            return new(target.Entry.CallableId, context.Factory,
                [.. context.Inputs.Select(static parameter => new CompilerTotalParameter(parameter.Entry, parameter.Current, parameter.PreState))], []);
        }
        var binding = new TotalContractBinder(compilation, context.Factory).BindTotalRequires(context,
            cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var preconditions = target.Entry.Assumptions.Where(assumption => assumption.Kind == WorkerAssumptionKind.Precondition).ToImmutableArray();
        if (!binding.IsSuccess || binding.Clauses.Length > CompilerArtifactLimits.MaximumInstructions ||
            binding.Clauses.Length != preconditions.Length)
        { return null; }
        factory.EnableThreadSafety();
        return new(target.Entry.CallableId, context.Factory,
            [.. context.Inputs.Select(parameter => new CompilerTotalParameter(parameter.Entry, parameter.Current, parameter.PreState))],
            [.. binding.Clauses.Select((clause, ordinal) => ((ordinal < 0) ? throw new System.ArgumentException("Value must be initialized.", nameof(ordinal)) : (clause is null ? throw new System.ArgumentNullException(nameof(clause)) : (new CompilerTotalClause(CompilerContractKind.Requires,
                clause.Value, clause.SafeCondition, clause.SourceOperation, null, preconditions[ordinal].Id)))))])
        { HasReceiver = context.Receiver != null };
    }

    internal static CompilerTotalCallablePreparation? Prepare(Compilation compilation,
        ManifestCallableTarget target, ImmutableArray<CompilerSyntaxTreeSnapshot> capturedTrees,
        ImmutableArray<CompilerReferenceSnapshot>? capturedReferences, CompilerSpecificationPackConfiguration specificationPackAuthority,
        CancellationToken cancellationToken, Action<WorkerDiagnosticContext>? reportDiagnostic = null,
        CompilerContractExports? contractExports = null, Dictionary<SyntaxTree, string>? documents = null)
    {
        specificationPackAuthority = RepositoryParameterGuard.NotNull(specificationPackAuthority, nameof(specificationPackAuthority));
        cancellationToken.ThrowIfCancellationRequested();
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
        RepositoryParameterGuard.ThrowIfMissing(capturedTrees.IsDefault, nameof(capturedTrees));
        RepositoryParameterGuard.ThrowIfMissing(capturedReferences is { IsDefault: true }, nameof(capturedReferences));
        if (!(SourceBodyGraphs.IsBodyDeclaration(target.Declaration) ||
              target.Declaration?.Language == LanguageNames.VisualBasic && target.IsVerifierSupported &&
              target.SemanticModel?.GetOperation(target.Declaration, cancellationToken) is IBlockOperation) || target.SemanticModel == null ||
            target.Method.Parameters.Length > CompilerArtifactLimits.MaximumInstructions)
        { return null; }
        var declaration = target.Declaration!;
        var autoAccessor = TotalBodyLowering.AutoAccessor(declaration);
        RequireCapturedTrees(compilation, capturedTrees);
        var documentMap = documents ?? BuildDocumentMap(compilation, capturedTrees);
        // A configured async join has its own resource projection (PrepareEntry).
        if (target.Method.IsAsync && ResourceForkJoinPlan.TryCreate(target.Method, compilation, cancellationToken) != null)
        { return null; }
        var factory = new IrFactory(singleThreaded: true);
        var context = new TotalLoweringContext(factory, target.Method, tree => documentMap[tree])
        {
            AdmitsAsync = true,
            CaptureCallFrames = true,
            AdmitsOutParameters = true,
            AdmitsReferenceParameters = true,
            AdmitsUnknownInitializerCalls = true,
            CaptureResourceLoopEntries = target.EffectClaims.Any(claim => claim.HasValidConstraint && claim.Entry.EffectContractKind == WorkerEffectContractKind.ResourceUpperBound)
        };
        context.ModelReceiver();
        context.ModelExtensionReceiver();
        if (target.Method.ReturnsByRefReadonly && target.Claims.IsEmpty && !target.EffectClaims.IsEmpty &&
            target.EffectClaims.All(static claim => claim.Entry.EffectContractKind != WorkerEffectContractKind.ResourceUpperBound))
        {
            context.ProjectReadOnlyFieldAddress(declaration, target.SemanticModel, cancellationToken);
        }
        // An auto-property accessor has no body to carry contract clauses.
        var binding = autoAccessor != null ? new TotalContractBindingResult([], ContractBindingFailure.None, context.Origin)
            : new TotalContractBinder(compilation, context.Factory).BindTotal(context,
                cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!binding.IsSuccess || binding.Clauses.Length > CompilerArtifactLimits.MaximumInstructions ||
            context.ProjectsReadOnlyFieldAddress && !binding.Clauses.IsEmpty)
        { return null; }
        var ensures = binding.Clauses.Where(clause => clause.Kind == BoundContractKind.Ensures).ToImmutableArray();
        // A postcondition on an overridable method is a contract for every
        // override; only effect claims, which describe this body, are verified.
        // A sealed override, or one in a sealed type, has no further
        // override: its postcondition describes this body alone.
        if (ensures.Length != 0 && (target.Method.IsVirtual || target.Method.IsOverride) &&
            !(target.Method.IsSealed || target.Method.ContainingType.IsSealed))
        { return null; }
        var requires = binding.Clauses.Where(clause => clause.Kind == BoundContractKind.Requires).ToImmutableArray();
        var preconditions = target.Entry.Assumptions.Where(assumption => assumption.Kind == WorkerAssumptionKind.Precondition).ToImmutableArray();
        var runtimeAssumptionIds = CompilerTaskRuntimePremiseCollector.VerifiedManifestAssumptionIds(target.Method,
            target.Entry.CallableId, target.Entry.Assumptions, cancellationToken) ?? ImmutableHashSet<string>.Empty;
        var assumptions = target.Entry.Assumptions.Where(assumption => assumption.Kind == WorkerAssumptionKind.UserAssume && !runtimeAssumptionIds.Contains(assumption.Id)).ToImmutableArray();
        if (ensures.Length != target.Claims.Length || requires.Length != preconditions.Length ||
            binding.Clauses.Count(clause => clause.Kind == BoundContractKind.Assume) != assumptions.Length)
        { return null; }
        for (var ordinal = 0; ordinal < ensures.Length; ordinal++)
        {
            var claim = target.Claims[ordinal];
            var span = context.Factory.GetOperationInfo(ensures[ordinal].SourceOperation).SourceSpan;
            var syntax = claim.SourceOperation?.Syntax ?? claim.SourceAttribute?.ApplicationSyntaxReference?.GetSyntax(cancellationToken);
            if (claim.Entry.Kind != WorkerClaimKind.Postcondition ||
                claim.Entry.Evidence != CompilerLoweringWireMappings.ToWorkerEvidence(ensures[ordinal].Evidence) ||
                claim.Entry.Ordinal != ordinal || syntax == null || span == null ||
                syntax.SpanStart != span.Start || syntax.Span.Length != span.Length ||
                !documentMap.TryGetValue(syntax.SyntaxTree, out var clauseDocument) || clauseDocument != span.Document)
            { return null; }
        }
        ControlFlowGraph? graph = null;
        FrontendProgramLoweringResult? lowering;
        if (autoAccessor != null)
        { lowering = RoslynProgramLowering.LowerAutoAccessor(context, autoAccessor); }
        else
        {
            graph = SourceBodyGraphs.CreateGraph(declaration, target.Method, target.SemanticModel, cancellationToken);
            lowering = graph == null ? null : LowerBody(compilation, graph, context, capturedReferences, specificationPackAuthority,
                cancellationToken, opaqueCalls: true, metadataCallees: true, contractExports: contractExports);
        }
        if (lowering == null)
        { return null; }
        // An out parameter may be a field or element the caller passed, so a
        // write to it may change memory the body later reads. Such a body is
        // admitted only when it touches no memory and makes no call.
        // A clause that reads memory may read storage the out argument
        // aliases, so each clause must read parameters and the result alone.
        // Without clauses, every by-reference store is already an argument
        // write that forgets memory and the other by-reference parameters.
        if (target.Method.Parameters.Any(static parameter => parameter.RefKind == RefKind.Out) && !binding.Clauses.IsEmpty &&
            (graph == null || !IsMemoryFree(graph.OriginalOperation, compilation) ||
                binding.Clauses.Any(clause => !ReadsOnlyParameters(clause.Value, context) ||
                    !ReadsOnlyParameters(clause.SafeCondition, context))))
        { return null; }
        cancellationToken.ThrowIfCancellationRequested();
        if (reportDiagnostic != null && !lowering.Abstentions.IsDefaultOrEmpty)
        {
            var abstention = lowering.Abstentions[0];
            var source = context.Factory.GetOperationInfo(abstention.Operation).SourceSpan;
            var tree = source == null ? null : documentMap.FirstOrDefault(pair => pair.Value == source.Document).Key;
            if (source != null && tree != null)
            {
                var location = Location.Create(tree, new Microsoft.CodeAnalysis.Text.TextSpan(source.Start, source.Length));
                reportDiagnostic(new WorkerDiagnosticContext { Code = abstention.Reason.ToString(), Location = CompilerSourceLocationProjection.Create(location) });
            }
        }
        var program = lowering.Program;
        // The artifact admits MaximumInstructions instructions in total, not only blocks.
        // A body it cannot hold abstains here; otherwise the codec rejects the whole manifest.
        var overfull = program.Blocks.Sum(block => block.Instructions.Length) > CompilerArtifactLimits.MaximumInstructions;
        var isBodyAbstraction = false;
        if (overfull || !lowering.IsExact || lowering.Program.Blocks.Length > CompilerArtifactLimits.MaximumInstructions)
        {
            if (context.ProjectsReadOnlyFieldAddress || overfull || lowering.ConstructionLimitExceeded || graph == null ||
                graph.Blocks.Length > CompilerArtifactLimits.MaximumInstructions ||
                graph.Blocks.Sum(block => block.Operations.Length) > CompilerArtifactLimits.MaximumInstructions ||
                binding.Clauses.Any(clause => clause.Kind == BoundContractKind.Assume) ||
                context.Receiver is { } receiver && binding.Clauses.Any(clause => IrTraversal.CollectVariables([clause.Value, clause.SafeCondition])
                    .Any(variable => variable.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(variable)) : (variable == receiver.Entry || variable == receiver.Current || variable == receiver.PreState))) ||
                context.Parameters.Any(parameter => !Primitive(parameter.Entry)) ||
                context.Result is { } resultVariable && !Primitive(resultVariable) ||
                context.Parameters.Length * 2 + 2 > CompilerArtifactLimits.MaximumInstructions)
            { return null; }
            var declarationOperation = target.SemanticModel.GetOperation(declaration, cancellationToken)!;
            var builder = new IrProgramBuilder(context.Factory);
            var block = builder.CreateBlock();
            var site = context.Site(declarationOperation);
            foreach (var parameter in context.Parameters)
            {
                builder.Assign(block, site, parameter.Current, context.Factory.Variable(parameter.Entry));
                builder.Assign(block, site, parameter.PreState, context.Factory.Variable(parameter.Entry));
            }
            var havocVariables = ImmutableArray.CreateBuilder<IrVarId>();
            havocVariables.AddRange(context.Parameters.Select(parameter => parameter.Current));
            if (context.Result is { } resultId)
            { havocVariables.Add(resultId); }
            if (havocVariables.Count == 0)
            { havocVariables.Add(context.Factory.CreateVariable("abstract-body", context.Factory.BooleanType)); }
            builder.HavocSnapshot(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, havocVariables.ToImmutable());
            builder.Return(block, site, context.Result is { } returned ? context.Factory.Variable(returned) : null);
            program = builder.Build();
            isBodyAbstraction = true;

            bool Primitive(IrVarId variable)
            { RepositoryParameterGuard.ThrowIfInvalid(variable.IsDefault, nameof(variable)); return context.Factory.GetTypeInfo(context.Factory.GetVariableInfo(variable).Type).Kind is IrTypeKind.Boolean or IrTypeKind.Integer; }
        }
        // Compiler-owned producers satisfy the independently tested artifact bound.
        foreach (var _ in program.Blocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
        // Initialization a source callee reaches is admitted only when it
        // stores constants; the declaring type's may also construct fresh
        // values, which only allocation-insensitive claims accept.
        var entryInitialization = lowering.SourceInitializationEffectsComplete
            ? EntryInitialization.ClassifyEntry(compilation, target.Method.ContainingType, cancellationToken)
            : InitializationEffect.Effectful;
        // A modeled struct value is built as an IR allocation, though the CLR
        // does not allocate it on the heap. Only allocation-insensitive claims
        // accept such a body, as they accept fresh-value initialization.
        if (entryInitialization == InitializationEffect.None && ConstructsValueStructs(context.Factory, program))
        { entryInitialization = InitializationEffect.FreshValues; }
        // So does initialization a source callee reaches that allocates.
        if (entryInitialization == InitializationEffect.None && lowering.SourceInitializationAllocates)
        { entryInitialization = InitializationEffect.FreshValues; }
        var claimOrdinal = 0;
        var assumptionOrdinal = 0;
        var userAssumptionOrdinal = 0;
        ImmutableArray<TotalInputBinding> inputs = isBodyAbstraction
            ? [.. context.Parameters.Select(parameter => parameter.Input)] : context.Inputs;
        factory.EnableThreadSafety();
        return new(target.Entry.CallableId, program,
            [.. inputs.Select(parameter => new CompilerTotalParameter(parameter.Entry, parameter.Current, parameter.PreState))],
            context.Result,
            [.. binding.Clauses.Select(clause => new CompilerTotalClause(CompilerLoweringWireMappings.ToCompiler(clause.Kind),
                clause.Value, clause.SafeCondition, clause.SourceOperation,
                clause.Kind == BoundContractKind.Ensures ? target.Claims[claimOrdinal++].Entry.ClaimId : null,
                clause.Kind == BoundContractKind.Requires ? preconditions[assumptionOrdinal++].Id :
                    clause.Kind == BoundContractKind.Assume ? assumptions[userAssumptionOrdinal++].Id : null))], isBodyAbstraction)
        {
            HasReceiver = inputs.Length != context.Parameters.Length,
            DisjointInputs = isBodyAbstraction ? [] : CompilerDisjointInputAnalysis.Collect(target.Method, cancellationToken),
            EffectsCompleteAtEntry = entryInitialization == InitializationEffect.None,
            EntryConstructsFreshValues = entryInitialization == InitializationEffect.FreshValues,
            // A store to an out or ref parameter is an argument write (see
            // TotalLoweringContext.AdmitsReferenceParameters).
            ValidEffectClaimIds = [.. target.EffectClaims.Where(claim => claim.HasValidConstraint &&
                        !(target.Method.IsAsync && !IsAsyncEffectClaim(claim.Entry.EffectContractKind)))
                    .Select(claim => claim.Evidence.ClaimId).OrderBy(id => id, StringComparer.Ordinal)],
            ExceptionConstraints = ExceptionConstraints(compilation, target, cancellationToken),
            CallPreconditions = isBodyAbstraction ? [] : CreateCallPreconditions(lowering)
        };
    }

    // A clause term over parameters, the result and constants alone: no
    // field, element, length, type test or opaque read.
    private static bool ReadsOnlyParameters(IrTerm term, TotalLoweringContext context)
    {
        term = RepositoryParameterGuard.NotNull(term, nameof(term));
        if (IrTraversal.Any(term, static node => node is not (IrBooleanTerm or IrIntegerTerm or IrNullTerm or IrVariableTerm or
            IrUnaryTerm or IrBinaryTerm or IrConditionalTerm or IrCastTerm)))
        { return false; }
        var allowed = new HashSet<IrVarId>(context.Inputs.SelectMany(static input => new[] { input.Entry, input.Current, input.PreState })
            .Concat(context.Parameters.SelectMany(static parameter => new[] { parameter.Entry, parameter.Current, parameter.PreState })));
        if (context.Result is { } result)
        { allowed.Add(result); }
        return IrTraversal.CollectVariables(term).All(allowed.Contains);
    }

    // The effect claims an async body's program decides. Its effects are those
    // of the call. Its exceptions are those that leave the body, which the call
    // stores in the task it returns: on an async method DoesNotThrow states that
    // the task never faults or is canceled, and AllowedExceptions bounds what
    // it holds. Its resource cost includes the builder's, which the body does
    // not show.
    private static bool IsAsyncEffectClaim(WorkerEffectContractKind kind)
    {
        return kind is WorkerEffectContractKind.EnforcePure or WorkerEffectContractKind.ZeroAllocations or
            WorkerEffectContractKind.AllowedCapabilities or WorkerEffectContractKind.EffectContract or
            WorkerEffectContractKind.DoesNotThrow or WorkerEffectContractKind.AllowedExceptions;
    }

    // A body over locals, parameters and constants alone: no field, element,
    // property, object, call or exception object. Contract clauses are
    // bound separately and not executed.
    private static bool IsMemoryFree(IOperation body, Compilation compilation)
    {
        var contract = ContractApiIdentityResolver.ForCompilation(compilation).Contract;
        var pending = new Stack<IOperation>();
        pending.Push(body);
        while (pending.Count != 0)
        {
            var operation = pending.Pop();
            if (operation is IInvocationOperation invocation && contract != null &&
                SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.ContainingType, contract))
            { continue; }
            if (operation is IFieldReferenceOperation { Field.IsConst: false } ||
                operation.Kind is not (OperationKind.MethodBody or OperationKind.Block or OperationKind.ExpressionStatement or
                    OperationKind.VariableDeclarationGroup or OperationKind.VariableDeclaration or OperationKind.VariableDeclarator or
                    OperationKind.VariableInitializer or OperationKind.SimpleAssignment or OperationKind.CompoundAssignment or
                    OperationKind.Increment or OperationKind.Decrement or OperationKind.Binary or OperationKind.Unary or
                    OperationKind.Conversion or OperationKind.Literal or OperationKind.LocalReference or OperationKind.ParameterReference or
                    OperationKind.FieldReference or OperationKind.Conditional or OperationKind.Return or OperationKind.Branch or
                    OperationKind.Labeled or OperationKind.Loop or OperationKind.Parenthesized or OperationKind.Empty))
            { return false; }
            foreach (var child in operation.ChildOperations)
            { pending.Push(child); }
        }
        return true;
    }

    // Captured snapshots are indexed by compilation tree ordinal; a mismatch
    // is a caller contract violation, not an admission decision.
    private static void RequireCapturedTrees(Compilation compilation, ImmutableArray<CompilerSyntaxTreeSnapshot> capturedTrees)
    {
        if (capturedTrees.Length != compilation.SyntaxTrees.Count())
        {
            throw new ArgumentException(
                "Captured source snapshots must match the compilation syntax trees.",
                nameof(capturedTrees));
        }
    }

    // Rebuild the bounded source census inside this batch. Callers cannot
    // provide a forged owner or bypass the all-tree contract-binding guard.
    internal static CompilerShadowPreparationBatch PrepareShadowCallers(CSharpCompilation compilation,
        WorkerFeatureSet features, ImmutableArray<CompilerSyntaxTreeSnapshot> capturedTrees,
        ImmutableArray<CompilerReferenceSnapshot>? capturedReferences, CompilerSpecificationPackConfiguration specificationPackAuthority,
        CancellationToken cancellationToken, bool enableMetadataRequires = false)
    {
        specificationPackAuthority = RepositoryParameterGuard.NotNull(specificationPackAuthority, nameof(specificationPackAuthority));
        cancellationToken.ThrowIfCancellationRequested();
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        RepositoryParameterGuard.ThrowIfMissing(capturedTrees.IsDefault, nameof(capturedTrees));
        RepositoryParameterGuard.ThrowIfMissing(capturedReferences is { IsDefault: true }, nameof(capturedReferences));
        if (enableMetadataRequires && capturedReferences is null)
        { return new([], [new(0, 0, 0, "MissingMetadataOwnership")]); }
        if (compilation.References.Any(static reference => reference is CompilationReference))
        { return new([], [new(0, 0, 0, "UnsupportedSourceReference")]); }
        var trees = compilation.SyntaxTrees;
        if (trees.Length > CompilerArtifactLimits.MaximumInstructions)
        { return new([], [new(0, 0, 0, "InventoryBudget")]); }
        if (trees.Length != capturedTrees.Length)
        { return new([], [new(0, 0, 0, "SourceSnapshotMismatch")]); }
        // Hashing materializes UTF-8; syntax-node limits do not bound comments.
        const int maximumTreeCharacters = 4_194_304;
        var remainingCharacters = 16_777_216;
        for (var ordinal = 0; ordinal < trees.Length; ordinal++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = trees[ordinal].GetText(cancellationToken);
            if (text.Length > maximumTreeCharacters || text.Length > remainingCharacters)
            { return new([], [new(ordinal, 0, 0, "SourceSnapshotBudget")]); }
            remainingCharacters -= text.Length;
            if (capturedTrees[ordinal].Sha256 != CompilerCompilationCapture.ComputeTextSha256(text))
            { return new([], [new(ordinal, 0, 0, "SourceSnapshotMismatch")]); }
        }
        var builder = new ClaimManifestBuilder(compilation, features, cancellationToken);
        // Inventory guards every source tree before any selected-body binding.
        var inventory = builder.BuildPotentialCallShadow(allowReferenceOwners: enableMetadataRequires);
        if (inventory.Owners.IsEmpty)
        { return new([], inventory.Gaps); }
        var discovery = builder.Build();
        var gaps = inventory.Gaps.ToBuilder();
        var prepared = ImmutableArray.CreateBuilder<CompilerShadowPreparation>();
        var published = discovery.Manifest.Callables.Select(static entry => entry.CallableId)
            .ToImmutableHashSet(StringComparer.Ordinal);
        // Use producer-owned paths instead of caller-supplied reporting metadata.
        var authoritativeTrees = CompilerCompilationCapture.CaptureTrees(compilation, cancellationToken).ToImmutableArray();
        var authoritativeDocuments = BuildDocumentMap(compilation, authoritativeTrees);
        var initializationFree = CreateShadowInitializationPredicate(compilation, cancellationToken);
        foreach (var owner in inventory.Owners.OrderBy(static owner => owner.CallableId, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (published.Contains(owner.CallableId) || !owner.DiscoveryComplete)
            { continue; }
            var treeOrdinal = trees.IndexOf(owner.Declaration.SyntaxTree);
            var body = PrepareShadow(compilation, owner, authoritativeDocuments, capturedReferences,
                specificationPackAuthority, initializationFree, cancellationToken, out var reason, enableMetadataRequires);
            if (body == null)
            { gaps.Add(new(treeOrdinal, owner.Declaration.SpanStart, owner.Declaration.Span.Length, reason)); }
            else if (!body.CallPreconditions.IsEmpty)
            { prepared.Add(new(body)); }
            else if (!owner.Calls.IsEmpty)
            { gaps.Add(new(treeOrdinal, owner.Declaration.SpanStart, owner.Declaration.Span.Length, "NoNativeCallPreconditions")); }
        }
        return new(prepared.ToImmutable(), gaps.ToImmutable());
    }

    private static CompilerTotalCallablePreparation? PrepareShadow(CSharpCompilation compilation,
        CompilerPotentialCallOwner owner, Dictionary<SyntaxTree, string> documents,
        ImmutableArray<CompilerReferenceSnapshot>? capturedReferences, CompilerSpecificationPackConfiguration specificationPackAuthority,
        Func<INamedTypeSymbol, bool> initializationFree, CancellationToken cancellationToken, out string reason, bool enableMetadataRequires = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        reason = "UnsupportedBody";
        if (owner.Method.Parameters.Length > CompilerArtifactLimits.MaximumInstructions ||
            !ReferenceEquals(owner.SemanticModel.Compilation, compilation) ||
            !ReferenceEquals(owner.SemanticModel.SyntaxTree, owner.Declaration.SyntaxTree) ||
            !SymbolEqualityComparer.Default.Equals(
                owner.SemanticModel.GetDeclaredSymbol(owner.Declaration, cancellationToken), owner.Method))
        { return null; }
        if (!initializationFree(owner.Method.ContainingType))
        { reason = "UnsupportedEntryInitialization"; return null; }
        var factory = new IrFactory(singleThreaded: true);
        var context = new TotalLoweringContext(factory, owner.Method, tree => documents[tree]) { CaptureShadowCallAncestry = true };
        var binding = new TotalContractBinder(compilation, context.Factory).BindTotal(context,
            cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!binding.IsSuccess || !binding.Clauses.IsEmpty)
        { reason = "UnsupportedOwnContracts"; return null; }
        // The source census retains the compiler-owned method body after
        // checking its declaration and null parent. Reuse that rooted body
        // instead of asking the semantic model to bind the declaration again.
        var graph = ControlFlowGraph.Create(owner.BodyOperation, cancellationToken);
        var lowering = LowerBody(compilation, graph, context, capturedReferences, specificationPackAuthority, cancellationToken, initializationFree, enableMetadataRequires);
        cancellationToken.ThrowIfCancellationRequested();
        if (!lowering.IsExact || lowering.Program.Blocks.Length > CompilerArtifactLimits.MaximumInstructions)
        { return null; }
        // CompilerFrontendInstructionBoundContractTests enforces the independent limits.
        // Exact shadow bodies satisfy the frontend bound; retain per-block cancellation.
        foreach (var _ in lowering.Program.Blocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
        factory.EnableThreadSafety();
        return new(owner.CallableId, lowering.Program,
            [.. context.Parameters.Select(parameter => new CompilerTotalParameter(parameter.Entry, parameter.Current, parameter.PreState))],
            context.Result, [], false)
        {
            CallPreconditions = CreateCallPreconditions(lowering)
        };
    }

    private static ImmutableArray<CompilerTotalCallPrecondition> CreateCallPreconditions(
        FrontendProgramLoweringResult lowering)
    {
        return [.. lowering.CallPreconditions.OrderBy(pair => pair.Key.Id.Value)
            .Select(pair => new CompilerTotalCallPrecondition(pair.Key.Id, pair.Value.CalleeIdentity,
                pair.Value.ClauseOrdinal, pair.Value.ClauseSite, pair.Value.Value, pair.Value.Safe,
                MetadataOrigin(pair.Value.MetadataClause))
            {
                Ancestry = [.. pair.Value.Ancestry.Select(hop => new CompilerShadowCallHop(hop.CallerIdentity, hop.CalleeIdentity, hop.Site))],
                CallerDeclared = pair.Value.CallerDeclared,
                ExportedClause = pair.Value.ExportedClause is { } exported
                    ? exported.Origin as CompilerExportedClauseOrigin ?? throw new InvalidOperationException("An exported row has no export origin.")
                    : null
            })];
    }

    private static FrontendProgramLoweringResult LowerBody(Compilation compilation,
        ControlFlowGraph graph, TotalLoweringContext context, ImmutableArray<CompilerReferenceSnapshot>? capturedReferences,
        CompilerSpecificationPackConfiguration specificationPackAuthority, CancellationToken cancellationToken,
        Func<INamedTypeSymbol, bool>? initializationFree = null, bool enableMetadataRequires = false, bool opaqueCalls = false,
        bool metadataCallees = false, CompilerContractExports? contractExports = null)
    {
        var specificationPacks = new CompilerSpecificationPackProvider(context.Factory, specificationPackAuthority);
        var images = new CompilerTotalIlBodyProvider(compilation, capturedReferences);
        return TotalBodyLowering.Lower(compilation, graph, context, cancellationToken,
            images.Resolve, specificationPacks.ResolveTotal,
            initializationFree, enableMetadataRequires ? (frame, body) => body is null ? throw new System.ArgumentNullException(nameof(body)) : frame is null ? throw new System.ArgumentNullException(nameof(frame)) : (PrepareMetadataRequires(compilation, frame, body, cancellationToken)) : null,
            opaqueCalls, prepareMetadataCallee: metadataCallees
                ? frame => PrepareMetadataCallee(compilation, images, RepositoryParameterGuard.NotNull(frame, nameof(frame)),
                    contractExports ?? CompilerContractExports.Empty, cancellationToken) : null);
    }

    internal static bool ConstructsValueStructs(IrFactory factory, IrProgram program)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        program = RepositoryParameterGuard.NotNull(program, nameof(program));
        return program.Blocks.SelectMany(static block => block.Instructions).OfType<IrAllocationInstruction>()
            .Any(allocation => factory.IsValueStructType(allocation.AllocatedType));
    }

    private static Func<INamedTypeSymbol, bool> CreateShadowInitializationPredicate(
        CSharpCompilation compilation, CancellationToken cancellationToken)
    {
        var types = new Dictionary<INamedTypeSymbol, bool>(SymbolEqualityComparer.Default);
        bool? moduleSafe = null;
        return type =>
        {
            type = RepositoryParameterGuard.NotNull(type, nameof(type));
            cancellationToken.ThrowIfCancellationRequested();
            if (moduleSafe == false)
            { return false; }
            if (!types.TryGetValue(type, out var typeSafe))
            {
                typeSafe = EntryInitialization.HasNoEffectTypeInitialization(compilation, type, cancellationToken);
                types.Add(type, typeSafe);
            }
            if (!typeSafe)
            { return false; }
            moduleSafe ??= EntryInitialization.ModuleInitializers(compilation, cancellationToken).IsEmpty;
            cancellationToken.ThrowIfCancellationRequested();
            return moduleSafe.Value;
        };
    }

    internal static bool HasNoEffectEntryInitialization(Compilation compilation, INamedTypeSymbol type,
        CancellationToken cancellationToken)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return EntryInitialization.FindEffectGap(compilation, type, cancellationToken) == EntryInitializationGap.None;
    }

    // Exception proof admission is separate from entry purity: a constant
    // static write or ordinary object allocation need not throw. Unproved
    // initializer code cannot supply a complete exception constraint row.
    private sealed class ExceptionEntryInitialization(CSharpCompilation compilation, CancellationToken cancellationToken)
    {
        private readonly Dictionary<INamedTypeSymbol, bool> _checked = (compilation is null ? throw new System.ArgumentNullException(nameof(compilation)) : new Dictionary<INamedTypeSymbol, bool>(SymbolEqualityComparer.Default));
        private readonly HashSet<INamedTypeSymbol> _active = new(SymbolEqualityComparer.Default);
        private int _remaining = CompilerArtifactLimits.MaximumInstructions;

        // An initializer the evaluator ran to completion never throws, except
        // by running out of memory, which allocation already admits.
        internal bool NoFault(INamedTypeSymbol type)
        {
            type = RepositoryParameterGuard.NotNull(type, nameof(type));
            return (NoFaultType(type) || TypeInitialization.Classify(compilation, type, cancellationToken) != InitializationEffect.Effectful) &&
                NoFaultModule();
        }

        private bool Spend()
        {
            cancellationToken.ThrowIfCancellationRequested();
            return --_remaining >= 0;
        }

        private bool NoFaultType(INamedTypeSymbol type)
        {
            if (!Spend())
            { return false; }
            if (_checked.TryGetValue(type, out var known))
            { return known; }
            if (type.DeclaringSyntaxReferences.Length == 0 || _active.Contains(type))
            { return false; }
            _active.Add(type);
            var safe = false;
            try
            {
                foreach (var member in type.GetMembers())
                {
                    if (!Spend())
                    { return false; }
                    if (member is IMethodSymbol { MethodKind: MethodKind.StaticConstructor, IsImplicitlyDeclared: false } constructor &&
                        !NoFaultBody(constructor, type))
                    { return false; }
                    if (!member.IsStatic)
                    { continue; }
                    var initializedType = member switch
                    {
                        IFieldSymbol { IsConst: false } field => field.Type,
                        IPropertySymbol property => property.Type,
                        IEventSymbol eventSymbol => eventSymbol.Type,
                        _ => null
                    };
                    if (initializedType == null)
                    { continue; }
                    foreach (var reference in member.DeclaringSyntaxReferences)
                    {
                        if (!Spend())
                        { return false; }
                        var value = reference.GetSyntax(cancellationToken) switch
                        {
                            VariableDeclaratorSyntax variable => variable.Initializer?.Value,
                            PropertyDeclarationSyntax property => property.Initializer?.Value,
                            _ => null
                        };
                        if (value == null)
                        { continue; }
                        var model = SharpProof.Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, reference.SyntaxTree);
                        // The literal can be constant while the implicit conversion
                        // into its declared field/property/event invokes user code.
                        var conversion = model.ClassifyConversion(value, initializedType);
                        if (!conversion.Exists || !conversion.IsImplicit || conversion.IsUserDefined ||
                            !NoFaultValue(model.GetOperation(value, cancellationToken)))
                        { return false; }
                    }
                }
                safe = true;
                return true;
            }
            finally
            {
                _active.Remove(type);
                _checked[type] = safe;
            }
        }

        private bool NoFaultModule()
        {
            foreach (var method in EntryInitialization.ModuleInitializers(compilation, cancellationToken))
            {
                if (!Spend() || !NoFaultType(method.ContainingType) || !NoFaultBody(method, method.ContainingType))
                { return false; }
            }
            return true;
        }

        private bool NoFaultBody(IMethodSymbol method, INamedTypeSymbol initializedOwner)
        {
            if (method.DeclaringSyntaxReferences.Length == 0)
            { return false; }
            foreach (var reference in method.DeclaringSyntaxReferences)
            {
                if (!Spend())
                { return false; }
                var declaration = reference.GetSyntax(cancellationToken);
                var (body, expression) = declaration switch
                {
                    ConstructorDeclarationSyntax constructor => (constructor.Body, constructor.ExpressionBody?.Expression),
                    MethodDeclarationSyntax ordinary => (ordinary.Body, ordinary.ExpressionBody?.Expression),
                    _ => ((BlockSyntax?)null, (ExpressionSyntax?)null)
                };
                var model = SharpProof.Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, reference.SyntaxTree);
                if (body != null ? !NoFaultStatement(body, model, initializedOwner) :
                    expression == null || !NoFaultStore(model.GetOperation(expression, cancellationToken), initializedOwner))
                { return false; }
            }
            return true;
        }

        private bool NoFaultStatement(StatementSyntax statement, SemanticModel model, INamedTypeSymbol initializedOwner)
        {
            if (!Spend())
            { return false; }
            return statement switch
            {
                BlockSyntax block => block.Statements.All(child => NoFaultStatement(child, model, initializedOwner)),
                EmptyStatementSyntax or ReturnStatementSyntax { Expression: null } => true,
                ExpressionStatementSyntax expression => NoFaultStore(model.GetOperation(expression.Expression, cancellationToken), initializedOwner),
                _ => false
            };
        }

        private bool NoFaultStore(IOperation? operation, INamedTypeSymbol initializedOwner)
        {
            return Spend() && operation is ISimpleAssignmentOperation
            {
                IsRef: false, Target: IFieldReferenceOperation { Field.IsStatic: true, Instance: null } target
            } assignment && NoFaultValue(assignment.Value) &&
                // A write into the type currently being initialized does not
                // start that initializer again; a different type is a dependency.
                (SymbolEqualityComparer.Default.Equals(target.Field.ContainingType, initializedOwner) ||
                    NoFaultType(target.Field.ContainingType));
        }

        private bool NoFaultValue(IOperation? operation)
        {
            if (!Spend() || operation == null)
            { return false; }
            if (operation is IConversionOperation conversion)
            {
                if (conversion.OperatorMethod != null)
                { return false; }
                if (conversion.ConstantValue.HasValue)
                { return NoFaultConstant(conversion); }
                return (conversion.Conversion.IsIdentity || conversion.IsImplicit && conversion.Conversion.IsReference ||
                    CSharpOperationSemantics.IsScalarBoxing(conversion)) && NoFaultValue(conversion.Operand);
            }
            if (operation.ConstantValue.HasValue)
            { return NoFaultConstant(operation); }
            return operation is IObjectCreationOperation creation && CSharpOperationSemantics.IsCoreObjectCreation(creation) ||
                operation is IParenthesizedOperation parentheses && NoFaultValue(parentheses.Operand);
        }

        private static bool NoFaultConstant(IOperation operation)
        {
            return CSharpOperationSemantics.IsScalar(operation.Type) || operation.Type?.SpecialType == SpecialType.System_String ||
                operation.ConstantValue.Value == null && (operation.Type == null || operation.Type.IsReferenceType);
        }
    }
    private static ImmutableArray<CompilerTotalExceptionConstraint> ExceptionConstraints(Compilation compilation,
        ManifestCallableTarget target, CancellationToken cancellationToken)
    {
        // Async void delivers faults through the ambient context, whose
        // builder callbacks can also fail. The body's exception exits do
        // not describe either the call's exceptions or eventual delivery.
        if (target.Method.IsAsync && target.Method.ReturnsVoid)
        { return []; }
        bool? initializationSafe = null;
        var core = compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly;
        return CompilerExceptionConstraintEvidence.Project(core, EligibleClaims());

        IEnumerable<CompilerEffectClaimArtifact> EligibleClaims()
        {
            foreach (var claim in target.EffectClaims)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var evidence = claim.Evidence;
                if (evidence.ContractKind is not (WorkerEffectContractKind.DoesNotThrow or WorkerEffectContractKind.AllowedExceptions or
                        WorkerEffectContractKind.EffectContract) || !claim.HasValidConstraint)
                { continue; }
                if (evidence.ContractKind is WorkerEffectContractKind.DoesNotThrow or WorkerEffectContractKind.AllowedExceptions)
                {
                    initializationSafe ??= compilation is CSharpCompilation csharp
                        ? new ExceptionEntryInitialization(csharp, cancellationToken).NoFault(target.Method.ContainingType)
                        : HasNoEffectEntryInitialization(compilation, target.Method.ContainingType, cancellationToken);
                    if (initializationSafe != true)
                    { continue; }
                }
                yield return evidence;
            }
        }
    }

    private static CompilerMetadataClauseOrigin? MetadataOrigin(TotalMetadataPrecondition? clause)
    {
        return clause == null ? null : MetadataOrigin(clause.Image, clause.Evidence);
    }

    private static CompilerMetadataClauseOrigin MetadataOrigin(TotalMetadataImage body, TotalIlClosedAttribute evidence)
    {
        return new(body.Method.ContainingAssembly.Identity.ToString(), body.ImageSha256, body.Module, body.ModuleMvid,
            evidence.MethodToken, evidence.ParameterOrdinal, evidence.ParameterSequence, evidence.ParameterToken,
            evidence.AttributeToken, evidence.ConstructorToken, evidence.AttributeIdentity, evidence.ConstructorIdentity,
            evidence.Kind, evidence.Minimum, evidence.Maximum, evidence.ConstructorSignature, evidence.ValueBlob);
    }

    private static bool PrepareMetadataRequires(Compilation compilation, TotalLoweringContext frame,
        TotalIlBody body, CancellationToken cancellationToken)
    {
        var binding = new TotalContractBinder(compilation, frame.Factory).BindTotalMetadataRequires(frame, cancellationToken);
        var clauses = PairedPreconditions(frame, binding.Clauses, body.Image, body.ParameterAttributes, cancellationToken);
        if (clauses is { } paired)
        { frame.MetadataCallPreconditions = paired; }
        return clauses != null;
    }

    // Each clause with the image row that carries it, or null when any of them cannot be paired and digested.
    private static ImmutableArray<TotalMetadataPrecondition>? PairedPreconditions(TotalLoweringContext frame,
        ImmutableArray<BoundTotalMetadataRequires> clauses, TotalMetadataImage? image,
        ImmutableArray<TotalIlClosedAttribute> evidence, CancellationToken cancellationToken)
    {
        var result = ImmutableArray.CreateBuilder<TotalMetadataPrecondition>(clauses.Length);
        var complete = false;
        if (image != null && CompilerTotalIlBodyProvider.TryPairMetadataRequires(clauses, evidence, cancellationToken, out var paired))
        {
            for (var ordinal = 0; ordinal < clauses.Length; ordinal++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (CompilerTotalCallableArtifactCodec.TryGetMetadataEvidenceDigest(MetadataOrigin(image, paired[ordinal]), out var digest))
                {
                    var bound = clauses[ordinal];
                    result.Add(new(bound.Value, bound.SafeCondition, frame.Factory.CreateOperation("metadata Requires"),
                        image, paired[ordinal], digest));
                }
            }
            complete = result.Count == clauses.Length;
        }
        return complete ? result.ToImmutable() : null;
    }

    // The checked clauses of a callee in another assembly: the Requires of a
    // companion this compilation declares for it, its closed parameter
    // attributes paired with the rows of its authenticated reference image,
    // and the Requires its project exported for the exact image bound here.
    // Either all of them are recorded at a call or none is, so a call is never
    // counted as checked while one of its clauses is not.
    private static bool PrepareMetadataCallee(Compilation compilation, CompilerTotalIlBodyProvider images,
        TotalLoweringContext frame, CompilerContractExports contractExports, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!contractExports.TryPrepare(frame, cancellationToken, out var exported))
        { return false; }
        var binder = new TotalContractBinder(compilation, frame.Factory);
        var companion = binder.BindTotalCompanionRequires(frame, cancellationToken);
        if (!companion.IsSuccess)
        { return false; }
        var attributes = binder.BindTotalMetadataRequires(frame, cancellationToken);
        var image = !attributes.IsSuccess || attributes.Clauses.IsEmpty ? null : images.ResolveParameterAttributes(frame.Target, cancellationToken);
        var clauses = !attributes.IsSuccess ? null
            : attributes.Clauses.IsEmpty ? ImmutableArray<TotalMetadataPrecondition>.Empty
            : PairedPreconditions(frame, attributes.Clauses, image, image?.ParameterAttributes ?? default, cancellationToken);
        if (clauses == null)
        { return false; }
        frame.SourceCallPreconditions = [.. companion.Clauses.Where(static clause => clause.Kind == BoundContractKind.Requires)
            .Select(static clause => new TotalSourcePrecondition(clause.Value, clause.SafeCondition, clause.SourceOperation))];
        frame.MetadataCallPreconditions = clauses.Value;
        frame.ExportedCallPreconditions = exported;
        return true;
    }
}
