// This lowerer runs only in the build-time compiler collector.
namespace SharpProof.CompilerCollector;

// Classifies a discovered callable and lowers its Total programs. The reason
// says why a callable cannot be verified; a body the Total IR cannot lower is
// UnsupportedBody.
internal sealed class CompilerCallableLowerer
{
    private readonly Compilation _compilation;
    private readonly CompilerTaskCarrierCollector _taskCarriers;
    private readonly ImmutableArray<CompilerSyntaxTreeSnapshot>? _capturedTrees;
    private readonly ImmutableArray<CompilerReferenceSnapshot>? _capturedReferences;
    private readonly Dictionary<SyntaxTree, string>? _capturedDocuments;
    private readonly ContractBinder _contracts;
    private readonly CompilerSpecificationPackConfiguration _specificationPackAuthority;
    private readonly CompilerContractExports _contractExports;

    internal CompilerCallableLowerer(
        Compilation compilation,
        IEnumerable<string>? specificationPacks = null)
        : this(
            compilation,
            CompilerSpecificationPackProvider.ResolveConfiguration(specificationPacks))
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
    }

    internal CompilerCallableLowerer(
        Compilation compilation,
        CompilerSpecificationPackConfiguration specificationPackAuthority,
        ImmutableArray<CompilerSyntaxTreeSnapshot>? capturedTrees = null,
        ImmutableArray<CompilerReferenceSnapshot>? capturedReferences = null,
        CompilerContractExports? contractExports = null,
        Dictionary<SyntaxTree, string>? capturedDocuments = null)
    {
        compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        _compilation = compilation;
        _contractExports = contractExports ?? CompilerContractExports.Empty;
        _taskCarriers = new(compilation);
        _capturedTrees = capturedTrees is { IsDefault: true } ? throw new ArgumentNullException(nameof(capturedTrees)) : capturedTrees;
        _capturedReferences = capturedReferences is { IsDefault: true } ? throw new ArgumentNullException(nameof(capturedReferences)) : capturedReferences;
        _capturedDocuments = capturedDocuments;
        _specificationPackAuthority = ArgumentNullGuard.NotNull(specificationPackAuthority, nameof(specificationPackAuthority));
        _contracts = new ContractBinder(compilation);
    }

    internal static IOperation? ResourceBody(SyntaxNode declaration, SemanticModel model, CancellationToken cancellationToken)
    {
        declaration = ArgumentNullGuard.NotNull(declaration, nameof(declaration));
        model = ArgumentNullGuard.NotNull(model, nameof(model));
        if (declaration is MethodDeclarationSyntax method)
        {
            return method.Body is { } block ? model.GetOperation(block, cancellationToken) :
                method.ExpressionBody is { } arrow ? model.GetOperation(arrow.Expression, cancellationToken) : null;
        }
        return model.GetOperation(declaration, cancellationToken) as IBlockOperation;
    }

    internal CompilerCallablePreparation Prepare(ManifestCallableTarget target, CancellationToken cancellationToken)
    {
        target = ArgumentNullGuard.NotNull(target, nameof(target));
        var capturedTrees = _capturedTrees ?? CompilerCompilationCapture.CaptureTrees(_compilation, cancellationToken).ToImmutableArray();
        WorkerDiagnosticContext? diagnostic = null;
        var total = CompilerTotalCallableLowerer.Prepare(_compilation, target, capturedTrees,
            _capturedReferences.HasValue ? _capturedReferences.Value : null, _specificationPackAuthority, cancellationToken, detail => { if (detail is null) { throw new ArgumentNullException(nameof(detail)); } diagnostic = detail; },
            _contractExports, _capturedDocuments);
        var entry = total == null
            ? CompilerTotalCallableLowerer.PrepareEntry(_compilation, target, capturedTrees, cancellationToken, _capturedDocuments)
            : new CompilerTotalEntryPreparation(total.CallableId, total.Program.Factory, total.Parameters,
                [.. total.Clauses.Where(clause => clause.Kind == CompilerContractKind.Requires)])
            { HasReceiver = total.HasReceiver };
        var reason = Classify(target, total != null, cancellationToken);
        ResourceProgram? resourceProgram = null;
        string? resourceUnknown = null;
        CompilerForkJoinProjection? forkJoin = null;
        if (target.EffectClaims.Any(claim => claim.Entry.EffectContractKind == WorkerEffectContractKind.ResourceUpperBound))
        {
            if (total is null || total.IsBodyAbstraction)
            {
                resourceUnknown = "ResourceOwnerUnavailable";
                if (entry != null && _compilation is CSharpCompilation csharp && ResourceForkJoinPlan.TryCreate(target.Method, csharp, cancellationToken) != null)
                { forkJoin = CompilerForkJoinResourceLowering.Lower(target.Method, csharp, target.Entry.CallableId, cancellationToken).Projection; }
            }
            else if (target.Declaration is not MethodDeclarationSyntax and not { Language: LanguageNames.VisualBasic } ||
                target.SemanticModel is null || target.Method.MethodKind != MethodKind.Ordinary)
            { resourceUnknown = "UnsupportedResourceCallable"; }
            else
            {
                var body = ResourceBody(target.Declaration, target.SemanticModel, cancellationToken);
                var resource = ResourceBoundsAnalysis.Analyze(target.Method, body, cancellationToken);
                resourceProgram = resource.Bounds?.Program;
                resourceUnknown = resource.UnknownReason;
            }
        }
        if (forkJoin != null && target.EffectClaims.Any(static claim => claim.Entry.ResourceUpperBound?.Metric is WorkerResourceMetric.AllocatedBytes or WorkerResourceMetric.PeakAuxiliaryBytes or WorkerResourceMetric.RetainedBytes))
        {
            var carriers = _taskCarriers.Capture(target.Method, target.Entry.CallableId, cancellationToken);
            if (carriers.Shapes is { } shapes)
            {
                carriers = carriers with
                {
                    Shapes = shapes with
                    {
                        RootExceptionBoundary = _taskCarriers.CaptureExceptionBoundary(target.Method, target.Entry.CallableId, cancellationToken),
                        CallbackActivations = _taskCarriers.CaptureCallbackActivations(target.Method, target.Entry.CallableId, cancellationToken),
                        SourceBodies = _taskCarriers.CaptureSourceBodies(target.Method, target.Entry.CallableId, cancellationToken),
                        EmittedFaultBodies = target.EffectClaims.Any(static claim => claim.Entry.ResourceUpperBound?.Metric == WorkerResourceMetric.AllocatedBytes)
                            ? _taskCarriers.CaptureEmittedFaultBodies(target.Method, target.Entry.CallableId, cancellationToken) : null
                    }
                };
            }
            forkJoin = forkJoin with { Carriers = carriers };
        }
        if (forkJoin != null && target.EffectClaims.Any(static claim => claim.Entry.ResourceUpperBound?.Metric == WorkerResourceMetric.AllocatedBytes))
        {
            var declarations = CompilerTaskRuntimePremiseCollector.Parse(target.Method, target.Entry.CallableId, cancellationToken);
            if (declarations.UnknownReason != "TaskRuntimePremisesNotDeclared")
            {
                var capture = forkJoin.Carriers?.Shapes is { } shapes
                    ? CompilerTaskRuntimePremiseCollector.Capture(target.Method, target.Entry.CallableId, shapes.ModuleSha256,
                        shapes.CompilerIdentity, forkJoin.FrameworkAssemblyIdentity, cancellationToken)
                    : new CompilerTaskRuntimePremiseCapture(null, declarations.UnknownReason ?? "TaskRuntimeCompilerOwnershipUnavailable");
                forkJoin = forkJoin with { RuntimePremises = capture };
            }
        }
        if (forkJoin is { ConfiguredAwait: true })
        { reason = WorkerClaimReason.None; }
        var parameters = target.Method.Parameters;
        if (TotalLoweringContext.ExtensionReceiver(target.Method) is { } receiver)
        { parameters = parameters.Add(receiver); }
        return new(target.Entry, reason)
        {
            Total = total,
            TotalEntry = entry,
            ResourceProgram = resourceProgram,
            ResourceUnknownReason = resourceUnknown,
            ForkJoinProjection = forkJoin,
            Diagnostic = diagnostic,
            Presentation = new WorkerCallablePresentation
            {
                Name = target.Method.ContainingType.Name + "." + target.Method.Name,
                ParameterNames = [.. parameters.Select(static parameter =>
                    (parameter ?? throw new ArgumentNullException(nameof(parameter))).Name)]
            }
        };
    }

    private WorkerClaimReason Classify(ManifestCallableTarget target, bool hasTotal, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!target.IsVerifierSupported || target.Declaration is not BaseMethodDeclarationSyntax and not { Language: LanguageNames.VisualBasic } || target.SemanticModel == null)
        {
            return WorkerClaimReason.UnsupportedCallable;
        }

        var binding = _contracts.Bind(target.Method, cancellationToken);
        if (!binding.IsSuccess)
        {
            return MapBindingFailure(binding.Failure);
        }

        var contracts = binding.Contracts ?? throw new InvalidOperationException(
            "A successful contract binding must carry its contracts.");
        var assumptions = ArgumentNullGuard.NotNull(target.Entry.Assumptions, nameof(target.Entry.Assumptions));
        var runtimeAssumptionIds = CompilerTaskRuntimePremiseCollector.VerifiedManifestAssumptionIds(target.Method,
            target.Entry.CallableId, target.Entry.Assumptions, cancellationToken) ?? ImmutableHashSet<string>.Empty;
        if (contracts.Clauses.Count(static clause => clause.Kind == BoundContractKind.Requires) !=
                assumptions.Count(static evidence => evidence.Kind == WorkerAssumptionKind.Precondition) ||
            contracts.Clauses.Count(static clause => clause.Kind == BoundContractKind.Assume) !=
                assumptions.Count(evidence => evidence.Kind == WorkerAssumptionKind.UserAssume && !runtimeAssumptionIds.Contains(evidence.Id)) ||
            !HasManifestParity(target, contracts))
        {
            return WorkerClaimReason.UnsupportedContract;
        }

        // An effect-only callable without clauses needs no body admission.
        return contracts.Clauses.IsDefaultOrEmpty || hasTotal ? WorkerClaimReason.None : WorkerClaimReason.UnsupportedBody;
    }

    private static bool HasManifestParity(ManifestCallableTarget target, BoundMethodContracts contracts)
    {
        var ensures = contracts.Clauses.Where(static clause => clause.Kind == BoundContractKind.Ensures).ToImmutableArray();
        if (ensures.Length != target.Claims.Length ||
            !target.Entry.ClaimIds.Take(target.Claims.Length).SequenceEqual(
                target.Claims.Select(static claim => claim.Entry.ClaimId), StringComparer.Ordinal))
        {
            return false;
        }

        for (var index = 0; index < ensures.Length; index++)
        {
            var claim = target.Claims[index];
            if (claim.Entry.Ordinal != index ||
                claim.Entry.Kind != WorkerClaimKind.Postcondition ||
                claim.Entry.CallableId != target.Entry.CallableId ||
                claim.Entry.Evidence !=
                    CompilerLoweringWireMappings.ToWorkerEvidence(ensures[index].Evidence) ||
                (ensures[index].Evidence == BoundContractEvidence.ClosedAttribute) != (claim.SourceAttribute != null) ||
                (ensures[index].Evidence != BoundContractEvidence.ClosedAttribute) != (claim.SourceOperation != null))
            {
                return false;
            }
        }
        return true;
    }

    private static WorkerClaimReason MapBindingFailure(ContractBindingFailure failure)
    {
        return CompilerLoweringWireMappings.ToWorkerFailure(failure);
    }
}
