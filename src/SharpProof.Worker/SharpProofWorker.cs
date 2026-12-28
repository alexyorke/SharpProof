using static SharpProof.Worker.CallableVerificationPolicy;
using SharpProof.Host;
using System.Threading.Channels;

namespace SharpProof.Worker;

internal sealed class SharpProofWorker : IDisposable
{
    private readonly ISmtBackend? _backend;
    private readonly Func<ISmtBackend>? _backendFactory;
    private readonly uint? _configuredQueryRlimit;
    private readonly Func<long>? _readConsumedResourceCount;
    private readonly Channel<byte>? _injectedBackendRunGate;
    private bool _disposed;
    // An injected backend cannot be renewed after interruption.  Once a run
    // has timed out or been cancelled, fail closed rather than handing the
    // potentially poisoned instance to a later request.
    private bool _injectedBackendPoisoned;
    public SharpProofWorker(ISmtBackend backend) : this(
        backend, ReadResources(backend))
    {
        System.ArgumentNullException.ThrowIfNull(backend, nameof(backend));
    }
    internal SharpProofWorker(ISmtBackend backend, Func<long>? readConsumedResourceCount)
    {
        ArgumentNullException.ThrowIfNull(backend);
        _backend = backend;
        _readConsumedResourceCount = readConsumedResourceCount;
        _injectedBackendRunGate = CreateInjectedBackendRunGate();
    }
    internal SharpProofWorker(Func<ISmtBackend> backendFactory)
    {
        ArgumentNullException.ThrowIfNull(backendFactory);
        _backendFactory = backendFactory;
    }
    private SharpProofWorker(Func<ISmtBackend> backendFactory, uint configuredQueryRlimit)
        : this(backendFactory)
    {
        System.ArgumentNullException.ThrowIfNull(backendFactory);
        _configuredQueryRlimit = configuredQueryRlimit;
    }
    public static SharpProofWorker Create(WorkerBudgets budgets)
    {
        budgets = budgets ?? throw new ArgumentNullException(nameof(budgets));
        var queryRlimit = budgets.QueryRlimit;
        return new SharpProofWorker(
            () =>
            {
                ContainerNativeLibrary.InstallZ3ResolverRequired(
                    typeof(Microsoft.Z3.Context).Assembly);
                return new NativeCallableBackend(
                    new IrSmtBackendOptions(queryRlimit));
            }, queryRlimit);
    }
    internal static SharpProofWorker CreateNative(WorkerBudgets budgets)
    {
        System.ArgumentNullException.ThrowIfNull(budgets);
        return Create(budgets);
    }

    public Task<WorkerVerifyResponse> VerifyAsync(
        WorkerVerifyRequest request, CancellationToken cancellationToken)
    {
        System.ArgumentNullException.ThrowIfNull(request);
        return VerifyAsync(request, null, cancellationToken);
    }

    internal async Task<WorkerVerifyResponse> VerifyAsync(
        WorkerVerifyRequest request, WorkerInputSnapshot? preparedInput,
        CancellationToken cancellationToken, long? operationStarted = null)
    {
        request = request ?? throw new ArgumentNullException(nameof(request));
#if NET8_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed)
        {
            throw new ObjectDisposedException(GetType().FullName);
        }
#endif
        var started = operationStarted ?? Stopwatch.GetTimestamp();
        var validation = WorkerProtocolJson.Validate(request);
        if (!validation.IsValid)
        {
            return Failure(string.Empty, WorkerRunFailureReason.InvalidRequest, new WorkerBudgets(), started, validation.Errors);
        }

        var budgets = request.Budgets;
        if (_configuredQueryRlimit.HasValue &&
            budgets.QueryRlimit != _configuredQueryRlimit.Value)
        {
            return Failure(string.Empty, WorkerRunFailureReason.InvalidRequest,
                request.Budgets, started,
                Error("budgets.query_rlimit_mismatch",
                    "The request query rlimit must match the worker creation limit."));
        }

        var requestHash = WorkerProtocolJson.ComputeRequestHash(request);
        ImmutableArray<CompilerCallablePreparation> interruptedTargets = default;
        ImmutableArray<CallableVerificationResult>.Builder? interruptedResults = null;
        using var projectBoundary =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);
        var remainingProjectMilliseconds =
            request.Budgets.ProjectWallTimeMilliseconds - Elapsed(started);
        var projectDeadlineExpired = remainingProjectMilliseconds <= 0;
        if (!projectDeadlineExpired)
        {
            projectBoundary.CancelAfter(
                checked((int)remainingProjectMilliseconds));
        }
        void ThrowIfProjectInterrupted()
        {
            ThrowIfProjectDeadlineInterrupted(Elapsed(started),
                request.Budgets.ProjectWallTimeMilliseconds, projectBoundary);
        }
        WorkerVerifyResponse Failed(WorkerRunFailureReason reason, string code, string message, string inputHash = "")
        {
            return Failure(inputHash, reason, request.Budgets, started, Error(code, message), requestHash);
        }

