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

        BuildResult build;
        WorkerVerifyRequest request;
        WorkerVerifyResponse response;
        ImmutableArray<WorkerCallableManifestEntry> callables;
        ImmutableArray<WorkerClaimManifestEntry> claims;
        ImmutableArray<WorkerCallableResult> callableResults;
        ImmutableArray<WorkerClaimResult> claimResults;
        if (scope is "method" or "type")
        {
            var shared = await GetSharedStrictNet8BatchAsync();
            build = shared.Build;
            request = shared.Request;
            response = shared.Response;
            var prefix = scope == "method" ? "M:MethodSuppressedSubject." : "M:TypeSuppressedSubject.";
            callables = response.Manifest.Callables.Where(c => c.CallableId.StartsWith(prefix, StringComparison.Ordinal)).ToImmutableArray();
            var callableIds = callables.Select(static c => c.CallableId).ToImmutableHashSet(StringComparer.Ordinal);
            claims = response.Manifest.Claims.Where(c => callableIds.Contains(c.CallableId)).ToImmutableArray();
            var claimIds = claims.Select(static c => c.ClaimId).ToImmutableHashSet(StringComparer.Ordinal);
            callableResults = response.CallableResults.Where(c => callableIds.Contains(c.CallableId)).ToImmutableArray();
            claimResults = response.ClaimResults.Where(c => claimIds.Contains(c.ClaimId)).ToImmutableArray();
        }
        else
        {
            await RequireContainerWorkerAsync();
            const string source = """
                using SharpProof.Attributes;
                [assembly: SharpProofSuppress("reviewed scope")]
                public static class Subject {
                    [DoesNotThrow]
                    public static void Throwing() =>
                        throw new System.InvalidOperationException();

                    public static long Wrong(long value) {
                        Contract.Ensures(
                            Contract.Result<long>() > value);
                        return value;
                    }
                }
                """;
            using var project = await ConsumerProject.CreateAsync(source);
            build = await project.BuildAsync(verify: null, [("SharpProofProfile", "strict")]);
            request = WorkerProtocolJson.DeserializeRequest(await File.ReadAllTextAsync(project.RequestPath, TestContext.CurrentContext.CancellationToken))!;
            response = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(project.ResultPath, TestContext.CurrentContext.CancellationToken))!;
            callables = response.Manifest.Callables;
            claims = response.Manifest.Claims;
            callableResults = response.CallableResults;
            claimResults = response.ClaimResults;
        }

        Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
        Assert.That(build.Output, Does.Contain("error SP0051"), build.Output);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.VerifyPolicy, Is.EqualTo(WorkerVerifyPolicy.RequireProven));
            Assert.That(callables, Has.Length.EqualTo(2));
            Assert.That(claims, Has.Length.EqualTo(2));
            Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(callableResults.Length, Is.EqualTo(2));
            Assert.That(claimResults.Length, Is.EqualTo(2));
            Assert.That(claimResults, Has.Length.EqualTo(2));
            var outcomesByKind = claims
                .Join(
                    claimResults,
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
                claimResults.Count(static claim => claim.Outcome == WorkerClaimOutcome.Refuted),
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
        if (!checkOverflowUnderflow)
        {
            var shared = await GetSharedStrictNet8BatchAsync();
            var claimId = shared.Response.Manifest.Claims
                .Single(static c => c.CallableId.StartsWith("M:MinimalCheckedCalculator.", StringComparison.Ordinal))
                .ClaimId;
            var claim = shared.Response.ClaimResults.Single(c => c.ClaimId == claimId);
            Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
            return;
        }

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
                ("CheckForOverflowUnderflow", "true"),
            ]
        );

        var build = await project.BuildAsync(verify: true, []);
        var response = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(project.ResultPath, TestContext.CurrentContext.CancellationToken))!;
        var claimResult = response.ClaimResults.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(build.ExitCode, Is.Zero, build.Output);
            Assert.That(claimResult.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        }
    }

    [Test]
    public async Task UncheckedIntIncrementOverflowProducesReplayedRefutation()
    {
        var shared = await GetSharedStrictNet8BatchAsync();
        var claimId = shared.Response.Manifest.Claims
            .Single(static c => c.CallableId.StartsWith("M:UncheckedOverflowCalculator.", StringComparison.Ordinal))
            .ClaimId;
        var claim = shared.Response.ClaimResults.Single(c => c.ClaimId == claimId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(shared.Build.ExitCode, Is.Not.Zero, shared.Build.Output);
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
        var shared = await GetSharedAdvisoryDiagnosticBatchAsync();
        var advisory = shared.Build;

        Assert.That(advisory.Output, Does.Contain("info SP0047"));

        using var project = await ConsumerProject.CreateAsync(IdentitySource);
        await CopyRestoredAssetsAsync(await GetSharedVerifiedIdentityProjectAsync(), project);
        var invocationManifest = project.CompilerManifestPath + ".invocation";
        Directory.CreateDirectory(Path.GetDirectoryName(invocationManifest)!);
        await File.WriteAllBytesAsync(
            invocationManifest,
            await File.ReadAllBytesAsync(shared.Project.CompilerManifestPath, TestContext.CurrentContext.CancellationToken),
            TestContext.CurrentContext.CancellationToken
        );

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
