using System.Numerics;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A store whose right-hand side branches has its target captured before the
// branches run, so the object it names is the one evaluated first.
[TestFixture]
public sealed class CapturedStoreReceiverLoweringTests
{
    private const string Types =
        "public sealed class K { public int Q { get; set; } public int Z; public K? Next { get; set; } private int at; "
        + "public int this[int i] { get => at + i; set => at = value * 10 + i; } } "
        + "public struct Sv { public int N { get; set; } } "
        + "public static class Held { public static K I; static Held() { I = new K(); System.Console.WriteLine(); } } "
        + "public static class BeforeFieldInitHeld { public static K I = Create(); private static K Create() { System.Console.WriteLine(); return new K(); } }";

    [TestCase("var a = new K(); var c = new K(); var p = a; p.Q = ((p = c) != null && true) ? 1 : 2; return a.Q * 10 + c.Q;")]
    [TestCase("var a = new K(); var c = new K(); var p = a; p.Z = ((p = c) != null && false) ? 1 : 2; return a.Z * 10 + c.Z;")]
    [TestCase(
        "var a = new K { Next = new K() }; var other = new K(); var old = a.Next; a.Next.Q = ((a.Next = other) != null && true) ? 1 : 2; return old.Q * 10 + a.Next.Q;"
    )]
    [TestCase(
        "var a = new K { Next = new K() }; var other = new K(); var old = a.Next; a.Next.Z = ((a.Next = other) != null && true) ? 1 : 2; return old.Z * 10 + a.Next.Z;"
    )]
    [TestCase("int i = 0; var k = new K(); k.Q = i++ == 0 ? 7 : 8; return k.Q * 10 + i;")]
    [TestCase("int i = 0; var k = new K(); k.Z = i++ == 0 ? 7 : 8; return k.Z * 10 + i;")]
    public void AStoreThroughAReceiverWithABranchingValueRunsLikeTheCompiledCode(string body)
    {
        RunsLikeTheCompiledCode(body, opaqueCalls: false);
    }

    // An indexer's receiver and index are evaluated before the value.
    [TestCase(
        "var a = new K(); var c = new K(); var p = a; int i = 1; p[i++] = ((p = c) != null && i++ > 0) ? 7 : 8; return a[0] * 1000 + c[0] * 10 + i;"
    )]
    [TestCase("var a = new byte[2]; int i = 0; a[i++] = i++ == 1 ? (byte)7 : (byte)8; return a[0] * 10 + i;")]
    [TestCase(
        "var a = new int[2]; var saved = a; int i = 0; a[i] = (a = new int[2]) != null && (i = 1) == 1 ? 9 : 7; return saved[0] * 10 + a[1];"
    )]
    [TestCase("var a = new int[2]; a[0] = 6; int n = a[1] = a[0] == 6 ? a[0] + 1 : 0; return n * 10 + a[1];")]
    public void AnIndexerStoreWithABranchingValueRunsLikeTheCompiledCode(string body)
    {
        RunsLikeTheCompiledCode(body, opaqueCalls: true);
    }

