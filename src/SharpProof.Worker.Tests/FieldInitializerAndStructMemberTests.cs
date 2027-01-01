using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class FieldInitializerAndStructMemberTests
{
    private const string Structs = """
        public struct MutableRect
        {
            public double Width;
            public double Height;
            public double Area => Width * Height;
            public int Tag { get { Width = 0; return 1; } }
        }
        public struct Counter
        {
            public int Value;
            public int MutatingProp { get { Value++; return Value; } }
            public void Bump() { Value++; }
            public readonly int ReadOnlyProp => Value;
        }
        public sealed class Box
        {
            public Counter Item;
        }

        """;

    [TestCase("MutableRect r", "var before = r.Width; _ = r.Tag; return r.Width == before;")]
    [TestCase("ref Counter c", "var before = c.Value; _ = c.MutatingProp; return c.Value == before;")]
    [TestCase("ref Counter c", "var before = c.Value; c.Bump(); return c.Value == before;")]
    [TestCase("Box b", "if (b == null) { return true; } var before = b.Item.Value; b.Item.Bump(); return b.Item.Value == before;")]
    public async Task MutatingStructGettersAndCallsInvalidateReceiverState(string parameters, string body)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);

        var claim = await VerifyPostconditionAsync(parameters, body, TestContext.CurrentContext.CancellationToken);

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), claim.Reason.ToString());
        Assert.That(claim.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [TestCase("in Counter c")]
    [TestCase("ref readonly Counter c")]
    public async Task AReadOnlyReferenceMutatesOnlyTheDefensiveCopy(string parameters)
    {
        var claim = await VerifyPostconditionAsync(
            parameters,
            "var before = c.Value; var next = c.MutatingProp; return c.Value == before && next == unchecked(before + 1);",
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [TestCase("ref Counter c", "_ = c.MutatingProp;")]
    [TestCase("ref Counter c", "c.Bump();")]
    [TestCase("Box b", "if (b != null) { b.Item.Bump(); }")]
    [TestCase("MutableRect r", "_ = r.Area;")]
    public async Task UnexpandedStructMembersAreNotProvenPure(string parameters, string body)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);

        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; "
                + Structs
                + "public static class Subject { [EnforcePure] public static void Target("
                + parameters
                + ") { "
                + body
                + " } }"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        var claim = response.ClaimResults.Single();
        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(claim.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [TestCase("public class Subject { private readonly System.Collections.Generic.List<int> _items = []; [DoesNotThrow] public Subject() { } }", false)]
    [TestCase("public class Subject { private System.Threading.CancellationToken _token = default; [DoesNotThrow] public Subject() { } }", true)]
    [TestCase("public class Subject<T> { private T _value = default!; [DoesNotThrow] public Subject() { } }", true)]
    [TestCase("public partial class Subject { private int _a = 1; } public partial class Subject { private int _b = 2; [DoesNotThrow] public Subject() { } }", true)]
    public async Task RootConstructorInitializersPreserveFaultAndEffectSemantics(string source, bool proven)
    {
        ArgumentNullException.ThrowIfNull(source);

        using var project = await ShadowTestProject.CreateAsync("using SharpProof.Attributes; " + source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        var claim = response.ClaimResults.Single();
        Assert.That(claim.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
        Assert.That(claim.Outcome, Is.EqualTo(proven ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Unknown), claim.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> VerifyPostconditionAsync(
        string parameters,
        string body,
        CancellationToken cancellationToken
    )
    {
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; "
                + Structs
                + "public static class Subject { public static bool Target("
                + parameters
                + ") { Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, cancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.Manifest.Claims.Single(static item => item.Kind == WorkerClaimKind.Postcondition);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
