using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class UnmodeledStructFieldStoreLoweringTests
{
    private const string Types =
        "public struct Vector { public float X; public int Count; } "
        + "public sealed class Body { public Vector Position; } "
        + "public struct Inner { public int X; public int Y; } "
        + "public struct Outer { public float Tag; public Inner M; } "
        + "public sealed class OuterHolder { public Outer O; } "
        + "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)] "
        + "public sealed class ExplicitBody { [System.Runtime.InteropServices.FieldOffset(0)] public Vector Position; }";

    [TestCase("void Target(Vector v, float f) { v.X = f; }", true)]
    [TestCase("void Target(Body b, float f) { b.Position.X = f; }", true)]
    [TestCase("void Target(Outer o) { o.M.X = 5; }", true)]
    [TestCase("void Target(Outer o) { o.M.X += 2; }", true)]
    [TestCase("void Target(OuterHolder h) { h.O.M.X = 5; }", true)]
    [TestCase("void Target(Vector v) { v.Count++; }", true)]
    [TestCase("void Target(Vector v) { v.Count += 2; }", true)]
    [TestCase("void Target(Body b) { b.Position.Count += 2; }", true)]
    [TestCase("void Target(Vector v, bool flag) { v.X = flag ? 1f : 2f; }", true)]
    [TestCase("void Target(Body b, bool flag) { b.Position.X = flag ? 1f : 2f; }", true)]
    [TestCase("void Target(((int A, int B) First, int Second) row) { row.First.B = 5; }", true)]
    [TestCase("void Target(Vector v, float f) { v.X = __refvalue(__makeref(f), float); }", false)]
    [TestCase("void Target(Body b) { __refvalue(__makeref(b), Body).Position.X = 1f; }", false)]
    [TestCase("void Target(ExplicitBody b) { b.Position.X = 1f; }", false)]
    [TestCase("void Target(Vector[] a) { a[0].X = 1f; }", false)]
    public void TheHolderAndTheValueMustLower(string members, bool exact)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, Types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.EqualTo(exact), lowering.Classification.Abstention.ToString());
    }

    [Test]
    public async Task ResettingAStructFieldRecordsAWriteToTheModeledReceiver()
    {
        var (context, lowered) = await LowerMethodAsync(
            """
            public struct Name
            {
                public static readonly Name Empty = default;
                private readonly string local, space;
                public Name(string local, string space) { this.local = local; this.space = space; }
            }
            public interface INode { }
            public sealed class Step { }
            public struct Iterator
            {
                public INode Node;
                public Name Current;
                public Step Next;
                private bool Stop() { Current = Name.Empty; return false; }
            }
            """,
            "Iterator",
            "Stop"
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var write = lowered.Program.Blocks.SelectMany(block => block.Instructions)
            .OfType<IrWriteInstruction>()
            .Single(write => IrWriteSites.IsObservable(context.Factory, write));
        Assert.That(write.Region, Is.EqualTo(IrWriteRegion.Field));
        Assert.That(write.Target, Is.EqualTo(context.ReceiverValue()));
        Assert.That(write.IsFieldStore, Is.False);
    }

    [TestCase("Min = Min * scale; Max = Max * scale;")]
    [TestCase("Min = (Min - origin) * scale + origin; Max = (Max - origin) * scale + origin;")]
    public async Task ScalingVectorFieldsRecordsBothWrites(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var (context, lowered) = await LowerMethodAsync(
            $$"""
            public struct Vector
            {
                public double X, Y;
                public Vector(double x, double y) { X = x; Y = y; }
                public static Vector operator *(Vector a, double f) => new Vector(a.X * f, a.Y * f);
                public static Vector operator +(Vector a, Vector b) => new Vector(a.X + b.X, a.Y + b.Y);
                public static Vector operator -(Vector a, Vector b) => new Vector(a.X - b.X, a.Y - b.Y);
            }
            public struct Bounds
            {
                public Vector Min, Max;
                public void Scale(double scale, Vector origin) { {{body}} }
            }
            """,
            "Bounds",
            "Scale"
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var writes = lowered.Program.Blocks.SelectMany(block => block.Instructions)
            .OfType<IrWriteInstruction>()
            .Where(write => IrWriteSites.IsObservable(context.Factory, write))
            .ToArray();
        Assert.That(writes, Has.Length.EqualTo(2));
        Assert.That(writes.Select(write => write.Region), Is.All.EqualTo(IrWriteRegion.Field));
    }

    [TestCase("Current = fail ? throw null! : default;")]
    [TestCase("this.Current = Make(fail);")]
    public async Task AThrowingValueDoesNotPublishTheFieldWrite(string assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        var (context, lowered) = await LowerMethodAsync(
            $$"""
            public struct Cell { public int Value; }
            public struct Box
            {
                public double Weight;
                public Cell Current;
                public void Set(bool fail) { {{assignment}} }
                private static Cell Make(bool fail) => fail ? throw null! : default;
            }
            """,
            "Box",
            "Set"
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var factory = context.Factory;
        foreach (var fail in new[] { false, true })
        {
            var writes = new List<IrWriteInstruction>();
            var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
                context.Parameters.Single().Entry,
                factory.CreateBooleanValue(fail)
            );
            var replay = new IrProgramInterpreter(factory).Execute(
                lowered.Program,
                inputs,
                1000,
                new IrProgramReplayOptions(static _ => null) { WriteObserver = writes.Add },
                TestContext.CurrentContext.CancellationToken
            );
            Assert.That(replay.Status, Is.EqualTo(fail ? IrProgramExecutionStatus.Exception : IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
            Assert.That(writes.Count(write => IrWriteSites.IsObservable(factory, write)), Is.EqualTo(fail ? 0 : 1));
        }
    }

    [Test]
    public async Task AssignmentExpressionReturnsTheValueEvaluatedBeforeTheWrite()
    {
        var (context, lowered) = await LowerMethodAsync(
            """
            public struct Cell { public int Value; }
            public struct Box
            {
                public double Weight;
                public Cell Current;
                public Cell Set(Cell value) => Current = value;
            }
            """,
            "Box",
            "Set"
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var factory = context.Factory;
        var entry = context.Parameters.Single().Entry;
        var input = factory.CreateReferenceValue(factory.GetVariableInfo(entry).Type, new object());
        var replay = new IrProgramInterpreter(factory).Execute(
            lowered.Program,
            ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, input)
        );
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        Assert.That(replay.ReturnValue!.Reference, Is.SameAs(input.Reference));
    }

    [TestCase("public struct Box<T> { public double Weight; public Cell Current; public void Set(Cell c) { Current = c; } }", "Box`1")]
    [TestCase("public struct Box { public double Weight; public Cell<int> Current; public void Set(Cell<int> c) { Current = c; } }", "Box")]
    [TestCase("public struct Box<T> { public double Weight; public Cell<T> Current; public void Set(Cell<T> c) { Current = c; } }", "Box`1")]
    public async Task GenericStructFieldStoresRecordAnObservableFieldWrite(string declaration, string typeName)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(typeName);
        var (context, lowered) = await LowerMethodAsync(
            "public struct Cell { public int Value; } public struct Cell<T> { public T Value; } " + declaration,
            typeName,
            "Set"
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var write = lowered.Program.Blocks.SelectMany(block => block.Instructions)
            .OfType<IrWriteInstruction>()
            .Single(write => IrWriteSites.IsObservable(context.Factory, write));
        Assert.That(write.Region, Is.EqualTo(IrWriteRegion.Field));
        Assert.That(write.IsFieldStore, Is.False);
    }

    [Test]
    public async Task GenericStructFieldStoreDoesNotPublishWriteWhenValueThrows()
    {
        var (context, lowered) = await LowerMethodAsync(
            """
            public struct Cell { public int Value; }
            public struct Box<T>
            {
                public double Weight;
                public Cell Current;
                public void Set(bool fail) { Current = fail ? throw null! : default; }
            }
            """,
            "Box`1",
            "Set"
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var factory = context.Factory;
        foreach (var fail in new[] { false, true })
        {
            var writes = new List<IrWriteInstruction>();
            var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
                context.Parameters.Single().Entry,
                factory.CreateBooleanValue(fail)
            );
            var replay = new IrProgramInterpreter(factory).Execute(
                lowered.Program,
                inputs,
                1000,
                new IrProgramReplayOptions(static _ => null) { WriteObserver = writes.Add },
                TestContext.CurrentContext.CancellationToken
            );
            Assert.That(replay.Status, Is.EqualTo(fail ? IrProgramExecutionStatus.Exception : IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
            Assert.That(writes.Count(write => IrWriteSites.IsObservable(factory, write)), Is.EqualTo(fail ? 0 : 1));
        }
    }

    [TestCase("public struct Box<T> { public double Weight; public Cell Current; public void Set(Cell c) { Current = __refvalue(__makeref(c), Cell); } }", "Box`1")]
    [TestCase("""
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)]
        public struct Box<T>
        {
            [System.Runtime.InteropServices.FieldOffset(0)] public Cell Current;
            [System.Runtime.InteropServices.FieldOffset(0)] public int Bits;
            public void Set(Cell c) { Current = c; }
        }
        """, "Box`1")]
    [TestCase("public ref struct Box { public System.Span<int> Current; public void Set(System.Span<int> c) { Current = c; } }", "Box")]
    [TestCase("public struct Box { public double Weight; public Cell Current; public void Set(Cell c) { Current = __refvalue(__makeref(c), Cell); } }", "Box")]
    [TestCase("""
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)]
        public struct Box
        {
            [System.Runtime.InteropServices.FieldOffset(0)] public Cell Current;
            [System.Runtime.InteropServices.FieldOffset(0)] public int Bits;
            public void Set(Cell c) { Current = c; }
        }
        """, "Box")]
    public async Task TheReceiverPathRequiresConcreteIndependentStorageAndALowerableValue(string declaration, string typeName)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(typeName);
        var (_, lowered) = await LowerMethodAsync("public struct Cell { public int Value; } " + declaration, typeName, "Set");

        Assert.That(lowered.IsExact, Is.False);
    }

    private static async Task<(TotalLoweringContext Context, FrontendProgramLoweringResult Lowered)> LowerMethodAsync(
        string source,
        string typeName,
        string methodName
    )
    {
        using var subject = TypedProgramSubject.Create("int Target() => 0;", source);
        var method = subject.Compilation.GetTypeByMetadataName(typeName)!.GetMembers(methodName).OfType<IMethodSymbol>().Single();
        var token = TestContext.CurrentContext.CancellationToken;
        var syntax = await method.DeclaringSyntaxReferences.Single().GetSyntaxAsync(token);
        var model = subject.Compilation.GetSemanticModel(syntax.SyntaxTree);
        var graph = SourceBodyGraphs.CreateGraph(syntax, method, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);
        return (context, lowered);
    }
}
