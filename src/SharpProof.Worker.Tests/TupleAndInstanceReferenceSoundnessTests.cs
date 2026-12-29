using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class TupleAndInstanceReferenceSoundnessTests
{
    [TestCase("int _x = 1; [EnforcePure] public C() { Keep(this); _x = 2; } static void Keep(C c) { }", "unknown")]
    [TestCase("int _x; static C? Published; [EnforcePure] public C(int x) { _x = x; Published = this; }", "refuted")]
    [TestCase("public C? Parent; [EnforcePure] public C(C other) { Contract.Requires(other != null); other.Parent = this; }", "refuted")]
    [TestCase("System.Action _a; [ZeroAllocations] public C() { _a = H; } void H() { }", "refuted")]
    [TestCase("bool _same; [DoesNotThrow] public C(C? other) { _same = this == other; }", "proven")]
    [TestCase("bool _same; [ZeroAllocations] public C(C? other) { _same = this == other; }", "proven")]
    [TestCase("public C? Parent; [DoesNotThrow] public C(C other) { other.Parent = this; }", "refuted")]
    public async Task ClassConstructorThisUsesPreserveEffectSoundness(string members, string expected)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(expected);

        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public sealed class C { " + members + " }"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        var actual = response.ClaimResults.Single().Outcome switch
        {
            WorkerClaimOutcome.Proven => "proven",
            WorkerClaimOutcome.Refuted => "refuted",
            _ => "unknown",
        };
        Assert.That(actual, Is.EqualTo(expected), response.ClaimResults.Single().Reason.ToString());
    }

    [Test]
    public async Task ModeledStructConstructorSnapshotPreservesValueSemantics()
    {
        using var project = await ShadowTestProject.CreateAsync(
            """
            using SharpProof.Attributes;
            public struct Pair
            {
                public int X;
                public int SnapshotX;
                public Pair(int initial)
                {
                    X = initial;
                    var copy = this;
                    X = initial + 1;
                    SnapshotX = copy.X;
                }
            }
            public static class Subject
            {
                public static bool Target(int x)
                {
                    Contract.Requires(x < int.MaxValue);
                    Contract.Ensures(Contract.Result<bool>());
                    var p = new Pair(x);
                    return p.SnapshotX == x && p.X == x + 1;
                }
            }
            """
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        var post = response.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.Postcondition);
        var result = response.ClaimResults.Single(item => item.ClaimId == post.ClaimId);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public struct Subject<T> { public T X; [EnforcePure] public string Target() => ToString(); }")]
    [TestCase("public struct Subject { public double X; [EnforcePure] public string Target() => base.ToString(); }")]
    [TestCase("public struct Subject { public double X; [ZeroAllocations] public System.Type Target() => GetType(); }")]
    public async Task StructInstanceCallsAreNotFalselyProvenPureOrAllocationFree(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        using var project = await ShadowTestProject.CreateAsync("using SharpProof.Attributes; " + source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        Assert.That(response.ClaimResults.Single().Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("[EnforcePure]")]
    [TestCase("[DoesNotThrow]")]
    [TestCase("[ZeroAllocations]")]
    public async Task RefStructSelfReturnIsPureSafeAndAllocationFree(string attribute)
    {
        ArgumentNullException.ThrowIfNull(attribute);

        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public ref struct Subject { public int X; " + attribute + " public Subject Target() => this; }"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        var result = response.ClaimResults.Single();
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task NullableTupleLiteralPreservesElementEffectsAndFaults()
    {
        using var project = await ShadowTestProject.CreateAsync(
            """
            using SharpProof.Attributes;
            public static class Subject
            {
                public static bool Target(int x)
                {
                    Contract.Ensures(Contract.Result<bool>());
                    int n = 0;
                    (int, int)? pair = (n = 2, n += 3);
                    return n == 5;
                }
            }
            """
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        var post = response.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.Postcondition);
        var result = response.ClaimResults.Single(item => item.ClaimId == post.ClaimId);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }
}
