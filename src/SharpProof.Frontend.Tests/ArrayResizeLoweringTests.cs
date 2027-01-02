using System.Numerics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ArrayResizeLoweringTests
{
    private const string Box = "public sealed class Box { public int[] Values; }";

    [TestCase(true)]
    [TestCase(false)]
    public async Task ConditionalSizeOnThisFieldRequiresAModeledReceiver(bool modelReceiver)
    {
        const string source = """
            public class Box
            {
                private object[] values;
                public void Grow(int count)
                {
                    System.Array.Resize(ref values, count == 0 ? 4 : count * 2);
                }
            }
            """;
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "Grow",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var method = (await tree.GetRootAsync(token)).DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var model = compilation.GetSemanticModel(tree);
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(method, token)!);
        if (modelReceiver)
        {
            context.ModelReceiver();
        }
        var graph = ControlFlowGraph.Create(method, model, token)!;
        var lowering = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.EqualTo(modelReceiver), lowering.Classification.Abstention.ToString());
        if (!modelReceiver)
        {
            return;
        }
        var writes = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrWriteInstruction>();

        Assert.That(writes.Count(static write => write.Region == IrWriteRegion.Field && write.IsStore), Is.EqualTo(1));
    }

    [TestCase(
        "var b = new Box(); b.Values = new[] { x, 2 }; var old = b.Values; System.Array.Resize(ref b.Values, 3); b.Values[1] = 7; return old[1] + b.Values[0] + b.Values.Length;"
    )]
    [TestCase(
        "var b = new Box(); b.Values = new[] { x, 2 }; var old = b.Values; System.Array.Resize(ref b.Values, 2); b.Values[1] = 7; return old[1];"
    )]
    [TestCase("var b = new Box(); b.Values = null; System.Array.Resize(ref b.Values, 0); return b.Values.Length;")]
    [TestCase(
        "var b = new Box(); b.Values = new[] { x }; System.Array.Resize(ref b.Values, (b.Values = new[] { 7, 8 }).Length); return b.Values[1];"
    )]
    [TestCase(
        "var b = new Box(); b.Values = null; var first = b; var second = new Box(); second.Values = new int[2]; System.Array.Resize(ref b.Values, (b = second).Values.Length); return first.Values.Length * 10 + second.Values.Length;"
    )]
    [TestCase(
        "var b = new Box(); b.Values = new[] { x }; var first = b; var second = new Box(); second.Values = new int[2]; System.Array.Resize(ref b.Values, (b = second).Values.Length); return first.Values.Length;"
    )]
    [TestCase(
        "var b = new Box(); b.Values = new[] { x }; System.Array.Resize(newSize: 2, array: ref b.Values); return b.Values[0] + b.Values.Length;"
    )]
    [TestCase(
        "var b = new Box(); b.Values = new[] { x }; try { System.Array.Resize(ref b.Values, 1 / x); } catch (System.DivideByZeroException) { return b.Values[0] + 10; } return b.Values.Length;"
    )]
    [TestCase(
        "Box b = null; try { System.Array.Resize(ref b.Values, 1 / x); } catch (System.NullReferenceException) { return 1; } catch (System.DivideByZeroException) { return 2; } return 3;"
    )]
    [TestCase(
        "Box b = null; try { System.Array.Resize(newSize: 1 / x, array: ref b.Values); } catch (System.NullReferenceException) { return 1; } catch (System.DivideByZeroException) { return 2; } return 3;"
    )]
    public void ResizingFieldsMatchesTheRuntime(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " }", Box);
        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        foreach (var input in new[] { 0, 1, 2, 3 })
        {
            var expected = subject.Invoke([input]);
            var replay = subject.Execute(lowering, [input]);
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
            Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)expected!)));
        }
    }

    [TestCase("void Target(Box b, int n) { System.Array.Resize(ref b.Values, n); }", true)]
    [TestCase("void Target(int n) { var b = new Box(); System.Array.Resize(ref b.Values, n); }", false)]
    public void FieldWritebackNamesItsReceiverAndRunsOnlyOnThePublishPath(string member, bool parameter)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Box);
        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var region = parameter ? IrWriteRegion.Parameter : IrWriteRegion.Field;
        var publish = lowering.Program.Blocks.Single(block =>
            block.Name is { } name && subject.Factory.GetString(name) == "array-resize:publish"
        );
        var writes = publish.Instructions.OfType<IrWriteInstruction>().Where(write => write.Region == region && write.IsStore).ToArray();

        Assert.That(writes, Has.Length.EqualTo(1));
    }

    [TestCase("var a = new[] { x, 2 }; var old = a; System.Array.Resize(ref a, 2); a[1] = 9; return old[1];")]
    [TestCase("var a = new[] { x, 2 }; var old = a; System.Array.Resize(ref a, 3); a[1] = 9; return old[1] + a[0] + a[2];")]
    [TestCase("var a = new[] { x, 2 }; System.Array.Resize(ref a, 1); return a[0] + a.Length;")]
    [TestCase("int[] a = null; System.Array.Resize(ref a, 0); return a.Length;")]
    [TestCase("int[] a = null; System.Array.Resize(ref a, 3); return a[1] + a.Length;")]
    [TestCase("var a = new[] { x }; System.Array.Resize(ref a, (a = new[] { 7, 8 }).Length); return a[1];")]
    [TestCase("var a = new[] { x, 2 }; System.Array.Resize(newSize: 1, array: ref a); return a[0];")]
    [TestCase("var a = new[] { x, 2 }; System.Array.Resize(ref a, x); return a.Length;")]
    [TestCase("object[] a = new object[1]; System.Array.Resize(ref a, x); return a.Length;")]
    [TestCase("decimal[] a = null; System.Array.Resize(ref a, x); return a.Length;")]
    [TestCase(
        "var a = new int?[1]; var old = a; System.Array.Resize(newSize: x, array: ref a); return (a == old ? 10 : 0) + a.Length;"
    )]
    [TestCase(
        "var a = new int[1][]; var old = a; System.Array.Resize(ref a, x); return (a == old ? 10 : 0) + a.Length;"
    )]
    public void ResizingLocalsMatchesTheRuntime(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " }");
        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        foreach (var input in new[] { 0, 1, 2, 3 })
        {
            var expected = subject.Invoke([input]);
            var replay = subject.Execute(lowering, [input]);
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)expected!)));
        }
    }

    [Test]
    public void ASizeFaultLeavesTheLocalUntouched()
    {
        using var subject = TypedProgramSubject.Create(
            """
            int Target(int x)
            {
                var a = new[] { 2 };
                try { System.Array.Resize(ref a, 1 / x); }
                catch (System.DivideByZeroException) { return a[0]; }
                return a.Length;
            }
            """
        );
        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(subject.Execute(lowering, [0]).ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(2)));
    }

    [Test]
    public void NegativeSizeFaultsBeforeAllocationAndWriteback()
    {
        using var subject = TypedProgramSubject.Create("void Target(int n) { int[] a = null; System.Array.Resize(ref a, n); }");
        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(subject.Invoke([-1]), Is.TypeOf<ArgumentOutOfRangeException>());

        var throws = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrThrowInstruction>();

        Assert.That(throws.Any(static instruction => instruction.ExceptionKind == IrExceptionKind.ArgumentOutOfRange), Is.True);
    }

    [TestCase("int Target<T>(T[] source) { var local = source; System.Array.Resize(ref local, 2); return local.Length; }")]
    [TestCase(
        "int Target<T>(Container<T> box) { System.Array.Resize(ref box.Items, 2); return box.Items.Length; } public class Container<T> { public T[] Items; }"
    )]
    [TestCase(
        "int Target(Entry[] source) { var local = source; System.Array.Resize(ref local, 2); return local.Length; } public struct Entry { public int X; }"
    )]
    [TestCase(
        "int Target(Container box) { System.Array.Resize(ref box.Items, 2); return box.Items.Length; } public class Container { public Entry[] Items; } public struct Entry { public object Value; }"
    )]
    [TestCase("int Target(float[] source) { var local = source; System.Array.Resize(ref local, 2); return local.Length; }")]
    [TestCase(
        "int Target(Container box) { System.Array.Resize(ref box.Items, 2); return box.Items.Length; } public class Container { public double[] Items; }"
    )]
    [TestCase("void Target() { decimal[] a = null; System.Array.Resize(ref a, 1); }")]
    [TestCase("void Target() { int?[] a = null; System.Array.Resize(ref a, 1); }")]
    [TestCase("void Target() { int[][] a = null; System.Array.Resize(ref a, 1); }")]
    [TestCase("int Target(object[][] source) { var a = source; System.Array.Resize(ref a, 2); return a.Length; }")]
    public void OpaqueCopiesRetainAnElementEffectWithoutInventingValues(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions);
        var allocation = instructions.OfType<IrAllocationInstruction>().Single();
        var copy = lowering.Program.Blocks.Single(block =>
            block.Name is { } name && subject.Factory.GetString(name) == "array-resize:copy"
        );
        var write = copy.Instructions.OfType<IrWriteInstruction>().Single();

        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(write.Region, Is.EqualTo(IrWriteRegion.Element));
        Assert.That(write.IsStore, Is.False);
        Assert.That(write.Target, Is.EqualTo(subject.Factory.Variable(allocation.Target!.Value)));
    }

    [TestCase("void Target(int n) { System.Array.Resize(ref Items, n); } static int[] Items;")]
    [TestCase("void Target(int n) { System.Array.Resize(newSize: n, array: ref Items); } static object[] Items = new object[1];")]
    public void StaticResizeWritesOnlyOnPublication(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var publish = lowering.Program.Blocks.Single(block =>
            block.Name is { } name && subject.Factory.GetString(name) == "array-resize:publish"
        );
        var write = publish.Instructions.OfType<IrWriteInstruction>().Single();

        Assert.That(write.Region, Is.EqualTo(IrWriteRegion.Static));
        Assert.That(write.IsStore, Is.False);
        Assert.That(
            lowering
                .Program.Blocks.SelectMany(static block => block.Instructions)
                .OfType<IrWriteInstruction>()
                .Count(static w => w.Region == IrWriteRegion.Static),
            Is.EqualTo(1)
        );
    }

    [TestCase("void Target() { System.Array.Resize(ref Values, 1); } [System.ThreadStatic] static int[] Values;")]
    [TestCase(
        "void Target(B b) { System.Array.Resize(ref __refvalue(__makeref(b), B).Values, 1); } public class B { public int[] Values; }"
    )]
    [TestCase(
        "void Target(B b) { System.Array.Resize(newSize: 1, array: ref __refvalue(__makeref(b), B).Values); } public class B { public int[] Values; }"
    )]
    [TestCase("void Target() { var a = new int[1]; ref var alias = ref a; System.Array.Resize(ref alias, 2); }")]
    [TestCase("void Target() { int[] a = null; System.Array.Resize(ref a, 1); System.Func<int> f = () => a.Length; }")]
    [TestCase("void Target(int n) { int[] a = null; System.Array.Resize(ref a, __refvalue(__makeref(n), int)); }")]
    public void UnsupportedStorageElementsAndSizesKeepTheirRefusal(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("void Target(int[] a) { System.Array.Resize(ref a, 1); }", 1)]
    [TestCase("void Target(B b) { System.Array.Resize(ref b.Values, 1); } public struct B { public int[] Values; }", 1)]
    [TestCase("void Target() { System.Array.Resize(ref Values, 1); } static volatile int[] Values;", 0)]
    [TestCase("void Target(B b) { System.Array.Resize(ref b.Values, 1); } public class B { public volatile int[] Values; }", 0)]
    public void UnmodeledResizesRunAsUnknownCalls(string member, int localWrites)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var called = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .SkipWhile(static instruction => instruction is not IrCallInstruction)
            .ToArray();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, called[0].Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(called.OfType<IrWriteInstruction>().Count(static write => write.Region == IrWriteRegion.Local), Is.EqualTo(localWrites));
    }

    [TestCase("int Target() { var b = new Box(); b.Values = new[] { 1, 2 }; Grow(b); return b.Values.Length; } static void Grow(Box b) => System.Array.Resize(ref b.Values, 4);", true, 4)]
    [TestCase("int Target() => GrowLocal(); static int GrowLocal() { var a = new[] { 1 }; System.Array.Resize(ref a, 3); return a.Length; }", true, 3)]
    [TestCase("int Target() { var b = new Box(); b.Values = new[] { 1, 2 }; Grow(b); return b.Values.Length; } static void Grow(Box b) { System.Func<int> f = () => b.Values.Length; var a = new int[1]; System.Array.Resize(ref a, 2); System.Func<int> g = () => a.Length; }", false, 0)]
    [TestCase("int Target() { var b = new VolatileBox(); Grow(b); return 0; } static void Grow(VolatileBox b) => System.Array.Resize(ref b.Values, 2); public sealed class VolatileBox { public volatile int[] Values; }", false, 0)]
    public void HelperResizesFollowTheSameStorageAdmissionAsRootResizes(string member, bool modeled, int expected)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Box);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        Assert.That(calls.Length == 0, Is.EqualTo(modeled));
        if (modeled)
        {
            var replay = subject.Execute(lowered, []);
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
            Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(expected)));
        }
    }
}
