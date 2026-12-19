using System.Numerics;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A store whose right-hand side branches has its target captured before the
// branches run, so the object it names is the one evaluated first.
[TestFixture]
public sealed class CapturedStoreReceiverLoweringTests
{
    private const string Types = "public sealed class K { public int Q { get; set; } public int Z; public K? Next { get; set; } } " +
        "public struct Sv { public int N { get; set; } } " +
        "public static class Held { public static K I; static Held() { I = new K(); System.Console.WriteLine(); } }";

    [TestCase("var a = new K(); var c = new K(); var p = a; p.Q = ((p = c) != null && true) ? 1 : 2; return a.Q * 10 + c.Q;")]
    [TestCase("var a = new K(); var c = new K(); var p = a; p.Z = ((p = c) != null && false) ? 1 : 2; return a.Z * 10 + c.Z;")]
    [TestCase("var a = new K { Next = new K() }; var other = new K(); var old = a.Next; a.Next.Q = ((a.Next = other) != null && true) ? 1 : 2; return old.Q * 10 + a.Next.Q;")]
    [TestCase("var a = new K { Next = new K() }; var other = new K(); var old = a.Next; a.Next.Z = ((a.Next = other) != null && true) ? 1 : 2; return old.Z * 10 + a.Next.Z;")]
    [TestCase("int i = 0; var k = new K(); k.Q = i++ == 0 ? 7 : 8; return k.Q * 10 + i;")]
    [TestCase("int i = 0; var k = new K(); k.Z = i++ == 0 ? 7 : 8; return k.Z * 10 + i;")]
    public void AStoreThroughAReceiverWithABranchingValueRunsLikeTheCompiledCode(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", Types);
        var expected = subject.Invoke([]);
        var lowering = subject.LowerSourceCalls();
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var execution = subject.Execute(lowering, []);
        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(System.Convert.ToInt32(expected, System.Globalization.CultureInfo.InvariantCulture))));
    }

    [TestCase("void Target(K k, bool x) { k.Q = x ? 1 : 2; }", true)]
    [TestCase("void Target(K k, bool x) { k.Z = x ? 1 : 2; }", true)]
    [TestCase("void Target(K k, bool x, K j) { k.Next = x ? j : null; }", true)]
    [TestCase("void Target(K k, bool x) { k.Next.Q = x ? 1 : 2; }", true)]
    [TestCase("void Target(K k, bool x) { k.Next.Z = x ? 1 : 2; }", true)]
    [TestCase("void Target(K[] ks, bool x) { ks[0].Q = x ? 1 : 2; }", true)]
    [TestCase("void Target(K k, K c, bool x) { var p = k; p.Q = ((p = c) != null && x) ? 1 : 2; }", true)]
    // A receiver that does not lower leaves the store refused, as a static
    // whose type runs an initializer the body cannot see does.
    [TestCase("void Target(bool x) { Held.I.Q = x ? 1 : 2; }", false)]
    [TestCase("void Target(bool x) { Held.I.Z = x ? 1 : 2; }", false)]
    // An unknown call that returns it is held where it ran.
    [TestCase("void Target(System.Func<K> f, bool x) { f().Q = x ? 1 : 2; }", true)]
    [TestCase("void Target(System.Func<K> f, bool x) { f().Z = x ? 1 : 2; }", true)]
    [TestCase("void Target(K k, K j, bool x, bool y) { (x ? k : j).Q = y ? 1 : 2; }", true)]
    // A struct receiver is a place, so a held value would store to a copy.
    [TestCase("void Target(Sv s, bool x) { s.N = x ? 1 : 2; }", false)]
    // An operation that reads the target as well as storing it is not a plain store.
    [TestCase("void Target(K k, bool x) { k.Q += x ? 1 : 2; }", false)]
    [TestCase("void Target(K k, K j) { k.Next ??= j; }", false)]
    public void AReceiverOfABranchingStoreLowersOnlyWhenItHoldsAReference(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Types);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        { AdmitsUnknownInitializerCalls = true, AdmitsReferenceParameters = true };
        var lowered = RoslynProgramLowering.LowerCandidate(subject.Graph, context, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    // A callee's store through an explicit receiver binds only as the lowering admits it: a retry that
    // refuses the expansions the audit's gaps admitted leaves the callee an unknown call.
    [TestCase(false, true)]
    [TestCase(true, false)]
    public void ACalleesStoreBindsUnlessTheRetryRefusesIt(bool refuse, bool bound)
    {
        const string member = "int Target(Box box, K k, bool b) { box.Run(k, b); return 0; }";
        const string types = "public sealed class K { public int Q { get; set; } } " +
            "public sealed class Box { public void Run(K k, bool b) { k.Q = b ? 1 : 2; } }";
        using var subject = TypedProgramSubject.Create(member, types);
        var session = TotalSourceCallSession.CreatePrepared(subject.Compilation, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true,
            refuseCalleeExtensions: refuse ? CalleeExtension.All : CalleeExtension.None);
        var lowered = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session)
            .Lower(subject.Graph);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(session.CalleeExtensionBound, Is.EqualTo(bound));
    }

    // Callees whose stores bind can together need more work than the body has, which they did not when each
    // was an unknown call. Lowering again without them gives back the exact lowering.
    [Test]
    public void ARetryRecoversABodyWhoseCalleesStoresExhaustedTheWork()
    {
        var statements = string.Concat(Enumerable.Repeat("x++; ", 150));
        var calls = string.Join(" + ", Enumerable.Repeat("box.Run(k, b, x)", 40));
        var member = "int Target(Box box, K k, bool b, int x) { return " + calls + "; }";
        var types = "public sealed class K { public int Q { get; set; } } " +
            "public sealed class Box { public int Run(K k, bool b, int x) { k.Q = b ? 1 : 2; " + statements + "return x; } }";
        using var subject = TypedProgramSubject.Create(member, types);
        var session = TotalSourceCallSession.CreatePrepared(subject.Compilation, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
        var first = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session)
            .Lower(subject.Graph);
        Assert.That(first.IsExact, Is.False, "the callees' expansions exceed the work");
        Assert.That(first.ConstructionLimitExceeded, Is.True);
        Assert.That(session.BoundExtensions & CalleeExtension.StoreReceiver, Is.EqualTo(CalleeExtension.StoreReceiver));

        using var retried = TypedProgramSubject.Create(member, types);
        var lowering = RoslynProgramLowering.LowerCandidate(retried.Graph, retried.Context, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    // A callee that still expands when ordinary callees run as unknown calls (an awaited one) can hold a
    // store through a receiver. Expanded, it spends more work than the attempt has, so only the first
    // lowering admits it: every later stage of the ladder runs the callee as it did before the store was
    // admitted, and an attempt that expands ordinary callees is not the only one that can succeed.
    [Test]
    public void OnlyTheFirstLoweringAdmitsAStoreInACallee()
    {
        var statements = string.Concat(Enumerable.Repeat("x++; ", 600));
        var plain = string.Concat(Enumerable.Repeat("x = box.Plain(x); ", 20));
        var stored = string.Concat(Enumerable.Repeat("x += await box.Stored(k, b, x); ", 20));
        var member = "async System.Threading.Tasks.Task<int> Target(Box box, K k, bool b, int x) { " + plain + stored + "return x; }";
        var types = "public sealed class K { public int Q { get; set; } } public sealed class Box { " +
            "public int Plain(int x) { " + statements + "return x; } " +
            "public async System.Threading.Tasks.Task<int> Stored(K k, bool b, int x) { k.Q = b ? 1 : 2; " + statements +
            "await System.Threading.Tasks.Task.Yield(); return x; } }";
        using var subject = TypedProgramSubject.Create(member, types);
        TotalLoweringContext Retrying()
        {
            return new(subject.Factory, subject.Context.Target)
            { AdmitsUnknownInitializerCalls = true, AdmitsReferenceParameters = true, AdmitsAsync = true };
        }
        var session = TotalSourceCallSession.CreatePrepared(subject.Compilation, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true, refuseCalleeExtensions: CalleeExtension.ExpandedCallee,
            budgetScale: 8, unknownInitializerCalls: true);
        var unexpanded = new RoslynTotalProgramLowerer(Retrying(), TestContext.CurrentContext.CancellationToken, session)
            .Lower(subject.Graph);
        Assert.That(unexpanded.IsExact, Is.False, "the awaited callees' stores exceed the work");
        Assert.That(unexpanded.ConstructionLimitExceeded, Is.True);
        Assert.That(session.BoundExtensions & CalleeExtension.StoreReceiver, Is.EqualTo(CalleeExtension.StoreReceiver));

        var lowering = RoslynProgramLowering.LowerCandidate(subject.Graph, Retrying(), static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }
}
