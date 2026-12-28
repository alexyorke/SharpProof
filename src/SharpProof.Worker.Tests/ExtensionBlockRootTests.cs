using NUnit.Framework;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// The receiver of an instance member of a C# 14 extension block is a by-value
// parameter of the block, so a call may pass null and the member is verified
// with it as one more input, not as `this`, which the worker assumes is not null.
[TestFixture]
public sealed class ExtensionBlockRootTests
{
    private const string Types =
        "public sealed class Box { public int N; } public struct Pt { public int X; public int Y; } "
        + "public interface ICounted<T> { int Count(); } ";

    // A claim about the receiver's fields or length.
    [TestCase("Box b", "public int Get() { Contract.Ensures(Contract.Result<int>() == 7); return b.N; }", "Refuted")]
    [TestCase("Box b", "public int Get() { Contract.Ensures(Contract.Result<int>() == b.N); return b.N; }", "Proven")]
    [TestCase("Box b", "public int Get() { Contract.Ensures(Contract.Result<int>() >= 0); return b.N * b.N; }", "Refuted")]
    [TestCase("string s", "public int Len() { Contract.Ensures(Contract.Result<int>() >= 0); return s.Length; }", "Proven")]
    [TestCase("string s", "public int Len() { Contract.Ensures(Contract.Result<int>() >= 1); return s.Length; }", "Refuted")]
    [TestCase("int i", "public int Twice() { Contract.Ensures(Contract.Result<int>() == i + i); return i + i; }", "Proven")]
    [TestCase("int i", "public int Twice() { Contract.Ensures(Contract.Result<int>() == 2 * i + 1); return i + i; }", "Refuted")]
    [TestCase("Pt p", "public int Sum() { Contract.Ensures(Contract.Result<int>() == p.X + p.Y); return p.X + p.Y; }", "Proven")]
    [TestCase("Pt p", "public int Sum() { Contract.Ensures(Contract.Result<int>() == 0); p.X = 5; return p.X; }", "Refuted")]
    [TestCase("Box b", "public int Get(int i) { Contract.Ensures(Contract.Result<int>() == i); return i; }", "Proven")]
    [TestCase("Box b", "public int Get(int i) { Contract.Ensures(Contract.Result<int>() == i + 1); return i; }", "Refuted")]
    [TestCase("Box b", "public int Get() { Contract.Ensures(Contract.Result<int>() == Contract.Old(b.N)); return b.N; }", "Proven")]
    public async Task AnExtensionMemberIsVerifiedWithItsReceiverAsAnInput(string receiver, string member, string outcome)
    {
        var claim = await VerifyAsync(receiver, member);

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    // `((Box)null).IsNull()` is a legal call, so a claim that the receiver is
    // not null is refuted and so is its negation; a store through the receiver
    // faults when it is null, so a postcondition is vacuous on that path.
    [TestCase("Box b", "public bool IsNull() { Contract.Ensures(Contract.Result<bool>() == false); return b == null; }", "Refuted")]
    [TestCase("Box b", "public bool IsNull() { Contract.Ensures(Contract.Result<bool>() == true); return b == null; }", "Refuted")]
    [TestCase("string s", "public bool IsNull() { Contract.Ensures(Contract.Result<bool>() == false); return s == null; }", "Refuted")]
    [TestCase(
        "System.Collections.Generic.IEnumerable<int> xs",
        "public bool Has() { Contract.Ensures(Contract.Result<bool>() == true); return xs != null; }",
        "Refuted"
    )]
    [TestCase(
        "Box b",
        "public int Get() { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == b.N); return b.N; }",
        "Proven"
    )]
    [TestCase("Box b", "public int Get() { Contract.Ensures(Contract.Result<int>() == 3); b.N = 3; return b.N; }", "Proven")]
    public async Task TheReceiverOfAnExtensionMemberMayBeNull(string receiver, string member, string outcome)
    {
        var claim = await VerifyAsync(receiver, member);

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    // The receiver and a reference parameter of the same type may be one object.
    [TestCase("Box b", "public int Get(Box c) { Contract.Ensures(Contract.Result<int>() == 1); b.N = 1; c.N = 2; return b.N; }", "Refuted")]
    [TestCase("Box b", "public int Get(Box c) { Contract.Ensures(Contract.Result<int>() == 2); b.N = 1; c.N = 2; return c.N; }", "Proven")]
    [TestCase(
        "Box b",
        "public bool Same(object o) { Contract.Ensures(Contract.Result<bool>() == false); return ReferenceEquals(b, o); }",
        "Refuted"
    )]
    public async Task TheReceiverOfAnExtensionMemberMayAliasAnArgument(string receiver, string member, string outcome)
    {
        var claim = await VerifyAsync(receiver, member);

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    // A block's own type parameter is opaque: the receiver may be null, a
    // claim that holds for every value is proved, and one about what a call on
    // the receiver returns is not.
    [TestCase(
        "<T>",
        "System.Collections.Generic.IEnumerable<T> xs",
        "public bool Has() { Contract.Ensures(Contract.Result<bool>() == (xs != null)); return xs != null; }",
        "Proven"
    )]
    [TestCase(
        "<T>",
        "System.Collections.Generic.IEnumerable<T> xs",
        "public bool Has() { Contract.Ensures(Contract.Result<bool>() == true); return xs != null; }",
        "Refuted"
    )]
    [TestCase(
        "<T>",
        "System.Collections.Generic.IList<T> xs",
        "public int Get(int i) { Contract.Ensures(Contract.Result<int>() == i); return i; }",
        "Proven"
    )]
    [TestCase(
        "<T>",
        "System.Collections.Generic.IList<T> xs",
        "public int Get(int i) { Contract.Ensures(Contract.Result<int>() == i + 1); return i; }",
        "Refuted"
    )]
    public async Task AMemberOfAGenericBlockIsVerifiedWithItsReceiver(string typeParameters, string receiver, string member, string outcome)
    {
        var claim = await VerifyAsync(receiver, member, typeParameters);

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("public int Count() { Contract.Ensures(Contract.Result<int>() >= 0); return source.Count(); }")]
    [TestCase("public int Count() { Contract.Ensures(Contract.Result<int>() < 0); return source.Count(); }")]
    public async Task AResultOfACallOnAGenericReceiverIsNotDecided(string member)
    {
        var claim = await VerifyAsync("ICounted<T> source", member, "<T>");

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), claim.Reason.ToString());
    }

    // These receivers, and a body that does not lower, keep their claims Unknown.
    [TestCase("in Pt p", "public int Sum() { Contract.Ensures(Contract.Result<int>() == p.X); return p.X; }")]
    [TestCase("ref Pt p", "public int Sum() { Contract.Ensures(Contract.Result<int>() == p.X); return p.X; }")]
    [TestCase("Box b", "public double Root() { Contract.Ensures(Contract.Result<double>() >= 0); return System.Math.Sqrt(b.N); }")]
    public async Task AnUnsupportedReceiverOrBodyKeepsItsClaimUnknown(string receiver, string member)
    {
        var claim = await VerifyAsync(receiver, member);

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), claim.Reason.ToString());
    }

    [Test]
    public async Task CounterexampleNamesIncludeTheReceiverAfterExplicitParameters()
    {
        var claim = await VerifyAsync(
            "int value",
            "public int Get(int other) { Contract.Ensures(Contract.Result<int>() == other); return value; }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
        Assert.That(claim.Presentation!.ParameterNames, Is.EqualTo(System.Collections.Immutable.ImmutableArray.Create("other", "value")));
    }

    // A static member of the block takes no receiver.
    [Test]
    public async Task AStaticMemberOfAnExtensionBlockIsVerifiedWithoutAReceiver()
    {
        var claim = await VerifyAsync("Box b", "public static int Id(int x) { Contract.Ensures(Contract.Result<int>() == x); return x; }");

        Assert.That(claim.Presentation!.ParameterNames, Is.EqualTo(System.Collections.Immutable.ImmutableArray.Create("x")));
        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string receiver, string member, string typeParameters = "")
    {
        ArgumentNullException.ThrowIfNull(receiver);
        ArgumentNullException.ThrowIfNull(member);
        var source =
            "using SharpProof.Attributes; "
            + Types
            + "public static class E { extension"
            + typeParameters
            + "("
            + receiver
            + ") { "
            + member
            + " } }";
        var compilation = TestCompilation.Create(
            "ExtensionBlock",
            [("Subject.cs", source)],
            Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview
        );
        TestCompilation.AssertNoErrors(compilation);
        var discovery = new ClaimManifestBuilder(compilation).Build();
        using var project = await ShadowTestProject.CreateAsync(
            CompilerManifestArtifactProducer.Create(
                compilation,
                "/project",
                "net10.0",
                WorkerFeatureSet.All,
                discovery,
                WorkerBudgets.DefaultMaximumExpressionDepth,
                TestContext.CurrentContext.CancellationToken
            )
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.Postcondition);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
