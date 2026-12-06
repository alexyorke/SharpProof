using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A coalescing assignment inside an inlined getter captures a reference-typed
// left operand. The flow capture must keep its reference storage, so the body
// lowers exactly and the claim is proved rather than abstained on.
[TestFixture]
public sealed class CoalesceCaptureAdmissionTests
{
    [Test]
    public async Task CoalescingAssignmentInInlinedGetterIsProven()
    {
        var claim = await VerifyAsync(
            """
            var r = box.Get(randomizer);
            return r != null;
            """,
            parameters: "Box box, Randomizer? randomizer",
            members: """
                public sealed class Randomizer { }
                public sealed class Box {
                    public Randomizer? Random;
                    public Randomizer Get(Randomizer? randomizer) => randomizer ?? (Random = new Randomizer());
                }
                """);
        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public async Task CoalescingAssignmentOnNullableBooleanInInlinedMethodIsProven()
    {
        var claim = await VerifyAsync(
            """
            var f = Security.Add(fillForward, universe);
            return f.HasValue;
            """,
            parameters: "Universe universe, bool? fillForward",
            members: """
                public sealed class Universe { public bool FillForward; }
                public static class Security {
                    public static bool? Add(bool? fillForward, Universe universe) {
                        fillForward ??= universe.FillForward;
                        return fillForward;
                    }
                }
                """);
        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    [Ignore("Open (G1b): a store into a bool? field is not an admitted field write, so Stored = fillForward is unsupported.")]
    public async Task CoalescingAssignmentOnNullableBooleanInlinedThroughPropertyIsProven()
    {
        var claim = await VerifyAsync(
            """
            var s = new Security();
            return s.Add(fillForward, universe);
            """,
            parameters: "Universe universe, bool? fillForward",
            members: """
                public sealed class Universe { public bool FillForward; }
                public sealed class Security {
                    public bool? Stored;
                    public bool Add(bool? fillForward, Universe universe) {
                        fillForward ??= universe.FillForward;
                        Stored = fillForward;
                        return fillForward.HasValue;
                    }
                }
                """);
        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public async Task CoalescingAssignmentOnNullableBooleanInInstanceMethodIsProven()
    {
        var claim = await VerifyAsync(
            """
            var s = new Security();
            return s.Add(fillForward, universe);
            """,
            parameters: "Universe universe, bool? fillForward",
            members: """
                public sealed class Universe { public bool FillForward; }
                public sealed class Security {
                    public bool Add(bool? fillForward, Universe universe) {
                        fillForward ??= universe.FillForward;
                        return fillForward.HasValue;
                    }
                }
                """);
        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string body, string parameters, string members)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        var source = """
            #undef SHARPPROOF_CONTRACTS
            using SharpProof.Attributes;
            public static class Subject {
                __MEMBERS__
                public static bool Target(__PARAMETERS__) {
                    Contract.Ensures(Contract.Result<bool>());
                    __BODY__
                }
            }
            """.Replace("__MEMBERS__", members, StringComparison.Ordinal)
                .Replace("__PARAMETERS__", parameters, StringComparison.Ordinal)
                .Replace("__BODY__", body, StringComparison.Ordinal) + "\n";
        var compilation = TestCompilation.CreateExact("CoalesceCaptureAdmission", [("Subject.cs", source)]);
        TestCompilation.AssertNoErrors(compilation);
        var discovery = new ClaimManifestBuilder(compilation).Build();
        var artifact = CompilerManifestArtifactProducer.Create(compilation, "/project", "net9.0", WorkerFeatureSet.All,
            discovery, WorkerBudgets.DefaultMaximumExpressionDepth, TestContext.CurrentContext.CancellationToken);
        Assert.That(artifact.Manifest.Claims, Has.Length.EqualTo(1));
        using var project = new ShadowTestProject(artifact, cacheEnabled: false);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        Assert.That(WorkerProtocolJson.Validate(response, project.Bind().InputHash, response.Manifest).IsValid, Is.True);
        var claim = response.ClaimResults.Single();
        Assert.That(claim.Vacuity, Is.EqualTo(WorkerVacuityKind.None));
        return claim;
    }
}
