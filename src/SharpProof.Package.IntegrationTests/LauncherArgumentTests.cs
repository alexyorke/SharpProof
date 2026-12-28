using System.Collections.Immutable;
using System.Text.Json;
using System.Runtime.InteropServices;
using NUnit.Framework;
using SharpProof.BuildTasks;
using SharpProof.CompilerArtifact;
using SharpProof.Host;
using SharpProof.Worker;
using SharpProof.Worker.Launcher;
using SharpProof.Worker.Protocol;
using Program = SharpProof.Worker.Launcher.Program;

namespace SharpProof.Package.Test;

[TestFixture]
internal sealed class LauncherArgumentTests
{
    private const string SarifProjectDirectory = "/source";
    private const string ValidInputHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Test]
    public void UnknownOptionIsRejected()
    {
        ImmutableArray<string> arguments = [
            .. ValidArguments(),
            "--project-wall-milliseconds",
            "100"
        ];

        Assert.That(
            LauncherArguments.TryParse(arguments, out _),
            Is.False);
    }

    [Test]
    public void SarifRequiresTheAtomicPublicationTriple()
    {
        ImmutableArray<string> arguments = [
            .. ValidArguments(),
            "--publish-sarif", "result.sarif"
        ];

        Assert.That(
            LauncherArguments.TryParse(arguments, out _),
            Is.False);
    }

    [Test]
    [Platform("Linux")]
    public void CompletePublicationAcceptsSarif()
    {
        ImmutableArray<string> arguments = [
            .. ValidArguments(),
            "--publish-request", "published-request.json",
            "--publish-result", "published-result.json",
            "--publish-compiler-manifest", "published-manifest.json",
            "--publish-sarif", "result.sarif"
        ];

        Assert.That(
            LauncherArguments.TryParse(arguments, out var parsed),
            Is.True);
        Assert.That(
            parsed.PublishSarifPath,
            Is.EqualTo(Path.GetFullPath("result.sarif")));
    }

    [Test]
    public void MinimalArgumentsProjectEveryRequestDefault()
    {
        Assert.That(
            LauncherArguments.TryParse(ValidArguments(), out var parsed),
            Is.True);
        var compilerManifest = new WorkerFileReference
        {
            Path = "compiler-manifest.json",
            Sha256 = new('a', 64)
        };

        var request = parsed.ProjectRequest(compilerManifest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.CompilerManifest, Is.SameAs(compilerManifest));
            Assert.That(request.VerifyPolicy, Is.EqualTo(WorkerVerifyPolicy.Advisory));
            Assert.That(request.AssumptionPolicy, Is.EqualTo(WorkerAssumptionPolicy.Allow));
            Assert.That(request.Budgets.QueryRlimit, Is.EqualTo(WorkerBudgets.DefaultQueryRlimit));
            Assert.That(request.Budgets.MethodRlimit, Is.EqualTo(WorkerBudgets.DefaultMethodRlimit));
            Assert.That(request.Budgets.MethodWallTimeMilliseconds,
                Is.EqualTo(WorkerBudgets.DefaultMethodWallTimeMilliseconds));
            Assert.That(request.Budgets.ProjectWallTimeMilliseconds,
                Is.EqualTo(WorkerBudgets.DefaultProjectWallTimeMilliseconds));
            Assert.That(request.Budgets.MaxParallelism, Is.EqualTo(WorkerBudgets.DefaultParallelism));
            Assert.That(request.Budgets.MaximumExpressionDepth,
                Is.EqualTo(WorkerBudgets.DefaultMaximumExpressionDepth));
            Assert.That(request.Cache.Enabled, Is.True);
            Assert.That(request.Cache.Directory, Is.Null);
            Assert.That(request.Cache.MaximumBytes,
                Is.EqualTo(WorkerCacheOptions.DefaultMaximumBytes));
        }
    }

    [Test]
    public void CustomArgumentsProjectEveryRequestValueExactly()
    {
        ImmutableArray<string> arguments = [
            .. ValidArguments(),
            "--query-rlimit", "101",
            "--method-rlimit", "102",
            "--method-wall-ms", "103",
            "--project-wall-ms", "104",
            "--max-parallelism", "2",
            "--max-expression-depth", "105",
            "--cache-enabled", "false",
            "--cache-directory", "relative-cache",
            "--cache-maximum-bytes", "107"
        ];
        Assert.That(
            LauncherArguments.TryParse(arguments, out var parsed),
            Is.True);

        var request = parsed.ProjectRequest(new WorkerFileReference());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.Budgets.QueryRlimit, Is.EqualTo(101));
            Assert.That(request.Budgets.MethodRlimit, Is.EqualTo(102));
            Assert.That(request.Budgets.MethodWallTimeMilliseconds, Is.EqualTo(103));
            Assert.That(request.Budgets.ProjectWallTimeMilliseconds, Is.EqualTo(104));
            Assert.That(request.Budgets.MaxParallelism, Is.EqualTo(2));
            Assert.That(request.Budgets.MaximumExpressionDepth, Is.EqualTo(105));
            Assert.That(request.Cache.Enabled, Is.False);
            Assert.That(request.Cache.Directory, Is.EqualTo("relative-cache"));
            Assert.That(request.Cache.MaximumBytes, Is.EqualTo(107));
        }
    }

    [Test]
    public void CachePathResolutionUsesTheManifestProjectDirectory()
    {
        var projectDirectory = Path.Combine(
            TestContext.CurrentContext.WorkDirectory,
            "cache-project");
        var defaultPath = Path.Combine(
            projectDirectory,
            "obj",
            "SharpProof",
            "cache");
        var relativePath = Path.Combine("nested", "cache");
        var absolutePath = Path.Combine(
            TestContext.CurrentContext.WorkDirectory,
            "absolute-cache");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                WorkerCachePath.Resolve(null, projectDirectory),
                Is.EqualTo(Path.GetFullPath(defaultPath)));
            Assert.That(
                WorkerCachePath.Resolve(" ", projectDirectory),
                Is.EqualTo(Path.GetFullPath(defaultPath)));
            Assert.That(
                WorkerCachePath.Resolve(relativePath, projectDirectory),
                Is.EqualTo(Path.GetFullPath(
                    Path.Combine(projectDirectory, relativePath))));
            Assert.That(
                WorkerCachePath.Resolve(absolutePath, projectDirectory),
                Is.EqualTo(Path.GetFullPath(absolutePath)));
        }
    }

    [Test]
    [Platform("Linux")]
    public void RequestProjectionRejectsDirectoryResultBeforeManifestRead()
    {
        using var root = new TempDirectory("sharpproof-directory-result-");
        var workerDirectory = Path.Combine(root.FullName, "worker");
        var ioDirectory = Path.Combine(root.FullName, "io");
        var resultDirectory = Path.Combine(ioDirectory, "result.json");
        Directory.CreateDirectory(workerDirectory);
        Directory.CreateDirectory(resultDirectory);

        var arguments = ProjectionArguments(
            worker: Path.Combine(workerDirectory, "worker.dll"),
            request: Path.Combine(ioDirectory, "request.json"),
            result: resultDirectory,
            compilerManifest: Path.Combine(
                ioDirectory,
                "missing-compiler-manifest.json"));
        AssertRequestProjectionRejects(arguments);
    }

    [Test]
    [Platform("Linux")]
    public void RequestProjectionRejectsCollidingIoPathsBeforeManifestRead()
    {
        var arguments = ProjectionArguments(
            result: Path.Combine(".", "request.json"));
        AssertRequestProjectionRejects(arguments);
    }

    [Test]
    [Platform("Linux")]
    public void RequestProjectionRejectsCachePathCollisionBeforeManifestRead()
    {
        var requestPath = Path.Combine(
            TestContext.CurrentContext.WorkDirectory,
            "request.json");
        var arguments = ProjectionArguments(
            request: requestPath,
            result: Path.Combine(
                TestContext.CurrentContext.WorkDirectory,
                "result.json"),
            cacheDirectory: requestPath);
        AssertRequestProjectionRejects(arguments);
    }

    [Test]
    [Platform("Linux")]
    public void DisabledCachePathDoesNotParticipateInIoTopology()
    {
        using var outputRoot = new TempDirectory("sharpproof-disabled-cache-");
        var requestPath = Path.Combine(
            outputRoot.FullName,
            "disabled-cache-request.json");
        var arguments = ProjectionArguments(
            request: requestPath,
            result: Path.Combine(
                outputRoot.FullName,
                "disabled-cache-result.json"),
            compilerManifest: Path.Combine(
                outputRoot.FullName,
                "missing-compiler-manifest.json"),
            cacheDirectory: requestPath,
            cacheEnabled: false);
        Assert.That(
            LauncherArguments.TryParse(arguments, out var parsed),
            Is.True);

        Assert.That(
            (Action)(() => parsed.CreateRequest(out _, out _, TestContext.CurrentContext.CancellationToken)),
            Throws.TypeOf<FileNotFoundException>());
    }

    [TestCase(0)]
    [TestCase(300_001)]
    public void TerminationGraceIsBoundedBeforeWorkerStarts(int graceMilliseconds)
    {
        ImmutableArray<string> arguments = [
            .. ValidArguments(),
            "--termination-grace-ms",
            graceMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
        ];
        Assert.That(
            LauncherArguments.TryParse(arguments, out var parsed),
            Is.True);

        Assert.That(
            (Action)parsed.ValidatePreflight,
            Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    [Platform("Linux")]
    public async Task MalformedManifestLeavesRequestAndResultSentinels()
    {
        using var temporary = new TempDirectory(
            "sharpproof-malformed-manifest-",
            TestContext.CurrentContext.WorkDirectory);
        var directory = temporary.FullName;
        var worker = Path.Combine(directory, "worker.dll");
        var request = Path.Combine(directory, "request.json");
        var result = Path.Combine(directory, "result.json");
        var manifest = Path.Combine(directory, "compiler-manifest.json");
        const string requestSentinel = "request sentinel";
        const string resultSentinel = "result sentinel";
        await File.WriteAllTextAsync(request, requestSentinel);
        await File.WriteAllTextAsync(result, resultSentinel);
        await File.WriteAllTextAsync(manifest, "{ malformed manifest");

        var exitCode = await Program.RunMain(
            ProjectionArguments(worker, request, result, manifest), verify: null, validatePreflight: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(2));
            Assert.That(await File.ReadAllTextAsync(request), Is.EqualTo(requestSentinel));
            Assert.That(await File.ReadAllTextAsync(result), Is.EqualTo(resultSentinel));
        }
    }

    [Test]
    public void MaximumProjectTimeoutAndAllowedGraceUseLongPublicationTimeout()
    {
        const int graceMilliseconds = WorkerLauncherDefaults.MaximumTerminationGraceMilliseconds;
        const long expectedMilliseconds = (long)int.MaxValue +
            graceMilliseconds +
            PublicationLease.TimeoutMilliseconds;

        Assert.That(
            Program.GetPublicationTimeout(int.MaxValue, graceMilliseconds),
            Is.EqualTo(TimeSpan.FromMilliseconds(expectedMilliseconds)));
    }

    [Test]
    public void CompilerManifestByteLimitIsEnforcedBeforeAllocation()
    {
        const int expectedLimit = 32 * 1024 * 1024;
        using var temporary = new TempDirectory(
            "sharpproof-compiler-manifest-limit-",
            TestContext.CurrentContext.WorkDirectory);
        var path = Path.Combine(
            temporary.FullName,
            "manifest.json");
        Assert.That(
            LauncherArguments.MaximumCompilerManifestBytes,
            Is.EqualTo(expectedLimit));
        using (var stream = File.Create(path))
        {
            stream.SetLength(expectedLimit + 1L);
        }

        Assert.That(
            (Action)(() => LauncherArguments.ReadCompilerManifest(path, TestContext.CurrentContext.CancellationToken)),
            Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    [Platform("Linux")]
    public async Task CompilerManifestFifoIsRejectedBeforeBlockingOpen()
    {
        using var temporary = new TempDirectory(
            "sharpproof-compiler-manifest-fifo-",
            TestContext.CurrentContext.WorkDirectory);
        var path = Path.Combine(
            temporary.FullName,
            "manifest.fifo");
        using var process = System.Diagnostics.Process.Start(
            new System.Diagnostics.ProcessStartInfo
            {
                FileName = "mkfifo",
                UseShellExecute = false,
                ArgumentList = { path }
            })!;
        await process.WaitForExitAsync(TestContext.CurrentContext.CancellationToken);
        Assert.That(process.ExitCode, Is.Zero);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        Assert.That(
            (Action)(() => LauncherArguments.ReadCompilerManifest(path, TestContext.CurrentContext.CancellationToken)),
            Throws.TypeOf<InvalidDataException>());
        stopwatch.Stop();
        Assert.That(
            stopwatch.Elapsed,
            Is.LessThan(TimeSpan.FromSeconds(1)));
    }

    [Test]
    public void WorkerResultByteLimitIsEnforcedBeforeDeserialization()
    {
        using var temporary = new TempDirectory(
            "sharpproof-worker-result-limit-",
            TestContext.CurrentContext.WorkDirectory);
        var path = Path.Combine(
            temporary.FullName,
            "result.json");
        var originalError = Console.Error;
        using var error = new StringWriter();
        try
        {
            using (var stream = File.Create(path))
            {
                stream.SetLength(WorkerProtocolJson.MaximumJsonBytes + 1L);
            }

            Console.SetError(error);
            var exitCode = Program.ValidateAndReport(
                path,
                new WorkerVerifyRequest(),
                null,
                null,
                null,
                out var validResponse,
                out var validatedResponse);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(exitCode, Is.EqualTo(3));
                Assert.That(validResponse, Is.False);
                Assert.That(validatedResponse, Is.Null);
                Assert.That(error.ToString(), Does.Contain("unavailable or malformed"));
            }
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    [Test]
    public async Task MalformedProtocolErrorsCannotInjectLauncherLogLines()
    {
        using var temporary = new TempDirectory(
            "sharpproof-malformed-protocol-",
            TestContext.CurrentContext.WorkDirectory);
        var path = Path.Combine(
            temporary.FullName,
            "result.json");
        var originalError = Console.Error;
        using var error = new StringWriter();
        try
        {
            var response = new WorkerVerifyResponse
            {
                Errors = [new WorkerProtocolError {
                    Code = "worker.infrastructure",
                    Message = "failure\nSharpProof forged: false status"
                }]
            };
            await File.WriteAllTextAsync(
                path,
                WorkerProtocolJson.SerializeResponse(response), TestContext.CurrentContext.CancellationToken);

            Console.SetError(error);
            var exitCode = Program.ValidateAndReport(
                path,
                new WorkerVerifyRequest(),
                null,
                null,
                null,
                out var validResponse,
                out var validatedResponse);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(exitCode, Is.EqualTo(3));
                Assert.That(validResponse, Is.False);
                Assert.That(validatedResponse, Is.Null);
                Assert.That(
                    error.ToString(),
                    Does.Not.Contain(
                        Environment.NewLine +
                        "SharpProof forged: false status"));
            }
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    [Test]
    [Platform("Linux")]
    public async Task WorkerResultFifoIsRejectedBeforeBlockingOpen()
    {
        using var temporary = new TempDirectory(
            "sharpproof-worker-result-fifo-",
            TestContext.CurrentContext.WorkDirectory);
        var path = Path.Combine(
            temporary.FullName,
            "result.fifo");
        using (var process = System.Diagnostics.Process.Start(
            new System.Diagnostics.ProcessStartInfo
            {
                FileName = "mkfifo",
                UseShellExecute = false,
                ArgumentList = { path }
            })!)
        {
            await process.WaitForExitAsync(TestContext.CurrentContext.CancellationToken);
            Assert.That(process.ExitCode, Is.Zero);
        }

        var validation = Task.Run(() => Program.ValidateAndReport(
            path,
            new WorkerVerifyRequest(),
            null,
            null,
            null,
            out _,
            out _));
        var completedBeforeTimeout = false;
        try
        {
            try
            {
                await validation.WaitAsync(TimeSpan.FromMilliseconds(500));
                completedBeforeTimeout = true;
            }
            catch (TimeoutException)
            {
                using (var writer = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Write,
                    FileShare.ReadWrite))
                {
                    writer.WriteByte((byte)'{');
                }
                // Release a regressed blocking FIFO read and verify its cleanup deadline.
                await validation.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            // Always join the operation before disposing the directory it reads.
            await validation;
        }

        Assert.That(
            completedBeforeTimeout,
            Is.True,
            "Worker-result validation must not wait for a FIFO writer.");
        Assert.That(await validation, Is.EqualTo(3));
    }
    [TestCase(1_000, 1_000)]
    [TestCase(1_000, 100)]
    [TestCase(1_000, 1)]
    public void PublicationTimeoutIncludesCleanupTime(
        int projectMilliseconds, int graceMilliseconds)
    {
        var expectedMilliseconds = (long)projectMilliseconds +
            graceMilliseconds +
            PublicationLease.TimeoutMilliseconds;

        Assert.That(
            Program.GetPublicationTimeout(projectMilliseconds, graceMilliseconds),
            Is.EqualTo(TimeSpan.FromMilliseconds(expectedMilliseconds)));
    }

    [TestCase("input", "response.input_mismatch")]
    [TestCase("budgets", "response.budgets_mismatch")]
    [TestCase("provenance", "response.versions_mismatch")]
    public async Task BoundResultValidationRejectsMismatches(
        string mismatch, string expectedError)
    {
        System.ArgumentNullException.ThrowIfNull(expectedError);
        System.ArgumentNullException.ThrowIfNull(mismatch);
        var request = CreateValidRequest();
        var manifest = new WorkerClaimManifest();
        WorkerProtocolJson.SealManifest(manifest);
        const string inputHash = ValidInputHash;
        var response = new WorkerVerifyResponse
        {
            RequestHash = WorkerProtocolJson.ComputeRequestHash(request),
            InputHash = inputHash,
            Manifest = manifest,
            RunStatus = WorkerRunStatus.Complete,
            FailureReason = WorkerRunFailureReason.None,
            Summary = new WorkerVerificationSummary
            {
                CacheStatus = WorkerCacheStatus.Disabled,
                Versions = new WorkerVersionSummary
                {
                    WorkerVersion = "test",
                    ApiSpecVersion = "test"
                },
                Budgets = new WorkerBudgets()
            }
        };
        var expectedVersions = new WorkerVersionSummary
        {
            WorkerVersion = response.Summary.Versions.WorkerVersion,
            ApiSpecVersion = response.Summary.Versions.ApiSpecVersion,
            WorkerBinarySha256 =
                response.Summary.Versions.WorkerBinarySha256,
            ApiSpecContentSha256 =
                response.Summary.Versions.ApiSpecContentSha256
        };
        if (mismatch == "input")
        {
            { response = response with { InputHash = new('b', 64) }; }
        }
        else if (mismatch == "budgets")
        {
            response.Summary.Budgets.QueryRlimit++;
        }
        else
        {
            { response = response with { Summary = response.Summary with { Versions = response.Summary.Versions with { WorkerVersion = "fabricated" } } }; }
        }

        using var temporary = new TempDirectory(
            "sharpproof-bound-result-",
            TestContext.CurrentContext.WorkDirectory);
        var path = Path.Combine(temporary.FullName, "response.json");
        var error = Console.Error;
        using var capture = new StringWriter();
        try
        {
            Console.SetError(capture);
            await File.WriteAllTextAsync(
                path, WorkerProtocolJson.SerializeResponse(response), TestContext.CurrentContext.CancellationToken);
            Assert.That(
                Program.ValidateAndReport(
                    path, request, inputHash, manifest,
                    expectedVersions, out var valid, out _),
                Is.EqualTo(3));
            Assert.That(valid, Is.False);
            Assert.That(capture.ToString(), Does.Contain(expectedError));
        }
        finally
        {
            Console.SetError(error);
        }
    }

    [Test]
    public async Task BoundResultReportsUnknownClaimsAndAssumptionsAccountably()
    {
        var request = new WorkerVerifyRequest
        {
            CompilerManifest = new WorkerFileReference
            {
                Path = "compiler.manifest.json",
                Sha256 = new('c', 64)
            },
            VerifyPolicy = WorkerVerifyPolicy.RequireProven,
            AssumptionPolicy = WorkerAssumptionPolicy.Error
        };
        var manifest = CreateSarifManifest();
        var usedAssumption = UsedUserAssumption();
        var response = new WorkerVerifyResponse
        {
            RequestHash = WorkerProtocolJson.ComputeRequestHash(request),
            InputHash = new('a', 64),
            Manifest = manifest,
            RunStatus = WorkerRunStatus.Complete,
            FailureReason = WorkerRunFailureReason.None,
            CallableResults = [
                new WorkerCallableResult {
                    CallableId = "C.M",
                    Coverage = WorkerCallableCoverage.Incomplete,
                    Reason = WorkerCallableCoverageReason.SemanticUnknown,
                    Assumptions = [
                        new WorkerAssumptionEvidence {
                            Id = "assumption-1",
                            Kind = WorkerAssumptionKind.UserAssume
                        }
                    ]
                },
                new WorkerCallableResult {
                    CallableId = "C.Unsupported",
                    Coverage = WorkerCallableCoverage.Incomplete,
                    Reason = WorkerCallableCoverageReason.UnsupportedCallable
                }
            ],
            ClaimResults = [
                new WorkerClaimResult {
                    ClaimId = "claim-1",
                    Outcome = WorkerClaimOutcome.Unknown,
                    Reason = WorkerClaimReason.UnsupportedExpression,
                    Assumptions = [usedAssumption]
                },
                new WorkerClaimResult {
                    ClaimId = "claim-2",
                    Outcome = WorkerClaimOutcome.Unknown,
                    Reason = WorkerClaimReason.UnsupportedCallable,
                    EffectCertainty = WorkerEffectEvidenceCertainty.Unavailable
                }
            ],
            Summary = new WorkerVerificationSummary
            {
                CacheStatus = WorkerCacheStatus.Disabled,
                Versions = new WorkerVersionSummary
                {
                    WorkerVersion = "launcher-test",
                    ApiSpecVersion = "launcher-test"
                },
                Budgets = new WorkerBudgets()
            }
        };
        const string inputHash = ValidInputHash;
        using var temporary = new TempDirectory(
            "sharpproof-bound-result-",
            TestContext.CurrentContext.WorkDirectory);
        var path = Path.Combine(temporary.FullName, "response.json");
        var output = Console.Out;
        var error = Console.Error;
        using var outputCapture = new StringWriter();
        using var errorCapture = new StringWriter();
        try
        {
            Console.SetOut(outputCapture);
            Console.SetError(errorCapture);
            await File.WriteAllTextAsync(
                path,
                WorkerProtocolJson.SerializeResponse(response), TestContext.CurrentContext.CancellationToken);

            var exitCode = Program.ValidateAndReport(
                path,
                request,
                inputHash,
                manifest,
                response.Summary.Versions,
                out var valid,
                out _);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(valid, Is.True, errorCapture.ToString());
                Assert.That(exitCode, Is.EqualTo(6));
                Assert.That(
                    outputCapture.ToString(),
                    Does.Contain(
                        "SharpProof Unknown C.M Postcondition claim claim-1 " +
                        "(UnsupportedExpression)"));
                Assert.That(outputCapture.ToString(), Does.Contain(
                    LauncherPresentation.SourcePrefix(manifest.Claims[0].Location) + ": Unknown claim-1 (UnsupportedExpression)."));
                Assert.That(outputCapture.ToString(), Does.Contain("increasing a timeout cannot add missing semantics."));
                Assert.That(outputCapture.ToString(), Does.Contain(
                    "https://github.com/alexyorke/SharpProof/blob/master/docs/unknown-reasons.md"));
                Assert.That(outputCapture.ToString(), Does.Contain(
                    "selected callables=2, claims=2; Proven=0, Refuted=0, Unknown=2; incomplete callables=2"));
                Assert.That(outputCapture.ToString(), Does.Contain("declared user/trusted assumptions=1, used=1;"));
                Assert.That(errorCapture.ToString(), Does.Contain("SP0047"));
                Assert.That(errorCapture.ToString(), Does.Contain("SP0048"));
                Assert.That(
                    errorCapture.ToString(),
                    Does.Contain("User assumption/trusted evidence declared for C.M"));
            }
        }
        finally
        {
            Console.SetOut(output);
            Console.SetError(error);
        }
    }

    [Test]
    public async Task BoundResultTimeoutDiagnosticsPreservePerCallableReasons()
    {
        var methodTimeout = await RunTimeoutClassificationCaseAsync(
            WorkerClaimReason.MethodTimeout);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(methodTimeout.Valid, Is.True, methodTimeout.Error);
            Assert.That(methodTimeout.ExitCode, Is.EqualTo(6));
            Assert.That(
                methodTimeout.Error,
                Does.Contain("Selected analysis is incomplete for C.MethodTimeout (MethodTimeout)."));
            Assert.That(
                methodTimeout.Error,
                Does.Contain("Selected analysis is incomplete for C.UnsupportedBody (SemanticUnknown)."));
            Assert.That(
                methodTimeout.Error,
                Does.Not.Contain("Project analysis timed out for C.MethodTimeout"));
            Assert.That(
                methodTimeout.Error,
                Does.Not.Contain("Project analysis timed out for C.UnsupportedBody"));
            Assert.That(
                methodTimeout.Output,
                Does.Contain("C.UnsupportedBody effect:EnforcePure claim claim-unsupported-body (UnsupportedBody)"));
        }

        var projectTimeout = await RunTimeoutClassificationCaseAsync(
            WorkerClaimReason.ProjectTimeout);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(projectTimeout.Valid, Is.True, projectTimeout.Error);
            Assert.That(projectTimeout.ExitCode, Is.EqualTo(6));
            Assert.That(
                projectTimeout.Error,
                Does.Contain("Project analysis timed out for C.ProjectTimeout (ProjectTimeout)."));
            Assert.That(
                projectTimeout.Error,
                Does.Contain("Selected analysis is incomplete for C.UnsupportedBody (SemanticUnknown)."));
            Assert.That(
                projectTimeout.Error,
                Does.Not.Contain("Project analysis timed out for C.UnsupportedBody"));
        }

        var complete = await RunTimeoutClassificationCaseAsync(WorkerClaimReason.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(complete.Valid, Is.True, complete.Error);
            Assert.That(complete.ExitCode, Is.Zero);
            Assert.That(complete.Error, Does.Not.Contain("SP0047"));
            Assert.That(complete.Error, Does.Not.Contain("incomplete"));
        }
    }

    private static async Task<(
        bool Valid,
        int ExitCode,
        string Output,
        string Error)> RunTimeoutClassificationCaseAsync(
        WorkerClaimReason timeoutReason)
    {
        var request = CreateValidRequest();
        { request = request with { VerifyPolicy = WorkerVerifyPolicy.RequireProven }; }
        var methodId = timeoutReason == WorkerClaimReason.ProjectTimeout
            ? "C.ProjectTimeout"
            : "C.MethodTimeout";
        var manifest = CreateTimeoutClassificationManifest(methodId);
        const string inputHash = ValidInputHash;
        var expectedVersions = new WorkerVersionSummary
        {
            WorkerVersion = "launcher-test",
            ApiSpecVersion = "launcher-test"
        };
        var complete = timeoutReason == WorkerClaimReason.None;
        var response = WorkerResultAssembler.Create(
            inputHash,
            manifest,
            complete ? WorkerRunStatus.Complete : WorkerRunStatus.TimedOut,
            WorkerRunFailureReason.None,
            [
                new WorkerCallableResult
                {
                    CallableId = methodId,
                    Coverage = complete
                        ? WorkerCallableCoverage.Complete
                        : WorkerCallableCoverage.Incomplete,
                    Reason = complete
                        ? WorkerCallableCoverageReason.None
                        : timeoutReason == WorkerClaimReason.MethodTimeout
                            ? WorkerCallableCoverageReason.MethodTimeout
                            : WorkerCallableCoverageReason.ProjectTimeout
                },
                new WorkerCallableResult
                {
                    CallableId = "C.UnsupportedBody",
                    Coverage = complete
                        ? WorkerCallableCoverage.Complete
                        : WorkerCallableCoverage.Incomplete,
                    Reason = complete
                        ? WorkerCallableCoverageReason.None
                        : WorkerCallableCoverageReason.SemanticUnknown
                }
            ],
            [
                new WorkerClaimResult
                {
                    ClaimId = "claim-timeout",
                    Outcome = complete
                        ? WorkerClaimOutcome.Proven
                        : WorkerClaimOutcome.Unknown,
                    Reason = complete
                        ? WorkerClaimReason.None
                        : timeoutReason
                },
                new WorkerClaimResult
                {
                    ClaimId = "claim-unsupported-body",
                    Outcome = complete
                        ? WorkerClaimOutcome.Proven
                        : WorkerClaimOutcome.Unknown,
                    Reason = complete
                        ? WorkerClaimReason.None
                        : WorkerClaimReason.UnsupportedBody,
                    EffectCertainty = complete
                        ? WorkerEffectEvidenceCertainty.CompleteMayEffectSummary
                        : WorkerEffectEvidenceCertainty.Unavailable
                }
            ],
            request.Budgets,
            WorkerCacheStatus.Disabled,
            elapsedMilliseconds: 0,
            requestHash: WorkerProtocolJson.ComputeRequestHash(request),
            versions: expectedVersions);

        using var temporary = new TempDirectory(
            "sharpproof-timeout-classification-",
            TestContext.CurrentContext.WorkDirectory);
        var path = Path.Combine(temporary.FullName, "response.json");
        var output = Console.Out;
        var error = Console.Error;
        using var outputCapture = new StringWriter();
        using var errorCapture = new StringWriter();
        try
        {
            Console.SetOut(outputCapture);
            Console.SetError(errorCapture);
            await File.WriteAllTextAsync(path, WorkerProtocolJson.SerializeResponse(response), TestContext.CurrentContext.CancellationToken);
            var exitCode = Program.ValidateAndReport(
                path,
                request,
                inputHash,
                manifest,
                expectedVersions,
                out var valid,
                out _);
            return (valid, exitCode, outputCapture.ToString(), errorCapture.ToString());
        }
        finally
        {
            Console.SetOut(output);
            Console.SetError(error);
        }
    }

    private static WorkerClaimManifest CreateTimeoutClassificationManifest(
        string timeoutCallableId)
    {
        System.ArgumentNullException.ThrowIfNull(timeoutCallableId);
        var location = new WorkerSourceLocation
        {
            Path = @"C:\source\Subject.cs",
            Start = 10,
            Length = 4,
            Line = 2,
            Column = 5
        };
        var manifest = new WorkerClaimManifest
        {
            Callables =
            [
                new WorkerCallableManifestEntry
                {
                    CallableId = timeoutCallableId,
                    SelectedFeatures = [WorkerSelectedFeature.Contracts],
                    SelectionReasons = [
                        WorkerSelectionReason.DiscoveredPostcondition
                    ],
                    Location = location,
                    ClaimIds = ["claim-timeout"]
                },
                new WorkerCallableManifestEntry
                {
                    CallableId = "C.UnsupportedBody",
                    SelectedFeatures = [WorkerSelectedFeature.Effects],
                    SelectionReasons = [WorkerSelectionReason.ExplicitAnnotation],
                    Location = location,
                    ClaimIds = ["claim-unsupported-body"]
                }
            ],
            Claims =
            [
                new WorkerClaimManifestEntry
                {
                    ClaimId = "claim-timeout",
                    CallableId = timeoutCallableId,
                    Kind = WorkerClaimKind.Postcondition,
                    Evidence = WorkerClaimEvidence.DirectClause,
                    Location = location
                },
                new WorkerClaimManifestEntry
                {
                    ClaimId = "claim-unsupported-body",
                    CallableId = "C.UnsupportedBody",
                    Kind = WorkerClaimKind.Effect,
                    Evidence = WorkerClaimEvidence.Attribute,
                    EffectContractKind = WorkerEffectContractKind.EnforcePure,
                    Location = location
                }
            ]
        };
        WorkerProtocolJson.SealManifest(manifest);
        return manifest;
    }

    private static WorkerVerifyRequest CreateValidRequest()
    {
        return new WorkerVerifyRequest
        {
            CompilerManifest = new WorkerFileReference
            {
                Path = "compiler.manifest.json",
                Sha256 = new('c', 64)
            }
        };
    }

    [Test]
    public void SarifProjectionIsDeterministicAndIncludesTypedResults()
    {
        var manifest = CreateSarifManifest();
        var response = new WorkerVerifyResponse
        {
            InputHash = new('a', 64),
            Manifest = manifest,
            RunStatus = WorkerRunStatus.Complete,
            FailureReason = WorkerRunFailureReason.None,
            CallableResults = [
                new WorkerCallableResult {
                    CallableId = "C.M",
                    Coverage = WorkerCallableCoverage.Complete,
                    Reason = WorkerCallableCoverageReason.None,
                    Assumptions = [UsedUserAssumption()]
                },
                new WorkerCallableResult {
                    CallableId = "C.Unsupported",
                    Coverage = WorkerCallableCoverage.Incomplete,
                    Reason = WorkerCallableCoverageReason.UnsupportedCallable
                }
            ],
            ClaimResults = [
                new WorkerClaimResult {
                    ClaimId = "claim-1",
                    Outcome = WorkerClaimOutcome.Refuted,
                    Reason = WorkerClaimReason.None,
                    Model = [
                        new WorkerModelValue {
                            Variable = "value",
                            Kind = "Int64",
                            Value = "0"
                        }
                    ],
                    Assumptions = [UsedUserAssumption()]
                }
            ],
            Summary = new WorkerVerificationSummary
            {
                CacheStatus = WorkerCacheStatus.Disabled,
                Versions = new WorkerVersionSummary
                {
                    WorkerVersion = "1.0.0-test",
                    ApiSpecVersion = "test"
                }
            }
        };
        var request = new WorkerVerifyRequest
        {
            VerifyPolicy = WorkerVerifyPolicy.RequireProven,
            AssumptionPolicy = WorkerAssumptionPolicy.Error
        };

        var first = SarifProjection.Serialize(
            request, response, SarifProjectDirectory);
        var second = SarifProjection.Serialize(
            request, response, SarifProjectDirectory);

        Assert.That(second, Is.EqualTo(first));
        using var document = JsonDocument.Parse(first);
        var root = document.RootElement;
        var run = root.GetProperty("runs")[0];
        var results = run.GetProperty("results");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                root.GetProperty("$schema").GetString(),
                Does.EndWith("sarif-2.1.0.json"));
            JsonAssert.Equal(root, "version", "2.1.0");
            JsonAssert.Equal(run, "invocations[0].executionSuccessful", true);
            Assert.That(results.GetArrayLength(), Is.EqualTo(3));
            JsonAssert.Equal(results[0], "ruleId", "SharpProof.Refuted");
            JsonAssert.Equal(results[0], "kind", "fail");
            JsonAssert.Equal(results[0], "level", "error");
            JsonAssert.Equal(results[0], "partialFingerprints.sharpProofSemanticId/v1", "claim-1");
            var physicalLocation = results[0].GetProperty("locations")[0]
                .GetProperty("physicalLocation");
            JsonAssert.Equal(physicalLocation, "artifactLocation.uri", "file:///C:/source/Subject.cs");
            JsonAssert.Equal(physicalLocation, "region.startLine", 2);
            JsonAssert.Equal(physicalLocation, "region.startColumn", 5);
            JsonAssert.Equal(results[1], "ruleId", "SP0047");
            JsonAssert.Equal(results[1], "level", "error");
            JsonAssert.Equal(results[2], "ruleId", "SP0048");
            JsonAssert.Equal(results[2], "kind", "fail");
            JsonAssert.Equal(results[2], "level", "error");
            JsonAssert.Equal(
                results[2],
                "partialFingerprints.sharpProofSemanticId/v1",
                "C.M");
            var assumptionLocation = results[2].GetProperty("locations")[0]
                .GetProperty("physicalLocation");
            JsonAssert.Equal(
                assumptionLocation,
                "artifactLocation.uri",
                "file:///C:/source/Subject.cs");
            Assert.That(
                run.GetProperty("invocations")[0]
                    .GetProperty("toolExecutionNotifications")
                    .GetArrayLength(),
                Is.EqualTo(0));
        }
    }

    [Test]
    public void SarifProjectionPreservesVacuityAndEffectCertainty()
    {
        var manifest = CreateSarifManifest();
        manifest.Callables = [manifest.Callables[0]];
        manifest.Claims = [manifest.Claims[0]];
        manifest.Callables[0].Assumptions = [];
        var claim = manifest.Claims.Single();
        WorkerProtocolJson.SealManifest(manifest);
        var response = new WorkerVerifyResponse
        {
            InputHash = new('a', 64),
            Manifest = manifest,
            RunStatus = WorkerRunStatus.Complete,
            FailureReason = WorkerRunFailureReason.None,
            CallableResults = [
                new WorkerCallableResult {
                    CallableId = claim.CallableId,
                    Coverage = WorkerCallableCoverage.Complete,
                    Reason = WorkerCallableCoverageReason.None
                }
            ],
            ClaimResults = [
                new WorkerClaimResult {
                    ClaimId = claim.ClaimId,
                    Outcome = WorkerClaimOutcome.Proven,
                    Reason = WorkerClaimReason.None,
                    Vacuity = WorkerVacuityKind.NoModeledNormalReturn
                }
            ]
        };
        var request = new WorkerVerifyRequest();

        using var vacuity = JsonDocument.Parse(
            SarifProjection.Serialize(
                request, response, SarifProjectDirectory));
        JsonAssert.Equal(ResultEvidence(vacuity), "vacuity", "NoModeledNormalReturn");

        manifest.Callables[0].SelectedFeatures = [
            WorkerSelectedFeature.Effects
        ];
        manifest.Callables[0].SelectionReasons = [
            WorkerSelectionReason.ExplicitAnnotation
        ];
        { var originalFixtureRow42902 = claim; claim = claim with { Kind = WorkerClaimKind.Effect }; manifest = manifest with { Claims = manifest.Claims.ReplaceReference(originalFixtureRow42902, claim) }; }
        { var originalFixtureRow42947 = claim; claim = claim with { Evidence = WorkerClaimEvidence.Attribute }; manifest = manifest with { Claims = manifest.Claims.ReplaceReference(originalFixtureRow42947, claim) }; }
        { var originalFixtureRow43003 = claim; claim = claim with { EffectContractKind = WorkerEffectContractKind.DoesNotThrow }; manifest = manifest with { Claims = manifest.Claims.ReplaceReference(originalFixtureRow43003, claim) }; }
        WorkerProtocolJson.SealManifest(manifest);
        response = response with { Manifest = manifest };
        { response = response with { ClaimResults = response.ClaimResults.ReplaceAt(0, response.ClaimResults[0] with { Vacuity = WorkerVacuityKind.None }) }; }
        { response = response with { ClaimResults = response.ClaimResults.ReplaceAt(0, response.ClaimResults[0] with { EffectCertainty = WorkerEffectEvidenceCertainty.CompleteMayEffectSummary }) }; }

        using var certainty = JsonDocument.Parse(
            SarifProjection.Serialize(
                request, response, SarifProjectDirectory));
        JsonAssert.Equal(ResultEvidence(certainty), "effectCertainty", "CompleteMayEffectSummary");
        JsonAssert.Equal(certainty.RootElement, "runs[0].results[0].properties.claim.kind", "Effect");
        JsonAssert.Equal(certainty.RootElement, "runs[0].results[0].properties.claim.evidence", "Attribute");
        JsonAssert.Equal(certainty.RootElement, "runs[0].results[0].properties.claim.effectContractKind", "DoesNotThrow");

        { response = response with { ClaimResults = response.ClaimResults.ReplaceAt(0, response.ClaimResults[0] with { Outcome = WorkerClaimOutcome.Refuted }) }; }
        { response = response with { ClaimResults = response.ClaimResults.ReplaceAt(0, response.ClaimResults[0] with { EffectCertainty = WorkerEffectEvidenceCertainty.DefiniteViolation }) }; }
        {
            response = response with
            {
                ClaimResults = response.ClaimResults.ReplaceAt(0, response.ClaimResults[0] with
                {
                    EffectWitness = new WorkerEffectViolationWitness
                    {
                        Kind = "explicit-throw",
                        Detail = "T:System.InvalidOperationException",
                        Effects = WorkerEffectSet.Throws,
                        ExactExceptionTypeHierarchy = [
                    "System.Private.CoreLib:T:System.InvalidOperationException",
                    "System.Private.CoreLib:T:System.Exception"
                ],
                        Location = new WorkerSourceLocation
                        {
                            Path = "witness.cs",
                            Start = 20,
                            Length = 5,
                            Line = 9,
                            Column = 7
                        }
                    }
                })
            };
        }
        using var refuted = JsonDocument.Parse(
            SarifProjection.Serialize(
                request, response, SarifProjectDirectory));
        var projected = refuted.RootElement.GetProperty("runs")[0]
            .GetProperty("results")[0];
        using (Assert.EnterMultipleScope())
        {
            JsonAssert.Equal(projected, "ruleId", "SharpProof.Refuted");
            Assert.That(
                projected.GetProperty("message").GetProperty("text")
                    .GetString(),
                Does.Contain("concrete explicit-throw")
                    .And.Contain("witness.cs:9:7"));
            JsonAssert.Equal(projected, "locations[0].physicalLocation.region.startLine", 9);
            JsonAssert.Equal(ResultEvidence(refuted), "effectWitness.kind", "explicit-throw");
        }

        static JsonElement ResultEvidence(JsonDocument document)
        {
            System.ArgumentNullException.ThrowIfNull(document);
            return document.RootElement.GetProperty("runs")[0]
                .GetProperty("results")[0]
                .GetProperty("properties")
                .GetProperty("result");
        }
    }

    [TestCase(
        WorkerVacuityKind.ContradictoryPreconditions,
        "review", "none")]
    [TestCase(
        WorkerVacuityKind.NoModeledNormalReturn,
        "review", "none")]
    [TestCase(WorkerVacuityKind.None, "pass", "none")]
    public async Task ProvenVacuityIsVisibleInConsoleAndSarif(
        WorkerVacuityKind vacuity,
        string expectedSarifKind,
        string expectedSarifLevel)
    {
        System.ArgumentNullException.ThrowIfNull(expectedSarifKind);
        System.ArgumentNullException.ThrowIfNull(expectedSarifLevel);
        var expectedVacuityText = vacuity == WorkerVacuityKind.None
            ? string.Empty
            : "[vacuous: " + vacuity + "]";
        var request = CreateValidRequest();
        var manifest = CreateSarifManifest();
        manifest.Callables = [manifest.Callables[0]];
        manifest.Claims = [manifest.Claims[0]];
        manifest.Callables[0].Assumptions = [];
        WorkerProtocolJson.SealManifest(manifest);
        var claim = manifest.Claims.Single();
        var response = new WorkerVerifyResponse
        {
            RequestHash = WorkerProtocolJson.ComputeRequestHash(request),
            InputHash = ValidInputHash,
            Manifest = manifest,
            RunStatus = WorkerRunStatus.Complete,
            FailureReason = WorkerRunFailureReason.None,
            CallableResults = [new WorkerCallableResult
            {
                CallableId = claim.CallableId,
                Coverage = WorkerCallableCoverage.Complete,
                Reason = WorkerCallableCoverageReason.None
            }],
            ClaimResults = [new WorkerClaimResult
            {
                ClaimId = claim.ClaimId,
                Outcome = WorkerClaimOutcome.Proven,
                Reason = WorkerClaimReason.None,
                Vacuity = vacuity,
                ProofCore = vacuity switch
                {
                    WorkerVacuityKind.ContradictoryPreconditions => ["requires:0"],
                    WorkerVacuityKind.NoModeledNormalReturn => ["body:normal-completion"],
                    _ => []
                }
            }],
            Summary = new WorkerVerificationSummary
            {
                CacheStatus = WorkerCacheStatus.Disabled,
                Versions = new WorkerVersionSummary
                {
                    WorkerVersion = "launcher-test",
                    ApiSpecVersion = "launcher-test"
                }
            }
        };
        Assert.That(WorkerProtocolJson.Validate(response).IsValid, Is.True);

        using var temporary = new TempDirectory(
            "sharpproof-vacuity-presentation-",
            TestContext.CurrentContext.WorkDirectory);
        var path = Path.Combine(temporary.FullName, "response.json");
        await File.WriteAllTextAsync(path, WorkerProtocolJson.SerializeResponse(response), TestContext.CurrentContext.CancellationToken);

        var originalOutput = Console.Out;
        var originalError = Console.Error;
        using var output = new StringWriter();
        using var error = new StringWriter();
        var expectedConsoleLine =
            "SharpProof Proven C.M Postcondition claim claim-1" +
            (expectedVacuityText.Length == 0
                ? string.Empty
                : " " + expectedVacuityText);
        var validResponse = false;
        var exitCode = -1;
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            exitCode = Program.ValidateAndReport(
                path,
                request,
                null,
                null,
                null,
                out validResponse,
                out _);
        }
        finally
        {
            Console.SetOut(originalOutput);
            Console.SetError(originalError);
        }

        using var sarif = JsonDocument.Parse(
            SarifProjection.Serialize(request, response, SarifProjectDirectory));
        var result = sarif.RootElement.GetProperty("runs")[0]
            .GetProperty("results")[0];
        var message = result.GetProperty("message").GetProperty("text").GetString();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(validResponse, Is.True, error.ToString());
            Assert.That(exitCode, Is.Zero);
            Assert.That(output.ToString(), Does.Contain(expectedConsoleLine));
            JsonAssert.Equal(result, "kind", expectedSarifKind);
            JsonAssert.Equal(result, "level", expectedSarifLevel);
            if (expectedVacuityText.Length == 0)
            {
                Assert.That(message, Does.Not.Contain("vacuous:"));
            }
            else
            {
                Assert.That(message, Does.Contain(expectedVacuityText));
            }
        }
    }

    [TestCase(
        WorkerClaimOutcome.Proven, WorkerVerifyPolicy.Advisory,
        "pass", "none")]
    [TestCase(
        WorkerClaimOutcome.Refuted, WorkerVerifyPolicy.Advisory,
        "fail", "error")]
    [TestCase(
        WorkerClaimOutcome.Unknown, WorkerVerifyPolicy.Advisory,
        "review", "none")]
    [TestCase(
        WorkerClaimOutcome.Unknown, WorkerVerifyPolicy.WarnOnUnknown,
        "fail", "warning")]
    [TestCase(
        WorkerClaimOutcome.Unknown, WorkerVerifyPolicy.RequireProven,
        "fail", "error")]
    public void SarifClaimPresentationFollowsOutcomeAndPolicy(
        WorkerClaimOutcome outcome, WorkerVerifyPolicy policy,
        string expectedKind, string expectedLevel)
    {
        System.ArgumentNullException.ThrowIfNull(expectedKind);
        System.ArgumentNullException.ThrowIfNull(expectedLevel);
        var response = new WorkerVerifyResponse
        {
            Manifest = CreateSarifManifest(),
            ClaimResults = [
                new WorkerClaimResult {
                    ClaimId = "claim-1",
                    Outcome = outcome,
                    Reason = outcome == WorkerClaimOutcome.Unknown
                        ? WorkerClaimReason.UnsupportedExpression
                        : WorkerClaimReason.None
                }
            ],
            Summary = new WorkerVerificationSummary
            {
                Versions = new WorkerVersionSummary
                {
                    WorkerVersion = "1.0.0-test"
                }
            }
        };
        using var document = JsonDocument.Parse(
            SarifProjection.Serialize(
                new WorkerVerifyRequest { VerifyPolicy = policy },
                response,
                SarifProjectDirectory));
        var result = document.RootElement.GetProperty("runs")[0]
            .GetProperty("results")[0];

        using (Assert.EnterMultipleScope())
        {
            JsonAssert.Equal(result, "ruleId", "SharpProof." + outcome);
            JsonAssert.Equal(result, "kind", expectedKind);
            JsonAssert.Equal(result, "level", expectedLevel);
        }
    }

    [TestCase(WorkerVerifyPolicy.Advisory, "info")]
    [TestCase(WorkerVerifyPolicy.WarnOnUnknown, "warning")]
    [TestCase(WorkerVerifyPolicy.RequireProven, "error")]
    public void VerifyPolicyPresentationUsesNamedMappings(
        WorkerVerifyPolicy policy, string expected)
    {
        System.ArgumentNullException.ThrowIfNull(expected);
        Assert.That(LauncherPresentation.Level(policy, "info"), Is.EqualTo(expected));
    }

    [TestCase(WorkerAssumptionPolicy.Allow, "info")]
    [TestCase(WorkerAssumptionPolicy.Warn, "warning")]
    [TestCase(WorkerAssumptionPolicy.Error, "error")]
    public void AssumptionPolicyPresentationUsesNamedMappings(
        WorkerAssumptionPolicy policy, string expected)
    {
        System.ArgumentNullException.ThrowIfNull(expected);
        Assert.That(LauncherPresentation.Level(policy, "info"), Is.EqualTo(expected));
    }

    [TestCase("advisory", WorkerVerifyPolicy.Advisory)]
    [TestCase("warn-on-unknown", WorkerVerifyPolicy.WarnOnUnknown)]
    [TestCase("require-proven", WorkerVerifyPolicy.RequireProven)]
    public void VerifyPolicyParsingUsesNames(
        string value, WorkerVerifyPolicy expected)
    {
        System.ArgumentNullException.ThrowIfNull(value);
        Assert.That(LauncherPresentation.ParseVerifyPolicy(value), Is.EqualTo(expected));
    }

    [TestCase("allow", WorkerAssumptionPolicy.Allow)]
    [TestCase("warn", WorkerAssumptionPolicy.Warn)]
    [TestCase("error", WorkerAssumptionPolicy.Error)]
    public void AssumptionPolicyParsingUsesNames(
        string value, WorkerAssumptionPolicy expected)
    {
        System.ArgumentNullException.ThrowIfNull(value);
        Assert.That(LauncherPresentation.ParseAssumptionPolicy(value), Is.EqualTo(expected));
    }

    [Test]
    public void NumericPolicyAliasesAreRejected()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.Throws<ArgumentException>(
                (Action)(() => LauncherPresentation.ParseVerifyPolicy("1")));
            Assert.Throws<ArgumentException>(
                (Action)(() => LauncherPresentation.ParseAssumptionPolicy("1")));
        }
    }

    [Test]
    public void UnknownClaimAndEffectKindsAreRejectedExhaustively()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.Throws<ArgumentOutOfRangeException>(
                (Action)(() => LauncherPresentation.ClaimKind(
                    new WorkerClaimManifestEntry
                    {
                        Kind = (WorkerClaimKind)int.MaxValue
                    })));
            Assert.Throws<ArgumentOutOfRangeException>(
                (Action)(() => LauncherPresentation.ClaimKind(
                    new WorkerClaimManifestEntry
                    {
                        Kind = WorkerClaimKind.Effect,
                        EffectContractKind =
                            (WorkerEffectContractKind)int.MaxValue
                    })));
        }
    }

    [Test]
    public void UnknownPresentationPolicyIsRejectedExhaustively()
    {
        Assert.Throws<InvalidOperationException>(
            (Action)(() => LauncherPresentation.Level(
                (WorkerVerifyPolicy)int.MaxValue,
                "info")));
    }

    [Test]
    public void ContainmentFailurePresentationPreservesDedicatedExitCode()
    {
        Assert.That(
            LauncherPresentation.ExitCode(
                WorkerRunStatus.Failed,
                WorkerRunFailureReason.ContainmentFailure),
            Is.EqualTo(125));
        Assert.That(
            LauncherPresentation.ExitCode(
                WorkerRunStatus.Failed,
                WorkerRunFailureReason.InfrastructureFailure),
            Is.EqualTo(3));
    }

    [Test]
    public void SarifProjectionPreservesInfrastructureFailure()
    {
        var manifest = new WorkerClaimManifest();
        WorkerProtocolJson.SealManifest(manifest);
        var response = new WorkerVerifyResponse
        {
            InputHash = new('a', 64),
            Manifest = manifest,
            RunStatus = WorkerRunStatus.Failed,
            FailureReason = WorkerRunFailureReason.InfrastructureFailure,
            Summary = new WorkerVerificationSummary
            {
                CacheStatus = WorkerCacheStatus.Disabled,
                Versions = new WorkerVersionSummary
                {
                    WorkerVersion = "launcher",
                    ApiSpecVersion = "unavailable"
                }
            },
            Errors = [
                new WorkerProtocolError {
                    Code = "infrastructure.test",
                    Message = "Deliberate failure."
                }
            ]
        };

        using var document = JsonDocument.Parse(
            SarifProjection.Serialize(
                new WorkerVerifyRequest
                {
                    AssumptionPolicy = WorkerAssumptionPolicy.Warn
                },
                response,
                SarifProjectDirectory));
        var invocation = document.RootElement.GetProperty("runs")[0]
            .GetProperty("invocations")[0];

        using (Assert.EnterMultipleScope())
        {
            JsonAssert.Equal(invocation, "executionSuccessful", false);
            JsonAssert.Equal(invocation, "properties.runStatus", "Failed");
            JsonAssert.Equal(invocation, "toolExecutionNotifications[0].descriptor.id", "infrastructure.test");
            Assert.That(
                invocation.GetProperty("toolExecutionNotifications")
                    .GetArrayLength(),
                Is.EqualTo(1));
        }
    }

    private static WorkerClaimManifest CreateSarifManifest()
    {
        var location = new WorkerSourceLocation
        {
            Path = @"C:\source\Subject.cs",
            Start = 10,
            Length = 4,
            Line = 2,
            Column = 5
        };
        var manifest = new WorkerClaimManifest
        {
            Callables = [
                new WorkerCallableManifestEntry {
                    CallableId = "C.M",
                    SelectedFeatures = [WorkerSelectedFeature.Contracts],
                    SelectionReasons = [
                        WorkerSelectionReason.DiscoveredPostcondition
                    ],
                    Location = location,
                    ClaimIds = ["claim-1"],
                    Assumptions = [
                        new WorkerAssumptionEvidence {
                            Id = "assumption-1",
                            Kind = WorkerAssumptionKind.UserAssume
                        }
                    ]
                },
                new WorkerCallableManifestEntry {
                    CallableId = "C.Unsupported",
                    SelectedFeatures = [WorkerSelectedFeature.Effects],
                    SelectionReasons = [
                        WorkerSelectionReason.ExplicitAnnotation
                    ],
                    Location = location,
                    ClaimIds = ["claim-2"]
                }
            ],
            Claims = [
                new WorkerClaimManifestEntry {
                    ClaimId = "claim-1",
                    CallableId = "C.M",
                    Kind = WorkerClaimKind.Postcondition,
                    Evidence = WorkerClaimEvidence.DirectClause,
                    Location = location
                },
                new WorkerClaimManifestEntry {
                    ClaimId = "claim-2",
                    CallableId = "C.Unsupported",
                    Kind = WorkerClaimKind.Effect,
                    Evidence = WorkerClaimEvidence.Attribute,
                    EffectContractKind = WorkerEffectContractKind.EnforcePure,
                    Location = location
                }
            ]
        };
        WorkerProtocolJson.SealManifest(manifest);
        return manifest;
    }

    private static WorkerAssumptionEvidence UsedUserAssumption()
    {
        return new()
        {
            Id = "assumption-1",
            Kind = WorkerAssumptionKind.UserAssume,
            Used = true
        };
    }

    private static void AssertRequestProjectionRejects(ImmutableArray<string> arguments)
    {
        if (arguments.IsDefault)
        { throw new ArgumentNullException(nameof(arguments)); }
        Assert.That(
            LauncherArguments.TryParse(arguments, out var parsed),
            Is.True);
        Assert.That(
            (Action)(() => parsed.CreateRequest(out _, out _, TestContext.CurrentContext.CancellationToken)),
            Throws.TypeOf<ArgumentException>());
    }

    private static ImmutableArray<string> ProjectionArguments(
        string worker = "worker.dll",
        string request = "request.json",
        string result = "result.json",
        string compilerManifest = "missing-compiler-manifest.json",
        string? cacheDirectory = null,
        bool? cacheEnabled = null)
    {
        System.ArgumentNullException.ThrowIfNull(compilerManifest);
        System.ArgumentNullException.ThrowIfNull(request);
        System.ArgumentNullException.ThrowIfNull(result);
        System.ArgumentNullException.ThrowIfNull(worker);
        ImmutableArray<string> cacheArguments = cacheDirectory == null
            ? []
            : cacheEnabled.HasValue
                ? [
                    "--cache-enabled",
                    cacheEnabled.Value ? "true" : "false",
                    "--cache-directory", cacheDirectory
                ]
                : ["--cache-directory", cacheDirectory];
        return [
            "verify",
            "--worker", worker,
            "--request", request,
            "--result", result,
            "--compiler-manifest", compilerManifest,
            ..cacheArguments,
            "--verify-policy", "advisory",
            "--assumption-policy", "allow"
        ];
    }

    private static ImmutableArray<string> ValidArguments()
    {
        return ProjectionArguments(compilerManifest: "compiler-manifest.json");
    }
}
