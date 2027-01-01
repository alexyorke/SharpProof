using System.Numerics;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class CoalescedStoreLoweringTests
{
    private const string Types =
        "public sealed class K { public K? Next { get; set; } public K? NextF; int n; public K? Held { get { n++; return held; } set { n += 10; held = value; } } K? held; public int Count => n; } "
        + "public struct Sv { public K? Next { get; set; } } "
        + "public sealed class Cache { public K? Entry; public int Keep(K value) { var before = Entry; int calls = 0; "
        + "Entry ??= ++calls == 1 ? value : null; return (Entry == before ? 10 : 0) + calls; } } "
        + "public static class H { public static K Pick(K a, K b, int i) { return i == 0 ? a : b; } }";

    [TestCase(
        "System.Random Target() => threadRandom ??= new System.Random(System.Threading.Interlocked.Increment(ref seed)); "
            + "static int seed = System.Environment.TickCount; [System.ThreadStatic] static System.Random threadRandom;",
        "", 0
    )]
    [TestCase(
        "string Target(string value) => (slot) ??= value; [System.ThreadStatic] static string slot; "
            + "static Subject() { System.Console.WriteLine(); }",
        "", 0
    )]
    [TestCase(
        "object Target(object value) => Slots.Value ??= value;",
        "public static class Slots { [System.ThreadStatic] public static object Value = new object(); }",
        1
    )]
    [TestCase(
        "string Target(string value) => Slots.Value ??= value;",
        "public static class Slots { [System.ThreadStatic] public static string Value; static Slots() { System.Console.WriteLine(); } }",
        1
    )]
    [TestCase(
        "int[] Target(int[] value) => Slots.Value ??= value;",
        "public static class Slots { [System.ThreadStatic] public static int[] Value = new int[1]; }",
        1
    )]
    [TestCase(
        "int Target(int value) => slot ??= value; [System.ThreadStatic] static int? slot; static int seed = System.Environment.TickCount;",
        "", 0, true
    )]
    [TestCase(
        "dynamic Target(dynamic value) => slot ??= value; [System.ThreadStatic] static dynamic slot; static int seed = System.Environment.TickCount;",
        "", 0
    )]
    [TestCase(
        "string Target(string value) => Slots<int>.Value ??= value;",
        "public static class Slots<T> { [System.ThreadStatic] public static string Value = System.Console.ReadLine(); }",
        1
    )]
    public void ThreadStaticCoalescingReadsOnceAndConditionallyWrites(
        string member, string declarations, int initializers, bool nullable = false
    )
    {
        using var subject = TypedProgramSubject.Create(member, declarations, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var read = instructions.OfType<IrHavocInstruction>()
            .Single(havoc => IrOperationSites.ReadsStaticField(subject.Factory, havoc.Operation));
        var write = instructions.OfType<IrWriteInstruction>().Single(static instruction => instruction.Region == IrWriteRegion.Static);
        var conditional = instructions.OfType<IrBranchInstruction>().First(branch => branch.Id.Value > read.Id.Value);
        var initializerCalls = instructions.OfType<IrCallInstruction>().Where(call => call.Id.Value < read.Id.Value).ToArray();

        // Reference coalescing tests for null, whereas nullable coalescing tests HasValue.
        var populated = nullable ? conditional.WhenTrue : conditional.WhenFalse;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(initializerCalls, Has.Length.EqualTo(initializers));
            if (initializers != 0)
            { Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.EqualTo(initializers)); }
            Assert.That(initializerCalls.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
            Assert.That(write.Id.Value, Is.GreaterThan(conditional.Id.Value));
            Assert.That(lowering.Program.Blocks[populated.Value].Instructions, Does.Not.Contain(write));
            Assert.That(lowering.SourceInitializationEffectsComplete, Is.EqualTo(initializers == 0));
        }
    }

    [TestCase("string Target(bool flag, string value) => flag ? Slots.Value ??= value : value;")]
    [TestCase("string Target(string value) { System.Console.WriteLine(); return Slots.Value ??= value; }")]
    [TestCase("string Target(string value) { try { return Slots.Value ??= value; } catch { return value; } }")]
    [TestCase("string Target(string value) => Slots.Value = value;")]
    public void ThreadStaticCoalescingRespectsInitializerBoundaries(string member)
    {
        const string slots = "public static class Slots { [System.ThreadStatic] public static string Value = System.Console.ReadLine(); }";
        using var subject = TypedProgramSubject.Create(member, slots, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.False);
    }

    [TestCase("string Target(string[] a, int i, string x) => a[i] ??= x;")]
    [TestCase("string Target(string[] a, int i, string x) => a[i++] ??= x;")]
    [TestCase("string Target(string[] a, string x) => a[0] ??= x.Split('/', '\\\\')[0];")]
    [TestCase("string Target(string[] a, int i, string x) => a[i] ??= i == 0 ? x : null;")]
    [TestCase("string Target(string[] a, int i, string x) => a[i] ??= ((a = null) == null ? x : null);")]
    [TestCase("string Target(string[] a, int i, string x) => a[i] ??= ((i = -1) == -1 ? x : null);")]
    [TestCase(
        "string Target(int i) => (uint)i < (uint)Keys.Length ? (Keys[i] ??= GetKey(i)) : GetKey(i); static readonly string[] Keys = new string[4]; static string GetKey(int i) => i.ToString();"
    )]
    [TestCase("K Target(K[] a, int i, K x) => a[i] ??= x;")]
    [TestCase("K Target(K[] a, int i) => a[++i] ??= new K();")]
    [TestCase("K Target(K[] a, int i, K x) => a[i] ??= ((a = null) == null ? x : null);")]
    [TestCase("K Target(K[] a, int i, K x) => a[i] ??= ((i = -1) == -1 ? x : null);")]
    [TestCase("Base Target(Base[] a, int i, Base x) => a[i] ??= x; public class Base { }")]
    [TestCase("I Target(I[] a, int i) => a[i] ??= new Entry(); public interface I { } public sealed class Entry : I { }")]
    [TestCase("I Target(I[] a, int i, I x) => a[i++] ??= x; public interface I { }")]
    [TestCase("I Target(I[] a, int i, I x) => a[i] ??= ((i = -1) == -1 ? x : null); public interface I { }")]
    [TestCase("int Target(int?[] a, int i, int x) => a[i] ??= x;")]
    [TestCase("int Target(int?[] a, int i) => a[i] ??= (i = -1);")]
    [TestCase("double Target(double?[] a, int i, double x) => a[i] ??= x;")]
    [TestCase("void Target(double?[] a) { a[0] ??= 0; }")]
    [TestCase("void Target(State?[] a, int i) { a[i] ??= State.Skipped; } public enum State { Skipped }")]
    [TestCase("T Target<T>(T[] a, int i, T x) where T : class => a[i] ??= x;")]
    [TestCase("void Target<T>(T[] a, char c, T x) where T : class { if (c < 128) a[c] ??= x; }")]
    [TestCase("T Target<T>(T[] a, int i, T x) where T : class => a[i++] ??= x;")]
    public void ArrayCoalescingKeepsTheCapturedStore(string member)
    {
        using var subject = TypedProgramSubject.Create(member, Types);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var write = lowered
            .Program.Blocks.SelectMany(block => block.Instructions)
            .OfType<IrWriteInstruction>()
            .Single(write => write.Region == IrWriteRegion.Element);

        Assert.That(write.Target, Is.Not.Null);
    }

    [TestCase("string Target(string[,] a, int i, string x) => a[i, 0] ??= x;")]
    [TestCase("K Target(K[,] a, int i, K x) => a[i, 0] ??= x;")]
    [TestCase("I Target(I[,] a, int i, I x) => a[i, 0] ??= x; public interface I { }")]
    [TestCase("int Target(int?[,] a, int i, int x) => a[i, 0] ??= x;")]
    [TestCase("Cell Target(Cell?[] a, int i, Cell x) => a[i] ??= x; public struct Cell { public object Value; }")]
    [TestCase("T Target<T>(T[] a, int i, T x) => a[i] ??= x;")]
    [TestCase("T Target<T>(T[] a, int i, T x) where T : System.IDisposable => a[i] ??= x;")]
    public void ArrayCoalescingRequiresASupportedLocation(string member)
    {
        using var subject = TypedProgramSubject.Create(member, Types);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void ObjectArrayCoalescingKeepsTheConditionalCovariantStore()
    {
        using var subject = TypedProgramSubject.Create("object Target(object[] a, int i, object x) => a[i] ??= x;");
        object[] values = new string[1];
        var incompatible = new object();
        Assert.That(subject.Invoke([values, 0, incompatible]), Is.TypeOf<ArrayTypeMismatchException>());
        Assert.That(values[0], Is.Null);
        Assert.That(subject.Invoke([values, 0, "saved"]), Is.EqualTo("saved"));
        Assert.That(subject.Invoke([values, 0, incompatible]), Is.EqualTo("saved"));

        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrThrowInstruction>().Any(static fault => fault.ExceptionKind == IrExceptionKind.Unknown), Is.True);
        Assert.That(instructions.OfType<IrWriteInstruction>().Single(static write => write.Region == IrWriteRegion.Element).Target, Is.Not.Null);
    }

    [Test]
    public void StringArrayCoalescingStoresThroughTheOriginalArrayAndIndex()
    {
        using var subject = TypedProgramSubject.Create(
            "string Target(string[] a, string[] b, int i) => a[i] ??= ((a = b) == b && (i = 1) == 1 ? \"new\" : null);"
        );
        var first = new string[2];
        var second = new string[2];

        Assert.That(subject.Invoke([first, second, 0]), Is.EqualTo("new"));
        Assert.That(first[0], Is.EqualTo("new"));
        Assert.That(first[1], Is.Null);
        Assert.That(second, Is.All.Null);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.True);
    }

    [TestCase("var a = new K(); var j = new K(); a.Next ??= j; return a.Next == j ? 1 : 0;")]
    [TestCase("var o = new K(); var a = new K { Next = o }; var j = new K(); a.Next ??= j; return a.Next == o ? 1 : 0;")]
    [TestCase("var a = new K(); var j = new K(); a.NextF ??= j; return a.NextF == j ? 1 : 0;")]
    [TestCase("var c = new Cache(); return c.Keep(new K());")]
    [TestCase("var c = new Cache { Entry = new K() }; return c.Keep(new K());")]
    [TestCase("var o = new K(); var a = new K { NextF = o }; var j = new K(); a.NextF ??= j; return a.NextF == o ? 1 : 0;")]
    [TestCase("var a = new K(); var j = new K(); var r = (a.Next ??= j); return r == j ? 1 : 0;")]
    [TestCase("var o = new K(); var a = new K { Next = o }; var j = new K(); var r = (a.Next ??= j); return r == o ? 1 : 0;")]
    [TestCase("var a = new K(); var j = new K(); var r = (a.NextF ??= j); return r == j ? 1 : 0;")]
    [TestCase("int i = 0; var a = new K(); a.Next ??= (i++ == 0 ? new K() : null); return i;")]
    [TestCase("int i = 0; var a = new K { Next = new K() }; a.Next ??= (i++ == 0 ? new K() : null); return i;")]
    [TestCase("int i = 0; var a = new K(); a.NextF ??= (i++ == 0 ? new K() : null); return i;")]
    [TestCase("int i = 0; var a = new K { NextF = new K() }; a.NextF ??= (i++ == 0 ? new K() : null); return i;")]
    [TestCase("var a = new K(); var j = new K(); a.Held ??= j; return a.Count;")]
    [TestCase("var a = new K(); a.Held = new K(); var before = a.Count; a.Held ??= new K(); return a.Count - before;")]
    [TestCase(
        "var a = new K(); var c = new K(); var j = new K(); var p = a; p.Next ??= ((p = c) != null ? j : null); return (a.Next == j ? 10 : 0) + (c.Next == j ? 1 : 0);"
    )]
    [TestCase(
        "var a = new K(); var c = new K(); var j = new K(); var p = a; p.NextF ??= ((p = c) != null ? j : null); return (a.NextF == j ? 10 : 0) + (c.NextF == j ? 1 : 0);"
    )]
    [TestCase(
        "int i = 0; var a = new K(); var b = new K(); H.Pick(a, b, i++).Next ??= new K(); return i * 10 + (a.Next != null ? 1 : 0) + (b.Next != null ? 2 : 0);"
    )]
    [TestCase(
        "int i = 0; var a = new K { Next = new K() }; var b = new K(); H.Pick(a, b, i++).Next ??= new K(); return i * 10 + (a.Next != null ? 1 : 0) + (b.Next != null ? 2 : 0);"
    )]
    [TestCase(
        "int i = 1; var a = new K(); var b = new K(); H.Pick(a, b, i--).Next ??= new K(); return i * 10 + (a.Next != null ? 1 : 0) + (b.Next != null ? 2 : 0);"
    )]
    [TestCase(
        "int i = 0; K? a = null; try { a!.Next ??= (i++ == 0 ? new K() : null); } catch (System.NullReferenceException) { } return i;"
    )]
    [TestCase(
        "int i = 0; K? a = null; try { a!.NextF ??= (i++ == 0 ? new K() : null); } catch (System.NullReferenceException) { } return i;"
    )]
    [TestCase(
        "var s = new Sv(); var previous = s; int i = 0; s.Next ??= (i++ == 0 ? new K() : null); "
            + "return (s.Next != null ? 10 : 0) + (previous.Next == null ? 1 : 0) + i * 100;"
    )]
    [TestCase(
        "var s = new Sv(); var kept = new K(); s.Next = kept; int i = 0; s.Next ??= (i++ == 0 ? new K() : null); "
            + "return (s.Next == kept ? 1 : 0) + i * 10;"
    )]
    public void ACoalescedStoreThroughAReceiverRunsLikeTheCompiledCode(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", Types);
        var expected = subject.Invoke([]);
        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var execution = subject.Execute(lowering, []);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(
            execution.ReturnValue!.IntegerNumericValue,
            Is.EqualTo(new BigInteger(System.Convert.ToInt32(expected, System.Globalization.CultureInfo.InvariantCulture)))
        );
    }

    [TestCase("void Target(K k, K j) { k.Next ??= j; }", true)]
    [TestCase("void Target(K k, K j) { k.NextF ??= j; }", true)]
    [TestCase("void Target(K k, K j) { k.Held ??= j; }", true)]
    [TestCase("K Target(K k, K j) { return k.Next ??= j; }", true)]
    [TestCase("void Target(K k) { k.Next ??= new K(); }", true)]
    [TestCase("void Target(K[] ks, K j) { ks[0].Next ??= j; }", true)]
    [TestCase("void Target(K k, K l, K j) { (k ?? l).Next ??= j; }", true)]
    [TestCase("void Target(System.Func<K> f, K j) { f().Next ??= j; }", true)]
    [TestCase("void Target(K k, K j) { k.Next.Next ??= j; }", true)]
    [TestCase("void Target(Sv s, K j) { s.Next ??= j; }", true)]
    public void ACoalescedStoreRequiresAnAddressableReceiver(string member, bool admitted)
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
}
