using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Specs;
using SharpProof.Tool;
using SharpProof.Worker.Protocol;

namespace SharpProof.DeveloperExperience.Tests;

[TestFixture]
internal sealed class EvidenceSetCoverageTests
{
    [Test]
    public async Task ConstructorRequiresEveryEvidenceAuthority()
    {
        using var fixture = await StoredEvidenceFixture.CreateAsync();

        Assert.Throws<ArgumentNullException>(
            new Action(() =>
            {
                _ = new EvidenceSet(null!, fixture.Request, fixture.Artifact);
            })
        );
        Assert.Throws<ArgumentNullException>(
            new Action(() =>
            {
                _ = new EvidenceSet(fixture.Response, null!, fixture.Artifact);
            })
        );
        Assert.Throws<ArgumentNullException>(
            new Action(() =>
            {
                _ = new EvidenceSet(fixture.Response, fixture.Request, null!);
            })
        );
        Assert.That(fixture.Evidence.Response, Is.SameAs(fixture.Response));
        Assert.That(fixture.Evidence.Request, Is.SameAs(fixture.Request));
        Assert.That(fixture.Evidence.Artifact, Is.SameAs(fixture.Artifact));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task StoredEvidenceRoundTripsWithOptionalDescriptions(bool includeMetadata)
    {
        using var fixture = await StoredEvidenceFixture.CreateAsync(includeMetadata);
        var loaded = await EvidenceSet.LoadAsync(fixture.ResultPath, null, null, TestContext.CurrentContext.CancellationToken);

        Assert.That(loaded.Response.InputHash, Is.EqualTo(fixture.Response.InputHash));
        Assert.That(loaded.Request.CompilerManifest.Sha256, Is.EqualTo(fixture.Request.CompilerManifest.Sha256));
        Assert.That(loaded.Artifact.Manifest.Hash, Is.EqualTo(fixture.Artifact.Manifest.Hash));
        Assert.That(loaded.Response.ClaimResults[0].Presentation is not null, Is.EqualTo(includeMetadata));
    }

    [Test]
    public async Task ExplicitEvidencePathsAndOmittedResponseDescriptionsAreAccepted()
    {
        using var fixture = await StoredEvidenceFixture.CreateAsync();
        fixture.Response.ClaimResults = [fixture.Response.ClaimResults[0] with { Presentation = null, Diagnostic = null }];
        await fixture.SaveAsync();
        var loaded = await EvidenceSet.LoadAsync(
            fixture.ResultPath,
            fixture.RequestPath,
            fixture.ManifestPath,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(loaded.Response.ClaimResults[0].Presentation, Is.Null);
        Assert.That(loaded.Artifact.Callables[0].Presentation, Is.Not.Null);
    }

    [Test]
    public async Task InvalidPathsAndCancellationFailBeforeEvidenceIo()
    {
        var token = TestContext.CurrentContext.CancellationToken;

        await Assert.ThatAsync(async () => await EvidenceSet.LoadAsync(null!, null, null, token), Throws.TypeOf<ArgumentNullException>());
        await Assert.ThatAsync(async () => await EvidenceSet.LoadAsync("", null, null, token), Throws.TypeOf<ArgumentException>());
        await Assert.ThatAsync(async () => await EvidenceSet.LoadAsync(" ", null, null, token), Throws.TypeOf<ArgumentException>());
        await Assert.ThatAsync(
            async () => await EvidenceSet.LoadAsync("missing.json", " ", null, token),
            Throws.TypeOf<ArgumentException>()
        );
        await Assert.ThatAsync(
            async () => await EvidenceSet.LoadAsync("missing.json", null, " ", token),
            Throws.TypeOf<ArgumentException>()
        );

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThatAsync(
            async () => await EvidenceSet.LoadAsync("missing.json", null, null, cancellation.Token),
            Throws.TypeOf<OperationCanceledException>()
        );
    }

    [Test]
    public async Task ReadRequiresNonemptyBoundedRegularFilesAndStrictUtf8()
    {
        using var fixture = await StoredEvidenceFixture.CreateAsync();
        var token = TestContext.CurrentContext.CancellationToken;

        await Assert.ThatAsync(
            async () => await EvidenceSet.ReadBoundedAsync((string)null!, 4, token),
            Throws.TypeOf<ArgumentNullException>()
        );
        await Assert.ThatAsync(async () => await EvidenceSet.ReadBoundedAsync("", 4, token), Throws.TypeOf<ArgumentException>());
        await Assert.ThatAsync(
            async () => await EvidenceSet.ReadBoundedAsync(fixture.ResultPath, 0, token),
            Throws.TypeOf<ArgumentOutOfRangeException>()
        );
        await Assert.ThatAsync(
            async () => await EvidenceSet.ReadBoundedAsync(fixture.ResultPath, -1, token),
            Throws.TypeOf<ArgumentOutOfRangeException>()
        );
        await Assert.ThatAsync(
            async () => await EvidenceSet.ReadBoundedAsync(Path.Combine(fixture.Root, "missing"), 4, token),
            Throws.TypeOf<InvalidDataException>()
        );
        await Assert.ThatAsync(
            async () => await EvidenceSet.ReadBoundedAsync(fixture.Root, 4, token),
            Throws.TypeOf<InvalidDataException>()
        );

        var path = Path.Combine(fixture.Root, "bytes");
        await File.WriteAllBytesAsync(path, [], TestContext.CurrentContext.CancellationToken);

        await Assert.ThatAsync(async () => await EvidenceSet.ReadBoundedAsync(path, 4, token), Throws.TypeOf<InvalidDataException>());
        await File.WriteAllBytesAsync(path, [1, 2, 3, 4, 5], TestContext.CurrentContext.CancellationToken);

        await Assert.ThatAsync(async () => await EvidenceSet.ReadBoundedAsync(path, 4, token), Throws.TypeOf<InvalidDataException>());
        await File.WriteAllBytesAsync(path, [0xc3, 0x28], TestContext.CurrentContext.CancellationToken);

        await Assert.ThatAsync(async () => await EvidenceSet.ReadBoundedAsync(path, 4, token), Throws.TypeOf<DecoderFallbackException>());
    }

    [Test]
    public async Task SymlinkEvidenceIsRejectedBeforeOpeningItsTarget()
    {
        using var fixture = await StoredEvidenceFixture.CreateAsync();
        var path = Path.Combine(fixture.Root, "linked.json");
        File.CreateSymbolicLink(path, fixture.ResultPath);

        await Assert.ThatAsync(
            async () => await EvidenceSet.ReadBoundedAsync(path, 16 * 1024 * 1024, TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>()
        );
    }

    [Test]
    public async Task ExactByteLimitAndMultipleReadChunksPreserveContent()
    {
        using var fixture = await StoredEvidenceFixture.CreateAsync();
        var text = new string('a', 65_537) + "\u00e9";
        var path = Path.Combine(fixture.Root, "large.txt");
        await File.WriteAllTextAsync(path, text, new UTF8Encoding(false), TestContext.CurrentContext.CancellationToken);
        var bytes = Encoding.UTF8.GetByteCount(text);

        Assert.That(await EvidenceSet.ReadBoundedAsync(path, bytes, TestContext.CurrentContext.CancellationToken), Is.EqualTo(text));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task JsonNullIsRejectedAsMissingEvidence(bool result)
    {
        using var fixture = await StoredEvidenceFixture.CreateAsync();
        await File.WriteAllTextAsync(
            result ? fixture.ResultPath : fixture.RequestPath,
            "null",
            TestContext.CurrentContext.CancellationToken
        );

        await Assert.ThatAsync(
            async () => await fixture.LoadAsync(),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains(result ? "result is empty" : "request is empty")
        );
    }

    [Test]
    public async Task TypedRequestValidationPrecedesProvenanceUse()
    {
        using var fixture = await StoredEvidenceFixture.CreateAsync();
        await fixture.WriteRequestAsync(fixture.Request with { VerifyPolicy = WorkerVerifyPolicy.Unspecified });

        await Assert.ThatAsync(
            async () => await fixture.LoadAsync(),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("policy.verify")
        );
    }

    [Test]
    public async Task MissingSummaryIsValidationFailureInsteadOfNullDereference()
    {
        using var fixture = await StoredEvidenceFixture.CreateAsync();
        await fixture.WriteResponseAsync(fixture.Response with { Summary = null! });

        await Assert.ThatAsync(
            async () => await fixture.LoadAsync(),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("response.summary")
        );
    }

    [Test]
    public async Task ChangedArtifactBytesCannotReuseRecordedDigest()
    {
        using var fixture = await StoredEvidenceFixture.CreateAsync();
        await File.AppendAllTextAsync(fixture.ManifestPath, " ", TestContext.CurrentContext.CancellationToken);

        await Assert.ThatAsync(
            async () => await fixture.LoadAsync(),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("request digest")
        );
    }

    [Test]
    public async Task MatchingDigestCannotMakeMalformedArtifactAuthoritative()
    {
        using var fixture = await StoredEvidenceFixture.CreateAsync();
        var bytes = Encoding.UTF8.GetBytes("{}").ToImmutableArray();
        await File.WriteAllBytesAsync(fixture.ManifestPath, bytes.ToArray(), TestContext.CurrentContext.CancellationToken);
        await fixture.WriteRequestAsync(
            fixture.Request with
            {
                CompilerManifest = fixture.Request.CompilerManifest with { Sha256 = ArtifactDigest.Compute(bytes) },
            }
        );

        await Assert.ThatAsync(async () => await fixture.LoadAsync(), Throws.TypeOf<JsonException>());
    }

    [Test]
    public async Task RequestPolicyMutationCannotReuseOldResponseHash()
    {
        using var fixture = await StoredEvidenceFixture.CreateAsync();
        await fixture.WriteRequestAsync(fixture.Request with { VerifyPolicy = WorkerVerifyPolicy.RequireProven });

        await Assert.ThatAsync(
            async () => await fixture.LoadAsync(),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("response.request_mismatch")
        );
    }

    [Test]
    public async Task ValidlyShapedButWrongInputHashIsRejected()
    {
        using var fixture = await StoredEvidenceFixture.CreateAsync();
        await fixture.WriteResponseAsync(fixture.Response with { InputHash = new string('a', 64) });

        await Assert.ThatAsync(
            async () => await fixture.LoadAsync(),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("response.input_mismatch")
        );
    }

    [Test]
    public async Task ResponseManifestMustMatchCapturedArtifact()
    {
        using var fixture = await StoredEvidenceFixture.CreateAsync();
        var original = fixture.Response;
        var originalCallable = fixture.Artifact.Manifest.Callables[0];
        fixture.Artifact = fixture.Artifact with
        {
            Manifest = fixture.Artifact.Manifest with
            {
                Callables = [originalCallable with { ClaimIds = ["claim:changed"] }],
                Claims = [fixture.Artifact.Manifest.Claims[0] with { ClaimId = "claim:changed" }],
            },
        };
        await fixture.SaveAsync();
        await fixture.WriteResponseAsync(
            original with
            {
                InputHash = fixture.Response.InputHash,
                RequestHash = fixture.Response.RequestHash,
            }
        );

        await Assert.ThatAsync(
            async () => await fixture.LoadAsync(),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("response.manifest_mismatch")
        );
    }

    [TestCase("name")]
    [TestCase("parameters")]
    [TestCase("absent")]
    public async Task ResponsePresentationMustMatchCapturedDescription(string mutation)
    {
        ArgumentException.ThrowIfNullOrEmpty(mutation);

        using var fixture = await StoredEvidenceFixture.CreateAsync();
        if (mutation == "absent")
        {
            fixture.Artifact = fixture.Artifact with { Callables = [fixture.Artifact.Callables[0] with { Presentation = null }] };
        }
        else
        {
            var presentation = fixture.Response.ClaimResults[0].Presentation!;
            fixture.Response.ClaimResults =
            [
                fixture.Response.ClaimResults[0] with
                {
                    Presentation =
                        mutation == "name" ? presentation with { Name = "Other.Sample" } : presentation with { ParameterNames = ["other"] },
                },
            ];
        }
        await fixture.SaveAsync();

        await Assert.ThatAsync(
            async () => await fixture.LoadAsync(),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("presentation does not match")
        );
    }

    [Test]
    public async Task ResponseDiagnosticMustMatchCapturedOrigin()
    {
        using var fixture = await StoredEvidenceFixture.CreateAsync();
        fixture.Response.ClaimResults =
        [
            fixture.Response.ClaimResults[0] with
            {
                Diagnostic = fixture.Response.ClaimResults[0].Diagnostic! with { Code = "lowering.Other" },
            },
        ];
        await fixture.SaveAsync();

        await Assert.ThatAsync(
            async () => await fixture.LoadAsync(),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("diagnostic context does not match")
        );
    }

    [Test]
    public async Task DepthMismatchRejectsResultsThatDidNotReportTheMismatch()
    {
        using var fixture = await StoredEvidenceFixture.CreateAsync(artifactDepth: 63);

        await Assert.ThatAsync(
            async () => await fixture.LoadAsync(),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("expression-depth limit")
        );
    }

    [Test]
    public async Task StreamAdmissionRejectsInvalidBoundsAndStaleObservedLength()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        using var stream = new MemoryStream([1, 2]);

        await Assert.ThatAsync(
            async () => await EvidenceSet.ReadBoundedAsync((Stream)null!, 2, 4, token),
            Throws.TypeOf<ArgumentNullException>()
        );
        await Assert.ThatAsync(
            async () => await EvidenceSet.ReadBoundedAsync(stream, 2, 0, token),
            Throws.TypeOf<ArgumentOutOfRangeException>()
        );
        await Assert.ThatAsync(async () => await EvidenceSet.ReadBoundedAsync(stream, 0, 4, token), Throws.TypeOf<InvalidDataException>());
        await Assert.ThatAsync(async () => await EvidenceSet.ReadBoundedAsync(stream, 5, 4, token), Throws.TypeOf<InvalidDataException>());
        await Assert.ThatAsync(
            async () => await EvidenceSet.ReadBoundedAsync(stream, 3, 4, token),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("changed while opening")
        );
    }

    [TestCase(1, 2)]
    [TestCase(3, 2)]
    public async Task ChangedBytesDuringReadFailClosed(int actualLength, int observedLength)
    {
        using var stream = new ObservedLengthStream(new byte[actualLength], observedLength);

        await Assert.ThatAsync(
            async () => await EvidenceSet.ReadBoundedAsync(stream, observedLength, 4, TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("changed while reading")
        );
    }

    [Test]
    public async Task CancellationBetweenReadAndPublicationPreventsReturningEvidence()
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new ObservedLengthStream([65, 66], 2, cancellation.Cancel);

        await Assert.ThatAsync(
            async () => await EvidenceSet.ReadBoundedAsync(stream, 2, 4, cancellation.Token),
            Throws.TypeOf<OperationCanceledException>()
        );
    }

    [Test]
    public async Task StreamReaderReturnsExactEvidenceWithoutOwningTheStream()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("abc"));

        Assert.That(await EvidenceSet.ReadBoundedAsync(stream, 3, 3, TestContext.CurrentContext.CancellationToken), Is.EqualTo("abc"));
        Assert.That(stream.CanRead, Is.True);
    }

    private sealed class ObservedLengthStream(byte[] bytes, int observedLength, Action? afterRead = null)
        : MemoryStream(bytes ?? throw new ArgumentNullException(nameof(bytes)), writable: false)
    {
        public override long Length => observedLength;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            afterRead?.Invoke();
            return read;
        }
    }