        WorkerVerifyResponse Interrupted(WorkerInputSnapshot? input = null)
        {
            var canceled = cancellationToken.IsCancellationRequested;
            if (input != null && !interruptedTargets.IsDefault && interruptedResults != null)
            {
                // Lanes have settled before this projection. Keep their validated
                // publications and synthesize interruption results only for work not started.
                ImmutableArray<CallableVerificationResult> publishedResults;
                lock (interruptedResults)
                {
                    publishedResults = interruptedResults.ToImmutable();
                }
                var settled = interruptedTargets.Select((target, index) => ((index < 0) ? throw new System.ArgumentException("Value must be initialized.", nameof(index)) : (target is null ? throw new System.ArgumentNullException(nameof(target)) : (publishedResults[index] ?? Unknown(target,
                    canceled ? WorkerClaimReason.Canceled : WorkerClaimReason.ProjectTimeout,
                    canceled ? WorkerCallableCoverageReason.Canceled : WorkerCallableCoverageReason.ProjectTimeout))))).ToImmutableArray();
                var projected = ProjectResults(settled);
                var run = WorkerResultAssembler.Classify(projected.Callables, projected.Claims);
                return WorkerResultAssembler.Create(input.InputHash, input.CompilerManifest.Manifest,
                    run.Status, run.Failure, projected.Callables, projected.Claims, request.Budgets,
                    WorkerCacheStatus.Disabled, Elapsed(started), requestHash: requestHash, versions: Versions());
            }
            return WorkerResultAssembler.CreateIncomplete(
                input?.InputHash ?? WorkerResultAssembler.EmptyInputHash, requestHash,
                input?.CompilerManifest.Manifest ?? WorkerResultAssembler.EmptyManifest(), request.Budgets,
                canceled ? WorkerRunStatus.Canceled : WorkerRunStatus.TimedOut, WorkerRunFailureReason.None,
                canceled ? WorkerCallableCoverageReason.Canceled : WorkerCallableCoverageReason.ProjectTimeout,
                canceled ? WorkerClaimReason.Canceled : WorkerClaimReason.ProjectTimeout,
                errors: input == null
                    ? Error(
                        canceled ? "worker.canceled" : WorkerProtocolErrorCodes.WorkerTimeout,
                        canceled
                            ? "The worker was canceled before loading the compiler manifest."
                            : "The project timed out before loading the compiler manifest.")
                    : null,
                versions: Versions(), elapsedMilliseconds: Elapsed(started));
        }
        if (projectDeadlineExpired)
        {
            return Interrupted();
        }
        WorkerInputSnapshot snapshot;
        ImmutableArray<VerificationLane> solverLanes = [];
        var laneRenewalGate = new object();
        var ownsInjectedBackendRunGate = false;
        var authoritativeResponseCompleted = false;
        try
        {
            snapshot = preparedInput == null
                ? WorkerInputSnapshot.Load(request, WorkerCacheIdentity.Current, projectBoundary.Token)
                : ArtifactValidator.Bind(request,
                    new ValidatedArtifact(preparedInput.CompilerManifest,
                        preparedInput.Callables, preparedInput.ArtifactDigest),
                    WorkerCacheIdentity.Current);
        }
        catch (OperationCanceledException) { return Interrupted(); }
        catch (IOException exception) when (exception.Message == WorkerInputSnapshot.ManifestUnavailable)
        {
            return Failed(WorkerRunFailureReason.InputUnavailable, "compiler_manifest.unavailable",
                "The compiler manifest could not be loaded.");
        }
        catch (IOException exception) when (exception.Message == WorkerInputSnapshot.ManifestInvalid)
        {
            return Failed(WorkerRunFailureReason.CompilerManifestMismatch, "compiler_manifest.invalid",
                "The compiler manifest digest or schema is invalid.");
        }
        catch (InvalidDataException)
        {
            return Failed(WorkerRunFailureReason.CompilerManifestMismatch, "compiler_manifest.invalid",
                "The prepared artifact does not match the request.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Failed(WorkerRunFailureReason.InputUnavailable, "input.unavailable",
                "The compiler artifact or a referenced image could not be loaded.");
        }
        WorkerVerifyResponse FailedAfterManifest(WorkerRunFailureReason reason,
            IEnumerable<WorkerProtocolError> errors, WorkerClaimReason claimReason = WorkerClaimReason.InfrastructureFailure)
        {
            return ManifestFailure(snapshot.InputHash, snapshot.CompilerManifest.Manifest,
                request.Budgets, started, reason, errors, requestHash, claimReason);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Interrupted(snapshot);
        }

