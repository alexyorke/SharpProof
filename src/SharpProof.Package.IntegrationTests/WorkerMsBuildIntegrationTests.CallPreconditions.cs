using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security;
using System.Text.Json;
using System.Xml.Linq;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Host;
using SharpProof.Worker;
using SharpProof.Worker.Launcher;
using SharpProof.Worker.Protocol;

namespace SharpProof.Package.Test;

public sealed partial class WorkerMsBuildIntegrationTests
{
    [TestCase("public static int Caller() { return F(-1); }", "error SP0051", TestName = "StrictBuildFailsWhenACallViolatesItsCallee")]
    [TestCase(
        "public static int Forward(int value) { return F(value); }",
        "error SP0051",
        TestName = "StrictBuildFailsWhenACallerForwardsItsInput"
    )]
    [TestCase(
        "public static int Caller() { return F(System.Environment.TickCount); }",
        "error SP0047",
        TestName = "StrictBuildFailsWhenACallCannotBeProven"
    )]
    public async Task StrictBuildRejectsAnUnestablishedCallPrecondition(string caller, string expected)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(expected);

        await RequireContainerWorkerAsync();
        using var project = await ConsumerProject.CreateAsync(CallPreconditionSource(caller));
        var build = await project.BuildAsync(verify: null, [("SharpProofProfile", "strict")]);
        var response = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(project.ResultPath))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
            Assert.That(build.Output, Does.Contain(expected), build.Output);
            Assert.That(response.Manifest.Claims.Select(static claim => claim.Kind), Has.Member(WorkerClaimKind.CallPrecondition));
        }
    }

    [Test]
    public async Task StrictBuildPassesWhenTheCallerSatisfiesItsCallee()
    {
        await RequireContainerWorkerAsync();
        using var project = await ConsumerProject.CreateAsync(
            CallPreconditionSource(
                """
                public static int Caller(int value) { return value > 0 ? F(value) : 0; }
                public static int Forward(int value) { Contract.Requires(value > 0); return F(value); }
                """
            )
        );
        var build = await project.BuildAsync(verify: null, [("SharpProofProfile", "strict")]);

        Assert.That(build.ExitCode, Is.Zero, build.Output);

        var response = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(project.ResultPath))!;

        Assert.That(response.ClaimResults.Select(static result => result.Outcome), Is.All.EqualTo(WorkerClaimOutcome.Proven));
    }

    // A real referenced project: the consumer compiles against its reference
    // assembly, which keeps the closed parameter attributes.
    [Test]
    public async Task StrictBuildChecksClosedAttributesOfAReferencedProject()
    {
        await RequireContainerWorkerAsync();
        using var project = await ConsumerProject.CreateWithLibraryAsync(
            """
            public static class Consumer {
                public static int BadNull() { return Remote.Length(null); }
                public static int BadRange() { return Remote.Pick(10); }
                public static int Good(string text, int index) { return text != null && index >= 0 && index <= 9 ? Remote.Length(text) + Remote.Pick(index) : 0; }
                public static int Dispatched(Shape shape) { return shape.Area(0); }
            }
            """,
            """
            using SharpProof.Attributes;
            public static class Remote {
                public static int Length([NonNull] string text) => text.Length;
                public static int Pick([InRange(0, 9)] int index) => index;
            }
            public class Shape { public virtual int Area([Positive] int side) => side * side; }
            """
        );
        var build = await project.BuildAsync(verify: null, [("SharpProofProfile", "strict")]);
        var response = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(project.ResultPath))!;
        var outcomes = response
            .Manifest.Claims.Where(static claim => claim.Kind == WorkerClaimKind.CallPrecondition)
            .Select(claim =>
                (
                    Caller: claim.CallableId,
                    claim.CallPrecondition!.MetadataClause?.Attribute,
                    response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId).Outcome
                )
            )
            .ToImmutableArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
            Assert.That(build.Output, Does.Contain("error SP0051").And.Contain("[NonNull] on parameter 0 in Library"), build.Output);
            Assert.That(
                outcomes
                    .Where(static row => row.Caller.Contains("BadNull", StringComparison.Ordinal))
                    .Select(static row => (row.Attribute, row.Outcome)),
                Is.EqualTo(new[] { ((string?)"NonNull", WorkerClaimOutcome.Refuted) })
            );
            Assert.That(
                outcomes
                    .Where(static row => row.Caller.Contains("BadRange", StringComparison.Ordinal))
                    .Select(static row => (row.Attribute, row.Outcome)),
                Is.EqualTo(new[] { ((string?)"InRange(0, 9)", WorkerClaimOutcome.Refuted) })
            );
            Assert.That(
                outcomes.Where(static row => row.Caller.Contains("Good", StringComparison.Ordinal)).Select(static row => row.Outcome),
                Is.EqualTo(new[] { WorkerClaimOutcome.Proven, WorkerClaimOutcome.Proven })
            );
            Assert.That(outcomes.Select(static row => row.Caller), Has.None.Contains("Dispatched"));
            Assert.That(response.Manifest.UncheckedCallSites, Is.EqualTo(1));
        }
    }

    private static ImmutableArray<(string Caller, string? ExportedBy, WorkerClaimOutcome Outcome)> ExportedOutcomes(
        WorkerVerifyResponse response
    )
    {
        ArgumentNullException.ThrowIfNull(response);
        return
        [
            .. response
                .Manifest.Claims.Where(static claim => claim.Kind == WorkerClaimKind.CallPrecondition)
                .Select(claim =>
                    (
                        claim.CallableId,
                        claim.CallPrecondition!.ExportedBy,
                        response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId).Outcome
                    )
                ),
        ];
    }

    // A referenced project in the same build exports the Requires of its
    // callables. The consumer checks them at its calls, cites the library's
    // clause, and counts every call it cannot check.
    [Test]
    public async Task StrictBuildChecksExportedRequiresOfAReferencedProject()
    {
        await RequireContainerWorkerAsync();
        using var project = await ConsumerProject.CreateWithVerifiedLibraryAsync(ExportingConsumerSource, ExportingLibrarySource);
        var build = await project.BuildAsync(verify: null, []);
        var response = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(project.ResultPath))!;
        var outcomes = ExportedOutcomes(response);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
            Assert.That(
                build.Output,
                Does.Contain("error SP0051").And.Contain("Library.cs(4,").And.Contain("exported by Library"),
                build.Output
            );
            Assert.That(
                outcomes
                    .Where(static row => row.Caller.Contains("Bad", StringComparison.Ordinal))
                    .Select(static row => (row.ExportedBy, row.Outcome)),
                Is.EqualTo(new[] { ((string?)"Library", WorkerClaimOutcome.Refuted) })
            );
            Assert.That(
                outcomes
                    .Where(static row => row.Caller.Contains("Good", StringComparison.Ordinal))
                    .Select(static row => (row.ExportedBy, row.Outcome)),
                Is.EqualTo(new[] { ((string?)"Library", WorkerClaimOutcome.Proven) })
            );
            // Dispatch and a clause that reads a field are excluded, and counted.
            Assert.That(outcomes.Select(static row => row.Caller), Has.None.Contains("Dispatched").And.None.Contains("State"));
            Assert.That(response.Manifest.UncheckedCallSites, Is.EqualTo(2));
            Assert.That(File.Exists(project.LibraryContractsExportPath("net8.0")), Is.True);
        }
    }

    // An export the build did not regenerate for the library it now
    // references, or one whose stamp was altered, is never checked: its
    // callees' calls are counted unchecked instead.
    [Test]
    public async Task StaleOrForgedExportLeavesCallsUnchecked()
    {
        await RequireContainerWorkerAsync();
        using var project = await ConsumerProject.CreateWithVerifiedLibraryAsync(ExportingConsumerSource, ExportingLibrarySource);
        _ = await project.BuildAsync(verify: null, []);
        var exportPath = project.LibraryContractsExportPath("net8.0");
        var original = await File.ReadAllTextAsync(exportPath);

        Assert.That(
            ExportedOutcomes(WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(project.ResultPath))!)
                .Select(static row => row.ExportedBy),
            Has.Member("Library")
        );

        // A new public member changes the reference image the consumer binds.
        await project.WriteLibrarySourceAsync(
            ExportingLibrarySource.Replace(
                "public static class Remote {",
                "public static class Remote { public static int Added() => 1;",
                StringComparison.Ordinal
            )
        );
        _ = await project.BuildAsync(verify: null, []);

        Assert.That(await File.ReadAllTextAsync(exportPath), Is.Not.EqualTo(original));
        await File.WriteAllTextAsync(exportPath, original, new System.Text.UTF8Encoding(false));
        var stale = await project.BuildAsync(verify: null, []);
        var staleResponse = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(project.ResultPath))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stale.ExitCode, Is.Zero, stale.Output);
            Assert.That(ExportedOutcomes(staleResponse), Is.Empty);
            Assert.That(staleResponse.Manifest.UncheckedCallSites, Is.EqualTo(4));
        }

        // Restamp the current export with image hashes nothing produced. The
        // consumer binds the reference image, so every stamped image changes.
        await project.WriteLibrarySourceAsync(ExportingLibrarySource);
        _ = await project.BuildAsync(verify: null, []);
        var current = await File.ReadAllTextAsync(exportPath);
        var stamps = System.Text.RegularExpressions.Regex.Matches(current, "\"sha256\":\"[0-9a-f]{64}\"");

        Assert.That(stamps, Has.Count.EqualTo(2), current);
        await File.WriteAllTextAsync(
            exportPath,
            System.Text.RegularExpressions.Regex.Replace(
                current,
                "\"sha256\":\"[0-9a-f]{64}\"",
                "\"sha256\":\"" + new string('0', 64) + "\""
            ),
            new System.Text.UTF8Encoding(false)
        );
        var forged = await project.BuildAsync(verify: null, []);
        var forgedResponse = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(project.ResultPath))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(forged.ExitCode, Is.Zero, forged.Output);
            Assert.That(ExportedOutcomes(forgedResponse), Is.Empty);
            Assert.That(forgedResponse.Manifest.UncheckedCallSites, Is.EqualTo(4));
        }
    }

    // A multi-targeting library exports per target framework; the consumer
    // reads the export of the framework it references.
    [Test]
    public async Task MultiTargetLibraryExportsPerFramework()
    {
        await RequireContainerWorkerAsync();
        using var project = await ConsumerProject.CreateWithVerifiedLibraryAsync(
            ExportingConsumerSource,
            ExportingLibrarySource,
            libraryFrameworks: "net8.0;net10.0"
        );
        var library = await project.BuildLibraryAsync();

        Assert.That(library.ExitCode, Is.Zero, library.Output);

        var build = await project.BuildAsync(verify: null, []);
        var response = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(project.ResultPath))!;
        var manifest = await File.ReadAllTextAsync(project.CompilerManifestPath);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
            Assert.That(File.Exists(project.LibraryContractsExportPath("net8.0")), Is.True);
            Assert.That(File.Exists(project.LibraryContractsExportPath("net10.0")), Is.True);
            Assert.That(manifest, Does.Contain("Library/obj/Release/net8.0/SharpProof/contracts-export.json"));
            Assert.That(
                ExportedOutcomes(response).Select(static row => row.Outcome),
                Is.EquivalentTo(new[] { WorkerClaimOutcome.Refuted, WorkerClaimOutcome.Proven })
            );
        }
    }

    private static string CallPreconditionSource(string members)
    {
        ArgumentNullException.ThrowIfNull(members);
        return $$"""
            using SharpProof.Attributes;
            public static class Subject {
                public static int F(int x) { Contract.Requires(x > 0); return x; }
                {{members}}
            }
            """;
    }

    [Test]
    public async Task RefutationAndHardBoundaryFailuresFailClosed()
    {
        await RequireContainerWorkerAsync();
        using var refuted = await ConsumerProject.CreateAsync(
            """
            using SharpProof.Attributes;
            public static class Subject {
                public static long Broken(long value) {
                    Contract.Ensures(Contract.Result<long>() > value);
                    return value;
                }
            }
            """
        );
        var refutedBuild = await refuted.BuildAsync(verify: true, []);

        Assert.That(refutedBuild.ExitCode, Is.Not.Zero);
        Assert.That(refutedBuild.Output, Does.Contain("SP0051"));

        var response = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(refuted.ResultPath))!;
        var refutedRequest = WorkerProtocolJson.DeserializeRequest(await File.ReadAllTextAsync(refuted.RequestPath))!;
        await AssertPublicationBindingAsync(refutedRequest, response);

        Assert.That(response.ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));

        var refutedInvocationManifest = await refuted.CopyCompilerManifestForInvocationAsync();
        var repeatedRefutation = await refuted.RunVerificationTargetAsync([("_SharpProofCompilerManifestPath", refutedInvocationManifest)]);

        Assert.That(repeatedRefutation.ExitCode, Is.Not.Zero, repeatedRefutation.Output);
        Assert.That(repeatedRefutation.Output, Does.Contain("SP0051"));

        using var timedOut = await ConsumerProject.CreateAsync(IdentitySource);
        var timedOutBuild = await timedOut.BuildAsync(
            verify: true,
            [
                ("SharpProofVerifyPolicy", "advisory"),
                ("SharpProofVerifyMethodWallTimeMilliseconds", "1"),
                ("SharpProofVerifyProjectWallTimeMilliseconds", "1"),
                ("SharpProofVerifyTerminationGraceMilliseconds", "1"),
            ]
        );

        Assert.That(File.Exists(timedOut.ResultPath), Is.True, timedOutBuild.Output);

        var timedOutResponse = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(timedOut.ResultPath))!;
        var publishedTimeout =
            timedOutResponse.RunStatus == WorkerRunStatus.TimedOut && timedOutResponse.FailureReason == WorkerRunFailureReason.None;
        var failClosedContainment =
            timedOutResponse.RunStatus == WorkerRunStatus.Failed
            && timedOutResponse.FailureReason == WorkerRunFailureReason.ContainmentFailure;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(publishedTimeout || failClosedContainment, Is.True);
            Assert.That(WorkerProtocolJson.Validate(timedOutResponse).IsValid, Is.True);
            if (publishedTimeout)
            {
                Assert.That(timedOutBuild.ExitCode, Is.Zero, timedOutBuild.Output);
                Assert.That(timedOutBuild.Output, Does.Contain(VerifierDiagnosticCodes.IncompleteSelectedCallable));
            }
            else
            {
                Assert.That(timedOutBuild.ExitCode, Is.Not.Zero, timedOutBuild.Output);
            }
        }

        using var strictTimeout = await ConsumerProject.CreateAsync(IdentitySource);
        var strictTimeoutBuild = await strictTimeout.BuildAsync(
            verify: true,
            [
                ("SharpProofVerifyPolicy", "require-proven"),
                ("SharpProofVerifyMethodWallTimeMilliseconds", "1"),
                ("SharpProofVerifyProjectWallTimeMilliseconds", "1"),
                ("SharpProofVerifyTerminationGraceMilliseconds", "1"),
            ]
        );

        Assert.That(strictTimeoutBuild.ExitCode, Is.Not.Zero);
        Assert.That(strictTimeoutBuild.Output, Does.Contain(VerifierDiagnosticCodes.IncompleteSelectedCallable));
    }

    private static async Task<BuildResult> BuildOkAsync(Task<BuildResult> resultTask)
    {
        ArgumentNullException.ThrowIfNull(resultTask);
        var result = await resultTask;
        Assert.That(result.ExitCode, Is.Zero, result.Output);
        return result;
    }

    private static string SemanticPayload(WorkerVerifyResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return System.Text.Json.JsonSerializer.Serialize(
            new
            {
                response.Manifest,
                response.RunStatus,
                response.FailureReason,
                response.CallableResults,
                response.ClaimResults,
                response.Errors,
            },
            WorkerProtocolJson.Options
        );
    }

    private static string WorkerOutputPath()
    {
        var configuration = new DirectoryInfo(Path.GetDirectoryName(typeof(WorkerMsBuildIntegrationTests).Assembly.Location)!).Parent?.Name
            ?? throw new InvalidOperationException("The test build configuration was not found.");
        return Path.Combine(
            TestRepository.FindRoot(),
            "src",
            "SharpProof.Worker",
            "bin",
            configuration,
            "net10.0",
            "SharpProof.Worker.dll"
        );
    }

    private static async Task RequireContainerWorkerAsync()
    {
        TestRepository.RequireCanonicalContainer();
        _ = await ContainerContract.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken);
    }

    private static IEnumerable<string?> CompilerVisibleProperties(XDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document
            .Descendants("CompilerVisibleProperty")
            .SelectMany(static property =>
                (property.Attribute("Include")?.Value ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries)
            );
    }
}
