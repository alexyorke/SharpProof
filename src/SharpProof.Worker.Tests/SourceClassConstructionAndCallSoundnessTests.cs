using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class SourceClassConstructionAndCallSoundnessTests
{
    [TestCase("var x = box.GetRef(); return x == box.Value ? 1 : 0;")]
    [TestCase("var x = box.RefValue; return x == box.Value ? 1 : 0;")]
    [TestCase("int n = 1; new ExplicitInitRefCtor(ref n, false); return n;")]
    [TestCase("int n = 1; try { new ExplicitInitRefCtor(ref n, true); } catch { return n; } return n;")]
    [TestCase("int n = 1; new ExplicitInitRefCtor(out n); return n;")]
    [TestCase("int n = 1; new DirectRefCtor(ref n); return n;")]
    public async Task OpaqueSourceClassCallsAndConstructionsDoNotOverProve(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var source = $$"""
            using SharpProof.Attributes;
            public sealed class Box
            {
                public int Value;
                public ref int RefValue => ref Value;
                public ref int GetRef() { Value = 99; return ref Value; }
            }
            public sealed class ExplicitInitRefCtor
            {
                static ExplicitInitRefCtor() { System.Console.WriteLine(); }
                public ExplicitInitRefCtor(ref int x, bool fail) { x = 0; if (fail) throw new System.Exception(); }
                public ExplicitInitRefCtor(out int x) { x = 0; }
            }
            public sealed class DirectRefCtor
            {
                public DirectRefCtor(ref int x)
                {
                    _ = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
                    x = 0;
                }
            }
            public static class C
            {
                public static int M(Box box)
                {
                    Contract.Requires(box != null);
                    Contract.Requires(box.Value == 1);
                    Contract.Ensures(Contract.Result<int>() == 1);
                    {{body}}
                }
            }
            """;
        var result = await VerifyPostconditionAsync(source, "C.M", TestContext.CurrentContext.CancellationToken);
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedCallable));
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("", true)]
    [TestCase("public Box() { Other++; }", false)]
    public async Task PartialConstructionPreservesBothInitializersAndLaterMutation(string constructor, bool proven)
    {
        ArgumentNullException.ThrowIfNull(constructor);
        var source = $$"""
            using SharpProof.Attributes;
            public sealed partial class Box { public int Value = 7; }
            public sealed partial class Box { public int Other = 8; {{constructor}} }
            public static class C
            {
                public static int M()
                {
                    Contract.Ensures(Contract.Result<int>() == 15);
                    var box = new Box();
                    return box.Value + box.Other;
                }
            }
            """;
        var result = await VerifyPostconditionAsync(source, "C.M", TestContext.CurrentContext.CancellationToken);
        Assert.That(result.Outcome, Is.EqualTo(proven ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Refuted),
            result.Reason.ToString());
    }

    [TestCase("Code = 4", 24, "Proven")]
    [TestCase("Size = 3, Code = 4", 34, "Proven")]
    [TestCase("Size = 3, Width = 7, Code = 4", 74, "Proven")]
    [TestCase("Size = 3, Width = 7, Code = 4", 34, "Refuted")]
    [TestCase("Width = 7, Size = 3, Code = 4", 34, "Proven")]
    [TestCase("Width = 7, Size = 3, Code = 4", 74, "Refuted")]
    public async Task NestedObjectAssignmentsPreserveConstructorAndSetterEffects(string assignments, int expected, string outcome)
    {
        ArgumentNullException.ThrowIfNull(assignments);
        ArgumentNullException.ThrowIfNull(outcome);
        var source = $$"""
            using SharpProof.Attributes;
            public sealed class Header
            {
                public int Size;
                public int Code { get; init; }
                public int Width { set { Size = value; } }
                public Header(int seed) { Size = seed; }
            }
            public sealed class Packet
            {
                public readonly Header H = new Header(2) { {{assignments}} };
            }
            public static class C
            {
                public static int M()
                {
                    Contract.Ensures(Contract.Result<int>() == {{expected}});
                    var packet = new Packet();
                    return packet.H.Size * 10 + packet.H.Code;
                }
            }
            """;
        var result = await VerifyPostconditionAsync(source, "C.M", TestContext.CurrentContext.CancellationToken);
        Assert.That(result.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), result.Reason.ToString());
    }

    [TestCase(2, "Proven")]
    [TestCase(1, "Refuted")]
    public async Task ASourceCallReadsTheChildAfterTheOuterInitializerMutatesIt(int expected, string outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        var source = $$"""
            using SharpProof.Attributes;
            public sealed class Node { public int Value { get; set; } }
            public sealed class Pair
            {
                public Node Child { get; init; }
                public int Replace { set { Child.Value = value; } }
            }
            public sealed class Packet
            {
                public readonly Pair Data = new Pair { Child = new Node { Value = 1 }, Replace = 2 };
            }
            public static class C
            {
                static int Read(Pair p) => p.Child.Value;
                public static int M()
                {
                    Contract.Ensures(Contract.Result<int>() == {{expected}});
                    return Read(new Packet().Data);
                }
            }
            """;
        var result = await VerifyPostconditionAsync(source, "C.M", TestContext.CurrentContext.CancellationToken);
        Assert.That(result.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), result.Reason.ToString());
    }

    [Test]
    public async Task ChainedBaseConstructorWithVirtualDispatchInvalidatesDerivedField()
    {
        const string source = """
            using SharpProof.Attributes;
            public class Base
            {
                public virtual int Slot { get; set; }
                public Base() { Slot = 0; }
            }
            public sealed class Derived : Base
            {
                private int _slot = 1;
                public override int Slot { get => _slot; set => _slot = value; }
                public Derived() : base()
                {
                    Contract.Ensures(_slot == 1);
                }
            }
            """;
        var result = await VerifyPostconditionAsync(source, "Derived", TestContext.CurrentContext.CancellationToken);
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedCallable));
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> VerifyPostconditionAsync(
        string source,
        string callableFragment,
        CancellationToken cancellationToken)
    {
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, cancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(item =>
            item.CallableId.Contains(callableFragment, StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Postcondition);
        return response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
    }
}
