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
    [Test]
    public async Task StrictProfileEnablesRequireProvenAndRejectsAssumptionsByDefault()
    {
        await RequireContainerWorkerAsync();
        using var project = await ConsumerProject.CreateAsync(IdentitySource);
        await File.WriteAllTextAsync(
            Path.Combine(project.Root, ".globalconfig"),
            """
            is_global = true
            sharpproof_profile = strict
            sharpproof_features = effects
            """,
            new System.Text.UTF8Encoding(false)
, TestContext.CurrentContext.CancellationToken        );

        var build = await BuildOkAsync(project.BuildAsync(verify: null, [("SharpProofProfile", "strict")]));
        var request = WorkerProtocolJson.DeserializeRequest(await File.ReadAllTextAsync(project.RequestPath, TestContext.CurrentContext.CancellationToken))!;
        var artifact = await CompilerManifestArtifact.ReadAsync(request.CompilerManifest.Path);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(artifact.Features, Is.EqualTo(WorkerFeatureSet.Effects));
            Assert.That(request.VerifyPolicy, Is.EqualTo(WorkerVerifyPolicy.RequireProven));
            Assert.That(request.AssumptionPolicy, Is.EqualTo(WorkerAssumptionPolicy.Error));
        }
    }

    [TestCase("method")]
    [TestCase("type")]
    [TestCase("assembly")]
    public async Task SuppressedClaimsRemainInStrictVerification(string scope)
    {
        ArgumentNullException.ThrowIfNull(scope);

        await RequireContainerWorkerAsync();
        const string template = """
            using SharpProof.Attributes;
            ASSEMBLY_SUPPRESSION
            TYPE_SUPPRESSION
            public static class Subject {
                METHOD_SUPPRESSION
                [DoesNotThrow]
                public static void Throwing() =>
                    throw new System.InvalidOperationException();

                METHOD_SUPPRESSION
                public static long Wrong(long value) {
                    Contract.Ensures(
                        Contract.Result<long>() > value);
                    return value;
                }
            }
            """;
        const string suppression = "[SharpProofSuppress(\"reviewed scope\")]";
        var source = template
            .Replace(
                "ASSEMBLY_SUPPRESSION",
                scope == "assembly" ? "[assembly: SharpProofSuppress(\"reviewed scope\")]" : string.Empty,
                StringComparison.Ordinal
            )
            .Replace("TYPE_SUPPRESSION", scope == "type" ? suppression : string.Empty, StringComparison.Ordinal)
            .Replace("METHOD_SUPPRESSION", scope == "method" ? suppression : string.Empty, StringComparison.Ordinal);
        using var project = await ConsumerProject.CreateAsync(source);

        var build = await project.BuildAsync(verify: null, [("SharpProofProfile", "strict")]);

        Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
        Assert.That(build.Output, Does.Contain("error SP0051"), build.Output);

        var request = WorkerProtocolJson.DeserializeRequest(await File.ReadAllTextAsync(project.RequestPath, TestContext.CurrentContext.CancellationToken))!;
        var response = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(project.ResultPath, TestContext.CurrentContext.CancellationToken))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.VerifyPolicy, Is.EqualTo(WorkerVerifyPolicy.RequireProven));
            Assert.That(response.Manifest.Callables, Has.Length.EqualTo(2));
            Assert.That(response.Manifest.Claims, Has.Length.EqualTo(2));
            Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(response.CallableResults.Length, Is.EqualTo(2));
            Assert.That(response.ClaimResults.Length, Is.EqualTo(2));
            Assert.That(response.ClaimResults, Has.Length.EqualTo(2));
            var outcomesByKind = response
                .Manifest.Claims.Join(
                    response.ClaimResults,
                    static claim => claim.ClaimId,
                    static result => result.ClaimId,
                    static (claim, result) =>
                        claim is null ? throw new System.ArgumentNullException(nameof(claim))
                        : result is null ? throw new System.ArgumentNullException(nameof(result))
                        : (
                            new
                            {
                                claim.Kind,
                                result.Outcome,
                                result.Reason,
                            }
                        )
                )
                .ToImmutableArray();
            Assert.That(
                outcomesByKind.Single(static result => result.Kind == WorkerClaimKind.Postcondition).Outcome,
                Is.EqualTo(WorkerClaimOutcome.Refuted),
                string.Join(", ", outcomesByKind.Select(static result => $"{result.Kind}={result.Outcome}/{result.Reason}"))
                    + Environment.NewLine
                    + build.Output
            );
            Assert.That(
                response.ClaimResults.Count(static claim => claim.Outcome == WorkerClaimOutcome.Refuted),
                Is.GreaterThanOrEqualTo(1)
            );
            Assert.That(
                outcomesByKind.Single(static result => result.Kind == WorkerClaimKind.Effect).Outcome,
                Is.EqualTo(WorkerClaimOutcome.Refuted)
            );
        }
    }

    [Test]
    public async Task StrictProfileCannotDisableVerification()
    {
        using var project = await ConsumerProject.CreateAsync(IdentitySource);

        var build = await project.BuildAsync(verify: false, [("SharpProofProfile", "strict")]);

        Assert.That(build.ExitCode, Is.Not.Zero);
        Assert.That(build.Output, Does.Contain("SharpProofProfile=strict requires SharpProofVerify=true"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MinimalContractProvesUnderStrictWorkerVerification(bool checkOverflowUnderflow)
    {
        await RequireContainerWorkerAsync();
        using var project = await ConsumerProject.CreateConfiguredAsync(
            """
            using SharpProof.Attributes;

            public static class Calculator
            {
                public static long Increment(long value)
                {
                    Contract.Requires(value >= 0 && value < long.MaxValue);
                    Contract.Ensures(Contract.Result<long>() == Contract.Old(value) + 1);
                    return checked(value + 1);
                }
            }
            """,
            [
                ("SharpProofProfile", "strict"),
                ("SharpProofFeatures", "all"),
                ("SharpProofVerifyPolicy", "require-proven"),
                ("SharpProofAssumptionPolicy", "error"),
                ("CheckForOverflowUnderflow", checkOverflowUnderflow ? "true" : "false"),
            ]
        );

        var build = await project.BuildAsync(verify: true, []);
        var response = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(project.ResultPath, TestContext.CurrentContext.CancellationToken))!;
        var claim = response.ClaimResults.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(build.ExitCode, Is.Zero, build.Output);
            Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        }
    }

    [Test]
    public async Task UncheckedIntIncrementOverflowProducesReplayedRefutation()
    {
        await RequireContainerWorkerAsync();
        using var project = await ConsumerProject.CreateConfiguredAsync(
            """
            using SharpProof.Attributes;

            public static class Calculator
            {
                public static int Increment(int value)
                {
                    Contract.Requires(value >= 0);
                    Contract.Ensures(Contract.Result<int>() > value);
                    return value + 1;
                }
            }
            """,
            [
                ("SharpProofProfile", "strict"),
                ("SharpProofFeatures", "all"),
                ("SharpProofVerifyPolicy", "require-proven"),
                ("SharpProofAssumptionPolicy", "error"),
            ]
        );

        var build = await project.BuildAsync(verify: true, []);
        var response = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(project.ResultPath, TestContext.CurrentContext.CancellationToken))!;
        var claim = response.ClaimResults.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
            Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
            Assert.That(claim.Reason, Is.EqualTo(WorkerClaimReason.None));
        }
    }

    [Test]
    public async Task ProjectBodyConfigurationRejectsRetiredMode()
    {
        await RequireContainerWorkerAsync();
        using var strict = await ConsumerProject.CreateConfiguredAsync(
            IdentitySource,
            [("SharpProofProfile", "strict"), ("SharpProofFeatures", "contracts")]
        );

        var strictBuild = await BuildOkAsync(strict.BuildAsync(verify: null, []));
        var strictRequest = WorkerProtocolJson.DeserializeRequest(await File.ReadAllTextAsync(strict.RequestPath, TestContext.CurrentContext.CancellationToken))!;
        var strictArtifact = await CompilerManifestArtifact.ReadAsync(strictRequest.CompilerManifest.Path);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(strictArtifact.Features, Is.EqualTo(WorkerFeatureSet.Contracts));
            Assert.That(strictRequest.VerifyPolicy, Is.EqualTo(WorkerVerifyPolicy.RequireProven));
            Assert.That(strictRequest.AssumptionPolicy, Is.EqualTo(WorkerAssumptionPolicy.Error));
        }

        using var legacy = await ConsumerProject.CreateConfiguredAsync(IdentitySource, [("SharpProofMode", "contracts")]);
        var legacyBuild = await legacy.BuildAsync(verify: true, []);

        Assert.That(legacyBuild.ExitCode, Is.Not.Zero);
        Assert.That(legacyBuild.Output, Does.Contain("SharpProofMode is not supported"));
        Assert.That(File.Exists(legacy.RequestPath), Is.False);
    }

    [Test]
    public async Task UnknownClaimSeverityFollowsVerificationPolicy()
    {
        await RequireContainerWorkerAsync();
        using var project = await ConsumerProject.CreateAsync(
            """
            using SharpProof.Attributes;
            public static class Subject {
                public static long Normalize(long value) {
                    Contract.Ensures(Contract.Result<long>() / value == 0L);
                    return 0L;
                }
            }
            """
        );

        var advisory = await BuildOkAsync(project.BuildAsync(verify: true, [("SharpProofVerifyPolicy", "advisory")]));

        Assert.That(advisory.Output, Does.Contain("info SP0047"));

        var invocationManifest = await project.CopyCompilerManifestForInvocationAsync();

        var warning = await BuildOkAsync(
            project.RunVerificationTargetAsync([
                ("_SharpProofCompilerManifestPath", invocationManifest),
                ("SharpProofVerifyPolicy", "warn-on-unknown"),
            ])
        );

        Assert.That(warning.Output, Does.Contain("warning SP0047"));

        var promotedWarning = await project.RunVerificationTargetAsync([
            ("_SharpProofCompilerManifestPath", invocationManifest),
            ("SharpProofVerifyPolicy", "warn-on-unknown"),
            ("MSBuildWarningsAsErrors", "SP0047"),
        ]);

        Assert.That(promotedWarning.ExitCode, Is.Not.Zero, promotedWarning.Output);
        Assert.That(promotedWarning.Output, Does.Contain("SP0047"));

        var required = await project.RunVerificationTargetAsync([
            ("_SharpProofCompilerManifestPath", invocationManifest),
            ("SharpProofVerifyPolicy", "require-proven"),
        ]);

        Assert.That(required.ExitCode, Is.Not.Zero);
        Assert.That(required.Output, Does.Contain("error SP0047"));
        Assert.That(required.Output, Does.Not.Contain("SharpProof verifier failed with exit code"));
    }

    [Test]
    public async Task TopLevelClaimWithTrailingCommentReachesTheWorker()
    {
        await RequireContainerWorkerAsync();
        const string source = "using SharpProof.Attributes;\n" + "Contract.Ensures(true);\n" + "return;\n" + "// trailing comment\n";
        using var project = await ConsumerProject.CreateConfiguredAsync(source, [("OutputType", "Exe")]);

        Assert.That(await File.ReadAllTextAsync(Path.Combine(project.Root, "Subject.cs"), TestContext.CurrentContext.CancellationToken), Is.EqualTo(source));

        var build = await BuildOkAsync(project.BuildAsync(verify: true, [("SharpProofVerifyPolicy", "advisory")]));
        var response = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(project.ResultPath, TestContext.CurrentContext.CancellationToken))!;
        var callable = response.Manifest.Callables.Single();
        var claimEntry = response.Manifest.Claims.Single();
        var claim = response.ClaimResults.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(response.Manifest.Claims, Has.Length.EqualTo(1));
            Assert.That(callable.CallableId, Is.EqualTo("M:Program.<Main>$(System.String[])"));
            Assert.That(callable.Location.Start, Is.Zero);
            Assert.That(
                callable.Location.Start + callable.Location.Length,
                Is.LessThan(source.IndexOf("// trailing comment", StringComparison.Ordinal))
            );
            Assert.That(claimEntry.Location.Start, Is.GreaterThanOrEqualTo(callable.Location.Start));
            Assert.That(
                claimEntry.Location.Start + claimEntry.Location.Length,
                Is.LessThanOrEqualTo(callable.Location.Start + callable.Location.Length)
            );
            Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
            Assert.That(claim.Reason, Is.EqualTo(WorkerClaimReason.UnsupportedCallable));
            Assert.That(build.Output, Does.Not.Contain("SharpProof launcher input is invalid"));
        }
    }

    [Test]
    public async Task VerificationPoliciesIgnoreSurroundingWhitespace()
    {
        await RequireContainerWorkerAsync();
        using var project = await ConsumerProject.CreateAsync(IdentitySource);

        var build = await BuildOkAsync(
            project.BuildAsync(verify: true, [("SharpProofVerifyPolicy", " Advisory "), ("SharpProofAssumptionPolicy", " Allow ")])
        );
        var request = WorkerProtocolJson.DeserializeRequest(await File.ReadAllTextAsync(project.RequestPath, TestContext.CurrentContext.CancellationToken))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.VerifyPolicy, Is.EqualTo(WorkerVerifyPolicy.Advisory));
            Assert.That(request.AssumptionPolicy, Is.EqualTo(WorkerAssumptionPolicy.Allow));
        }
    }
}
