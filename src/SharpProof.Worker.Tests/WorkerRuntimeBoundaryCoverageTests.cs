using NUnit.Framework;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

internal sealed partial class WorkerTests
{
    [Test]
    public async Task InvalidCachePathPreservesNativeRefutation()
    {
        using var project = await TestProject.CreateAsync(RefutationSource);
        var request = await project.CreateRequestAsync(cacheEnabled: true);
        {
            request = request with { Cache = request.Cache with { Directory = request.Cache.Directory + ("\0") } };
        }
        using var worker = SharpProofWorker.Create(request.Budgets);

        var response = await worker.VerifyAsync(request, cancellationToken: TestContext.CurrentContext.CancellationToken);

        AssertClaimVerdict(response, WorkerClaimOutcome.Refuted);

        Assert.That(response.Summary.CacheStatus, Is.EqualTo(WorkerCacheStatus.Unavailable));
        Assert.That(WorkerProtocolJson.Validate(response).IsValid, Is.True);
    }

    [Test]
    public async Task InvalidCompilerPathReturnsTypedInputFailure()
    {
        using var project = await TestProject.CreateAsync(TautologySource);
        var request = await project.CreateRequestAsync(cacheEnabled: false);
        {
            request = request with { CompilerManifest = request.CompilerManifest with { Path = request.CompilerManifest.Path + ("\0") } };
        }
        using var worker = SharpProofWorker.Create(request.Budgets);

        var response = await worker.VerifyAsync(request, cancellationToken: TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Failed));
            Assert.That(response.FailureReason, Is.EqualTo(WorkerRunFailureReason.InputUnavailable));
            Assert.That(response.Errors.Single().Code, Is.EqualTo("input.unavailable"));
            Assert.That(response.Manifest.Claims, Is.Empty);
            Assert.That(WorkerProtocolJson.Validate(response).IsValid, Is.True);
        }
    }

    [Test]
    public async Task ReceiverPreconditionSupportsNativeEffectProof()
    {
        using var project = await TestProject.CreateAsync(
            """
            using SharpProof.Attributes;
            public sealed class Subject {
                [DoesNotThrow]
                public int Identity(int value) {
                    Contract.Requires(value > 0);
                    return value;
                }
            }
            """
        );
        var request = await project.CreateRequestAsync(cacheEnabled: false);
        using var worker = SharpProofWorker.Create(request.Budgets);

        var response = await worker.VerifyAsync(request, cancellationToken: TestContext.CurrentContext.CancellationToken);

        AssertClaimVerdict(response, WorkerClaimOutcome.Proven);

        Assert.That(WorkerProtocolJson.Validate(response).IsValid, Is.True);
    }

    [TestCase("missing", WorkerClaimReason.InfrastructureFailure)]
    [TestCase("failure", WorkerClaimReason.InfrastructureFailure)]
    [TestCase("cancellation", WorkerClaimReason.InfrastructureFailure)]
    public async Task BackendQueryExceptionsProduceTypedFailure(string kind, WorkerClaimReason expected)
    {
        System.ArgumentNullException.ThrowIfNull(kind);

        using var project = await TestProject.CreateAsync(TautologySource);
        var request = await project.CreateRequestAsync(cacheEnabled: false);
        Exception failure = kind switch
        {
            "missing" => new DllNotFoundException("The backend dependency is unavailable."),
            "cancellation" => new OperationCanceledException("The backend canceled without a caller request."),
            _ => new InvalidOperationException("The backend failed during its query."),
        };
        using var worker = new SharpProofWorker(new QueryExceptionBackend(failure));

        var response = await worker.VerifyAsync(request, cancellationToken: TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Failed));
            Assert.That(response.ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
            Assert.That(response.ClaimResults.Single().Reason, Is.EqualTo(expected));
            Assert.That(WorkerProtocolJson.Validate(response).IsValid, Is.True);
        }
    }

    [Test]
    public async Task AggregateBackendFailuresPreserveTheThrownException()
    {
        using var project = await TestProject.CreateAsync(TautologySource);
        var request = await project.CreateRequestAsync(cacheEnabled: false);
        var failure = new AggregateException(new InvalidOperationException("Backend aggregate failure."));
        using var worker = new SharpProofWorker(new QueryExceptionBackend(failure));

        await Assert.ThatAsync(
            async () =>
            {
                await worker.VerifyAsync(request, cancellationToken: TestContext.CurrentContext.CancellationToken);
            },
            Throws.TypeOf<AggregateException>().And.SameAs(failure)
        );
    }

    private sealed class QueryExceptionBackend(Exception failure) : ISmtBackend
    {
        private readonly Exception _guarded_failure = failure ?? throw new System.ArgumentNullException(nameof(failure));

        public Task<BackendCheckResult> CheckAsync(VerificationQuery query, CancellationToken cancellationToken)
        {
            System.ArgumentNullException.ThrowIfNull(query);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromException<BackendCheckResult>(_guarded_failure);
        }
    }
}
