using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A field or auto-property of a struct the heap model does not hold reads as an
// unknown value: nothing read from one copy says anything about another.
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
    [TestCase("Point p", "return p.X == p.X;")]
    [TestCase("Box<int> p", "return p.Count == p.Count;")]
    [TestCase("(int A, int B) p", "return p.A == p.A;")]
    [TestCase("int x", "var p = (A: x, B: 0); return p.A == x;")]
    [TestCase("int x", "var p = (x, 1); return p.Item2 == 0;")]
    [TestCase("Holder h", "return h.P.X == h.P.X;")]
    [TestCase("Pair p", "var q = p; q.ToString(); return p.X == q.X;")]
    public async Task ItsValueIsUnknown(string parameters, string body)
    {
        System.ArgumentNullException.ThrowIfNull(parameters);
        System.ArgumentNullException.ThrowIfNull(body);

        var claim = await VerifyAsync(parameters, body);

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), claim.Reason.ToString());
        Assert.That(claim.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [TestCase("Pair p", "var x = p.X; return x == x;")]
    [TestCase("int x", "int n = 0; var p = (n = 1, n += 2, n *= 3); return n == 9;")]
    [TestCase("int x", "int n = 0; var p = (n++, (n++, n++)); return n == 3;")]
    [TestCase("Holder h", "if (h == null) { return true; } var x = h.P.X; return h != null;")]
    public async Task TheRestOfTheBodyIsStillProven(string parameters, string body)
    {
        System.ArgumentNullException.ThrowIfNull(parameters);
        System.ArgumentNullException.ThrowIfNull(body);

        var claim = await VerifyAsync(parameters, body);

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    // The receiver still runs, and may throw.
    [TestCase("Holder h", "[DoesNotThrow]", "var x = h.P.X;")]
    [TestCase("Pair[] p", "[DoesNotThrow]", "var x = p[0].X;")]
    [TestCase("Holder h", "[DoesNotThrow]", "var p = (1, h.P.X);")]
    [TestCase("Holder h", "[EnforcePure]", "var p = (1, h.P = default);")]
    [TestCase("Throwing t", "[DoesNotThrow]", "(int A, int B) p = (1, t);")]
    public async Task ItsReceiverStillFaults(string parameters, string attribute, string body)
    {
        System.ArgumentNullException.ThrowIfNull(parameters);
        System.ArgumentNullException.ThrowIfNull(attribute);
        System.ArgumentNullException.ThrowIfNull(body);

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

    // A write is still refused, so no claim about the body is proven.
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
        System.ArgumentNullException.ThrowIfNull(write);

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

    // The controls for the two tests above: without the write, and without a
    // receiver that can fault, the claim is proven.
    [TestCase("public struct Subject { public int X; [EnforcePure] public void Target() { var before = X; } }")]
    [TestCase(
        "public struct S { public int X; } public static class Subject { [DoesNotThrow] public static void Target(S p) { var x = p.X; } }"
    )]
    public async Task AReadAloneKeepsEffectClaims(string subject)
    {
        System.ArgumentNullException.ThrowIfNull(subject);

        using var project = await ShadowTestProject.CreateAsync("using SharpProof.Attributes; " + subject);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        var result = response.ClaimResults.Single();

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // A precondition over such a read cannot be established, and is not a
    // violation either.
    [TestCase("Positive(p.Y);")]
    [TestCase("var t = (A: 1, B: 2); Positive(t.A);")]
    [TestCase("if (p.X > 0) { Positive(p.X); }")]
    public async Task APreconditionOverItIsUnknown(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);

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
