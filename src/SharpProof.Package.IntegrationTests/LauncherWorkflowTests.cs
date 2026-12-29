using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Worker;
using SharpProof.Worker.Launcher;
using SharpProof.Worker.Protocol;
using Program = SharpProof.Worker.Launcher.Program;

namespace SharpProof.Package.Test;

[TestFixture]
[NonParallelizable]
internal sealed class LauncherWorkflowTests
{
    [TestCase(WorkerRunStatus.TimedOut, 124)]
    [TestCase(WorkerRunStatus.Canceled, 4)]
    public void InterruptedRunExitCodesPreserveTheirStatus(WorkerRunStatus status, int expected)
    {
        Assert.That(LauncherPresentation.ExitCode(status, WorkerRunFailureReason.None), Is.EqualTo(expected));
    }

    [Test]
    public void DeclaredAssumptionMessagePreservesUserAndTrustedIdentities()
    {
        Assert.That(
            LauncherPresentation.AssumptionsDeclaredMessage(
                "C.M",
                [
                    new WorkerAssumptionEvidence { Id = "user", Kind = WorkerAssumptionKind.UserAssume },
                    new WorkerAssumptionEvidence { Id = "trusted", Kind = WorkerAssumptionKind.TrustedBoundary },
                ]
            ),
            Is.EqualTo(
                "User assumption/trusted evidence declared for C.M: total=2, user=1, trusted=1; user-ids=[user], trusted-ids=[trusted]."
            )
        );
    }