        try
        {
            ThrowIfProjectInterrupted();
            if (snapshot.CompilerManifest.MaximumExpressionDepth != request.Budgets.MaximumExpressionDepth)
            {
                return FailedAfterManifest(WorkerRunFailureReason.CompilerManifestMismatch,
                    Error("compiler_manifest.options", "The compiler artifact options do not match the request."));
            }

            if (snapshot.CompilerManifest.CompilerDiagnostics.Length != 0)
            {
                return FailedAfterManifest(WorkerRunFailureReason.CompilationFailure,
                    snapshot.CompilerManifest.CompilerDiagnostics.Select(static item =>
                        new WorkerProtocolError { Code = item.Code, Message = CompilerDiagnosticMessage(item) }));
            }

            var targets = snapshot.Callables;
            ThrowIfProjectInterrupted();
            var manifest = snapshot.CompilerManifest.Manifest;
            WorkerVerifyResponse Assemble(WorkerRunStatus status, WorkerRunFailureReason reason,
                IEnumerable<WorkerCallableResult> callables, IEnumerable<WorkerClaimResult> claims,
                WorkerCacheStatus resultCacheStatus, IEnumerable<WorkerProtocolError>? errors = null)
            {
                ThrowIfProjectInterrupted();
                var assembled = WorkerResultAssembler.Create(snapshot.InputHash, manifest, status, reason, callables, claims,
                    request.Budgets, resultCacheStatus, Elapsed(started), errors,
                    requestHash, Versions());
                return assembled;
            }
            var cache = CreateCacheIfEnabled(request,
                snapshot.CompilerManifest.Compilation.ProjectDirectory, out var cacheStatus);
            if (cache != null)
            {
                var cached = await cache.TryReadAsync(
                    snapshot.InputHash,
                    manifest,
                    request.Budgets,
                    projectBoundary.Token).ConfigureAwait(false);
                ThrowIfProjectInterrupted();
                if (cached != null)
                {
                    var cachedResponse = WorkerResultAssembler.ApplyRequestContext(
                        cached,
                        requestHash,
                        request.Budgets,
                        Versions(),
                        WorkerCacheStatus.Hit,
                        Elapsed(started));
                    if (WorkerProtocolJson.Validate(
                            cachedResponse,
                            snapshot.InputHash,
                            manifest).IsValid)
                    {
                        ThrowIfProjectInterrupted();
                        return cachedResponse;
                    }
                }
                if (cache.LastReadUnavailable)
                {
                    cacheStatus = WorkerCacheStatus.Unavailable;
                }
            }
            if (_backend != null)
            {
                var injectedBackendRunGate = _injectedBackendRunGate ??
                    throw new InvalidOperationException(
                        "The injected backend run gate was not initialized.");
                await injectedBackendRunGate.Reader.ReadAsync(
                        projectBoundary.Token)
                    .ConfigureAwait(false);
                ownsInjectedBackendRunGate = true;
            }
            ThrowIfProjectInterrupted();
            var orderedTargets = targets.OrderBy(
                static target => target.Entry.CallableId, StringComparer.Ordinal).ToImmutableArray();
            var scalarProofs = cache != null && _configuredQueryRlimit.HasValue
                ? await cache.ReadScalarProofsAsync(request.Budgets.QueryRlimit, projectBoundary.Token).ConfigureAwait(false)
                : null;
            var laneCreation = TryCreateLanes(
                request.Budgets,
                CountSolverTargets(orderedTargets),
                scalarProofs,
                out solverLanes,
                out var laneError);
            if (laneCreation != LaneCreationResult.Success)
            {
                var backendUnavailable =
                    laneCreation == LaneCreationResult.BackendUnavailable;
                return FailedAfterManifest(
                    backendUnavailable
                        ? WorkerRunFailureReason.BackendUnavailable
                        : WorkerRunFailureReason.InfrastructureFailure,
                    Error(
                        backendUnavailable
                            ? "backend.unavailable"
                            : "worker.infrastructure",
                        (backendUnavailable
                            ? "The native SMT backend is unavailable: "
                            : "The worker could not initialize verification lanes: ") +
                        laneError),
                    backendUnavailable
                        ? WorkerClaimReason.BackendUnavailable
                        : WorkerClaimReason.InfrastructureFailure);
            }
            var results = ImmutableArray.CreateBuilder<CallableVerificationResult>(orderedTargets.Length);
            results.Count = orderedTargets.Length;
            interruptedTargets = orderedTargets;
            interruptedResults = results;
            for (var index = 0; index < orderedTargets.Length; index++)
            {
                if (!CanVerifyTarget(orderedTargets[index]))
                {
                    lock (results)
                    {
                        results[index] = CallableVerificationPolicy.FailedLowering(
                            orderedTargets[index], projectBoundary.Token);
                    }
                }
            }
            var costs = new WorkerCallableCost?[orderedTargets.Length];
            var scheduler = new VerificationTargetScheduler(orderedTargets.Length);
            var verificationOrder = VerificationOrder(orderedTargets);
            async Task RunLane(VerificationLane lane)
            {
                while (scheduler.TryClaim(out var position))
                {
                    var index = verificationOrder[position];
                    if (!CanVerifyTarget(orderedTargets[index]))
                    {
                        continue;
                    }

                    ThrowIfProjectInterrupted();
                    var consumedResources = 0L;
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    var result = await VerifyNativeTargetAsync(lane.Backend, orderedTargets[index], request.Budgets,
                        lane.ReadConsumedResourceCount, request.Budgets.MethodWallTimeMilliseconds,
                        projectBoundary, cancellationToken, consumed => consumedResources = consumed).ConfigureAwait(false);
                    lock (results)
                    {
                        results[index] = result;
                        costs[index] = new WorkerCallableCost
                        {
                            CallableId = orderedTargets[index].Entry.CallableId,
                            ConsumedRlimit = consumedResources,
                            ElapsedMilliseconds = clock.ElapsedMilliseconds
                        };
                    }
                    // A fatal sibling can take priority in the callable summary,
                    // but any timed-out query still retires the backend.
                    if ((result.Callable.Reason == WorkerCallableCoverageReason.MethodTimeout ||
                         result.Claims.Any(static claim => claim.Reason == WorkerClaimReason.MethodTimeout)) &&
                        !projectBoundary.IsCancellationRequested)
                    {
                        var renewal = lane.Renew(solverLanes, laneRenewalGate);
                        if (renewal != LaneRenewalResult.Success)
                        {
                            if (renewal == LaneRenewalResult.Unsupported && _backend != null)
                            {
                                _injectedBackendPoisoned = true;
                            }
                            scheduler.RecordRetirement(
                                renewal == LaneRenewalResult.Unsupported
                                    ? WorkerCallableCoverageReason.MethodTimeout
                                    : WorkerCallableCoverageReason.InfrastructureFailure,
                                renewal switch
                                {
                                    LaneRenewalResult.Unsupported =>
                                        WorkerClaimReason.MethodTimeout,
                                    LaneRenewalResult.BackendUnavailable =>
                                        WorkerClaimReason.BackendUnavailable,
                                    _ => WorkerClaimReason.InfrastructureFailure
                                });
                            return;
                        }
                    }
                }
            }
            await Task.WhenAll(solverLanes.Select(RunLane)).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                return Interrupted(snapshot);
            }
            ThrowIfProjectInterrupted();