    [Test]
    public async Task DifferentFailureReasonDoesNotExcuseDepthMismatch()
    {
        using var fixture = await StoredEvidenceFixture.CreateAsync(artifactDepth: 63, failedDepthMismatch: true);
        fixture.Response = fixture.Response with
        {
            FailureReason = WorkerRunFailureReason.InfrastructureFailure,
            Errors = [new() { Code = "worker.infrastructure", Message = "Other failure" }],
        };
        await fixture.SaveAsync();

        Assert.That(WorkerProtocolJson.Validate(fixture.Response).IsValid, Is.True);
        await Assert.ThatAsync(
            async () => await fixture.LoadAsync(),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("expression-depth limit")
        );
    }

    [Test]
    public async Task DepthMismatchFailureCannotCarryAnAcceptedProof()
    {
        using var fixture = await StoredEvidenceFixture.CreateAsync(artifactDepth: 63, failedDepthMismatch: true);
        fixture.Response.ClaimResults =
        [
            fixture.Response.ClaimResults[0] with
            {
                Outcome = WorkerClaimOutcome.Proven,
                Reason = WorkerClaimReason.None,
                Diagnostic = null,
            },
        ];
        await fixture.SaveAsync();

        Assert.That(WorkerProtocolJson.Validate(fixture.Response).IsValid, Is.True);
        await Assert.ThatAsync(
            async () => await fixture.LoadAsync(),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("expression-depth limit")
        );
    }

