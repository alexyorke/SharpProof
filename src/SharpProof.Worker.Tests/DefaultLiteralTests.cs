using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// The `default` literal of a type the IR does not model lowers as `default(T)`
// does: its value is unknown, and the rest of the body keeps its meaning.
[TestFixture]
public sealed class DefaultLiteralTests
{
    private const string Types = """
        public struct Pair { public int X; public int Y { get; set; } public double D; }
        public record struct Point(int X, int Y);

        """;

    [TestCase("", "System.Guid g = default; return g == default;")]
    [TestCase("System.Guid g", "return g == default;")]
    [TestCase("", "Pair p = default; return p.X == 0;")]
    [TestCase("", "Pair p = default; return p.X != 0;")]
    [TestCase("", "Point p = default; return p.X == 0;")]
    public async Task ItsValueIsUnknown(string parameters, string body)
    {
        System.ArgumentNullException.ThrowIfNull(parameters);
        System.ArgumentNullException.ThrowIfNull(body);

        var claim = await VerifyAsync(parameters, body);

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), claim.Reason.ToString());
        Assert.That(claim.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [TestCase("", "System.Guid g = default; return true;")]
    [TestCase("", "System.DateTime d = default; var x = 1; return x == 1;")]
    [TestCase("int x", "Pair p = default; return x == x;")]
    [TestCase("ref System.Guid g, int x", "g = default; return x == x;")]
    public async Task TheRestOfTheBodyIsStillProven(string parameters, string body)
    {
        System.ArgumentNullException.ThrowIfNull(parameters);
        System.ArgumentNullException.ThrowIfNull(body);

        var claim = await VerifyAsync(parameters, body);

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    // An omitted optional argument is that same default.
    [TestCase("Take(1); return true;", true)]
    [TestCase("return Echo() == default;", false)]
    [TestCase("return Read() == 0;", false)]
    [TestCase("return Read() != 0;", false)]
    public async Task AnOmittedArgumentIsTheDefault(string body, bool proven)
    {
        System.ArgumentNullException.ThrowIfNull(body);

        var claim = await VerifyAsync(
            "",
            body,
            "static void Take(int x, System.Guid g = default) { } "
                + "static System.Guid Echo(System.Guid g = default) => g; "
                + "static int Read(Pair p = default) => p.X; "
        );

        Assert.That(claim.Outcome, Is.EqualTo(proven ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Unknown), claim.Reason.ToString());
        Assert.That(claim.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string parameters, string body, string members = "")
    {
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; "
                + Types
                + "public static class Subject { "
                + members
                + "public static bool Target("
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
