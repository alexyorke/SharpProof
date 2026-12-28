using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.BuildTasks;
using SharpProof.Host;
using SharpProof.Worker;
using SharpProof.Worker.Launcher;
using SharpProof.Worker.Protocol;

namespace SharpProof.Package.Test;

[TestFixture]
public sealed class BuildTaskTests
{
    [TestCase("SP0047", "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0047")]
    [TestCase("SP0051", "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0051")]
    [TestCase("SPB030", "")]
    [TestCase("SP00X1", "")]
    [TestCase("", "")]
    public void VerifierDiagnosticsLinkToTheirDocumentationSection(string code, string expected)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(expected);

        Assert.That(RunVerifier.HelpLink(code), Is.EqualTo(expected));
    }

    [Test]
    public void PresentPathVectorsRejectDefaultAndPreserveNonblankOrderAndDuplicates()
    {
        var failure = Assert.Throws<ArgumentNullException>((Action)(() => PresentPathsProbe.Capture(default)));
        Assert.That(failure!.ParamName, Is.EqualTo("paths"));
        Assert.That(PresentPathsProbe.Capture(ImmutableArray<string?>.Empty), Is.Empty);

        ImmutableArray<string?> paths = [null, "", " ", " a ", "b", "a", "b"];

        Assert.That(PresentPathsProbe.Capture(paths), Is.EqualTo(ImmutableArray.Create(" a ", "b", "a", "b")));
        Assert.That(paths, Has.Length.EqualTo(7));
    }

    private abstract class PresentPathsProbe : CancelableBuildTask
    {
        internal static ImmutableArray<string> Capture(ImmutableArray<string?> paths)
        {
            return Present(paths);
        }
    }

    private static readonly string DotNetHost = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";

    [TestCase("declared")]
    [TestCase("declared-leaf")]
    [TestCase("launch")]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task RuntimePublicationRejectsBeforeRewritingInvocationArguments(string workerIdentity)
    {
        System.ArgumentNullException.ThrowIfNull(workerIdentity);

        using var directory = new TempDirectory("sharpproof-publication-runtime-");
        var runtime = Path.Combine(directory.FullName, "runtime");
        Directory.CreateDirectory(runtime);
        var worker = Path.Combine(runtime, "worker.dll");
        var companion = Path.Combine(runtime, "worker.deps.json");
        await File.WriteAllTextAsync(worker, "preserved worker", TestContext.CurrentContext.CancellationToken);
        await File.WriteAllTextAsync(companion, "preserved companion", TestContext.CurrentContext.CancellationToken);
        var declared = worker;
        if (workerIdentity == "declared-leaf")
        {
            var alias = Path.Combine(directory.FullName, "alias");
            Directory.CreateDirectory(alias);
            declared = Path.Combine(alias, "worker.dll");
            File.CreateSymbolicLink(declared, worker);
        }
        var arguments = ImmutableArray.CreateBuilder<string>();
        arguments.AddRange(
            (ImmutableArray<string>)
                [
                    workerIdentity == "launch" ? worker : "verify",
                    "--request",
                    Path.Combine(directory.FullName, "request.json"),
                    "--result",
                    Path.Combine(directory.FullName, "result.json"),
                    "--publish-request",
                    Path.Combine(directory.FullName, "published-request.json"),
                    "--publish-result",
                    companion,
                    "--publish-compiler-manifest",
                    Path.Combine(directory.FullName, "manifest.json"),
                ]
        );
        if (workerIdentity != "launch")
        {
            arguments.AddRange((ImmutableArray<string>)["--worker", declared]);
        }
        var expectedArguments = arguments.ToImmutable();
        var invocation = expectedArguments.ToArray();
        Action prepare = () =>
        {
            VerificationPublication.Prepare(invocation, directory.FullName);
        };

        Assert.That(prepare, Throws.ArgumentException);
        Assert.That(invocation, Is.EqualTo(expectedArguments));
        Assert.That(await File.ReadAllTextAsync(worker, TestContext.CurrentContext.CancellationToken), Is.EqualTo("preserved worker"));
        Assert.That(
            await File.ReadAllTextAsync(companion, TestContext.CurrentContext.CancellationToken),
            Is.EqualTo("preserved companion")
        );
    }

    [Test]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task PublicationAliasesThroughDirectoriesRejectBeforeChangingStableFiles()
    {
        using var directory = new TempDirectory("sharpproof-publication-alias-");
        var stable = Path.Combine(directory.FullName, "stable");
        Directory.CreateDirectory(stable);
        var alias = Path.Combine(directory.FullName, "alias");
        Directory.CreateSymbolicLink(alias, stable);
        var request = Path.Combine(stable, "request.json");
        await File.WriteAllTextAsync(request, "baseline", TestContext.CurrentContext.CancellationToken);
        string[] arguments =
        [
            "verify",
            "--request",
            Path.Combine(directory.FullName, "private-request.json"),
            "--result",
            Path.Combine(directory.FullName, "private-result.json"),
            "--publish-request",
            request,
            "--publish-result",
            Path.Combine(alias, "request.json"),
            "--publish-compiler-manifest",
            Path.Combine(stable, "manifest.json"),
        ];
        Action prepare = () =>
        {
            VerificationPublication.Prepare(arguments, directory.FullName);
        };

        Assert.That(prepare, Throws.ArgumentException);
        Assert.That(await File.ReadAllTextAsync(request, TestContext.CurrentContext.CancellationToken), Is.EqualTo("baseline"));
        Assert.That(File.Exists(Path.Combine(stable, "manifest.json")), Is.False);
    }

    [TestCase("publish")]
    [TestCase("invalidate")]
    [TestCase("reset")]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task PublicationValidationKeepsCooperatingWritersAndDeletesOutsideTheLease(string competingAction)
    {
        System.ArgumentNullException.ThrowIfNull(competingAction);

        using var directory = new TempDirectory("sharpproof-publication-lease-");
        var stable = Path.Combine(directory.FullName, "stable");
        Directory.CreateDirectory(stable);
        var request = Path.Combine(stable, "request.json");
        var result = Path.Combine(stable, "result.json");
        var manifest = Path.Combine(stable, "manifest.json");
        var sarif = Path.Combine(stable, "result.sarif");
        ImmutableArray<string> stablePaths = [request, result, manifest, sarif];
        var (first, _) = await PreparePublicationAsync(directory.FullName, "first", 'a', stablePaths);
        var (second, _) = await PreparePublicationAsync(directory.FullName, "second", 'b', stablePaths);
        var promoted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var firstRun = first.PublishAsync(deadline.Token, () =>
        {
            promoted.SetResult();
            return release.Task.WaitAsync(TimeSpan.FromSeconds(10), deadline.Token);
        });
        System.Threading.Tasks.Task? competing = null;
        try
        {
            var reachedPromotion = promoted.Task.WaitAsync(TimeSpan.FromSeconds(10), deadline.Token);
            var ready = await System.Threading.Tasks.Task.WhenAny(firstRun, reachedPromotion);
            if (ready == firstRun)
            {
                await firstRun;
            }
            await reachedPromotion;
            async System.Threading.Tasks.Task CompeteAsync()
            {
                if (competingAction == "publish")
                {
                    await second.PublishAsync(deadline.Token);
                }
                else if (competingAction == "reset")
                {
                    var task = new ResetPublishedVerification
                    {
                        BuildEngine = new RecordingBuildEngine(),
                        RequestPath = request,
                        ResultPath = result,
                        ManifestPath = manifest,
                        SarifPath = sarif,
                    };
                    Assert.That(await task.ExecuteAsync(deadline.Token), Is.True);
                }
                else
                {
                    var task = new InvalidatePublishedResult
                    {
                        BuildEngine = new RecordingBuildEngine(),
                        ProjectDirectory = directory.FullName,
                        RequestPath = request,
                        ResultPath = result,
                        ManifestPath = manifest,
                        SarifPath = sarif,
                        WorkerPath = Path.Combine(directory.FullName, "runtime", "worker.dll"),
                        LauncherPath = Path.Combine(directory.FullName, "runtime", "launcher.dll"),
                        WorkerProtocolPath = Path.Combine(directory.FullName, "runtime", "protocol.dll"),
                    };
                    Assert.That(await task.ExecuteAsync(deadline.Token), Is.True);
                }
            }
            competing = CompeteAsync();
            await System.Threading.Tasks.Task.Delay(100, deadline.Token);
            Assert.That(competing.IsCompleted, Is.False, "A competing operation must wait until the first invocation validates.");
            Assert.That(
                WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(result))!.InputHash,
                Is.EqualTo(new string('a', 64))
            );
        }
        finally
        {
            release.SetResult();
        }
        await firstRun;
        if (competing != null)
        {
            await competing;
        }
        if (competingAction == "publish")
        {
            await ValidatePublishedVerificationResult.ValidateFilesAsync(
                request,
                result,
                manifest,
                sarif,
                Path.Combine(directory.FullName, "second", "result.json"),
                deadline.Token
            );
            Assert.That(
                WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(result))!.InputHash,
                Is.EqualTo(new string('b', 64))
            );
        }
        else
        {
            Assert.That(File.Exists(result), Is.False);
            Assert.That(File.Exists(sarif), Is.False);
            Assert.That(File.Exists(request), Is.EqualTo(competingAction == "invalidate"));
            Assert.That(File.Exists(manifest), Is.EqualTo(competingAction == "invalidate"));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void PublicationEvidenceMessageUsesResolvedStablePathsAndOptionalSarif(bool includeSarif)
    {
        using var directory = new TempDirectory("sharpproof-publication-message-");
        var arguments = ImmutableArray.CreateBuilder<string>();
        arguments.AddRange(
            (ImmutableArray<string>)
                [
                    "verify",
                    "--request",
                    "private-request.json",
                    "--result",
                    "private-result.json",
                    "--publish-request",
                    "request.json",
                    "--publish-result",
                    "result.json",
                    "--publish-compiler-manifest",
                    "manifest.json",
                ]
        );
        if (includeSarif)
        {
            arguments.Add("--publish-sarif");
            arguments.Add("report.sarif");
        }
        var expectedArguments = arguments.ToImmutable();
        var invocation = expectedArguments.ToArray();
        var publication = VerificationPublication.Prepare(invocation, directory.FullName)!;
        var expected =
            "SharpProof evidence: request="
            + Path.Combine(directory.FullName, "request.json")
            + "; result="
            + Path.Combine(directory.FullName, "result.json")
            + "; compiler manifest="
            + Path.Combine(directory.FullName, "manifest.json")
            + (includeSarif ? "; SARIF=" + Path.Combine(directory.FullName, "report.sarif") : string.Empty);

        Assert.That(publication.PublishedEvidenceMessage(), Is.EqualTo(expected));
        Assert.That(invocation, Has.Some.Contains("publication-"));
    }

    private static async System.Threading.Tasks.Task<(VerificationPublication Plan, string[] Arguments)> PreparePublicationAsync(
        string root,
        string name,
        char inputIdentity,
        ImmutableArray<string> stablePaths
    )
    {
        if (stablePaths.IsDefault)
        {
            throw new ArgumentNullException(nameof(stablePaths));
        }
        System.ArgumentNullException.ThrowIfNull(name);
        System.ArgumentNullException.ThrowIfNull(root);
        var invocation = Path.Combine(root, name);
        Directory.CreateDirectory(invocation);
        string[] arguments =
        [
            "verify",
            "--request",
            Path.Combine(invocation, "request.json"),
            "--result",
            Path.Combine(invocation, "result.json"),
            "--publish-request",
            stablePaths[0],
            "--publish-result",
            stablePaths[1],
            "--publish-compiler-manifest",
            stablePaths[2],
            "--publish-sarif",
            stablePaths[3],
        ];
        var plan = VerificationPublication.Prepare(arguments, root)!;
        Assert.That(arguments[2], Is.EqualTo(Path.Combine(invocation, "request.json")));
        Assert.That(arguments[4], Is.EqualTo(Path.Combine(invocation, "result.json")));
        var preparedManifest = arguments[10];
        Directory.CreateDirectory(Path.GetDirectoryName(preparedManifest)!);
        await File.WriteAllTextAsync(preparedManifest, "{}", TestContext.CurrentContext.CancellationToken);
        var inputManifest = Path.Combine(invocation, "input-manifest.json");
        await File.WriteAllTextAsync(inputManifest, "{}", TestContext.CurrentContext.CancellationToken);
        var boundRequest = new WorkerVerifyRequest
        {
            CompilerManifest = new WorkerFileReference
            {
                Path = inputManifest,
                Sha256 = await WorkerProtocolJson.ComputeCompilerManifestSha256Async(
                    inputManifest,
                    TestContext.CurrentContext.CancellationToken
                ),
            },
        };
        var declarations = new WorkerClaimManifest();
        WorkerProtocolJson.SealManifest(declarations);
        var response = new WorkerVerifyResponse
        {
            InputHash = new string(inputIdentity, 64),
            Manifest = declarations,
            RequestHash = WorkerProtocolJson.ComputeRequestHash(boundRequest),
            RunStatus = WorkerRunStatus.Complete,
            FailureReason = WorkerRunFailureReason.None,
            Summary = new WorkerVerificationSummary
            {
                CacheStatus = WorkerCacheStatus.Miss,
                Budgets = boundRequest.Budgets,
                Versions = new WorkerVersionSummary { WorkerVersion = "publication-test", ApiSpecVersion = "publication-test" },
            },
        };
        await File.WriteAllTextAsync(
            arguments[2],
            WorkerProtocolJson.SerializeRequest(boundRequest),
            TestContext.CurrentContext.CancellationToken
        );
        await File.WriteAllTextAsync(
            arguments[4],
            WorkerProtocolJson.SerializeResponse(response),
            TestContext.CurrentContext.CancellationToken
        );
        {
            boundRequest = boundRequest with { CompilerManifest = boundRequest.CompilerManifest with { Path = preparedManifest } };
        }
        {
            response = response with { RequestHash = WorkerProtocolJson.ComputeRequestHash(boundRequest) };
        }
        await File.WriteAllTextAsync(
            arguments[6],
            WorkerProtocolJson.SerializeRequest(boundRequest),
            TestContext.CurrentContext.CancellationToken
        );
        await File.WriteAllTextAsync(
            arguments[8],
            WorkerProtocolJson.SerializeResponse(response),
            TestContext.CurrentContext.CancellationToken
        );
        await File.WriteAllTextAsync(arguments[12], "{\"version\":\"2.1.0\",\"runs\":[{}]}", TestContext.CurrentContext.CancellationToken);
        return (plan, arguments);
    }

    [TestCase("policy")]
    [TestCase("budget")]
    [TestCase("private-hash")]
    [TestCase("private-budget")]
    [TestCase("private-result-invalid")]
    [TestCase("published-request-invalid")]
    [TestCase("sarif-version")]
    [TestCase("sarif-runs")]
    [TestCase("manifest-hash")]
    [TestCase("published-result-version")]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task PreparedPublicationCannotSubstituteItsPrivateInvocation(string change)
    {
        System.ArgumentNullException.ThrowIfNull(change);

        using var directory = new TempDirectory("sharpproof-publication-binding-");
        var stableDirectory = Path.Combine(directory.FullName, "stable");
        Directory.CreateDirectory(stableDirectory);
        ImmutableArray<string> stable =
        [
            Path.Combine(stableDirectory, "request.json"),
            Path.Combine(stableDirectory, "result.json"),
            Path.Combine(stableDirectory, "manifest.json"),
            Path.Combine(stableDirectory, "result.sarif"),
        ];
        var (plan, arguments) = await PreparePublicationAsync(directory.FullName, "private", 'a', stable);
        foreach (var path in stable)
        {
            await File.WriteAllTextAsync(path, "baseline", TestContext.CurrentContext.CancellationToken);
        }
        var request = WorkerProtocolJson.DeserializeRequest(
            await File.ReadAllTextAsync(arguments[6], TestContext.CurrentContext.CancellationToken)
        )!;
        var response = WorkerProtocolJson.DeserializeResponse(
            await File.ReadAllTextAsync(arguments[8], TestContext.CurrentContext.CancellationToken)
        )!;
        var privateResponse = WorkerProtocolJson.DeserializeResponse(
            await File.ReadAllTextAsync(arguments[4], TestContext.CurrentContext.CancellationToken)
        )!;
        if (change == "policy")
        {
            {
                request = request with { VerifyPolicy = WorkerVerifyPolicy.RequireProven };
            }
        }
        else if (change == "budget")
        {
            request.Budgets.MethodRlimit++;
        }
        else if (change == "private-hash")
        {
            {
                privateResponse = privateResponse with { RequestHash = new string('0', 64) };
            }
        }
        else if (change == "private-result-invalid")
        {
            {
                privateResponse = privateResponse with { InputHash = "invalid" };
            }
        }
        else if (change == "published-request-invalid")
        {
            {
                request = request with { CompilerManifest = request.CompilerManifest with { Sha256 = "invalid" } };
            }
        }
        else if (change is "sarif-version" or "sarif-runs")
        {
            await File.WriteAllTextAsync(
                arguments[12],
                change == "sarif-version" ? "{\"version\":\"2.0.0\",\"runs\":[{}]}" : "{\"version\":\"2.1.0\",\"runs\":[]}",
                TestContext.CurrentContext.CancellationToken
            );
        }
        else if (change == "manifest-hash")
        {
            await File.WriteAllTextAsync(arguments[10], "{\"changed\":true}", TestContext.CurrentContext.CancellationToken);
        }
        else if (change == "published-result-version")
        {
            {
                response = response with
                {
                    Summary = response.Summary with
                    {
                        Versions = response.Summary.Versions with { WorkerVersion = "different-invocation" },
                    },
                };
            }
        }
        else
        {
            response.Summary.Budgets.MethodRlimit++;
            privateResponse.Summary.Budgets.MethodRlimit++;
        }
        {
            response = response with { RequestHash = WorkerProtocolJson.ComputeRequestHash(request) };
        }
        await File.WriteAllTextAsync(
            arguments[6],
            WorkerProtocolJson.SerializeRequest(request),
            TestContext.CurrentContext.CancellationToken
        );
        await File.WriteAllTextAsync(
            arguments[8],
            WorkerProtocolJson.SerializeResponse(response),
            TestContext.CurrentContext.CancellationToken
        );
        await File.WriteAllTextAsync(
            arguments[4],
            WorkerProtocolJson.SerializeResponse(privateResponse),
            TestContext.CurrentContext.CancellationToken
        );

        await Assert.ThatAsync(
            () => plan.PublishAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>()
        );
        foreach (var path in stable)
        {
            Assert.That(await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken), Is.EqualTo("baseline"));
        }
    }

    [Test]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task CanceledPublicationWaitDoesNotDisturbItsOwnerOrPublish()
    {
        using var directory = new TempDirectory("sharpproof-publication-cancel-");
        var path = Path.Combine(directory.FullName, "result.json");
        using var held = await PublicationLease.AcquireAsync([path], TestContext.CurrentContext.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        var waiting = PublicationLease.AcquireAsync([path], cancellation.Token);
        await cancellation.CancelAsync();
        Func<System.Threading.Tasks.Task> canceled = async () =>
        {
            using var acquired = await waiting;
        };

        await Assert.ThatAsync(canceled, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(File.Exists(path), Is.False);
    }

    [Test]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task PublicationLeaseAllowsPublicationAndReacquisition()
    {
        using var directory = new TempDirectory("sharpproof-publication-sync-");
        var path = Path.Combine(directory.FullName, "result.json");
        using (await PublicationLease.AcquireAsync([path], TestContext.CurrentContext.CancellationToken))
        {
            await PublicationFile.WriteUtf8Async(path, "published", TestContext.CurrentContext.CancellationToken);
            Assert.That(await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken), Is.EqualTo("published"));
        }
        using var nextOwner = await PublicationLease.AcquireAsync([path], TestContext.CurrentContext.CancellationToken);

        Assert.That(await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken), Is.EqualTo("published"));
    }

    [TestCase(0)]
    [TestCase(5)]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task PublicationLeaseRejectsMemberCountsOutsideThePublicationBoundary(int count)
    {
        using var directory = new TempDirectory("sharpproof-publication-count-");
        var paths = Enumerable.Range(0, count).Select(index => Path.Combine(directory.FullName, $"member-{index}.json")).ToImmutableArray();

        await Assert.ThatAsync(
            async () => await PublicationLease.AcquireAsync(paths, TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<ArgumentException>().With.Property("ParamName").EqualTo("paths")
        );
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.EnumerateFiles(directory.FullName), Is.Empty);
        }
    }

    [TestCase("missing")]
    [TestCase("malformed")]
    [TestCase("stale-request")]
    [TestCase("complete-without-payload")]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task PublishedResultValidatorRejectsInvalidEvidence(string kind)
    {
        System.ArgumentNullException.ThrowIfNull(kind);

        using var directory = new TempDirectory("sharpproof-result-binding-");
        var manifest = Path.Combine(directory.FullName, "compiler-manifest.json");
        var request = Path.Combine(directory.FullName, "request.json");
        var result = Path.Combine(directory.FullName, "result.json");
        await File.WriteAllTextAsync(manifest, "{}", TestContext.CurrentContext.CancellationToken);
        var manifestHash = Convert.ToHexString(
            SHA256.HashData(await File.ReadAllBytesAsync(manifest, TestContext.CurrentContext.CancellationToken))
        );
        var requestJson = JsonSerializer.Serialize(
            new
            {
                protocolVersion = WorkerProtocolVersions.Current,
                compilerManifest = new { path = manifest, sha256 = manifestHash },
                budgets = new { },
                cache = new { },
                verifyPolicy = "Advisory",
                assumptionPolicy = "Allow",
            }
        );
        await File.WriteAllTextAsync(request, requestJson, TestContext.CurrentContext.CancellationToken);
        if (kind == "malformed")
        {
            await File.WriteAllTextAsync(result, "not json", TestContext.CurrentContext.CancellationToken);
        }
        else if (kind == "stale-request")
        {
            await File.WriteAllTextAsync(
                result,
                JsonSerializer.Serialize(
                    new
                    {
                        protocolVersion = WorkerProtocolVersions.Current,
                        requestHash = new string('0', 64),
                        inputHash = new string('1', 64),
                        runStatus = "Complete",
                    }
                ),
                TestContext.CurrentContext.CancellationToken
            );
        }
        else if (kind == "complete-without-payload")
        {
            var requestHash = Convert.ToHexString(
                SHA256.HashData(await File.ReadAllBytesAsync(request, TestContext.CurrentContext.CancellationToken))
            );
            await File.WriteAllTextAsync(
                result,
                JsonSerializer.Serialize(
                    new
                    {
                        protocolVersion = WorkerProtocolVersions.Current,
                        requestHash,
                        inputHash = new string('z', 64),
                        runStatus = "Complete",
                    }
                ),
                TestContext.CurrentContext.CancellationToken
            );
        }

        var engine = new RecordingBuildEngine();
        var task = new ValidatePublishedVerificationResult
        {
            BuildEngine = engine,
            RequestPath = request,
            ResultPath = result,
            ManifestPath = manifest,
        };

        Assert.That(task.Execute(), Is.False);
        Assert.That(engine.Errors, Is.Not.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task PublishedResultValidatorBindsResultToPrivateInvocation(bool publishedMatchesInvocation)
    {
        using var directory = new TempDirectory("sharpproof-result-invocation-binding-");
        var manifestPath = Path.Combine(directory.FullName, "compiler-manifest.json");
        var requestPath = Path.Combine(directory.FullName, "request.json");
        var resultPath = Path.Combine(directory.FullName, "result.json");
        var invocationResultPath = Path.Combine(directory.FullName, "invocation-result.json");
        var manifestBytes = ImmutableArray.Create<byte>("{}"u8);
        await File.WriteAllBytesAsync(manifestPath, manifestBytes.AsMemory(), TestContext.CurrentContext.CancellationToken);
        var request = new WorkerVerifyRequest
        {
            CompilerManifest = new WorkerFileReference { Path = manifestPath, Sha256 = WorkerProtocolJson.ComputeSha256(manifestBytes) },
        };
        var responseManifest = new WorkerClaimManifest();
        WorkerProtocolJson.SealManifest(responseManifest);

        WorkerVerifyResponse CreateResponse(char inputHashCharacter)
        {
            return new WorkerVerifyResponse
            {
                RequestHash = WorkerProtocolJson.ComputeRequestHash(request),
                InputHash = new string(inputHashCharacter, 64),
                Manifest = responseManifest,
                RunStatus = WorkerRunStatus.Complete,
                FailureReason = WorkerRunFailureReason.None,
                Summary = new WorkerVerificationSummary
                {
                    CacheStatus = WorkerCacheStatus.Miss,
                    Versions = new WorkerVersionSummary { WorkerVersion = "build-task-test", ApiSpecVersion = "build-task-test" },
                    Budgets = request.Budgets,
                },
            };
        }

        var invocationResponse = CreateResponse('a');
        var publishedResponse = CreateResponse(publishedMatchesInvocation ? 'a' : 'b');

        Assert.That(WorkerProtocolJson.Validate(request).IsValid, Is.True);
        Assert.That(WorkerProtocolJson.Validate(invocationResponse).IsValid, Is.True);
        Assert.That(WorkerProtocolJson.Validate(publishedResponse).IsValid, Is.True);
        await File.WriteAllTextAsync(
            requestPath,
            WorkerProtocolJson.SerializeRequest(request),
            TestContext.CurrentContext.CancellationToken
        );
        await File.WriteAllTextAsync(
            invocationResultPath,
            WorkerProtocolJson.SerializeResponse(invocationResponse),
            TestContext.CurrentContext.CancellationToken
        );
        await File.WriteAllTextAsync(
            resultPath,
            WorkerProtocolJson.SerializeResponse(publishedResponse),
            TestContext.CurrentContext.CancellationToken
        );

        var engine = new RecordingBuildEngine();
        var task = new ValidatePublishedVerificationResult
        {
            BuildEngine = engine,
            ProjectDirectory = directory.FullName,
            RequestPath = requestPath,
            ResultPath = resultPath,
            ManifestPath = manifestPath,
            InvocationResultPath = invocationResultPath,
        };

        Assert.That(task.Execute(), Is.EqualTo(publishedMatchesInvocation));
        Assert.That(engine.Errors, publishedMatchesInvocation ? Is.Empty : Is.Not.Empty);
    }

    [TestCase("invocation-result")]
    [TestCase("request")]
    [TestCase("result")]
    [TestCase("manifest")]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task PublishedResultValidatorRejectsOversizedProtocolFilesBeforeReading(string oversizedMember)
    {
        using var directory = new TempDirectory("sharpproof-result-size-");
        var manifest = Path.Combine(directory.FullName, "compiler-manifest.json");
        var requestPath = Path.Combine(directory.FullName, "request.json");
        var resultPath = Path.Combine(directory.FullName, "result.json");
        var invocationResultPath = Path.Combine(directory.FullName, "invocation-result.json");
        var manifestBytes = ImmutableArray.Create<byte>("{}"u8);
        await File.WriteAllBytesAsync(manifest, manifestBytes.AsMemory(), TestContext.CurrentContext.CancellationToken);
        var request = new WorkerVerifyRequest
        {
            CompilerManifest = new WorkerFileReference { Path = manifest, Sha256 = WorkerProtocolJson.ComputeSha256(manifestBytes) },
        };
        var responseManifest = new WorkerClaimManifest();
        WorkerProtocolJson.SealManifest(responseManifest);
        var response = new WorkerVerifyResponse
        {
            RequestHash = WorkerProtocolJson.ComputeRequestHash(request),
            InputHash = new('a', 64),
            Manifest = responseManifest,
            RunStatus = WorkerRunStatus.Complete,
            FailureReason = WorkerRunFailureReason.None,
            Summary = new WorkerVerificationSummary
            {
                CacheStatus = WorkerCacheStatus.Miss,
                Versions = new WorkerVersionSummary { WorkerVersion = "build-task-test", ApiSpecVersion = "build-task-test" },
                Budgets = request.Budgets,
            },
        };

        Assert.That(WorkerProtocolJson.Validate(request).IsValid, Is.True);
        Assert.That(WorkerProtocolJson.Validate(response).IsValid, Is.True);
        await File.WriteAllTextAsync(
            requestPath,
            WorkerProtocolJson.SerializeRequest(request),
            TestContext.CurrentContext.CancellationToken
        );
        await File.WriteAllTextAsync(
            resultPath,
            WorkerProtocolJson.SerializeResponse(response),
            TestContext.CurrentContext.CancellationToken
        );

        var oversizedPath = oversizedMember switch
        {
            "invocation-result" => invocationResultPath,
            "request" => requestPath,
            "result" => resultPath,
            "manifest" => manifest,
            _ => throw new InvalidOperationException("Unknown oversized protocol member."),
        };
        // Compiler manifests have their own, larger bound.
        var limit = oversizedMember == "manifest" ? WorkerProtocolJson.MaximumCompilerManifestBytes : WorkerProtocolJson.MaximumJsonBytes;
        using (var stream = new FileStream(oversizedPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
        {
            stream.SetLength(limit + 1L);
        }

        var engine = new RecordingBuildEngine();
        var task = new ValidatePublishedVerificationResult
        {
            BuildEngine = engine,
            RequestPath = requestPath,
            ResultPath = resultPath,
            ManifestPath = manifest,
            InvocationResultPath = oversizedMember == "invocation-result" ? invocationResultPath : null,
        };

        Assert.That(task.Execute(), Is.False);
        Assert.That(
            engine.Errors.Single().Message,
            Does.Contain($"'{oversizedPath}' is {limit + 1L} bytes, which exceeds the {limit} byte limit")
        );
    }

    // A build of SharpProof.Worker.Tests wrote a valid compiler
    // manifest above 16 MiB (one line map entry per source line), and the
    // publication validator rejected it with the protocol JSON bound.
    [Test]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task PublishedResultValidatorAcceptsCompilerManifestsAboveTheProtocolJsonBound()
    {
        using var directory = new TempDirectory("sharpproof-result-large-manifest-");
        var manifest = Path.Combine(directory.FullName, "compiler-manifest.json");
        var requestPath = Path.Combine(directory.FullName, "request.json");
        var resultPath = Path.Combine(directory.FullName, "result.json");
        var manifestBytes = new byte[WorkerProtocolJson.MaximumJsonBytes + 1];
        manifestBytes.AsSpan().Fill((byte)' ');
        manifestBytes[0] = (byte)'{';
        manifestBytes[^1] = (byte)'}';
        await File.WriteAllBytesAsync(manifest, manifestBytes, TestContext.CurrentContext.CancellationToken);
        var request = new WorkerVerifyRequest
        {
            CompilerManifest = new WorkerFileReference { Path = manifest, Sha256 = WorkerProtocolJson.ComputeSha256([.. manifestBytes]) },
        };
        var responseManifest = new WorkerClaimManifest();
        WorkerProtocolJson.SealManifest(responseManifest);
        var response = new WorkerVerifyResponse
        {
            RequestHash = WorkerProtocolJson.ComputeRequestHash(request),
            InputHash = new('a', 64),
            Manifest = responseManifest,
            RunStatus = WorkerRunStatus.Complete,
            FailureReason = WorkerRunFailureReason.None,
            Summary = new WorkerVerificationSummary
            {
                CacheStatus = WorkerCacheStatus.Miss,
                Versions = new WorkerVersionSummary { WorkerVersion = "build-task-test", ApiSpecVersion = "build-task-test" },
                Budgets = request.Budgets,
            },
        };
        await File.WriteAllTextAsync(
            requestPath,
            WorkerProtocolJson.SerializeRequest(request),
            TestContext.CurrentContext.CancellationToken
        );
        await File.WriteAllTextAsync(
            resultPath,
            WorkerProtocolJson.SerializeResponse(response),
            TestContext.CurrentContext.CancellationToken
        );
        var engine = new RecordingBuildEngine();
        var task = new ValidatePublishedVerificationResult
        {
            BuildEngine = engine,
            RequestPath = requestPath,
            ResultPath = resultPath,
            ManifestPath = manifest,
        };

        Assert.That(task.Execute(), Is.True, string.Join(Environment.NewLine, engine.Errors.Select(static error => error.Message)));
        Assert.That(
            await WorkerProtocolJson.ComputeCompilerManifestSha256Async(manifest, TestContext.CurrentContext.CancellationToken),
            Is.EqualTo(request.CompilerManifest.Sha256)
        );
    }

    [Test]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task PublishedResultValidatorResolvesRelativePathsAgainstProjectDirectory()
    {
        using var parent = new TempDirectory("sharpproof-result-relative-");
        var project = Directory.CreateDirectory(Path.Combine(parent.FullName, "project"));
        var evidence = Directory.CreateDirectory(Path.Combine(project.FullName, "evidence"));
        await File.WriteAllTextAsync(Path.Combine(evidence.FullName, "request.json"), "{}", TestContext.CurrentContext.CancellationToken);
        var engine = new RecordingBuildEngine();
        var task = new ValidatePublishedVerificationResult
        {
            BuildEngine = engine,
            ProjectDirectory = project.FullName,
            RequestPath = Path.Combine("evidence", "request.json"),
            ResultPath = Path.Combine("evidence", "result.json"),
            ManifestPath = Path.Combine("evidence", "manifest.json"),
        };

        Assert.That(task.Execute(), Is.False);
        Assert.That(
            engine.Errors.Single().Message,
            Does.Contain("SharpProof verification did not publish a valid current result").And.Not.Contain("Could not find file")
        );
    }

    [Test]
    public void CanceledVerifierTaskDoesNotLaunchAProcess()
    {
        var engine = new RecordingBuildEngine();
        using var task = new RunVerifier
        {
            BuildEngine = engine,
            Executable = "dotnet",
            WorkingDirectory = TestContext.CurrentContext.WorkDirectory,
            Arguments = [new TaskItem("--info")],
        };

        task.Cancel();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(task, Is.InstanceOf<ICancelableTask>());
            Assert.That(task.Execute(), Is.True);
            Assert.That(task.ExitCode, Is.EqualTo(-1));
            Assert.That(engine.Errors, Is.Empty);
        }
    }

    [Test]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task ActiveVerifierProcessDeadlineStopsItsReadyChildAndPreservesPublication()
    {
        using var directory = new TempDirectory("sharpproof-active-process-deadline-");
        var fixture = await GoldenTest.LoadAsync("build-task", "active-cancel-readiness");
        var runtime = Path.Combine(directory.FullName, "runtime");
        Directory.CreateDirectory(runtime);
        var helper = await CreateTimedProcessAssemblyAsync(runtime, fixture.Source);
        var marker = Path.Combine(directory.FullName, "ready.pid");
        ImmutableArray<string> stable =
        [
            Path.Combine(directory.FullName, "request.json"),
            Path.Combine(directory.FullName, "result.json"),
            Path.Combine(directory.FullName, "manifest.json"),
        ];
        foreach (var path in stable)
        {
            await File.WriteAllTextAsync(path, "preserved publication");
        }
        var engine = new RecordingBuildEngine();
        using var task = CreateVerifier(directory, helper, 1, 1, engine);
        task.Arguments =
        [
            new TaskItem(helper),
            new TaskItem("--request"),
            new TaskItem("private-request.json"),
            new TaskItem("--result"),
            new TaskItem("private-result.json"),
            new TaskItem("--publish-request"),
            new TaskItem(stable[0]),
            new TaskItem("--publish-result"),
            new TaskItem(stable[1]),
            new TaskItem("--publish-compiler-manifest"),
            new TaskItem(stable[2]),
        ];
        var expectedTimeout = RunVerifier.ComputeProcessTimeout(task.ProjectWallTimeMilliseconds, task.TerminationGraceMilliseconds);

        Assert.That(expectedTimeout, Is.EqualTo(30_002));

        var elapsed = Stopwatch.StartNew();
        var execution = task.ExecuteAsync();
        try
        {
            while (!File.Exists(marker) && elapsed.Elapsed < TimeSpan.FromSeconds(5) && !execution.IsCompleted)
            {
                await System.Threading.Tasks.Task.Delay(10);
            }
            Assert.That(
                File.Exists(marker),
                Is.True,
                "The actual child must publish its closed PID before its process deadline. Exit="
                    + task.ExitCode
                    + "; messages="
                    + string.Join(";", engine.Messages.Select(message => message.Message))
            );
            var processId = int.Parse(await File.ReadAllTextAsync(marker), CultureInfo.InvariantCulture);
            Assert.That(processId, Is.GreaterThan(0));
            Assert.That(IsProcessRunning(processId), Is.True);
            Assert.That(execution.IsCompleted, Is.False);
            // Observe the actual child deadline independently of bounded publication cleanup. The
            // child's deadline runs from its launch, which under load can trail this task's start by
            // several seconds, so the window is anchored at the moment its PID is published.
            var childDeadline = elapsed.Elapsed + TimeSpan.FromMilliseconds(expectedTimeout + 10_000);
            while (IsProcessRunning(processId) && elapsed.Elapsed < childDeadline && !execution.IsCompleted)
            {
                await System.Threading.Tasks.Task.Delay(10);
            }
            // The task can return before the kernel has finished ending the child it killed.
            var settled = elapsed.Elapsed + TimeSpan.FromSeconds(5);
            while (IsProcessRunning(processId) && elapsed.Elapsed < settled)
            {
                await System.Threading.Tasks.Task.Delay(10);
            }
            Assert.That(IsProcessRunning(processId), Is.False, "The ready verifier child must stop by its process deadline.");
            Assert.That(
                await execution.WaitAsync(TimeSpan.FromMilliseconds(WorkerLauncherDefaults.ResultPublicationTimeoutMilliseconds + 5_000)),
                Is.True
            );
            Assert.That(elapsed.ElapsedMilliseconds, Is.GreaterThanOrEqualTo(expectedTimeout));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(task.ExitCode, Is.EqualTo(LinuxProcessControlConstants.TimeoutExitCode));
                Assert.That(task.HasStructuredError, Is.False);
                Assert.That(engine.Errors, Is.Empty);
                Assert.That(IsProcessRunning(processId), Is.False);
                foreach (var path in stable)
                {
                    Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("preserved publication"));
                }
            }
            await TestContext.Progress.WriteLineAsync(
                "ACTUAL-VERIFIER-PROCESS-DEADLINE "
                    + JsonSerializer.Serialize(
                        new
                        {
                            sourceSha256 = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(fixture.Source))),
                            projectWallTimeMilliseconds = task.ProjectWallTimeMilliseconds,
                            terminationGraceMilliseconds = task.TerminationGraceMilliseconds,
                            expectedTimeout,
                            elapsedMilliseconds = elapsed.ElapsedMilliseconds,
                            task.ExitCode,
                            task.HasStructuredError,
                            childRunningAfterTimeout = IsProcessRunning(processId),
                        }
                    )
            );
        }
        finally
        {
            // Cleanup cancellation happens only after the deadline observation.
            task.Cancel();
            await execution.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async System.Threading.Tasks.Task ActiveVerifierCancellationStopsItsProcess(bool heldPartialPublication)
    {
        using var directory = new TempDirectory("sharpproof-active-cancel-");
        var fixture = await GoldenTest.LoadAsync("build-task", "active-cancel-readiness");
        if (heldPartialPublication)
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "hold-partial"), string.Empty);
        }
        var helper = await CreateTimedProcessAssemblyAsync(directory.FullName, fixture.Source);
        var marker = Path.Combine(directory.FullName, "ready.pid");
        using var task = CreateVerifier(directory, helper, 10_000);
        var execution = task.ExecuteAsync();
        try
        {
            var deadline = Stopwatch.StartNew();
            var heldEmptyTemporary = false;
            var publicReadyBeforeRelease = false;
            if (heldPartialPublication)
            {
                var partial = Path.Combine(directory.FullName, "partial.ready");
                while (!File.Exists(partial) && deadline.Elapsed < TimeSpan.FromSeconds(5) && !execution.IsCompleted)
                {
                    await System.Threading.Tasks.Task.Delay(10);
                }
                Assert.That(File.Exists(partial), Is.True, "The helper must hold an empty temporary before publication.");
                heldEmptyTemporary = (await File.ReadAllTextAsync(Path.Combine(directory.FullName, "ready.pid.tmp"))).Length == 0;
                publicReadyBeforeRelease = File.Exists(marker);
                Assert.That(heldEmptyTemporary, Is.True);
                Assert.That(publicReadyBeforeRelease, Is.False, "An incomplete PID must remain private.");
                await File.WriteAllTextAsync(Path.Combine(directory.FullName, "publish.release"), "release");
            }
            while (!File.Exists(marker) && deadline.Elapsed < TimeSpan.FromSeconds(5) && !execution.IsCompleted)
            {
                await System.Threading.Tasks.Task.Delay(10);
            }
            Assert.That(File.Exists(marker), Is.True, "The process must start before active cancellation.");
            var processId = int.Parse(await File.ReadAllTextAsync(marker), CultureInfo.InvariantCulture);
            Assert.That(processId, Is.GreaterThan(0));
            task.Cancel();
            Assert.That(await execution.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(task.ExitCode, Is.EqualTo(-1));
                Assert.That(task.HasStructuredError, Is.False);
                Assert.That(IsProcessRunning(processId), Is.False);
            }
            if (heldPartialPublication)
            {
                await GoldenTest.CompareAsync(
                    fixture,
                    "publication: closed temporary then atomic rename\n"
                        + "held-empty-temporary: "
                        + heldEmptyTemporary
                        + "\npublic-ready-before-release: "
                        + publicReadyBeforeRelease
                        + "\nready-pid-positive: "
                        + (processId > 0)
                        + "\ncancel-exit: "
                        + task.ExitCode.ToString(CultureInfo.InvariantCulture)
                        + "\nstructured-error: "
                        + task.HasStructuredError
                        + "\nprocess-running-after-cancel: "
                        + IsProcessRunning(processId)
                );
            }
        }
        finally
        {
            task.Cancel();
            await execution.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    public void StructuredVerifierDiagnosticsPreserveArbitraryPathText()
    {
        var engine = new RecordingBuildEngine();
        using var task = new RunVerifier { BuildEngine = engine };
        const string path = "/tmp/line\nbreak: warning SP0047: (draft), \u03c0.cs";
        var warning = VerifierDiagnosticTransport.Serialize(
            new VerifierDiagnostic("warning", "SP0048", path, 12, 14, "assumptions: (user, trusted)")
        );
        var error = VerifierDiagnosticTransport.Serialize(
            new VerifierDiagnostic("error", "SP0047", string.Empty, 0, 0, "strict incomplete")
        );
        var unknown = warning.Replace("SP0048", "SP9999", StringComparison.Ordinal);

        task.LogStandardError(
            warning
                + Environment.NewLine
                + error
                + Environment.NewLine
                + unknown
                + Environment.NewLine
                + VerifierDiagnosticTransport.Prefix
                + "{malformed"
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(engine.Warnings, Has.Length.EqualTo(1));
            Assert.That(engine.Warnings[0].Code, Is.EqualTo("SP0048"));
            Assert.That(engine.Warnings[0].File, Is.EqualTo(path));
            Assert.That(engine.Warnings[0].LineNumber, Is.EqualTo(12));
            Assert.That(engine.Warnings[0].ColumnNumber, Is.EqualTo(14));
            Assert.That(engine.Warnings[0].Message, Is.EqualTo("assumptions: (user, trusted)"));
            Assert.That(engine.Errors, Has.Length.EqualTo(1));
            Assert.That(engine.Errors[0].Code, Is.EqualTo("SP0047"));
            Assert.That(engine.Errors[0].File, Is.Empty);
            Assert.That(task.HasStructuredError, Is.True);
            Assert.That(engine.Messages, Has.Length.EqualTo(2));
        }
    }

    [TestCase(5, true)]
    [TestCase(6, true)]
    [TestCase(42, false)]
    [TestCase(124, false)]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task StructuredErrorsSuppressOnlySemanticVerifierExitDiagnostics(
        int exitCode,
        bool suppressExitDiagnostic
    )
    {
        using var directory = new TempDirectory("sharpproof-structured-exit-");
        var diagnostic = VerifierDiagnosticTransport.Serialize(
            new VerifierDiagnostic("error", "SP0047", "source.cs", 1, 1, "strict incomplete")
        );
        var helper = await CreateTimedProcessAssemblyAsync(
            directory.FullName,
            "System.Console.Error.WriteLine("
                + JsonSerializer.Serialize(diagnostic)
                + "); return "
                + exitCode.ToString(CultureInfo.InvariantCulture)
                + ";"
        );
        var engine = new RecordingBuildEngine();
        using var task = CreateVerifier(directory, helper, 2000, 1000, engine);

        Assert.That(task.Execute(), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(task.ExitCode, Is.EqualTo(exitCode));
            Assert.That(engine.Errors.Select(static error => error.Code), Does.Contain("SP0047"));
            Assert.That(
                task.HasStructuredError,
                Is.EqualTo(suppressExitDiagnostic),
                "A partial semantic diagnostic must not suppress an " + "infrastructure exit diagnostic."
            );
        }
    }

    [Test]
    [Platform("Linux")]
    public void VerifierTaskCapturesDotNetOutputAndErrors()
    {
        var outputEngine = new RecordingBuildEngine();
        using var outputTask = new RunVerifier
        {
            BuildEngine = outputEngine,
            Executable = "dotnet",
            WorkingDirectory = TestContext.CurrentContext.WorkDirectory,
            Arguments = [new TaskItem("--info")],
        };
        var errorEngine = new RecordingBuildEngine();
        using var errorTask = new RunVerifier
        {
            BuildEngine = errorEngine,
            Executable = "dotnet",
            WorkingDirectory = TestContext.CurrentContext.WorkDirectory,
            Arguments = [new TaskItem("--not-a-sharpproof-dotnet-option")],
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outputTask.Execute(), Is.True);
            Assert.That(outputTask.ExitCode, Is.Zero);
            Assert.That(outputEngine.Messages, Is.Not.Empty);
            Assert.That(errorTask.Execute(), Is.True);
            Assert.That(errorTask.ExitCode, Is.Not.Zero);
            Assert.That(errorEngine.Messages, Is.Not.Empty);
        }
    }

    [Test]
    [Platform("Linux")]
    public void VerifierTaskAppliesValidAndRejectsRelativeNativeCacheDirectory()
    {
        using var cacheDir = new TempDirectory("SharpProof.RunVerifier.NativeCache.");
        var validEngine = new RecordingBuildEngine();
        using var validTask = new RunVerifier
        {
            BuildEngine = validEngine,
            Executable = "dotnet",
            WorkingDirectory = TestContext.CurrentContext.WorkDirectory,
            Arguments = [new TaskItem("--info")],
            NativeCacheDirectory = cacheDir.FullName,
        };
        var invalidEngine = new RecordingBuildEngine();
        using var invalidTask = new RunVerifier
        {
            BuildEngine = invalidEngine,
            Executable = "dotnet",
            WorkingDirectory = TestContext.CurrentContext.WorkDirectory,
            Arguments = [new TaskItem("--info")],
            NativeCacheDirectory = "relative/native-cache",
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(validTask.Execute(), Is.True);
            Assert.That(validTask.ExitCode, Is.Zero);
            Assert.That(invalidTask.Execute(), Is.True);
            Assert.That(invalidTask.ExitCode, Is.EqualTo(2));
            Assert.That(
                invalidEngine.Messages.Any(static message =>
                    message.Message!.Contains("SharpProof native cache directory is invalid", StringComparison.Ordinal)
                ),
                Is.True
            );
        }
    }

    [Test]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task VerifierTaskRejectsOverflowingTimeoutBeforeLaunch()
    {
        using var directory = new TempDirectory("sharpproof-launcher-overflow-");
        var marker = Path.Combine(directory.FullName, "started.txt");
        var helper = await CreateTimedProcessAssemblyAsync(
            directory.FullName,
            "System.IO.File.WriteAllText(\"started.txt\", \"started\"); " + "System.Threading.Thread.Sleep(3000);"
        );
        using var task = CreateVerifier(directory, helper, int.MaxValue, 1);

        Assert.That(task.Execute(), Is.True);
        await System.Threading.Tasks.Task.Delay(250, TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(task.ExitCode, Is.EqualTo(-1));
            Assert.That(File.Exists(marker), Is.False);
        }
    }

    [Test]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task VerifierTaskDoesNotWaitForOutputHoldingDescendants()
    {
        using var directory = new TempDirectory("sharpproof-launcher-descendant-");
        int? descendantId = null;
        try
        {
            var pidPath = Path.Combine(directory.FullName, "descendant.pid");
            var helper = await CreateTimedProcessAssemblyAsync(
                directory.FullName,
                "using System.Diagnostics; using System.IO; using System.Threading; "
                    + "var start = new ProcessStartInfo(\"/bin/sleep\"); "
                    + "start.ArgumentList.Add(\"10\"); start.UseShellExecute = false; "
                    + "var child = Process.Start(start)!; "
                    + "File.WriteAllText(\"descendant.pid\", child.Id.ToString()); "
                    + "Thread.Sleep(800);"
            );
            var engine = new RecordingBuildEngine();
            using var task = CreateVerifier(directory, helper, 2000, 50, engine);

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            Assert.That(task.Execute(), Is.True);
            stopwatch.Stop();
            Assert.That(File.Exists(pidPath), Is.True);
            descendantId = int.Parse(
                await File.ReadAllTextAsync(pidPath, TestContext.CurrentContext.CancellationToken),
                CultureInfo.InvariantCulture
            );

            using (Assert.EnterMultipleScope())
            {
                Assert.That(task.ExitCode, Is.Zero);
                Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(6)));
                Assert.That(engine.Messages.Select(static message => message.Message), Has.Some.Contains("descendant holding its output"));
            }
        }
        finally
        {
            if (descendantId.HasValue && IsProcessRunning(descendantId.Value))
            {
                Process.GetProcessById(descendantId.Value).Kill(entireProcessTree: true);
            }
        }
    }

    [Test]
    public async System.Threading.Tasks.Task VerifierThatSurvivesTerminationIsReportedAsAbandoned()
    {
        using var directory = new TempDirectory("sharpproof-abandoned-verifier-");
        var helper = await CreateTimedProcessAssemblyAsync(directory.FullName, "using System.Threading; Thread.Sleep(10000);");
        var engine = new RecordingBuildEngine();
        using var task = CreateVerifier(directory, helper, 1, 1, engine);
        task.WaitForExitAfterTerminationAsync = static (_, _) => System.Threading.Tasks.Task.FromResult(false);

        task.Execute();

        Assert.That(engine.Messages.Select(static message => message.Message), Has.Some.Contains("did not exit after termination"));
    }

    [Test]
    public async System.Threading.Tasks.Task CanceledInvalidationDoesNotMutate()
    {
        using var directory = new TempDirectory("sharpproof-invalidation-canceled-");
        var result = Path.Combine(directory.FullName, "result.json");
        await File.WriteAllTextAsync(result, "published result", TestContext.CurrentContext.CancellationToken);
        var task = new InvalidatePublishedResult
        {
            BuildEngine = new RecordingBuildEngine(),
            ProjectDirectory = directory.FullName,
            ResultPath = "result.json",
        };

        task.Cancel();

        Assert.That(task.Execute(), Is.False);
        Assert.That(await File.ReadAllTextAsync(result, TestContext.CurrentContext.CancellationToken), Is.EqualTo("published result"));
    }

    [Test]
    public async System.Threading.Tasks.Task InvalidationDeletesPublishedOutputsAndPreservesEveryInput()
    {
        using var directory = new TempDirectory("sharpproof-invalidation-");
        Directory.CreateDirectory(Path.Combine(directory.FullName, "runtime"));
        ImmutableArray<string> names =
        [
            "result.json",
            "result.sarif",
            "request.json",
            "manifest.json",
            "invocation-request.json",
            "invocation-result.json",
            "invocation-manifest.json",
            "compiler.dll",
            "runtime/worker.dll",
            "runtime/protocol.dll",
        ];
        foreach (var name in names)
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, name), name, TestContext.CurrentContext.CancellationToken);
        }
        var engine = new RecordingBuildEngine();
        var task = new InvalidatePublishedResult
        {
            BuildEngine = engine,
            ProjectDirectory = directory.FullName,
            ResultPath = "result.json",
            SarifPath = "result.sarif",
            RequestPath = "request.json",
            ManifestPath = "manifest.json",
            InvocationRequestPath = "invocation-request.json",
            InvocationResultPath = "invocation-result.json",
            InvocationManifestPath = "invocation-manifest.json",
            WorkerPath = "runtime/worker.dll",
            LauncherPath = "runtime/worker.dll",
            WorkerProtocolPath = "runtime/protocol.dll",
            CachePath = "cache",
            CompilerOutputPaths = [new TaskItem("compiler.dll")],
        };

        Assert.That(task.Execute(), Is.True);
        Assert.That(task.Execute(), Is.True, "Already absent outputs are harmless.");
        Assert.That(engine.Errors, Is.Empty);
        foreach (var name in names)
        {
            var path = Path.Combine(directory.FullName, name);
            if (name is "result.json" or "result.sarif")
            {
                Assert.That(File.Exists(path), Is.False);
            }
            else
            {
                Assert.That(await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken), Is.EqualTo(name));
            }
        }
    }

    [TestCase("duplicate", "output paths must be distinct")]
    [TestCase("input", "must not alias input paths")]
    [TestCase("runtime", "must not be inside the worker runtime")]
    [TestCase("cache", "cache, and worker paths must be distinct")]
    [TestCase("compiler", "must not alias compiler-owned outputs")]
    public async System.Threading.Tasks.Task InvalidationPreflightsAllCollisionsBeforeDeletingAnyOutput(
        string collision,
        string expectedError
    )
    {
        System.ArgumentNullException.ThrowIfNull(collision);
        System.ArgumentNullException.ThrowIfNull(expectedError);

        using var directory = new TempDirectory("sharpproof-invalidation-collision-");
        Directory.CreateDirectory(Path.Combine(directory.FullName, "runtime"));
        await File.WriteAllTextAsync(
            Path.Combine(directory.FullName, "result.json"),
            "result",
            TestContext.CurrentContext.CancellationToken
        );
        await File.WriteAllTextAsync(
            Path.Combine(directory.FullName, "result.sarif"),
            "sarif",
            TestContext.CurrentContext.CancellationToken
        );
        await File.WriteAllTextAsync(
            Path.Combine(directory.FullName, "runtime/worker.dll"),
            "worker",
            TestContext.CurrentContext.CancellationToken
        );
        var engine = new RecordingBuildEngine();
        var task = new InvalidatePublishedResult
        {
            BuildEngine = engine,
            ProjectDirectory = directory.FullName,
            ResultPath = "result.json",
            SarifPath = "result.sarif",
            WorkerPath = "runtime/worker.dll",
            LauncherPath = "runtime/worker.dll",
            WorkerProtocolPath = "runtime/protocol.dll",
        };
        switch (collision)
        {
            case "duplicate":
                task.SarifPath = task.ResultPath;
                break;
            case "input":
                task.RequestPath = task.ResultPath;
                break;
            case "runtime":
                task.ManifestPath = "runtime/manifest.json";
                break;
            case "cache":
                task.CachePath = "result.json";
                break;
            case "compiler":
                task.CompilerOutputPaths = [new TaskItem("result.json")];
                break;
        }

        Assert.That(task.Execute(), Is.False);
        Assert.That(engine.Errors.Select(static item => item.Message), Has.Some.Contains(expectedError));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                await File.ReadAllTextAsync(Path.Combine(directory.FullName, "result.json"), TestContext.CurrentContext.CancellationToken),
                Is.EqualTo("result")
            );
            Assert.That(
                await File.ReadAllTextAsync(Path.Combine(directory.FullName, "result.sarif"), TestContext.CurrentContext.CancellationToken),
                Is.EqualTo("sarif")
            );
            Assert.That(
                await File.ReadAllTextAsync(
                    Path.Combine(directory.FullName, "runtime/worker.dll"),
                    TestContext.CurrentContext.CancellationToken
                ),
                Is.EqualTo("worker")
            );
        }
    }

    [Test]
    public async System.Threading.Tasks.Task ResetRemovesOnlyTheConfiguredPublicationSet()
    {
        using var directory = new TempDirectory("sharpproof-reset-publication-");
        ImmutableArray<string> names = ["request.json", "result.json", "manifest.json", "result.sarif", "unrelated.txt"];
        foreach (var name in names)
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, name), name, TestContext.CurrentContext.CancellationToken);
        }
        var engine = new RecordingBuildEngine();
        var task = new ResetPublishedVerification
        {
            BuildEngine = engine,
            ProjectDirectory = directory.FullName,
            RequestPath = "request.json",
            ResultPath = "result.json",
            ManifestPath = "manifest.json",
            SarifPath = "result.sarif",
        };

        Assert.That(task.Execute(), Is.True);
        Assert.That(task.Execute(), Is.True);
        Assert.That(engine.Errors, Is.Empty);
        Assert.That(
            await File.ReadAllTextAsync(Path.Combine(directory.FullName, "unrelated.txt"), TestContext.CurrentContext.CancellationToken),
            Is.EqualTo("unrelated.txt")
        );
        Assert.That(names.Take(4).Select(name => File.Exists(Path.Combine(directory.FullName, name))), Is.All.False);
    }

    [Test]
    public async System.Threading.Tasks.Task ResetRejectsInvalidPathsBeforeDeletingExistingPublication()
    {
        using var directory = new TempDirectory("sharpproof-reset-invalid-");
        var result = Path.Combine(directory.FullName, "result.json");
        await File.WriteAllTextAsync(result, "preserved result", TestContext.CurrentContext.CancellationToken);
        var engine = new RecordingBuildEngine();
        var task = new ResetPublishedVerification
        {
            BuildEngine = engine,
            ProjectDirectory = directory.FullName,
            RequestPath = "request.json",
            ResultPath = result,
            ManifestPath = "invalid\0manifest.json",
        };

        Assert.That(task.Execute(), Is.False);
        Assert.That(engine.Errors, Has.Length.EqualTo(1));
        Assert.That(await File.ReadAllTextAsync(result, TestContext.CurrentContext.CancellationToken), Is.EqualTo("preserved result"));
    }

    [Test]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task ActiveResetCancellationPreservesThePublicationAndReleasesItsLease()
    {
        using var directory = new TempDirectory("sharpproof-reset-active-cancel-");
        var request = Path.Combine(directory.FullName, "a-request.json");
        var result = Path.Combine(directory.FullName, "b-result.json");
        var manifest = Path.Combine(directory.FullName, "z-manifest.json");
        foreach (var path in ImmutableArray.Create<string>(request, result, manifest))
        {
            await File.WriteAllTextAsync(path, "preserved publication");
        }
        using var owner = await PublicationLease.AcquireAsync([manifest], TestContext.CurrentContext.CancellationToken);
        var engine = new RecordingBuildEngine();
        var task = new ResetPublishedVerification
        {
            BuildEngine = engine,
            RequestPath = request,
            ResultPath = result,
            ManifestPath = manifest,
        };
        var sidecar = Path.Combine(
            directory.FullName,
            ".sharpproof-publication-"
                + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(PublicationLease.CanonicalMember(request))))
                + ".lock"
        );
        var execution = System.Threading.Tasks.Task.Run(task.Execute);
        try
        {
            var deadline = Stopwatch.StartNew();
            while (!IsLocked(sidecar) && deadline.Elapsed < TimeSpan.FromSeconds(5) && !execution.IsCompleted)
            {
                await System.Threading.Tasks.Task.Delay(10);
            }
            Assert.That(IsLocked(sidecar), Is.True, "Reset must enter its lease acquisition before cancellation.");
            task.Cancel();

            Assert.That(await execution.WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
            Assert.That(engine.Errors, Is.Empty);
            foreach (var path in ImmutableArray.Create<string>(request, result, manifest))
            {
                Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("preserved publication"));
            }
            using var released = await PublicationLease.AcquireAsync([request, result], TestContext.CurrentContext.CancellationToken);
        }
        finally
        {
            task.Cancel();
            await execution.WaitAsync(TimeSpan.FromSeconds(5));
        }

        static bool IsLocked(string path)
        {
            if (!File.Exists(path))
            {
                return false;
            }
            try
            {
                using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return false;
            }
            catch (IOException)
            {
                return true;
            }
        }
    }

    [Test]
    public async System.Threading.Tasks.Task ResetReportsAnUnusablePublicationDirectory()
    {
        using var directory = new TempDirectory("sharpproof-reset-io-");
        var blocker = Path.Combine(directory.FullName, "blocked");
        await File.WriteAllTextAsync(blocker, "preserved blocker", TestContext.CurrentContext.CancellationToken);
        var engine = new RecordingBuildEngine();
        var task = new ResetPublishedVerification
        {
            BuildEngine = engine,
            RequestPath = Path.Combine(blocker, "request.json"),
            ResultPath = Path.Combine(blocker, "result.json"),
            ManifestPath = Path.Combine(blocker, "manifest.json"),
        };

        Assert.That(task.Execute(), Is.False);
        Assert.That(engine.Errors, Has.Length.EqualTo(1));
        Assert.That(await File.ReadAllTextAsync(blocker, TestContext.CurrentContext.CancellationToken), Is.EqualTo("preserved blocker"));
    }

    [TestCase("--publish-request")]
    [TestCase("--publish-result")]
    [TestCase("--publish-compiler-manifest")]
    public void IncompletePublicationOptionsRejectBeforeRewritingArguments(string option)
    {
        System.ArgumentNullException.ThrowIfNull(option);

        using var directory = new TempDirectory("sharpproof-publication-incomplete-");
        string[] arguments = ["verify", option, Path.Combine(directory.FullName, "stable.json")];
        var original = arguments.ToImmutableArray();
        Action prepare = () =>
        {
            VerificationPublication.Prepare(arguments, directory.FullName);
        };

        Assert.That(prepare, Throws.ArgumentException);
        Assert.That(arguments, Is.EqualTo(original));
        Assert.That(Directory.EnumerateFileSystemEntries(directory.FullName), Is.Empty);
    }

    [Test]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task CompletedVerifierWithoutPreparedEvidenceReportsPublicationFailure()
    {
        using var directory = new TempDirectory("sharpproof-launcher-missing-publication-");
        var runtime = Path.Combine(directory.FullName, "runtime");
        Directory.CreateDirectory(runtime);
        var helper = await CreateTimedProcessAssemblyAsync(
            runtime,
            "System.IO.File.WriteAllText(\"completed.txt\", \"completed\"); return 0;"
        );
        ImmutableArray<string> stable =
        [
            Path.Combine(directory.FullName, "request.json"),
            Path.Combine(directory.FullName, "result.json"),
            Path.Combine(directory.FullName, "manifest.json"),
        ];
        foreach (var path in stable)
        {
            await File.WriteAllTextAsync(path, "preserved publication", TestContext.CurrentContext.CancellationToken);
        }
        var engine = new RecordingBuildEngine();
        using var task = CreateVerifier(directory, helper, buildEngine: engine);
        task.Arguments =
        [
            new TaskItem(helper),
            new TaskItem("--request"),
            new TaskItem("private-request.json"),
            new TaskItem("--result"),
            new TaskItem("private-result.json"),
            new TaskItem("--publish-request"),
            new TaskItem(stable[0]),
            new TaskItem("--publish-result"),
            new TaskItem(stable[1]),
            new TaskItem("--publish-compiler-manifest"),
            new TaskItem(stable[2]),
        ];

        Assert.That(task.Execute(), Is.True);
        Assert.That(
            await File.ReadAllTextAsync(Path.Combine(directory.FullName, "completed.txt"), TestContext.CurrentContext.CancellationToken),
            Is.EqualTo("completed")
        );
        Assert.That(task.ExitCode, Is.EqualTo(3));
        Assert.That(task.HasStructuredError, Is.False);
        Assert.That(
            engine.Messages.Select(static item => item.Message),
            Has.Some.Contains("SharpProof worker result could not be published")
        );
        Assert.That(engine.Messages.Select(static item => item.Message), Has.None.Contains("SharpProof evidence:"));
        foreach (var path in stable)
        {
            Assert.That(
                await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken),
                Is.EqualTo("preserved publication")
            );
        }
    }

    [Test]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task LauncherCancellationWhilePublishingPreservesThePreviousPublication()
    {
        using var directory = new TempDirectory("sharpproof-launcher-publication-cancel-");
        ImmutableArray<string> stable =
        [
            Path.Combine(directory.FullName, "a-request.json"),
            Path.Combine(directory.FullName, "b-result.json"),
            Path.Combine(directory.FullName, "z-manifest.json"),
            Path.Combine(directory.FullName, "c-result.sarif"),
        ];
        var (_, fixtureArguments) = await PreparePublicationAsync(directory.FullName, "private", 'a', stable);
        foreach (var path in stable)
        {
            await File.WriteAllTextAsync(path, "preserved publication");
        }
        var runtime = Path.Combine(directory.FullName, "runtime");
        Directory.CreateDirectory(runtime);
        var preparedResponse = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(fixtureArguments[8]))!;
        var helper = await CreateTimedProcessAssemblyAsync(
            runtime,
            $$"""
            using System;
            using System.IO;
            using System.Linq;
            using System.Security.Cryptography;
            using System.Text;
            var options = Enumerable.Range(0, args.Length / 2)
                .ToDictionary(index => args[index * 2], index => args[index * 2 + 1]);
            var manifest = options["--publish-compiler-manifest"];
            Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
            File.Copy({{JsonSerializer.Serialize(fixtureArguments[10])}}, manifest);
            var request = File.ReadAllText({{JsonSerializer.Serialize(fixtureArguments[6])}})
                .Replace({{JsonSerializer.Serialize(fixtureArguments[10])}}, manifest, StringComparison.Ordinal);
            File.WriteAllText(options["--publish-request"], request);
            var requestHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request))).ToLowerInvariant();
            var response = File.ReadAllText({{JsonSerializer.Serialize(fixtureArguments[8])}})
                .Replace({{JsonSerializer.Serialize(preparedResponse.RequestHash)}}, requestHash, StringComparison.Ordinal);
            File.WriteAllText(options["--publish-result"], response);
            File.Copy({{JsonSerializer.Serialize(fixtureArguments[12])}}, options["--publish-sarif"]);
            return 0;
            """
        );
        using var owner = await PublicationLease.AcquireAsync([stable[2]], TestContext.CurrentContext.CancellationToken);
        var engine = new RecordingBuildEngine();
        using var task = CreateVerifier(directory, helper, buildEngine: engine);
        task.Arguments =
        [
            new TaskItem(helper),
            new TaskItem("--request"),
            new TaskItem(fixtureArguments[2]),
            new TaskItem("--result"),
            new TaskItem(fixtureArguments[4]),
            new TaskItem("--publish-request"),
            new TaskItem(stable[0]),
            new TaskItem("--publish-result"),
            new TaskItem(stable[1]),
            new TaskItem("--publish-compiler-manifest"),
            new TaskItem(stable[2]),
            new TaskItem("--publish-sarif"),
            new TaskItem(stable[3]),
        ];
        var sidecar = Path.Combine(
            directory.FullName,
            ".sharpproof-publication-"
                + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(PublicationLease.CanonicalMember(stable[0]))))
                + ".lock"
        );
        var execution = task.ExecuteAsync();
        try
        {
            var deadline = Stopwatch.StartNew();
            var publishing = false;
            while (!publishing && deadline.Elapsed < TimeSpan.FromSeconds(5) && !execution.IsCompleted)
            {
                if (File.Exists(sidecar))
                {
                    try
                    {
                        using var probe = new FileStream(sidecar, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    }
                    catch (IOException)
                    {
                        publishing = true;
                    }
                }
                if (!publishing)
                {
                    await System.Threading.Tasks.Task.Delay(10);
                }
            }
            Assert.That(
                publishing,
                Is.True,
                "The launcher must acquire a publication member after the child exits. "
                    + string.Join(Environment.NewLine, engine.Messages.Select(static message => message.Message))
            );
            task.Cancel();

            Assert.That(await execution.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(task.ExitCode, Is.EqualTo(-1));
            Assert.That(task.HasStructuredError, Is.False);
            Assert.That(engine.Errors, Is.Empty);
            foreach (var path in stable)
            {
                Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("preserved publication"));
            }
            using var released = await PublicationLease.AcquireAsync(
                [stable[0], stable[1], stable[3]],
                TestContext.CurrentContext.CancellationToken
            );
        }
        finally
        {
            task.Cancel();
            await execution.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task OutputDrainPastThePublicationDeadlinePreservesThePreviousPublication()
    {
        using var directory = new TempDirectory("sharpproof-publication-drain-deadline-");
        var runtime = Path.Combine(directory.FullName, "runtime");
        Directory.CreateDirectory(runtime);
        var helper = await CreateTimedProcessAssemblyAsync(
            runtime,
            """
            using System;
            using System.Diagnostics;
            using System.Globalization;
            using System.IO;
            using System.Threading;
            if (args.Length != 0 && args[0] == "descendant")
            {
                File.WriteAllText("descendant.pid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                Thread.Sleep(60000);
                return 0;
            }
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
            start.ArgumentList.Add("descendant");
            using var descendant = Process.Start(start)!;
            var completion = long.Parse(File.ReadAllText("completion-deadline.txt"), CultureInfo.InvariantCulture);
            var remaining = completion - Stopwatch.GetTimestamp();
            if (remaining > 0)
            { Thread.Sleep(TimeSpan.FromSeconds(remaining / (double)Stopwatch.Frequency)); }
            File.WriteAllText("completed.txt", "completed");
            return 0;
            """
        );
        ImmutableArray<string> stable =
        [
            Path.Combine(directory.FullName, "request.json"),
            Path.Combine(directory.FullName, "result.json"),
            Path.Combine(directory.FullName, "manifest.json"),
        ];
        foreach (var path in stable)
        {
            await File.WriteAllTextAsync(path, "preserved publication", TestContext.CurrentContext.CancellationToken);
        }
        var engine = new RecordingBuildEngine();
        using var task = CreateVerifier(directory, helper, 1, 1, engine);
        task.Arguments =
        [
            new TaskItem(helper),
            new TaskItem("--request"),
            new TaskItem("private-request.json"),
            new TaskItem("--result"),
            new TaskItem("private-result.json"),
            new TaskItem("--publish-request"),
            new TaskItem(stable[0]),
            new TaskItem("--publish-result"),
            new TaskItem(stable[1]),
            new TaskItem("--publish-compiler-manifest"),
            new TaskItem(stable[2]),
        ];
        try
        {
            // Anchor completion to the parent operation so helper startup consumes
            // the sleep interval rather than delaying completion past the deadline.
            await File.WriteAllTextAsync(
                Path.Combine(directory.FullName, "completion-deadline.txt"),
                (Stopwatch.GetTimestamp() + Stopwatch.Frequency * 29).ToString(CultureInfo.InvariantCulture),
                TestContext.CurrentContext.CancellationToken
            );
            Assert.That(task.Execute(), Is.True);
            Assert.That(
                await File.ReadAllTextAsync(
                    Path.Combine(directory.FullName, "completed.txt"),
                    TestContext.CurrentContext.CancellationToken
                ),
                Is.EqualTo("completed"),
                "The verifier child must exit successfully before its process wait times out."
            );
            Assert.That(task.ExitCode, Is.EqualTo(LinuxProcessControlConstants.TimeoutExitCode));
            Assert.That(task.HasStructuredError, Is.False);
            Assert.That(engine.Errors, Is.Empty);
            Assert.That(engine.Messages.Select(static message => message.Message), Has.Some.Contains("descendant holding its output"));
            foreach (var path in stable)
            {
                Assert.That(
                    await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken),
                    Is.EqualTo("preserved publication")
                );
            }
        }
        finally
        {
            var marker = Path.Combine(directory.FullName, "descendant.pid");
            if (File.Exists(marker))
            {
                var descendantId = int.Parse(
                    await File.ReadAllTextAsync(marker, TestContext.CurrentContext.CancellationToken),
                    CultureInfo.InvariantCulture
                );
                if (IsProcessRunning(descendantId))
                {
                    using var descendant = Process.GetProcessById(descendantId);
                    descendant.Kill(entireProcessTree: true);
                }
            }
        }
    }

    [Test]
    public async System.Threading.Tasks.Task PublicationCannotOverwriteAnExplicitCompilerManifest()
    {
        using var directory = new TempDirectory("sharpproof-publication-input-manifest-");
        var manifest = Path.Combine(directory.FullName, "manifest.json");
        await File.WriteAllTextAsync(manifest, "preserved compiler manifest", TestContext.CurrentContext.CancellationToken);
        string[] arguments =
        [
            "verify",
            "--request",
            Path.Combine(directory.FullName, "private-request.json"),
            "--result",
            Path.Combine(directory.FullName, "private-result.json"),
            "--publish-request",
            Path.Combine(directory.FullName, "request.json"),
            "--publish-result",
            Path.Combine(directory.FullName, "result.json"),
            "--publish-compiler-manifest",
            manifest,
            "--compiler-manifest",
            manifest,
        ];
        var original = arguments.ToImmutableArray();
        Action prepare = () =>
        {
            VerificationPublication.Prepare(arguments, directory.FullName);
        };

        Assert.That(prepare, Throws.ArgumentException);
        Assert.That(arguments, Is.EqualTo(original));
        Assert.That(
            await File.ReadAllTextAsync(manifest, TestContext.CurrentContext.CancellationToken),
            Is.EqualTo("preserved compiler manifest")
        );
    }

    [TestCase("")]
    [TestCase(" ")]
    [TestCase("relative/dotnet")]
    [TestCase("/tmp/other-host")]
    public void VerifierRejectsUntrustedMuxerNames(string executable)
    {
        System.ArgumentNullException.ThrowIfNull(executable);

        Action resolve = () =>
        {
            RunVerifier.ResolveDotNetHost(executable);
        };

        Assert.That(resolve, Throws.InvalidOperationException);
    }

    [Test]
    public async System.Threading.Tasks.Task VerifierRejectsAnIncompleteDotNetInstallation()
    {
        using var directory = new TempDirectory("sharpproof-muxer-incomplete-");
        var executable = Path.Combine(directory.FullName, "dotnet");
        await File.WriteAllTextAsync(executable, "untrusted muxer", TestContext.CurrentContext.CancellationToken);

        Action resolve = () =>
        {
            RunVerifier.ResolveDotNetHost(executable);
        };

        Assert.That(resolve, Throws.InvalidOperationException);
        Assert.That(await File.ReadAllTextAsync(executable, TestContext.CurrentContext.CancellationToken), Is.EqualTo("untrusted muxer"));
    }

    [Test]
    public async System.Threading.Tasks.Task VerifierRejectsACompleteInstallationOtherThanItsCurrentMuxer()
    {
        using var directory = new TempDirectory("sharpproof-muxer-other-");
        var executable = Path.Combine(directory.FullName, "dotnet");
        await File.WriteAllTextAsync(executable, "untrusted muxer", TestContext.CurrentContext.CancellationToken);
        Directory.CreateDirectory(Path.Combine(directory.FullName, "host", "fxr"));

        Action resolve = () =>
        {
            RunVerifier.ResolveDotNetHost(executable);
        };

        Assert.That(resolve, Throws.InvalidOperationException);
        Assert.That(await File.ReadAllTextAsync(executable, TestContext.CurrentContext.CancellationToken), Is.EqualTo("untrusted muxer"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async System.Threading.Tasks.Task VerifierResolvesSdkTaskHostMuxerFromItsLoadedRuntime(bool configureAbsoluteMuxer)
    {
        using var directory = new TempDirectory("sharpproof-taskhost-muxer-");
        var installation = await CreateTaskHostInstallationAsync(directory.FullName);
        var executable = configureAbsoluteMuxer ? installation.Muxer : "dotnet";

        Assert.That(
            RunVerifier.ResolveDotNetHost(executable, installation.AppHost, installation.CoreLibrary, installation.EntryAssembly),
            Is.EqualTo(installation.Muxer)
        );
    }

    [TestCase("null-process")]
    [TestCase("relative-process")]
    [TestCase("wrong-process-name")]
    [TestCase("relative-runtime")]
    [TestCase("null-entry")]
    [TestCase("relative-entry")]
    [TestCase("wrong-core-name")]
    [TestCase("wrong-framework")]
    [TestCase("wrong-shared")]
    [TestCase("missing-core")]
    [TestCase("outside-sdk")]
    [TestCase("nested-sdk")]
    [TestCase("wrong-entry")]
    [TestCase("missing-process")]
    [TestCase("missing-entry")]
    [TestCase("missing-muxer")]
    [TestCase("missing-fxr")]
    [TestCase("other-configured-muxer")]
    public async System.Threading.Tasks.Task VerifierRejectsTaskHostRuntimeAndSdkIdentityMismatches(string mismatch)
    {
        ArgumentNullException.ThrowIfNull(mismatch);

        using var directory = new TempDirectory("sharpproof-taskhost-mismatch-");
        var installation = await CreateTaskHostInstallationAsync(directory.FullName);
        string? process = installation.AppHost;
        var coreLibrary = installation.CoreLibrary;
        string? entryAssembly = installation.EntryAssembly;
        var executable = "dotnet";
        switch (mismatch)
        {
            case "null-process":
                process = null;
                break;
            case "relative-process":
                process = Path.GetFileName(installation.AppHost);
                break;
            case "wrong-process-name":
                process = Path.Combine(directory.FullName, "arbitrary-host");
                break;
            case "relative-runtime":
                coreLibrary = "System.Private.CoreLib.dll";
                break;
            case "null-entry":
                entryAssembly = null;
                break;
            case "relative-entry":
                entryAssembly = "MSBuild.dll";
                break;
            case "wrong-core-name":
                coreLibrary = Path.Combine(Path.GetDirectoryName(coreLibrary)!, "Other.CoreLib.dll");
                break;
            case "wrong-framework":
                coreLibrary = Path.Combine(directory.FullName, "shared", "Other.Framework", "10.0.12", "System.Private.CoreLib.dll");
                break;
            case "wrong-shared":
                coreLibrary = Path.Combine(directory.FullName, "other", "Microsoft.NETCore.App", "10.0.12", "System.Private.CoreLib.dll");
                break;
            case "missing-core":
                File.Delete(coreLibrary);
                break;
            case "outside-sdk":
                process = Path.Combine(directory.FullName, Path.GetFileName(installation.AppHost));
                break;
            case "nested-sdk":
                process = Path.Combine(Path.GetDirectoryName(installation.AppHost)!, "nested", Path.GetFileName(installation.AppHost));
                break;
            case "wrong-entry":
                entryAssembly = Path.Combine(directory.FullName, "MSBuild.dll");
                break;
            case "missing-process":
                File.Delete(installation.AppHost);
                break;
            case "missing-entry":
                File.Delete(installation.EntryAssembly);
                break;
            case "missing-muxer":
                File.Delete(installation.Muxer);
                break;
            case "missing-fxr":
                Directory.Delete(Path.Combine(directory.FullName, "host", "fxr"));
                break;
            case "other-configured-muxer":
                executable = (await CreateTaskHostInstallationAsync(Path.Combine(directory.FullName, "other-installation"))).Muxer;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mismatch));
        }
        if (mismatch is "wrong-core-name" or "wrong-framework" or "wrong-shared")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(coreLibrary)!);
            await File.WriteAllTextAsync(
                coreLibrary,
                "mismatched runtime identity; never executed",
                TestContext.CurrentContext.CancellationToken
            );
        }
        if (mismatch is "outside-sdk" or "nested-sdk")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(process!)!);
            await File.WriteAllTextAsync(
                process!,
                "mismatched process identity; never executed",
                TestContext.CurrentContext.CancellationToken
            );
        }
        if (mismatch == "wrong-entry")
        {
            await File.WriteAllTextAsync(
                entryAssembly!,
                "mismatched entry assembly; never executed",
                TestContext.CurrentContext.CancellationToken
            );
        }
        Action resolve = () => RunVerifier.ResolveDotNetHost(executable, process, coreLibrary, entryAssembly);

        Assert.That(resolve, Throws.InvalidOperationException);
    }

    [TestCase("process")]
    [TestCase("entry")]
    [TestCase("runtime")]
    [TestCase("muxer")]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task VerifierRejectsTaskHostLinksIntoAnotherInstallation(string linkedMember)
    {
        ArgumentNullException.ThrowIfNull(linkedMember);

        using var directory = new TempDirectory("sharpproof-taskhost-link-");
        var installation = await CreateTaskHostInstallationAsync(Path.Combine(directory.FullName, "trusted"));
        var other = await CreateTaskHostInstallationAsync(Path.Combine(directory.FullName, "other"));
        var member = linkedMember switch
        {
            "process" => (installation.AppHost, other.AppHost),
            "entry" => (installation.EntryAssembly, other.EntryAssembly),
            "runtime" => (installation.CoreLibrary, other.CoreLibrary),
            "muxer" => (installation.Muxer, other.Muxer),
            _ => throw new ArgumentOutOfRangeException(nameof(linkedMember)),
        };
        File.Delete(member.Item1);
        File.CreateSymbolicLink(member.Item1, member.Item2);
        Action resolve = () =>
            RunVerifier.ResolveDotNetHost("dotnet", installation.AppHost, installation.CoreLibrary, installation.EntryAssembly);

        Assert.That(resolve, Throws.InvalidOperationException);
    }

    private static async System.Threading.Tasks.Task<(
        string Muxer,
        string AppHost,
        string CoreLibrary,
        string EntryAssembly
    )> CreateTaskHostInstallationAsync(string root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var muxer = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var appHost = Path.Combine(root, "sdk", "10.0.405", OperatingSystem.IsWindows() ? "MSBuild.exe" : "MSBuild");
        var coreLibrary = Path.Combine(root, "shared", "Microsoft.NETCore.App", "10.0.12", "System.Private.CoreLib.dll");
        var entryAssembly = Path.Combine(root, "sdk", "10.0.405", "MSBuild.dll");
        Directory.CreateDirectory(Path.Combine(root, "host", "fxr"));
        foreach (var file in ImmutableArray.Create<string>(muxer, appHost, coreLibrary, entryAssembly))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, "filesystem identity fixture; never executed", TestContext.CurrentContext.CancellationToken);
        }
        return (muxer, appHost, coreLibrary, entryAssembly);
    }

    private static async System.Threading.Tasks.Task<string> CreateTimedProcessAssemblyAsync(
        string directory,
        string source = "using System.Threading; Thread.Sleep(3000);"
    )
    {
        System.ArgumentNullException.ThrowIfNull(directory);
        System.ArgumentNullException.ThrowIfNull(source);
        var assemblyPath = Path.Combine(directory, "TimedProcess.dll");
        var syntaxTree = CSharpSyntaxTree.ParseText(source);
        var references = TestMetadataReferences.Platform;
        var compilation = CSharpCompilation.Create(
            "TimedProcess",
            [syntaxTree],
            references,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication)
        );
        using (var stream = File.Create(assemblyPath))
        {
            var result = compilation.Emit(stream);
            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
        }
        // Platform metadata references come from this test host's runtime. The
        // generated executable must select that same framework.
        var runtimeVersion = Environment.Version;
        await File.WriteAllTextAsync(
            Path.ChangeExtension(assemblyPath, ".runtimeconfig.json"),
            JsonSerializer.Serialize(
                new
                {
                    runtimeOptions = new
                    {
                        tfm = FormattableString.Invariant($"net{runtimeVersion.Major}.{runtimeVersion.Minor}"),
                        framework = new
                        {
                            name = "Microsoft.NETCore.App",
                            version = FormattableString.Invariant($"{runtimeVersion.Major}.{runtimeVersion.Minor}.0"),
                        },
                    },
                }
            ),
            TestContext.CurrentContext.CancellationToken
        );
        return assemblyPath;
    }

    private static bool IsProcessRunning(int processId)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var stat = File.ReadAllText($"/proc/{processId.ToString(CultureInfo.InvariantCulture)}/stat");
                var commandEnd = stat.LastIndexOf(')');
                return commandEnd < 0 || commandEnd + 2 >= stat.Length || stat[commandEnd + 2] != 'Z';
            }
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            // The kernel reports a process that exited between the existence check and the read as
            // ESRCH ("No such process"), which surfaces as a plain IOException rather than a
            // FileNotFoundException. An exited process is not running.
            return false;
        }
    }

    private static RunVerifier CreateVerifier(
        TempDirectory directory,
        string helper,
        int wallTimeMilliseconds = 300000,
        int graceMilliseconds = 1000,
        RecordingBuildEngine? buildEngine = null
    )
    {
        System.ArgumentNullException.ThrowIfNull(directory);
        System.ArgumentNullException.ThrowIfNull(helper);
        return new RunVerifier
        {
            BuildEngine = buildEngine ?? new RecordingBuildEngine(),
            Executable = DotNetHost,
            WorkingDirectory = directory.FullName,
            Arguments = [new TaskItem(helper)],
            ProjectWallTimeMilliseconds = wallTimeMilliseconds,
            TerminationGraceMilliseconds = graceMilliseconds,
        };
    }

    internal sealed class RecordingBuildEngine : IBuildEngine
    {
        private readonly object _eventGate = new();
        private readonly ImmutableArray<BuildErrorEventArgs>.Builder _errors = ImmutableArray.CreateBuilder<BuildErrorEventArgs>();
        private readonly ImmutableArray<BuildWarningEventArgs>.Builder _warnings = ImmutableArray.CreateBuilder<BuildWarningEventArgs>();
        private readonly ImmutableArray<BuildMessageEventArgs>.Builder _messages = ImmutableArray.CreateBuilder<BuildMessageEventArgs>();

        public ImmutableArray<BuildErrorEventArgs> Errors
        {
            get
            {
                lock (_eventGate)
                {
                    return _errors.ToImmutable();
                }
            }
        }

        public ImmutableArray<BuildWarningEventArgs> Warnings
        {
            get
            {
                lock (_eventGate)
                {
                    return _warnings.ToImmutable();
                }
            }
        }

        public ImmutableArray<BuildMessageEventArgs> Messages
        {
            get
            {
                lock (_eventGate)
                {
                    return _messages.ToImmutable();
                }
            }
        }
        internal Action<BuildMessageEventArgs>? MessageObserver { get; init; }
        internal System.Threading.Tasks.TaskCompletionSource WorkerReported { get; } =
            new(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);

        public bool ContinueOnError => false;

        public int LineNumberOfTaskNode => 0;

        public int ColumnNumberOfTaskNode => 0;

        public string ProjectFileOfTaskNode => string.Empty;

        public void LogErrorEvent(BuildErrorEventArgs e)
        {
            System.ArgumentNullException.ThrowIfNull(e);
            lock (_eventGate)
            {
                _errors.Add(e);
            }
        }

        public void LogWarningEvent(BuildWarningEventArgs e)
        {
            System.ArgumentNullException.ThrowIfNull(e);
            lock (_eventGate)
            {
                _warnings.Add(e);
            }
        }

        public void LogMessageEvent(BuildMessageEventArgs e)
        {
            System.ArgumentNullException.ThrowIfNull(e);
            lock (_eventGate)
            {
                _messages.Add(e);
            }
            MessageObserver?.Invoke(e);
            if (e.Message?.Contains("SharpProof summary", StringComparison.Ordinal) == true)
            {
                WorkerReported.TrySetResult();
            }
        }

        public void LogCustomEvent(CustomBuildEventArgs e)
        {
            System.ArgumentNullException.ThrowIfNull(e, nameof(e));
        }

        public bool BuildProjectFile(
            string projectFileName,
            string[] targetNames,
            System.Collections.IDictionary globalProperties,
            System.Collections.IDictionary targetOutputs
        )
        {
            System.ArgumentNullException.ThrowIfNull(targetNames, nameof(targetNames));
            System.ArgumentNullException.ThrowIfNull(globalProperties);
            System.ArgumentNullException.ThrowIfNull(projectFileName);
            System.ArgumentNullException.ThrowIfNull(targetOutputs);
            return false;
        }
    }
}
