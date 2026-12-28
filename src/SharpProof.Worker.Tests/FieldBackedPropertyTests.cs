using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A C# 14 `field` getter can compute with the field that backs it, so a read of
// the property is not a read of the field.
[TestFixture]
public sealed class FieldBackedPropertyTests
{
    private const string Added = "public sealed class Box { public int P { get => field + 1; set; } }";
    private const string AddedBlock = "public sealed class Box { public int P { get { return field + 1; } set; } }";
    private const string AddedRecord = "public sealed record Box { public int P { get => field + 1; set; } }";
    private const string Counted = "public sealed class Box { private int n; public int P { get => field + n++; set; } }";

    [TestCase("c.P = 5; return c.P == 5;", Added)]
    [TestCase("c.P = 5; return c.P == 5;", AddedBlock)]
    [TestCase("c.P = 5; return c.P == 5;", AddedRecord)]
    [TestCase("c.P = 5; int a = c.P; return c.P == a;", Counted)]
    public async Task AFieldReadDoesNotStandForAGetterThatDoesMore(string body, string members)
    {
        var claim = await VerifyAsync(body, "Box c", members);

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [TestCase("c.P = 5; return c.P == 6;", Added)]
    [TestCase("c.P = 5; return c.P == 6;", AddedBlock)]
    [TestCase("c.P = 5; return c.P == 6;", AddedRecord)]
    [TestCase("c.P = 5; return c.P == 5;", "public sealed class Box { public int P { get => field; set; } }")]
    [TestCase("c.P = 5; return c.P == 5;", "public sealed class Box { public int P { get { return (field); } set; } }")]
    [TestCase("c.P = 5; return c.P == 5;", "public sealed class Box { public int P { get; set; } }")]
    [TestCase("return c.P == c.P;", "public sealed record Box(int P);")]
    public async Task TheGetterRunsAsWritten(string body, string members)
    {
        var claim = await VerifyAsync(body, "Box c", members);

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    // This getter's body does not lower (it passes a lambda), so it runs as an
    // unknown call: nothing is known about its value or what it changed.
    private const string Unexpanded =
        "public sealed class Box { public static int N; public string S => "
        + "field ??= string.Concat(System.Linq.Enumerable.Select(new[] { 1 }, item => (N++).ToString())); }";

    private const string UnexpandedCount =
        "public sealed class Box { public int Count => " + "field += System.Linq.Enumerable.Count(new[] { 1 }, item => item > 0); }";

    [TestCase("int before = Box.N; var s = c.S; return Box.N == before;")]
    [TestCase("return c.S == c.S;")]
    public async Task AnUnexpandedGetterIsAnUnknownCall(string body)
    {
        var claim = await VerifyAsync(body, "Box c", Unexpanded);

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), claim.Reason.ToString());
    }

    [Test]
    public async Task ABodyThatReadsAnUnexpandedGetterStillLowers()
    {
        var claim = await VerifyAsync("var n = c.Count; return n == n;", "Box c", UnexpandedCount);

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    // A type with an initializer refuses an expanded call into it, but not the
    // unknown call, which covers the initializer running.
    [TestCase("var n = c.P; return n == n;", true)]
    [TestCase("int before = Other.N; var n = c.P; return Other.N == before;", false)]
    public async Task AGetterInAnInitializedTypeStillLowers(string body, bool proven)
    {
        var claim = await VerifyAsync(
            body,
            "Box c",
            "public static class Other { public static int N; } "
                + "public sealed class Box { public static readonly Box Empty = new(); public int P => field + Other.N++; }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(proven ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Unknown), claim.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> VerifyAsync(
        string body,
        string parameters = "string value, System.Action<string> mutate",
        string members = ""
    )
    {
        System.ArgumentNullException.ThrowIfNull(body);
        var source =
            """
                #undef SHARPPROOF_CONTRACTS
                using SharpProof.Attributes;
                public static class Subject {
                    __MEMBERS__
                    public static bool Target(__PARAMETERS__) {
                        Contract.Ensures(Contract.Result<bool>());
                        __BODY__
                    }
                }
                """.Replace("__MEMBERS__", members, StringComparison.Ordinal).Replace(
                "__PARAMETERS__",
                parameters,
                StringComparison.Ordinal
            ).Replace("__BODY__", body, StringComparison.Ordinal) + "\n";
        var compilation = TestCompilation.Create(
            "FieldBackedProperty",
            [("Subject.cs", source)],
            Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview
        );
        TestCompilation.AssertNoErrors(compilation);
        var discovery = new ClaimManifestBuilder(compilation).Build();
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net9.0",
            WorkerFeatureSet.All,
            discovery,
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );
        Assert.That(artifact.Manifest.Claims, Has.Length.EqualTo(1));
        Assert.That(artifact.Callables.Single().Total, Is.Not.Null, "Expected admitted compiler-captured total body.");
        using var project = await ShadowTestProject.CreateAsync(artifact, cacheEnabled: false);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        Assert.That(WorkerProtocolJson.Validate(response, project.Bind().InputHash, response.Manifest).IsValid, Is.True);
        var claim = response.ClaimResults.Single();
        Assert.That(claim.Vacuity, Is.EqualTo(WorkerVacuityKind.None));
        return claim;
    }
}