    [Test]
    public async Task RecordedDepthMismatchFailureRemainsExplainable()
    {
        using var fixture = await StoredEvidenceFixture.CreateAsync(artifactDepth: 63, failedDepthMismatch: true);
        var evidence = await fixture.LoadAsync();

        Assert.That(evidence.Response.FailureReason, Is.EqualTo(WorkerRunFailureReason.CompilerManifestMismatch));
        Assert.That(evidence.Response.ClaimResults[0].Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
    }
}

// A small, admitted compiler failure isolates evidence transport from compiler or solver execution.
internal sealed class StoredEvidenceFixture : IDisposable
{
    private StoredEvidenceFixture(bool includeMetadata, int artifactDepth, int requestDepth, bool failedDepthMismatch)
    {
        Root = Path.Combine(Path.GetTempPath(), "sharpproof-evidence-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        ManifestPath = Path.Combine(Root, "compiler-manifest.json");
        RequestPath = Path.Combine(Root, "request.json");
        ResultPath = Path.Combine(Root, "result.json");
        var location = new WorkerSourceLocation
        {
            Path = "Evidence.cs",
            Start = 0,
            Length = 1,
            Line = 1,
            Column = 1,
        };
        var manifest = new WorkerClaimManifest
        {
            Callables =
            [
                new()
                {
                    CallableId = "M:Evidence.Sample(System.Int32)",
                    ClaimIds = ["claim:captured"],
                    SelectedFeatures = [WorkerSelectedFeature.Contracts],
                    SelectionReasons = [WorkerSelectionReason.DiscoveredPostcondition],
                    Location = location,
                },
            ],
            Claims =
            [
                new()
                {
                    ClaimId = "claim:captured",
                    CallableId = "M:Evidence.Sample(System.Int32)",
                    Kind = WorkerClaimKind.Postcondition,
                    Evidence = WorkerClaimEvidence.DirectClause,
                    Location = location,
                },
            ],
        };
        WorkerProtocolJson.SealManifest(manifest);
        var presentation = includeMetadata ? new WorkerCallablePresentation { Name = "Evidence.Sample", ParameterNames = ["value"] } : null;
        var diagnostic = includeMetadata ? new WorkerDiagnosticContext { Code = "lowering.Unsupported", Location = location } : null;
        Artifact = new CompilerManifestArtifact
        {
            Features = WorkerFeatureSet.Contracts,
            MaximumExpressionDepth = artifactDepth,
            Manifest = manifest,
            Compilation = new()
            {
                ProjectDirectory = Root,
                AssemblyName = "EvidenceFixture",
                AssemblyIdentity = "EvidenceFixture, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
                TargetFramework = "net10.0",
            },
            Callables =
            [
                new()
                {
                    CallableId = manifest.Callables[0].CallableId,
                    FailureReason = WorkerClaimReason.UnsupportedCallable,
                    Presentation = presentation,
                    Diagnostic = diagnostic,
                },
            ],
        };
        Request = new WorkerVerifyRequest
        {
            CompilerManifest = new() { Path = ManifestPath, Sha256 = WorkerProtocolVersions.EmptySha256 },
            Cache = new() { Enabled = false },
            Budgets = new() { MaximumExpressionDepth = requestDepth },
        };
        var versions = new WorkerVersionSummary
        {
            WorkerVersion = "fixture-worker",
            ApiSpecVersion = "fixture-api",
            WorkerBinarySha256 = new string('1', 64),
            ApiSpecContentSha256 = new string('2', 64),
        };
        Response = WorkerResultAssembler.CreateIncomplete(
            WorkerProtocolVersions.EmptySha256,
            WorkerProtocolVersions.EmptySha256,
            manifest,
            Request.Budgets,
            failedDepthMismatch ? WorkerRunStatus.Failed : WorkerRunStatus.Complete,
            failedDepthMismatch ? WorkerRunFailureReason.CompilerManifestMismatch : WorkerRunFailureReason.None,
            failedDepthMismatch ? WorkerCallableCoverageReason.InfrastructureFailure : WorkerCallableCoverageReason.UnsupportedCallable,
            failedDepthMismatch ? WorkerClaimReason.InfrastructureFailure : WorkerClaimReason.UnsupportedCallable,
            failedDepthMismatch
                ?
                [
                    new WorkerProtocolError
                    {
                        Code = "compiler_manifest.options",
                        Message = "Captured expression depth differs from the request.",
                    },
                ]
                : [],
            versions
        );
        Response.ClaimResults = [Response.ClaimResults[0] with { Presentation = presentation, Diagnostic = diagnostic }];
    }

    internal static async Task<StoredEvidenceFixture> CreateAsync(
        bool includeMetadata = true,
        int artifactDepth = 64,
        int requestDepth = 64,
        bool failedDepthMismatch = false
    )
    {
        var fixture = new StoredEvidenceFixture(includeMetadata, artifactDepth, requestDepth, failedDepthMismatch);
        try
        {
            await fixture.SaveAsync();
            var validation = WorkerProtocolJson.Validate(fixture.Response);
            Assert.That(validation.IsValid, Is.True, string.Join(", ", validation.Errors.Select(static error => error.Code)));
            return fixture;
        }
        catch
        {
            fixture.Dispose();
            throw;
        }
    }

    internal string Root { get; }
    internal string ManifestPath { get; }
    internal string RequestPath { get; }
    internal string ResultPath { get; }
    internal CompilerManifestArtifact Artifact { get; set; }
    internal WorkerVerifyRequest Request { get; set; }
    internal WorkerVerifyResponse Response { get; set; }
    internal EvidenceSet Evidence => new(Response, Request, Artifact);

    internal async Task SaveAsync()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        WorkerProtocolJson.SealManifest(Artifact.Manifest);
        var json = CompilerManifestArtifactJson.Serialize(Artifact, token);
        await File.WriteAllTextAsync(ManifestPath, json, token);
        Request = Request with
        {
            CompilerManifest = Request.CompilerManifest with
            {
                Path = ManifestPath,
                Sha256 = ArtifactDigest.Compute(Encoding.UTF8.GetBytes(json).ToImmutableArray()),
            },
        };
        var versions = Response.Summary.Versions;
        Response = Response with
        {
            Manifest = Artifact.Manifest,
            RequestHash = WorkerProtocolJson.ComputeRequestHash(Request),
            InputHash = CompilerArtifactInputHash.Compute(
                Request,
                Request.CompilerManifest.Sha256,
                "SharpProof.Worker",
                versions.WorkerVersion,
                versions.WorkerBinarySha256,
                ApiSpecTable.DefaultTableIdentity,
                versions.ApiSpecVersion,
                versions.ApiSpecContentSha256
            ),
            Summary = Response.Summary with { Budgets = Request.Budgets },
        };
        await WriteRequestAsync(Request);
        await WriteResponseAsync(Response);
    }

    internal Task<EvidenceSet> LoadAsync()
    {
        return EvidenceSet.LoadAsync(ResultPath, RequestPath, ManifestPath, TestContext.CurrentContext.CancellationToken);
    }

    internal Task WriteRequestAsync(WorkerVerifyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return File.WriteAllTextAsync(
            RequestPath,
            WorkerProtocolJson.SerializeRequest(request),
            TestContext.CurrentContext.CancellationToken
        );
    }

    internal Task WriteResponseAsync(WorkerVerifyResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return File.WriteAllTextAsync(
            ResultPath,
            JsonSerializer.Serialize(response, WorkerProtocolJson.SharedOptions),
            TestContext.CurrentContext.CancellationToken
        );
    }

    public void Dispose()
    {
        Directory.Delete(Root, recursive: true);
    }
}