    private static void RunsLikeTheCompiledCode(string body, bool opaqueCalls)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", Types);
        var expected = subject.Invoke([]);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var execution = subject.Execute(lowering, []);
        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(
            execution.ReturnValue!.IntegerNumericValue,
            Is.EqualTo(new BigInteger(System.Convert.ToInt32(expected, System.Globalization.CultureInfo.InvariantCulture)))
        );
    }

    [TestCase("void Target(K k, bool x) { k.Q = x ? 1 : 2; }", true)]
    [TestCase("void Target(K k, bool x) { k.Z = x ? 1 : 2; }", true)]
    [TestCase("void Target(K k, bool x, K j) { k.Next = x ? j : null; }", true)]
    [TestCase("void Target(K k, bool x) { k.Next.Q = x ? 1 : 2; }", true)]
    [TestCase("void Target(K k, bool x) { k.Next.Z = x ? 1 : 2; }", true)]
    [TestCase("void Target(K[] ks, bool x) { ks[0].Q = x ? 1 : 2; }", true)]
    [TestCase("void Target(string[] a, int i, bool x) { a[i] = x ? \"a\" : \"b\"; }", true)]
    [TestCase("void Target(byte[] a, int i, bool x) { a[i] = x ? (byte)1 : (byte)2; }", true)]
    [TestCase("void Target(int[] a, int i, bool x) { a[i] = x ? 1 : 2; }", true)]
    [TestCase("void Target(int[] a, bool x) { a[(int)((dynamic)a).GetIndex()] = x ? 1 : 2; }", false)]
    [TestCase("void Target(byte[,] a, bool x) { a[0, 0] = x ? (byte)1 : (byte)2; }", false)]
    [TestCase("void Target(int[] a, bool x) { a[0] += x ? 1 : 2; }", false)]
    [TestCase("string Target(string[] a, int i, string x) => a[i++] = x ?? \"b\";", true)]
    [TestCase("void Target(string[] a, string[] b, int i) { a[i] = (a = b) == b && (i = 1) == 1 ? \"a\" : \"b\"; }", true)]
    [TestCase("void Target(string[] a, int i, bool x) { a[i] = x ? a[i] : null; }", true)]
    [TestCase("void Target(string[] a, bool x) { ((string[])((dynamic)a).GetArray())[0] = x ? \"a\" : \"b\"; }", false)]
    [TestCase("void Target(string[] a, bool x) { a[(int)((dynamic)a).GetIndex()] = x ? \"a\" : \"b\"; }", false)]
    [TestCase("void Target(string[,] a, bool x) { a[0, 0] = x ? \"a\" : \"b\"; }", false)]
    [TestCase("void Target(int?[] a, bool x) { a[0] = x ? 1 : null; }", true)]
    [TestCase("void Target(double?[,] a, int i, int j, bool x) { a[i, j] = x ? null : 1.0; }", true)]
    [TestCase("void Target(int?[,,] a, bool x) { a[0, 0, 0] = x ? null : 1; }", true)]
    [TestCase("void Target(int?[,] a, bool x) { a[0, (int)((dynamic)a).GetIndex()] = x ? 1 : null; }", false)]
    [TestCase("void Target(System.Guid?[,] a, bool x, System.Guid value) { a[0, 0] = x ? value : null; }", false)]
    [TestCase("void Target(object[] a, bool x) { a[0] = x ? \"a\" : \"b\"; }", false)]
    [TestCase("void Target(K[] a, bool x, K k) { a[0] = x ? k : null; }", false)]
    [TestCase("void Target(K k, K c, bool x) { var p = k; p.Q = ((p = c) != null && x) ? 1 : 2; }", true)]
    // A receiver that does not lower leaves the store refused, as a static
    // whose beforefieldinit type runs an initializer the body cannot see does.
    // A static on a type with an explicit static constructor runs it at the read.
    [TestCase("void Target(bool x) { Held.I.Q = x ? 1 : 2; }", true)]
    [TestCase("void Target(bool x) { Held.I.Z = x ? 1 : 2; }", true)]
    [TestCase("void Target(bool x) { BeforeFieldInitHeld.I.Q = x ? 1 : 2; }", false)]
    [TestCase("void Target(bool x) { BeforeFieldInitHeld.I.Z = x ? 1 : 2; }", false)]
    // An unknown call that returns it is held where it ran.
    [TestCase("void Target(System.Func<K> f, bool x) { f().Q = x ? 1 : 2; }", true)]
    [TestCase("void Target(System.Func<K> f, bool x) { f().Z = x ? 1 : 2; }", true)]
    [TestCase("void Target(K k, K j, bool x, bool y) { (x ? k : j).Q = y ? 1 : 2; }", true)]
    // A struct receiver is a place, so a held value would store to a copy.
    [TestCase("void Target(Sv s, bool x) { s.N = x ? 1 : 2; }", false)]
    // An indexer of an object holds its receiver and arguments.
    [TestCase("void Target(System.Collections.Generic.Dictionary<string, K> d, string k, K j, bool x) { d[k] = x ? j : null; }", true)]
    [TestCase("void Target(System.Collections.Generic.IDictionary<string, K> d, string k, K j) { d[k] = j ?? d[k]; }", true)]
    [TestCase("void Target(System.Collections.Generic.List<K> d, int i, K j, bool x) { d[i + 1] = x ? j : null; }", true)]
    [TestCase("void Target(System.Collections.Generic.Dictionary<string, K> d, string k, K j) { d[k] ??= j; }", true)]
    [TestCase("void Target(System.ArraySegment<K> s, K j, bool x) { s[0] = x ? j : null; }", false)]
    // A receiver or an index that does not lower leaves the store refused.
    [TestCase("void Target(bool x) { BeforeFieldInitHeld.I[0] = x ? 1 : 2; }", false)]
    [TestCase(
        "void Target(System.Collections.Generic.Dictionary<K, K> d, K j, bool x) { d[BeforeFieldInitHeld.I] = x ? j : null; }",
        false
    )]
    // An operation that reads the target as well as storing it is not a plain store.
    [TestCase("void Target(K k, bool x) { k.Q += x ? 1 : 2; }", false)]
    public void AReceiverOfABranchingStoreLowersOnlyWhenItHoldsAReference(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    // A callee's store through an explicit receiver is expanded.
    [Test]
    public void ACalleesStoreBinds()
    {
        const string member = "int Target(Box box, K k, bool b) { box.Run(k, b); return 0; }";
        const string types =
            "public sealed class K { public int Q { get; set; } } "
            + "public sealed class Box { public void Run(K k, bool b) { k.Q = b ? 1 : 2; } }";
        using var subject = TypedProgramSubject.Create(member, types);
        var session = TotalSourceCallSession.CreatePrepared(
            subject.Compilation,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
        var lowered = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session).Lower(
            subject.Graph
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    // Callees whose stores bind can together need more work than there is: the
    // rest then run as unknown calls.
    [Test]
    public void ABodyWhoseCalleesStoresExceedTheWorkStillLowers()
    {
        var statements = string.Concat(Enumerable.Repeat("x++; ", 150));
        var calls = string.Join(" + ", Enumerable.Repeat("box.Run(k, b, x)", 40));
        var member = "int Target(Box box, K k, bool b, int x) { return " + calls + "; }";
        var types =
            "public sealed class K { public int Q { get; set; } } "
            + "public sealed class Box { public int Run(K k, bool b, int x) { k.Q = b ? 1 : 2; "
            + statements
            + "return x; } }";
        using var subject = TypedProgramSubject.Create(member, types);
        using var retried = TypedProgramSubject.Create(member, types);
        var lowering = RoslynProgramLowering.LowerCandidate(
            retried.Graph,
            retried.Context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    // The same for callees that are awaited.
    [Test]
    public void AwaitedCalleesHoldingStoresStillLowerWhenTheyExceedTheWork()
    {
        var statements = string.Concat(Enumerable.Repeat("x++; ", 600));
        var plain = string.Concat(Enumerable.Repeat("x = box.Plain(x); ", 20));
        var stored = string.Concat(Enumerable.Repeat("x += await box.Stored(k, b, x); ", 20));
        var member = "async System.Threading.Tasks.Task<int> Target(Box box, K k, bool b, int x) { " + plain + stored + "return x; }";
        var types =
            "public sealed class K { public int Q { get; set; } } public sealed class Box { "
            + "public int Plain(int x) { "
            + statements
            + "return x; } "
            + "public async System.Threading.Tasks.Task<int> Stored(K k, bool b, int x) { k.Q = b ? 1 : 2; "
            + statements
            + "await System.Threading.Tasks.Task.Yield(); return x; } }";
        using var subject = TypedProgramSubject.Create(member, types);
        TotalLoweringContext Retrying()
        {
            return new(subject.Factory, subject.Context.Target)
            {
                AdmitsUnknownInitializerCalls = true,
                AdmitsReferenceParameters = true,
                AdmitsAsync = true,
            };
        }
        var lowering = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            Retrying(),
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }
}
