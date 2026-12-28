using static SharpProof.Worker.CallableVerificationPolicy;
using SharpProof.Host;

namespace SharpProof.Worker;

internal sealed class SharpProofWorker : IDisposable
{
    private readonly ISmtBackend? _backend;
    private readonly Func<ISmtBackend>? _backendFactory;
    private readonly uint? _configuredQueryRlimit;
    private readonly Func<long>? _readConsumedResourceCount;
    private readonly SemaphoreSlim? _injectedBackendRunGate;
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
        _injectedBackendRunGate = new SemaphoreSlim(1, 1);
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
                var settled = interruptedTargets.Select((target, index) =>
                    interruptedResults[index] ?? Unknown(target,
                        canceled ? WorkerClaimReason.Canceled : WorkerClaimReason.ProjectTimeout,
                        canceled ? WorkerCallableCoverageReason.Canceled : WorkerCallableCoverageReason.ProjectTimeout))
                    .ToImmutableArray();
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
        ISmtBackend? backend = null;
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
            if (_injectedBackendRunGate != null)
            {
                await _injectedBackendRunGate.WaitAsync(projectBoundary.Token).ConfigureAwait(false);
                ownsInjectedBackendRunGate = true;
            }
            ThrowIfProjectInterrupted();
            var orderedTargets = targets.OrderBy(
                static target => target.Entry.CallableId, StringComparer.Ordinal).ToImmutableArray();
            if (orderedTargets.Any(CanVerifyTarget))
            {
                var failure = AcquireBackend(ref backend, out var error);
                if (failure != WorkerRunFailureReason.None)
                {
                    var unavailable = failure == WorkerRunFailureReason.BackendUnavailable;
                    return FailedAfterManifest(failure,
                        Error(unavailable ? "backend.unavailable" : "worker.infrastructure",
                            (unavailable ? "The native SMT backend is unavailable: " :
                                "The worker could not initialize the solver: ") + error),
                        unavailable ? WorkerClaimReason.BackendUnavailable : WorkerClaimReason.InfrastructureFailure);
                }
            }
            var results = ImmutableArray.CreateBuilder<CallableVerificationResult>(orderedTargets.Length);
            results.Count = orderedTargets.Length;
            interruptedTargets = orderedTargets;
            interruptedResults = results;
            var costs = ImmutableArray.CreateBuilder<WorkerCallableCost>();
            WorkerClaimReason? stopped = null;
            foreach (var index in VerificationOrder(orderedTargets))
            {
                ThrowIfProjectInterrupted();
                var target = orderedTargets[index];
                if (!CanVerifyTarget(target))
                {
                    results[index] = CallableVerificationPolicy.FailedLowering(target, projectBoundary.Token);
                    continue;
                }
                if (stopped is { } reason)
                {
                    results[index] = Unknown(target, reason, reason == WorkerClaimReason.MethodTimeout
                        ? WorkerCallableCoverageReason.MethodTimeout
                        : WorkerCallableCoverageReason.InfrastructureFailure);
                    continue;
                }

                var consumedResources = 0L;
                var clock = Stopwatch.StartNew();
                var result = await VerifyNativeTargetAsync(backend!, target, budgets,
                    _readConsumedResourceCount ?? ReadResources(backend!), budgets.MethodWallTimeMilliseconds,
                    projectBoundary, cancellationToken, consumed => consumedResources = consumed).ConfigureAwait(false);
                results[index] = result;
                costs.Add(new WorkerCallableCost
                {
                    CallableId = target.Entry.CallableId,
                    ConsumedRlimit = consumedResources,
                    ElapsedMilliseconds = clock.ElapsedMilliseconds
                });

                // A timed-out native context cannot be used for the next callable.
                if ((result.Callable.Reason == WorkerCallableCoverageReason.MethodTimeout ||
                     result.Claims.Any(static claim => claim.Reason == WorkerClaimReason.MethodTimeout)) &&
                    !projectBoundary.IsCancellationRequested)
                {
                    if (_backend != null)
                    {
                        _injectedBackendPoisoned = true;
                        stopped = WorkerClaimReason.MethodTimeout;
                    }
                    else
                    {
                        stopped = AcquireBackend(ref backend, out _) switch
                        {
                            WorkerRunFailureReason.None => null,
                            WorkerRunFailureReason.BackendUnavailable => WorkerClaimReason.BackendUnavailable,
                            _ => WorkerClaimReason.InfrastructureFailure
                        };
                    }
                }
            }
            ThrowIfProjectInterrupted();
            var completedResults = results.ToImmutable();
            var projected = ProjectResults(completedResults);
            var callableResults = projected.Callables;
            var claimResults = projected.Claims;
            ThrowIfProjectInterrupted();
            var run = WorkerResultAssembler.Classify(callableResults, claimResults);
            var response = Assemble(run.Status, run.Failure, callableResults, claimResults, cacheStatus);
            response = WorkerResultAssembler.WithCosts(response, costs.OrderBy(static cost => cost.CallableId, StringComparer.Ordinal));
            var completion = CompleteResponse(response, snapshot, request.Budgets,
                requestHash, started, projectBoundary);
            response = completion.Response;
            if (completion.IsValid && cache != null && VerificationCache.IsCacheable(
                    response,
                    snapshot.InputHash,
                    manifest))
            {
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
            if (_backend == null)
            {
                DisposeBackend(backend);
            }
            if (ownsInjectedBackendRunGate)
            {
                _injectedBackendRunGate!.Release();
            }
        }
    }
    public void Dispose()
    {
        _disposed = true;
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

    private WorkerRunFailureReason AcquireBackend(ref ISmtBackend? backend, out string? error)
    {
        error = null;
        if (_backend != null)
        {
            if (_injectedBackendPoisoned)
            {
                error = "The injected SMT backend was interrupted and cannot be reused.";
                return WorkerRunFailureReason.InfrastructureFailure;
            }
            backend = _backend;
            return WorkerRunFailureReason.None;
        }

        try
        {
            var next = _backendFactory?.Invoke() ??
                throw new InvalidOperationException("The backend factory returned null.");
            if (ReferenceEquals(next, backend))
            {
                error = "The backend factory returned the interrupted backend.";
                return WorkerRunFailureReason.BackendUnavailable;
            }
            var previous = backend;
            backend = next;
            (previous as IDisposable)?.Dispose();
            return WorkerRunFailureReason.None;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and
            not OperationCanceledException and not AggregateException)
        {
            error = WorkerHost.SingleLineMessage(exception);
            return WorkerHost.IsBackendUnavailable(exception)
                ? WorkerRunFailureReason.BackendUnavailable
                : WorkerRunFailureReason.InfrastructureFailure;
        }
    }

    // Check explicit obligations before spending the remaining budget on discovered calls.
    internal static ImmutableArray<int> VerificationOrder(ImmutableArray<CompilerCallablePreparation> targets)
    {
        RepositoryParameterGuard.RequireInitialized(targets.IsDefault, nameof(targets), "Array must be initialized.");
        return [.. Enumerable.Range(0, targets.Length)
            .OrderBy(index => targets[index].Entry.SelectionReasons is [WorkerSelectionReason.DiscoveredCallPrecondition])];
    }

    internal static bool CanVerifyTarget(CompilerCallablePreparation target)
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

    private static void DisposeBackend(ISmtBackend? backend)
    {
        try
        {
            (backend as IDisposable)?.Dispose();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and
            not OperationCanceledException and not AggregateException)
        {
            // Cleanup must not replace an already completed response.
        }
    }
}
