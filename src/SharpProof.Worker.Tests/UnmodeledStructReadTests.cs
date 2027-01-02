using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class UnmodeledStructReadTests
{
    private const string Types = """
        public struct Pair { public int X; public int Y { get; set; } public double D; public int Z => X; }
        public record struct Point(int X, int Y);
        public struct Box<T> { public T Value; public int Count { get; set; } }
        public sealed class Holder { public Pair P; }
        public sealed class Throwing {
            public static implicit operator int(Throwing value) => throw new System.InvalidOperationException();
        }

        """;

    [TestCase("Pair p", "return p.X == p.X;")]
    [TestCase("Pair p", "return p.Y == p.Y;")]
    [TestCase("Pair p", "return p.Z == p.X;")]
    [TestCase("Box<int> p", "return p.Count == p.Count;")]
    [TestCase("(int A, int B) p", "return p.A == p.A;")]
    [TestCase("int x", "var p = (A: x, B: 0); return p.A == x;")]
    [TestCase("int x", "var p = (x, 1); return p.Item2 == 0;")]
    [TestCase("Holder h", "return h.P.X == h.P.X;")]
    [TestCase("Pair p", "var q = p; q.ToString(); return p.X == q.X;")]
    public async Task ItsValueIsUnknown(string parameters, string body)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);

        var claim = await VerifyAsync(parameters, body);

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), claim.Reason.ToString());
        Assert.That(claim.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [TestCase("Pair p", "var x = p.X; return x == x;")]
    [TestCase("Point p", "return p.X == p.X;")]
    [TestCase("int x", "int n = 0; var p = (n = 1, n += 2, n *= 3); return n == 9;")]
    [TestCase("int x", "int n = 0; var p = (n++, (n++, n++)); return n == 3;")]
    [TestCase("Holder h", "if (h == null) { return true; } var x = h.P.X; return h != null;")]
    public async Task TheRestOfTheBodyIsStillProven(string parameters, string body)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);

        var claim = await VerifyAsync(parameters, body);

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [TestCase("Holder h", "[DoesNotThrow]", "var x = h.P.X;")]
    [TestCase("Pair[] p", "[DoesNotThrow]", "var x = p[0].X;")]
    [TestCase("Holder h", "[DoesNotThrow]", "var p = (1, h.P.X);")]
    [TestCase("Holder h", "[EnforcePure]", "var p = (1, h.P = default);")]
    [TestCase("Throwing t", "[DoesNotThrow]", "(int A, int B) p = (1, t);")]
    public async Task ItsReceiverStillFaults(string parameters, string attribute, string body)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(attribute);
        ArgumentNullException.ThrowIfNull(body);

        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; "
                + Types
                + "public static class Subject { "
                + attribute
                + " public static void Target("
                + parameters
                + ") { "
                + body
                + " } }"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.ClaimResults.Single().Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("this.X = 5;")]
    [TestCase("X++;")]
    [TestCase("X += 2;")]
    [TestCase("Y = 1;")]
    [TestCase("(X, Y) = (1, 2);")]
    [TestCase("ref int r = ref X; r = 5;")]
    [TestCase("System.Threading.Interlocked.Increment(ref X);")]
    [TestCase("this = default;")]
    public async Task AWriteThroughThisIsNotMissed(string write)
    {
        ArgumentNullException.ThrowIfNull(write);

        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; "
                + "public struct Subject { public int X; public int Y { get; set; } [EnforcePure] public void Target() { var before = X; "
                + write
                + " } }"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.ClaimResults.Single().Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("public struct Subject { public int X; [EnforcePure] public void Target() { var before = X; } }")]
    [TestCase("public readonly record struct Subject(int Value) { [EnforcePure] public Subject Target() => this; }")]
    [TestCase("public struct Subject { public double X; [DoesNotThrow] public Subject Target() { var copy = this; return copy; } }")]
    [TestCase(
        "public struct S { public int X; } public static class Subject { [DoesNotThrow] public static void Target(S p) { var x = p.X; } }"
    )]
    public async Task AReadAloneKeepsEffectClaims(string subject)
    {
        ArgumentNullException.ThrowIfNull(subject);

        using var project = await ShadowTestProject.CreateAsync("using SharpProof.Attributes; " + subject);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        var result = response.ClaimResults.Single();

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task CopyingTheReceiverDoesNotEraseWritesToItsStorage()
    {
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public record struct Counter(int Value) { " +
            "[EnforcePure] public Counter Reset() { var before = this; this = default; return before; } }"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        Assert.That(response.ClaimResults.Single().Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("Positive(p.Y);")]
    [TestCase("var t = (A: 1, B: 2); Positive(t.A);")]
    [TestCase("if (p.X > 0) { Positive(p.X); }")]
    public async Task APreconditionOverItIsUnknown(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; "
                + Types
                + "public static class Subject { "
                + "static void Positive(int x) { Contract.Requires(x > 0); } public static void Caller(Pair p) { "
                + body
                + " } }"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.Kind == WorkerClaimKind.CallPrecondition && claim.CallableId.Contains("Subject.Caller", StringComparison.Ordinal)
        );

        Assert.That(
            response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId).Outcome,
            Is.EqualTo(WorkerClaimOutcome.Unknown)
        );
    }

    // A contract reads one field of the opaque value. The value is never a
    // null reference, so the read itself cannot make the contract undefined.
    [TestCase("Box<int> p", "", true)]
    [TestCase("Box<int> p", "var q = p; q.Value = 9;", true)]
    [TestCase("Box<int> p", "p.Count = 9;", false)]
    [TestCase("ref Box<int> p", "p = default;", false)]
    [TestCase("Point p", "", true)]
    public async Task APostconditionReadsItsFieldAtBothStates(string parameters, string body, bool proven)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);

        var field = parameters.StartsWith("Point", StringComparison.Ordinal) ? "X" : "Count";
        var claim = await VerifyClaimAsync(
            $"public static class Subject {{ public static void Target({parameters}) {{ "
                + $"Contract.Ensures(p.{field} == Contract.Old(p.{field})); {body} }} }}",
            WorkerClaimKind.Postcondition
        );

        Assert.That(claim.Outcome, Is.EqualTo(proven ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Unknown), claim.Reason.ToString());
    }

    // Storing into a with-expression copy must reach the copy, not the
    // variable it was copied from: otherwise the copy keeps the old field.
    [TestCase("Box<int> p", "Need(p);", nameof(WorkerClaimOutcome.Proven))]
    [TestCase("Box<int> p", "p.Value = 9; Need(p);", nameof(WorkerClaimOutcome.Unknown))]
    [TestCase("Box<int> p", "p = p with { Value = 9 }; Need(p);", nameof(WorkerClaimOutcome.Unknown))]
    [TestCase("Box<int> p", "Need(p with { Value = 9 });", nameof(WorkerClaimOutcome.Unknown))]
    [TestCase("Box<int> p", "var q = p with { Value = 9 }; Need(p);", nameof(WorkerClaimOutcome.Proven))]
    [TestCase("Modeled p", "Need(p);", nameof(WorkerClaimOutcome.Proven))]
    [TestCase("Modeled p", "p = p with { Value = 9 }; Need(p);", nameof(WorkerClaimOutcome.Refuted))]
    [TestCase("Modeled p", "Need(p with { Value = 1 });", nameof(WorkerClaimOutcome.Proven))]
    [TestCase("Modeled p", "Need((p with { Value = 9 }) with { Value = 1 });", nameof(WorkerClaimOutcome.Proven))]
    [TestCase("Modeled p", "var q = p with { Value = 9 }; Need(p);", nameof(WorkerClaimOutcome.Proven))]
    public async Task AFieldPreconditionFollowsTheCopyThatWasStored(string parameters, string body, string expected)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);

        var claim = await VerifyClaimAsync(
            "public struct Modeled { public int Value; } public static class Subject { "
                + $"static void Need({parameters}) {{ Contract.Requires(p.Value == 1); }} "
                + $"public static void Caller({parameters}) {{ Contract.Requires(p.Value == 1); {body} }} }}",
            WorkerClaimKind.CallPrecondition
        );

        Assert.That(claim.Outcome.ToString(), Is.EqualTo(expected), claim.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> VerifyClaimAsync(string source, WorkerClaimKind kind)
    {
        using var project = await ShadowTestProject.CreateAsync("using SharpProof.Attributes; " + Types + source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.Manifest.Claims.Single(claim => claim.Kind == kind);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string parameters, string body)
    {
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; "
                + Types
                + "public static class Subject { public static bool Target("
                + parameters
                + ") { Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.Postcondition);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