            var (completedRetirementCallableReason, completedRetirementClaimReason) = scheduler.SnapshotRetirement();
            for (var index = 0; index < results.Count; index++)
            {
                ThrowIfProjectInterrupted();
                lock (results)
                {
                    if (results[index] == null)
                    {
                        results[index] = Unknown(
                            orderedTargets[index],
                            completedRetirementClaimReason,
                            completedRetirementCallableReason);
                    }
                }
            }

            ImmutableArray<CallableVerificationResult> completedResults;
            lock (results)
            {
                completedResults = results.ToImmutable();
            }
            var projected = ProjectResults(completedResults);
            var callableResults = projected.Callables;
            var claimResults = projected.Claims;
            ThrowIfProjectInterrupted();
            var run = WorkerResultAssembler.Classify(callableResults, claimResults);
            var response = Assemble(run.Status, run.Failure, callableResults, claimResults, cacheStatus);
            lock (results)
            {
                response = WorkerResultAssembler.WithCosts(response, costs.OfType<WorkerCallableCost>());
            }
            var completion = CompleteResponse(response, snapshot, request.Budgets,
                requestHash, started, projectBoundary);
            response = completion.Response;
            if (completion.IsValid && cache != null && VerificationCache.IsCacheable(
                    response,
                    snapshot.InputHash,
                    manifest))
            {
                if (scalarProofs != null)
                { await cache.WriteScalarProofsAsync(scalarProofs, request.Budgets.QueryRlimit, projectBoundary.Token).ConfigureAwait(false); }
                var written = await cache.TryWriteAsync(
                    response, snapshot.InputHash, manifest, projectBoundary.Token).ConfigureAwait(false);
                ThrowIfProjectInterrupted();
                response = WorkerResultAssembler.ApplyRequestContext(
                    response,
                    requestHash,
                    request.Budgets,
                    Versions(),
                    written ? WorkerCacheStatus.Written : WorkerCacheStatus.Unavailable,
                    Elapsed(started));
            }
            if (completion.IsValid)
            {
                ThrowIfProjectInterrupted();
                authoritativeResponseCompleted = true;
            }
            return response;
        }
        catch (OperationCanceledException) { return Interrupted(snapshot); }
        finally
        {
            if (ownsInjectedBackendRunGate && !authoritativeResponseCompleted && projectBoundary.IsCancellationRequested)
            {
                _injectedBackendPoisoned = true;
            }
            foreach (var lane in solverLanes)
            {
                lane.DisposeOwnedBackend();
            }
            if (ownsInjectedBackendRunGate)
            {
                _ = _injectedBackendRunGate?.Writer.TryWrite(0);
            }
        }
    }
    public void Dispose()
    {
        _disposed = true;
    }

    private static Channel<byte> CreateInjectedBackendRunGate()
    {
        var gate = Channel.CreateBounded<byte>(1);
        // A new bounded channel is empty and open, so its initial token fits.
        _ = gate.Writer.TryWrite(0);

        return gate;
    }

    private static VerificationCache? CreateCacheIfEnabled(
        WorkerVerifyRequest request, string projectDirectory, out WorkerCacheStatus status)
    {
        if (!request.Cache.Enabled)
        {
            status = WorkerCacheStatus.Disabled;
            return null;
        }
        try
        {
            status = WorkerCacheStatus.Miss;
            var directory = WorkerCachePath.Resolve(
                request.Cache.Directory,
                projectDirectory);
            return new VerificationCache(
                directory,
                request.Cache.MaximumBytes);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            status = WorkerCacheStatus.Unavailable;
            return null;
        }
    }

    private static WorkerVerifyResponse ManifestFailure(
        string inputHash, WorkerClaimManifest manifest, WorkerBudgets budgets, long started,
        WorkerRunFailureReason reason, IEnumerable<WorkerProtocolError> errors, string requestHash,
        WorkerClaimReason claimReason = WorkerClaimReason.InfrastructureFailure)
    {
        return WorkerResultAssembler.CreateIncomplete(
            inputHash, requestHash, manifest, budgets,
            WorkerRunStatus.Failed, reason,
            WorkerCallableCoverageReason.InfrastructureFailure,
            claimReason, errors, Versions(),
            Elapsed(started));
    }

    private static WorkerVerifyResponse Failure(string inputHash, WorkerRunFailureReason reason,
        WorkerBudgets budgets, long started, IEnumerable<WorkerProtocolError> errors, string? requestHash = null)
    {
        return WorkerResultAssembler.Create(
            string.IsNullOrEmpty(inputHash) ? WorkerResultAssembler.EmptyInputHash : inputHash,
            WorkerResultAssembler.EmptyManifest(), WorkerRunStatus.Failed, reason,
            [], [], budgets, WorkerCacheStatus.Disabled, Elapsed(started), errors,
            requestHash, Versions());
    }

    // Names the error's source site, so a failed run points at what to fix.
    internal static string CompilerDiagnosticMessage(CompilerDiagnosticArtifact diagnostic)
    {
        System.ArgumentNullException.ThrowIfNull(diagnostic);
        return diagnostic.IsSource && diagnostic.Location.Path.Length != 0
            ? string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "{0}({1},{2}): {3}",
                diagnostic.Location.Path,
                diagnostic.Location.Line,
                diagnostic.Location.Column,
                diagnostic.Message)
            : diagnostic.Message;
    }

    private static WorkerVersionSummary Versions()
    {
        return new()
        {
            WorkerVersion = WorkerCacheIdentity.Current.ToolVersion,
            ApiSpecVersion = WorkerCacheIdentity.Current.ApiSpecVersion,
            WorkerBinarySha256 = WorkerCacheIdentity.Current.WorkerBinarySha256,
            ApiSpecContentSha256 = WorkerCacheIdentity.Current.ApiSpecContentSha256
        };
    }

    private static ImmutableArray<WorkerProtocolError> Error(string code, string message)
    {
        return [new WorkerProtocolError { Code = code, Message = message }];
    }

    private static void ThrowIfProjectDeadlineInterrupted(long elapsedMilliseconds,
        int projectWallTimeMilliseconds, CancellationTokenSource projectBoundary)
    {
        if (elapsedMilliseconds >= projectWallTimeMilliseconds)
        {
            projectBoundary.Cancel();
        }
        projectBoundary.Token.ThrowIfCancellationRequested();
    }

    private static long Elapsed(long started)
    {
#if NET7_0_OR_GREATER
        return (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
#else
        return (long)((Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency);
#endif
    }

    private LaneCreationResult TryCreateLanes(
        WorkerBudgets budgets,
        int targetCount,
        ScalarProofStore? scalarProofs,
        out ImmutableArray<VerificationLane> lanes, out string? error)
    {
        lanes = [];
        error = null;
        if (targetCount == 0)
        {
            return LaneCreationResult.Success;
        }

        if (_backend != null)
        {
            if (_injectedBackendPoisoned)
            {
                error = "The injected SMT backend was interrupted and cannot be reused.";
                return LaneCreationResult.InfrastructureFailure;
            }
            lanes = [new VerificationLane(_backend, null, null,
                _readConsumedResourceCount)];
            return LaneCreationResult.Success;
        }
        var created = ImmutableArray.CreateBuilder<VerificationLane>();
        try
        {
            var backendFactory = _backendFactory ??
                throw new InvalidOperationException("The backend factory is not configured.");
            for (var index = 0; index < Math.Min(budgets.MaxParallelism, targetCount); index++)
            {
                var backend = backendFactory() ??
                    throw new InvalidOperationException("The backend factory returned null.");
                if (created.Any(lane => ReferenceEquals(lane.Backend, backend)))
                {
                    throw new InvalidOperationException("The backend factory returned the same backend for multiple lanes.");
                }

                created.Add(new VerificationLane(backend,
                    backend as IDisposable, _backendFactory, scalarProofs: scalarProofs));
            }
            lanes = created.ToImmutable();
            return LaneCreationResult.Success;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and
            not OperationCanceledException and not AggregateException)
        {
            foreach (var lane in created)
            {
                lane.DisposeOwnedBackend();
            }

            error = WorkerHost.SingleLineMessage(exception);
            return WorkerHost.IsBackendUnavailable(exception)
                ? LaneCreationResult.BackendUnavailable
                : LaneCreationResult.InfrastructureFailure;
        }
    }

    internal static int CountSolverTargets(
        IEnumerable<CompilerCallablePreparation> targets)
    {
        System.ArgumentNullException.ThrowIfNull(targets);
        return targets.Count(CanVerifyTarget);
    }

    // A callable selected only for its calls runs after every declared claim,
    // so claims nobody wrote cannot spend the project budget first. Within each
    // tier, schedule heavier callables first to minimize parallel tail latency.
    internal static ImmutableArray<int> VerificationOrder(ImmutableArray<CompilerCallablePreparation> targets)
    {
        RepositoryParameterGuard.RequireInitialized(targets.IsDefault, nameof(targets), "Array must be initialized.");
        return [.. Enumerable.Range(0, targets.Length)
            .OrderBy(index => targets[index].Entry.SelectionReasons is [WorkerSelectionReason.DiscoveredCallPrecondition])
            .ThenByDescending(index => EstimateVerificationWork(targets[index]))
            .ThenBy(index => index)];
    }

    private static int EstimateVerificationWork(CompilerCallablePreparation target)
    {
        if (target.Total is not { } total)
        { return 0; }
        var blocks = total.Program.Blocks;
        var instructions = 0;
        for (var index = 0; index < blocks.Length; index++)
        { instructions += blocks[index].Instructions.Length; }
        return instructions;
    }

    private static bool CanVerifyTarget(CompilerCallablePreparation target)
    { return target.IsSuccess || target.Total != null || target.TotalEntry != null && target.FailureReason != WorkerClaimReason.UnsupportedCallable; }

    // Raw final response admission. Actual output from another owner is a
    // negative validation input; it never becomes evidence for this snapshot.
    internal static (WorkerVerifyResponse Response, bool IsValid) CompleteResponse(
        WorkerVerifyResponse response, WorkerInputSnapshot snapshot, WorkerBudgets budgets,
        string requestHash, long started, CancellationTokenSource projectBoundary)
    {
        System.ArgumentNullException.ThrowIfNull(budgets);
        System.ArgumentNullException.ThrowIfNull(projectBoundary);
        System.ArgumentNullException.ThrowIfNull(requestHash);
        var responseValidation = WorkerProtocolJson.Validate(response, snapshot.InputHash,
            snapshot.CompilerManifest.Manifest);
        if (responseValidation.IsValid)
        { return (response, true); }
        var malformedProjection = ProjectMalformedResults(snapshot.Callables);
        // Use the same deadline enforcement as every verification stage.
        ThrowIfProjectDeadlineInterrupted(Elapsed(started), budgets.ProjectWallTimeMilliseconds, projectBoundary);
        var malformed = WorkerResultAssembler.Create(snapshot.InputHash, snapshot.CompilerManifest.Manifest,
            WorkerRunStatus.Failed, WorkerRunFailureReason.MalformedResult, malformedProjection.Callables,
            malformedProjection.Claims, budgets, WorkerCacheStatus.Rejected, Elapsed(started), responseValidation.Errors,
            requestHash, Versions());
        return (malformed, false);
    }

    internal static (ImmutableArray<WorkerCallableResult> Callables, ImmutableArray<WorkerClaimResult> Claims)
        ProjectMalformedResults(ImmutableArray<CompilerCallablePreparation> targets)
    {

        RepositoryParameterGuard.RequireInitialized(targets.IsDefault, nameof(targets), "Array must be initialized.");
        var malformed = targets.Select(target => Unknown(target, WorkerClaimReason.InfrastructureFailure,
            WorkerCallableCoverageReason.MissingClaimResult)).ToImmutableArray();
        return ProjectResults(malformed);
    }

    private static (ImmutableArray<WorkerCallableResult> Callables, ImmutableArray<WorkerClaimResult> Claims)
        ProjectResults(ImmutableArray<CallableVerificationResult> results)
    {
        RepositoryParameterGuard.RequireInitialized(results.IsDefault, nameof(results), "Array must be initialized.");
        var callables = ImmutableArray.CreateBuilder<WorkerCallableResult>(results.Length);
        var claims = ImmutableArray.CreateBuilder<WorkerClaimResult>();
        foreach (var result in results)
        {
            callables.Add(result.Callable);
            claims.AddRange(result.Claims);
        }

        return (callables.ToImmutable(), claims.ToImmutable());
    }

    private static Func<long>? ReadResources(ISmtBackend backend)
    {
        return backend switch
        {
            NativeCallableBackend native => () => native.ConsumedResourceCount,
            _ => null
        };
    }

    private sealed class VerificationLane(
        ISmtBackend backend,
        IDisposable? ownedBackend, Func<ISmtBackend>? backendFactory, Func<long>? resourceReader = null,
        ScalarProofStore? scalarProofs = null)
    {
        private readonly Func<ISmtBackend>? _backendFactory = backendFactory;
        private IDisposable? _ownedBackend = ownedBackend;
        private (ISmtBackend Backend, Func<long>? ResourceReader)
            _backend = ProjectBackend((backend ?? throw new System.ArgumentNullException(nameof(backend))), resourceReader);
        internal ISmtBackend Backend
        {
            get
            {
                if (_backend.Backend is NativeCallableBackend native)
                { native.SharedProofs = scalarProofs; }
                return _backend.Backend;
            }
        }
        internal Func<long>? ReadConsumedResourceCount => _backend.ResourceReader;
        internal LaneRenewalResult Renew(ImmutableArray<VerificationLane> lanes, object renewalGate)
        {
            ArgumentNullException.ThrowIfNull(renewalGate);
            RepositoryParameterGuard.RequireInitialized(lanes.IsDefault, nameof(lanes), "Array must be initialized.");
            if (_backendFactory == null)
            {
                return LaneRenewalResult.Unsupported;
            }

            lock (renewalGate)
            {
                var prior = Backend;
                IDisposable? replacementOwner = null;
                try
                {
                    var replacement = _backendFactory() ??
                        throw new InvalidOperationException("The backend factory returned null.");
                    if (ReferenceEquals(replacement, prior) ||
                        lanes.Any(lane => !ReferenceEquals(lane, this) &&
                            ReferenceEquals(lane.Backend, replacement)))
                    {
                        return LaneRenewalResult.BackendUnavailable;
                    }

                    // Do not tear down the currently healthy backend until the
                    // replacement has been accepted.  A factory can return an
                    // instance already owned by another lane; disposing the
                    // prior backend before this check can destroy live work.
                    var priorOwner = _ownedBackend;
                    replacementOwner = replacement as IDisposable;
                    _ownedBackend = null;
                    priorOwner?.Dispose();
                    _backend = ProjectBackend(replacement);
                    _ownedBackend = replacementOwner;
                    replacementOwner = null;
                    return LaneRenewalResult.Success;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException and
                    not OperationCanceledException and not AggregateException)
                {
                    return WorkerHost.IsBackendUnavailable(exception)
                        ? LaneRenewalResult.BackendUnavailable
                        : LaneRenewalResult.InfrastructureFailure;
                }
                finally
                {
                    DisposeBackend(replacementOwner);
                }
            }
        }
        private static (ISmtBackend, Func<long>?) ProjectBackend(
            ISmtBackend backend,
            Func<long>? resourceReader = null)
        {
            return (backend, resourceReader ?? ReadResources(backend));
        }
        internal void DisposeOwnedBackend()
        {
            var ownedBackend = _ownedBackend;
            _ownedBackend = null;
            DisposeBackend(ownedBackend);
        }

        private static void DisposeBackend(IDisposable? ownedBackend)
        {
            if (ownedBackend == null)
            {
                return;
            }

            try
            {
                ownedBackend.Dispose();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and
                not OperationCanceledException and not AggregateException)
            {
                // Backend cleanup is best-effort and cannot replace a
                // completed response or interrupt cleanup of later lanes.
            }
        }
    }

    private enum LaneRenewalResult
    {
        Success,
        Unsupported,
        BackendUnavailable,
        InfrastructureFailure
    }

    private enum LaneCreationResult
    {
        Success,
        BackendUnavailable,
        InfrastructureFailure
    }
}