    [TestCase(WorkerRunFailureReason.InfrastructureFailure, "worker.infrastructure")]
    [TestCase(WorkerRunFailureReason.BackendUnavailable, "backend.unavailable")]
    public void HostFallbackFailurePreservesTypedReasonAndErrorContext(WorkerRunFailureReason reason, string code)
    {
        ArgumentNullException.ThrowIfNull(code);

        var error = new WorkerProtocolError { Code = code, Message = "Original initialization failure." };
        var response = WorkerHost.Failure(reason, [error], new WorkerBudgets());
        var roundtrip = WorkerProtocolJson.DeserializeResponse(WorkerProtocolJson.SerializeResponse(response))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(WorkerProtocolJson.Validate(roundtrip).IsValid, Is.True);
            Assert.That(roundtrip.RunStatus, Is.EqualTo(WorkerRunStatus.Failed));
            Assert.That(roundtrip.FailureReason, Is.EqualTo(reason));
            Assert.That(roundtrip.Errors.Single().Message, Is.EqualTo(error.Message));
            Assert.That(roundtrip.Errors.Single().Code, Is.EqualTo(code));
            Assert.That(roundtrip.Manifest.Claims, Is.Empty);
            Assert.That(roundtrip.ClaimResults, Is.Empty);
        }
    }

    [Test]
    public async Task UnsafeRuntimeEnvironmentStopsBeforeArgumentParsing()
    {
        const string variable = "DOTNET_STARTUP_HOOKS";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "unreviewed-hook");
            Assert.That(await Program.Main([]), Is.EqualTo(125));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    [TestCase("missing")]
    [TestCase("unknown")]
    [TestCase("policy")]
    public async Task InvalidInvocationProducesUsageWithoutWritingEvidence(string invalid)
    {
        ArgumentNullException.ThrowIfNull(invalid);

        using var directory = new TempDirectory("sharpproof-direct-invalid-");
        ImmutableArray<string> arguments = invalid == "missing" ? [] : await ArgumentsAsync(directory.FullName);
        arguments = invalid switch
        {
            "unknown" => [.. arguments, "--unknown", "value"],
            "policy" => [.. arguments, "--verify-policy", "invalid"],
            _ => arguments,
        };

        Assert.That(
            await Program.RunMain(
                arguments,
                verify: null,
                validatePreflight: null,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.EqualTo(2)
        );
        Assert.That(File.Exists(Path.Combine(directory.FullName, "request.json")), Is.False);
        Assert.That(File.Exists(Path.Combine(directory.FullName, "result.json")), Is.False);
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task PreManifestTimeoutIsPromotedOnlyWhenItsRequestAuthorityIsValid(bool invalidAuthority, bool requireProven)
    {
        using var directory = new TempDirectory("sharpproof-pre-manifest-timeout-");
        var argumentBuilder = (await ArgumentsAsync(directory.FullName)).ToBuilder();
        if (requireProven)
        {
            argumentBuilder[argumentBuilder.IndexOf("--verify-policy") + 1] = "require-proven";
        }
        var arguments = argumentBuilder.ToImmutable();
        var versions = await Program.ExpectedVersionsAsync(TestContext.CurrentContext.CancellationToken);
        var exit = await Program.RunMain(
            arguments,
            (request, _) =>
                request is null
                    ? throw new System.ArgumentNullException(nameof(request))
                    : (
                        Task.FromResult(
                            WorkerResultAssembler.Create(
                                WorkerResultAssembler.EmptyInputHash,
                                WorkerResultAssembler.EmptyManifest(),
                                WorkerRunStatus.TimedOut,
                                WorkerRunFailureReason.None,
                                [],
                                [],
                                request.Budgets,
                                WorkerCacheStatus.Disabled,
                                1,
                                [
                                    new WorkerProtocolError
                                    {
                                        Code = WorkerProtocolErrorCodes.WorkerTimeout,
                                        Message = "Project timed out before preparation.",
                                    },
                                ],
                                invalidAuthority ? new string('0', 64) : WorkerProtocolJson.ComputeRequestHash(request),
                                versions
                            )
                        )
                    ),
            validatePreflight: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var response = WorkerProtocolJson.DeserializeResponse(
            await File.ReadAllTextAsync(Path.Combine(directory.FullName, "result.json"), TestContext.CurrentContext.CancellationToken)
        )!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                exit,
                Is.EqualTo(
                    invalidAuthority ? 3
                    : requireProven ? 6
                    : 0
                ),
                "RequireProven must reject incomplete project coverage."
            );
            Assert.That(response.RunStatus, Is.EqualTo(invalidAuthority ? WorkerRunStatus.Failed : WorkerRunStatus.TimedOut));
            Assert.That(
                response.FailureReason,
                Is.EqualTo(invalidAuthority ? WorkerRunFailureReason.MalformedResult : WorkerRunFailureReason.None)
            );
            Assert.That(response.InputHash, Is.Not.EqualTo(WorkerResultAssembler.EmptyInputHash));
            Assert.That(
                response.Errors.Select(static item => item.Code),
                invalidAuthority ? Does.Contain("worker.malformed_result") : Does.Contain(WorkerProtocolErrorCodes.WorkerTimeout)
            );
            if (!invalidAuthority)
            {
                Assert.That(response.Errors.Single().Message, Is.EqualTo("Project timed out before preparation."));
            }
        }
    }

    [Test]
    public async Task PublicationFailurePreservesTheValidPrivateResult()
    {
        using var directory = new TempDirectory("sharpproof-publication-failure-");
        var result = Path.Combine(directory.FullName, "published-result.json");
        Directory.CreateDirectory(result);
        var arguments = await ArgumentsAsync(directory.FullName);
        arguments =
        [
            .. arguments,
            "--publish-request",
            Path.Combine(directory.FullName, "published-request.json"),
            "--publish-result",
            result,
            "--publish-compiler-manifest",
            Path.Combine(directory.FullName, "published-manifest.json"),
        ];

        Assert.That(
            await Program.RunMain(
                arguments,
                verify: null,
                validatePreflight: null,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.EqualTo(3)
        );

        var response = WorkerProtocolJson.DeserializeResponse(
            await File.ReadAllTextAsync(Path.Combine(directory.FullName, "result.json"), TestContext.CurrentContext.CancellationToken)
        )!;

        Assert.That(WorkerProtocolJson.Validate(response).IsValid, Is.True);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        Assert.That(Directory.Exists(result), Is.True);
    }

    [Test]
    public async Task AggregateFailureIsPropagatedWithoutPublishingAResult()
    {
        using var directory = new TempDirectory("sharpproof-aggregate-failure-");
        var failure = new AggregateException("Cannot classify combined failures", new FormatException());

        await Assert.ThatAsync(
            async () =>
                await Program.RunMain(
                    await ArgumentsAsync(directory.FullName),
                    (_, _) => throw failure,
                    validatePreflight: null,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<AggregateException>().And.SameAs(failure)
        );
        Assert.That(File.Exists(Path.Combine(directory.FullName, "result.json")), Is.False);
    }

    [Test]
    public async Task DirectWorkerPublishesOneBoundRequestResultAndSarifSet()
    {
        using var directory = new TempDirectory("sharpproof-direct-publication-");
        var arguments = await ArgumentsAsync(directory.FullName);
        var publishedRequest = Path.Combine(directory.FullName, "published-request.json");
        var publishedResult = Path.Combine(directory.FullName, "published-result.json");
        var publishedManifest = Path.Combine(directory.FullName, "published-manifest.json");
        var sarif = Path.Combine(directory.FullName, "published.sarif");
        arguments =
        [
            .. arguments,
            "--publish-request",
            publishedRequest,
            "--publish-result",
            publishedResult,
            "--publish-compiler-manifest",
            publishedManifest,
            "--publish-sarif",
            sarif,
        ];
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "result.json"), "stale result", TestContext.CurrentContext.CancellationToken);

        using var output = new StringWriter();
        var originalOutput = Console.Out;
        try
        {
            Console.SetOut(output);
            Assert.That(
                await Program.RunMain(
                    arguments,
                    verify: null,
                    validatePreflight: null,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
                Is.Zero
            );
        }
        finally
        {
            Console.SetOut(originalOutput);
        }

        Assert.That(output.ToString(), Does.Contain("SharpProof results: run=Complete (None); selected callables=0, claims=0;"));
        Assert.That(output.ToString(), Does.Contain("Proven=0, Refuted=0, Unknown=0; incomplete callables=0, vacuous claims=0;"));
        Assert.That(output.ToString(), Does.Contain("SharpProof summary {"), "The structured summary remains available.");
        Assert.That(output.ToString(), Does.Contain("SharpProof evidence: request=" + publishedRequest));
        Assert.That(output.ToString(), Does.Contain("; result=" + publishedResult));
        Assert.That(output.ToString(), Does.Contain("; SARIF=" + sarif));

        var request = WorkerProtocolJson.DeserializeRequest(await File.ReadAllTextAsync(publishedRequest, TestContext.CurrentContext.CancellationToken))!;
        var response = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(publishedResult, TestContext.CurrentContext.CancellationToken))!;
        var manifestBytes = (await File.ReadAllBytesAsync(publishedManifest, TestContext.CurrentContext.CancellationToken)).ToImmutableArray();
        var artifact = CompilerManifestArtifactJson.Deserialize(
            Encoding.UTF8.GetString(manifestBytes.AsSpan()),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        )!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.CompilerManifest.Path, Is.EqualTo(publishedManifest));
            Assert.That(request.CompilerManifest.Sha256, Is.EqualTo(ArtifactDigest.Compute(manifestBytes)));
            Assert.That(
                WorkerProtocolJson
                    .ValidateForRequest(
                        response,
                        WorkerProtocolJson.ComputeRequestHash(request),
                        await Program.ComputeExpectedInputHashAsync(request, manifestBytes, TestContext.CurrentContext.CancellationToken),
                        artifact.Manifest,
                        request,
                        await Program.ExpectedVersionsAsync(TestContext.CurrentContext.CancellationToken)
                    )
                    .IsValid,
                Is.True
            );
            Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(response.Summary.CacheStatus, Is.EqualTo(WorkerCacheStatus.Disabled));
        }

        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(sarif, TestContext.CurrentContext.CancellationToken));

        Assert.That(
            document.RootElement.GetProperty("runs")[0].GetProperty("invocations")[0].GetProperty("executionSuccessful").GetBoolean(),
            Is.True
        );
    }

    [TestCase("infrastructure", WorkerRunFailureReason.InfrastructureFailure)]
    [TestCase("containment", WorkerRunFailureReason.ContainmentFailure)]
    [TestCase("platform", WorkerRunFailureReason.ContainmentFailure)]
    [TestCase("overflow", WorkerRunFailureReason.InvalidRequest)]
    [TestCase("malformed", WorkerRunFailureReason.MalformedResult)]
    public async Task LauncherFailuresReplaceStaleEvidenceWithBoundFailure(string failure, WorkerRunFailureReason expected)
    {
        ArgumentNullException.ThrowIfNull(failure);

        using var directory = new TempDirectory("sharpproof-direct-failure-");
        var arguments = await ArgumentsAsync(directory.FullName);
        var resultPath = Path.Combine(directory.FullName, "result.json");
        await File.WriteAllTextAsync(resultPath, "stale result", TestContext.CurrentContext.CancellationToken);
        var exit = await Program.RunMain(
            arguments,
            (_, _) =>
                failure switch
                {
                    "containment" => throw new IOException("cannot establish containment"),
                    "platform" => throw new PlatformNotSupportedException("unsupported host"),
                    "overflow" => throw new OverflowException("invalid combined budget"),
                    "infrastructure" => throw new FormatException("unexpected verifier state"),
                    _ => Task.FromResult(new WorkerVerifyResponse()),
                },
            validatePreflight: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var request = WorkerProtocolJson.DeserializeRequest(await File.ReadAllTextAsync(Path.Combine(directory.FullName, "request.json"), TestContext.CurrentContext.CancellationToken))!;
        var response = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(resultPath, TestContext.CurrentContext.CancellationToken))!;
        var bytes = (await File.ReadAllBytesAsync(Path.Combine(directory.FullName, "manifest.json"), TestContext.CurrentContext.CancellationToken)).ToImmutableArray();
        var artifact = CompilerManifestArtifactJson.Deserialize(
            Encoding.UTF8.GetString(bytes.AsSpan()),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        )!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exit, Is.Not.Zero);
            Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Failed));
            Assert.That(response.FailureReason, Is.EqualTo(expected));
            Assert.That(response.Errors, Has.Length.EqualTo(1));
            Assert.That(
                WorkerProtocolJson
                    .ValidateForRequest(
                        response,
                        WorkerProtocolJson.ComputeRequestHash(request),
                        await Program.ComputeExpectedInputHashAsync(request, bytes, TestContext.CurrentContext.CancellationToken),
                        artifact.Manifest,
                        request,
                        await Program.ExpectedVersionsAsync(TestContext.CurrentContext.CancellationToken)
                    )
                    .IsValid,
                Is.True
            );
        }
    }

    [Test]
    public async Task PreflightFailureWritesNoInvocationEvidence()
    {
        using var directory = new TempDirectory("sharpproof-direct-preflight-");
        var exit = await Program.RunMain(
            await ArgumentsAsync(directory.FullName),
            validatePreflight: static _ => throw new PlatformNotSupportedException("unsupported container"),
            verify: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exit, Is.EqualTo(125));
            Assert.That(File.Exists(Path.Combine(directory.FullName, "request.json")), Is.False);
            Assert.That(File.Exists(Path.Combine(directory.FullName, "result.json")), Is.False);
        }
    }

    [Test]
    public async Task WorkerHostRejectsInvalidRequestWithoutClaims()
    {
        var request = new WorkerVerifyRequest { Budgets = new WorkerBudgets { QueryRlimit = 0 } };
        var response = await WorkerHost.VerifyAsync(request, TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Failed));
            Assert.That(response.FailureReason, Is.EqualTo(WorkerRunFailureReason.InvalidRequest));
            Assert.That(response.Errors.Select(static item => item.Code), Does.Contain("budgets.rlimit"));
            Assert.That(response.Manifest.Claims, Is.Empty);
            Assert.That(response.ClaimResults, Is.Empty);
        }
    }

    private static async Task<ImmutableArray<string>> ArgumentsAsync(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        var manifest = new WorkerClaimManifest();
        WorkerProtocolJson.SealManifest(manifest);
        var artifact = new CompilerManifestArtifact
        {
            Features = WorkerFeatureSet.All,
            Compilation = new CompilerCompilationSnapshot { ProjectDirectory = directory },
            Manifest = manifest,
        };
        var artifactPath = Path.Combine(directory, "manifest.json");
        var token = TestContext.CurrentContext.CancellationToken;
        await File.WriteAllTextAsync(artifactPath, CompilerManifestArtifactJson.Serialize(artifact, cancellationToken: token), token);
        return
        [
            "verify",
            "--worker",
            typeof(SharpProofWorker).Assembly.Location,
            "--request",
            Path.Combine(directory, "request.json"),
            "--result",
            Path.Combine(directory, "result.json"),
            "--compiler-manifest",
            artifactPath,
            "--verify-policy",
            "advisory",
            "--assumption-policy",
            "allow",
            "--cache-enabled",
            "false",
        ];
    }
}
