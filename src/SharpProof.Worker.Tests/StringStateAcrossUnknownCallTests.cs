using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A string's content and length can change through MemoryMarshal or reflection,
// so a delegate the analyzer cannot see into may change a string it was given.
// A claim that reads the string after that call must not be Proven from a value
// read before it.
[TestFixture]
public sealed class StringStateAcrossUnknownCallTests
{
    [Test]
    public async Task ContentEqualityAcrossUnknownMutationIsNotProven()
    {
        var claim = await VerifyAsync(
            """
            bool before = value == "abc";
            mutate(value);
            return (value == "abc") == before;
            """);
        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public async Task LengthAcrossUnknownMutationIsNotProven()
    {
        var claim = await VerifyAsync(
            """
            int before = value.Length;
            mutate(value);
            return value.Length == before;
            """);
        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public async Task ContentEqualityWithoutAnUnknownCallRemainsProven()
    {
        var claim = await VerifyAsync(
            """
            bool before = value == "abc";
            return (value == "abc") == before;
            """);
        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    // A field is state too: a delegate can rewrite it through reflection, so a read
    // of the field after such a call must not be Proven from a value read before it.
    [Test]
    public async Task FieldReadAcrossUnknownMutationIsNotProven()
    {
        var claim = await VerifyAsync(
            """
            int before = box.N;
            mutate();
            return box.N == before;
            """,
            parameters: "Box box, System.Action mutate",
            members: "public sealed class Box { public int N; }");
        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public async Task FieldReadWithoutAnUnknownCallRemainsProven()
    {
        var claim = await VerifyAsync(
            """
            int before = box.N;
            return box.N == before;
            """,
            parameters: "Box box, System.Action mutate",
            members: "public sealed class Box { public int N; }");
        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> VerifyAsync(
        string body,
        string parameters = "string value, System.Action<string> mutate",
        string members = "")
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
        var compilation = TestCompilation.CreateExact("StringStateAcrossUnknownCall", [("Subject.cs", source)]);
        TestCompilation.AssertNoErrors(compilation);
        var discovery = new ClaimManifestBuilder(compilation).Build();
        var artifact = CompilerManifestArtifactProducer.Create(compilation, "/project", "net9.0", WorkerFeatureSet.All,
            discovery, WorkerBudgets.DefaultMaximumExpressionDepth, TestContext.CurrentContext.CancellationToken);
        Assert.That(artifact.Manifest.Claims, Has.Length.EqualTo(1));
        Assert.That(artifact.Callables.Single().Total, Is.Not.Null, "Expected admitted compiler-captured total body.");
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
