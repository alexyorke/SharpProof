using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class RecursiveRefSourceCallLoweringTests
{
    private const string NodeSource = """
        public class Node<T> where T : System.IComparable<T>
        {
            public T Value { get; set; }
            public Node<T> Parent { get; set; }
            public Node<T> Left { get; set; }
            public Node<T> Right { get; set; }
            public Node() { Value = default!; Parent = null!; Left = null!; Right = null!; }
        }
        public static class Comparers2
        {
            public static bool IsLessThan<T>(this T a, T b) where T : System.IComparable<T> { return a.CompareTo(b) < 0; }
        }
        """;

    private static FrontendProgramLoweringResult LowerExact(TypedProgramSubject subject)
    {
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        return lowered;
    }

    [Test]
    public void RecursiveRefListCallLowersExactAndForgetsTheRefStorage()
    {
        using var subject = TypedProgramSubject.Create("""
            void Target(System.Collections.Generic.List<int> c) { Helper(3, ref c); }
            static void Helper(int n, ref System.Collections.Generic.List<int> c) { if (n <= 0) return; c.Add(n); Helper(n - 1, ref c); }
            """);
        var lowered = LowerExact(subject);

        var storage = lowered.Variables.Single(binding => binding.Symbol.Name == "c").Variable;
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions);

        Assert.That(instructions.OfType<IrHavocInstruction>().Any(), Is.True);
        Assert.That(instructions.OfType<IrAssignInstruction>().Any(assign => assign.Target == storage), Is.True,
            "The recursive re-entry is an opaque call, so the ref storage must be forgotten afterwards.");
    }

    [Test]
    public void RecursiveRefIntCallLowersExact()
    {
        using var subject = TypedProgramSubject.Create("""
            void Target(int x) { Helper(x, ref x); }
            static void Helper(int n, ref int x) { if (n <= 0) return; x++; Helper(n - 1, ref x); }
            """);
        LowerExact(subject);
    }

    [Test]
    public void RecursiveRefGenericNodeTravelLowersExact()
    {
        using var subject = TypedProgramSubject.Create("""
            void Target<T>(Node<T> r, System.Collections.Generic.List<T> c) where T : System.IComparable<T> { Helper(r, ref c); }
            static void Helper<T>(Node<T> n, ref System.Collections.Generic.List<T> c) where T : System.IComparable<T> { if (n == null) return; Helper(n.Left, ref c); c.Add(n.Value); Helper(n.Right, ref c); }
            """, NodeSource);
        LowerExact(subject);
    }

    [Test]
    public void RecursiveOutCallLowersExact()
    {
        using var subject = TypedProgramSubject.Create("""
            void Target(System.Collections.Generic.List<int> c) { Helper(3, c, out var x); }
            static void Helper(int n, System.Collections.Generic.List<int> c, out int x) { x = n; if (n <= 0) return; c.Add(n); Helper(n - 1, c, out x); }
            """);
        LowerExact(subject);
    }

    [Test]
    public void MutualRecursionRefCallLowersExact()
    {
        using var subject = TypedProgramSubject.Create("""
            void Target(int x) { A(x, ref x); }
            static void A(int n, ref int x) { if (n <= 0) return; x++; B(n - 1, ref x); }
            static void B(int n, ref int x) { if (n <= 0) return; x++; A(n - 1, ref x); }
            """);
        LowerExact(subject);
    }

    [Test]
    public void TreeWalkWithRecursiveRefTravelLowersExact()
    {
        using var subject = TypedProgramSubject.Create("""
            void Target<T>(this System.Collections.Generic.List<T> c) where T : System.IComparable<T>
            {
                if (c.Count == 0) return;
                var root = new Node<T>() { Value = c[0] };
                for (int i = 1; i < c.Count; ++i)
                {
                    var cur = root;
                    var nw = new Node<T>() { Value = c[i] };
                    while (true)
                    {
                        if (nw.Value.IsLessThan(cur.Value))
                        {
                            if (cur.Left == null) { nw.Parent = cur; cur.Left = nw; break; }
                            cur = cur.Left;
                        }
                        else
                        {
                            if (cur.Right == null) { nw.Parent = cur; cur.Right = nw; break; }
                            cur = cur.Right;
                        }
                    }
                }
                c.Clear();
                var r = root;
                Travel(r, ref c);
                r = root = null!;
            }
            static void Travel<T>(Node<T> n, ref System.Collections.Generic.List<T> c) where T : System.IComparable<T>
            {
                if (n == null) return;
                Travel(n.Left, ref c);
                c.Add(n.Value);
                Travel(n.Right, ref c);
            }
            """, NodeSource);
        LowerExact(subject);
    }

    [Test]
    public void RecursiveRefArrayElementStaysRefused()
    {
        using var subject = TypedProgramSubject.Create("""
            void Target(int[] a) { Helper(3, ref a[0]); }
            static void Helper(int n, ref int x) { if (n <= 0) return; x++; Helper(n - 1, ref x); }
            """);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void RecursiveRefInsideTryForgetsTheSlotBeforeAnExceptionalExit()
    {
        using var subject = TypedProgramSubject.Create("""
            void Target(int x) { try { Helper(x, ref x); } catch (System.Exception) { } }
            static void Helper(int n, ref int x) { if (n <= 0) return; x++; Helper(n - 1, ref x); }
            """);
        var lowered = LowerExact(subject);
        var block = lowered.Program.Blocks.Single(block => block.Instructions.OfType<IrCallInstruction>().Any());
        var call = block.Instructions.OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        var after = block.Instructions.SkipWhile(instruction => instruction != call).Skip(1).ToArray();
        var unknowns = after.OfType<IrHavocInstruction>().SelectMany(havoc => havoc.Variables).ToHashSet();
        Assert.That(after.OfType<IrAssignInstruction>().Any(assign => assign.Target == subject.Context.Parameters[0].Current &&
            assign.Value is IrVariableTerm value && unknowns.Contains(value.Variable)), Is.True);
    }

    [Test]
    public void RecursiveRefStaticFieldStaysRefused()
    {
        using var subject = TypedProgramSubject.Create("""
            void Target() { Helper(3, ref _s); }
            static int _s;
            static void Helper(int n, ref int x) { if (n <= 0) return; x++; Helper(n - 1, ref x); }
            """);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void RecursiveInCallLowersExactAndForgetsTheInStorage()
    {
        using var subject = TypedProgramSubject.Create("""
            int Target(in int x) => Helper(x, in x);
            static int Helper(int n, in int x) { if (n <= 0) return x; return Helper(n - 1, in x); }
            """);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsReferenceParameters = true };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph, context, static _ => true, null, TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var block = lowered.Program.Blocks.Single(block => block.Instructions.OfType<IrCallInstruction>().Any());
        var call = block.Instructions.OfType<IrCallInstruction>().Single();
        var after = block.Instructions.SkipWhile(instruction => instruction != call).Skip(1).ToArray();
        var unknowns = after.OfType<IrHavocInstruction>().SelectMany(havoc => havoc.Variables).ToHashSet();

        Assert.That(after.OfType<IrAssignInstruction>().Any(assign => assign.Target == context.Parameters[0].Current &&
            assign.Value is IrVariableTerm value && unknowns.Contains(value.Variable)), Is.True,
            "The recursive re-entry is an opaque call, so the shared in storage must be forgotten afterwards.");
    }

    [Test]
    public void RecursiveInCallInsideFilterForgetsTheSlotBeforeAnExceptionalExit()
    {
        using var subject = TypedProgramSubject.Create("""
            int Target(in int x) { try { return Helper(x, in x); } catch (System.Exception) when (x == 7) { return 0; } }
            static int Helper(int n, in int x) { if (n <= 0) return x; return Helper(n - 1, in x); }
            """);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsReferenceParameters = true };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph, context, static _ => true, null, TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var block = lowered.Program.Blocks.Single(block => block.Instructions.OfType<IrCallInstruction>().Any());
        var call = block.Instructions.OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        var after = block.Instructions.SkipWhile(instruction => instruction != call).Skip(1).ToArray();
        var unknowns = after.OfType<IrHavocInstruction>().SelectMany(havoc => havoc.Variables).ToHashSet();
        Assert.That(after.OfType<IrAssignInstruction>().Any(assign => assign.Target == context.Parameters[0].Current &&
            assign.Value is IrVariableTerm value && unknowns.Contains(value.Variable)), Is.True);
    }

    [TestCase("int Target(int[] a) => Helper(3, in a[0]); static int Helper(int n, in int x) => n <= 0 ? x : Helper(n - 1, in x);")]
    [TestCase("int Target() => Helper(3, in _s); static int _s; static int Helper(int n, in int x) => n <= 0 ? x : Helper(n - 1, in x);")]
    public void RecursiveInHeapAndStaticPlacesStayRefusedWithoutUnknownInitializerMode(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void ExplicitStaticConstructorIndexerWithInParameterLowersExact()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(ExplicitIndexer box, int x) => box[in x];",
            """
            public sealed class ExplicitIndexer
            {
                public static int s_shared;
                static ExplicitIndexer() { s_shared = System.Environment.TickCount; }
                public int this[in int index] => index + s_shared;
            }
            """);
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
            opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
        var x = lowered.Variables.Single(binding => binding.Symbol.Name == "x").Variable;
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions);
        Assert.That(instructions.OfType<IrAssignInstruction>().Any(assign => assign.Target == x), Is.True,
            "The opaque indexer call may run the explicit static constructor and alias x, so x must be forgotten.");
    }
}
