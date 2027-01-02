using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class AnonymousFunctionCreationBranchTests
{
    [TestCase("x => x > 0", false)]
    [TestCase("x => x > n", true)]
    public async Task ExpressionTreeReportsWhetherItCaptures(string lambda, bool captures)
    {
        var (compilation, tree) = Compile(
            "public static class C { public static void Target(int n) { "
                + "System.Linq.Expressions.Expression<System.Func<int, bool>> e = "
                + lambda
                + "; } }"
        );
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<SimpleLambdaExpressionSyntax>()
            .Single();
        var conversion = (IConversionOperation)model.GetOperation(syntax, Token)!.Parent!;

        Assert.That(AnonymousFunctionCreation.Captures(conversion, compilation, Token), Is.EqualTo(captures));
    }

    [Test]
    public async Task OwnerWithoutAFunctionHasEmptyCapturedStorage()
    {
        var (compilation, tree) = Compile("public static class C { public static void Target(int n) { System.GC.KeepAlive(n); } }");
        var captured = AnonymousFunctionCreation.OwnerCapturedStorage(
            await MethodOfAsync(compilation, tree, "Target"),
            compilation,
            static () => { },
            Token
        );

        Assert.That(captured.IsDefault, Is.False);
        Assert.That(captured, Is.Empty);
    }

    [TestCase("x => this.N = x")]
    [TestCase("delegate (int x) { N = x; }")]
    public async Task ReceiverWriteTargetsTheTrailingInput(string lambda)
    {
        ArgumentNullException.ThrowIfNull(lambda);

        var (compilation, tree) = Compile("public sealed class C { public int N; public System.Action<int> Target() => " + lambda + "; }");
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<AnonymousFunctionExpressionSyntax>()
            .Single();
        var owner = SourceBodyGraphs.BodySymbol(syntax, model, Token)!;

        Assert.That(SourceBodyGraphs.CreateGraph(syntax, owner, model, Token), Is.Null);

        var context = new TotalLoweringContext(new IrFactory(), owner) { Compilation = compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(syntax, owner, model, Token, standaloneContext: context);

        Assert.That(graph, Is.Not.Null);
        Assert.That(context.Inputs, Has.Length.EqualTo(2));
        Assert.That(context.Inputs[1], Is.EqualTo(context.Receiver));

        var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, Token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var write = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrWriteInstruction>().Single();

        Assert.That(write.Target, Is.TypeOf<IrCastTerm>());
        Assert.That(((IrCastTerm)write.Target!).Operand, Is.EqualTo(context.ReceiverValue()));
    }

    [Test]
    public async Task StableCapturedParameterFollowsTheReceiver()
    {
        var (compilation, tree) = Compile("public class C { public int N; public System.Func<int, int> Target(int k) => x => this.N + k; }");
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(Token)).DescendantNodes().OfType<AnonymousFunctionExpressionSyntax>().Single();
        var owner = SourceBodyGraphs.BodySymbol(syntax, model, Token)!;
        var context = new TotalLoweringContext(new IrFactory(), owner) { Compilation = compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(syntax, owner, model, Token, standaloneContext: context);

        Assert.That(graph, Is.Not.Null);
        Assert.That(context.Inputs, Has.Length.EqualTo(3));
        Assert.That(context.Inputs[1], Is.EqualTo(context.Receiver));
        Assert.That(context.EntryVariables.Distinct().Count(), Is.EqualTo(3));
        Assert.That(RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, Token, opaqueCalls: true).IsExact, Is.True);
    }

    [TestCase("static x => this.N + x", false)]
    [TestCase("static x => k", false)]
    [TestCase("x => this.N + ++k", false)]
    [TestCase("x => this.Mutating + k", true)]
    [TestCase("x => { System.Func<int> f = () => N; return f(); }", false)]
    [TestCase("x => this.VolatileCount + x", true)]
    public async Task UnavailableSharedOrQuotedReceiversRemainUnbound(string lambda, bool quoted)
    {
        ArgumentNullException.ThrowIfNull(lambda);

        var type = quoted ? "System.Linq.Expressions.Expression<System.Func<int, int>>" : "System.Func<int, int>";
        var (compilation, tree) = Compile(
            "public class C { public int N; public int Mutating => N++; public volatile int VolatileCount; " +
            "public " + type + " Target(int k) => " + lambda + "; }"
        );
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<AnonymousFunctionExpressionSyntax>()
            .First();
        var owner = SourceBodyGraphs.BodySymbol(syntax, model, Token)!;
        var context = new TotalLoweringContext(new IrFactory(), owner) { Compilation = compilation, AdmitsAnonymousFunction = true };

        Assert.That(SourceBodyGraphs.CreateGraph(syntax, owner, model, Token, standaloneContext: context), Is.Null);
        Assert.That(
            SourceBodyGraphs.CreateGraph(syntax, owner, model, Token, checkExpressionTree: false, standaloneContext: context),
            Is.Null
        );
        Assert.That(context.Receiver, Is.Null);
    }

    [TestCase("y => y + 1")]
    [TestCase("static y => { int value = y; return value; }")]
    [TestCase("delegate (int y) { System.Console.WriteLine(y); return y; }")]
    public async Task AnalyzedOuterLambdaCreatesOnlyTheNestedCachedDelegate(string inner)
    {
        ArgumentNullException.ThrowIfNull(inner);

        var (compilation, tree) = Compile(
            "public class C { public System.Func<int, System.Func<int, int>> Target() => x => " + inner + "; }"
        );
        var model = compilation.GetSemanticModel(tree);
        var outer = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<AnonymousFunctionExpressionSyntax>()
            .First();
        var owner = SourceBodyGraphs.BodySymbol(outer, model, Token)!;
        var context = new TotalLoweringContext(new IrFactory(), owner) { Compilation = compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(outer, owner, model, Token, standaloneContext: context);

        Assert.That(graph, Is.Not.Null);
        Assert.That(context.Receiver, Is.Null);

        var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, Token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True);

        var effects = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrCallInstruction>()
            .Select(call => IrOpaqueCallSite.Effects(context.Factory, call.Operation));

        Assert.That(effects, Is.EqualTo(new[] { IrOpaqueCallEffects.Allocates }));
    }

    [TestCase("b => new byte[] { b, 0 }")]
    [TestCase("b => { return new byte[] { b, 0 }; }")]
    public async Task AnonymousArrayReturnKeepsTheAllocationAndOrderedStores(string lambda)
    {
        ArgumentNullException.ThrowIfNull(lambda);

        var (context, lowered) = await LowerEnumerableLambdaAsync(lambda);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var allocation = instructions.OfType<IrAllocationInstruction>().Single();
        var stores = instructions.OfType<IrWriteInstruction>().Where(static write => write.Region == IrWriteRegion.Element).ToArray();

        Assert.That(allocation.Length, Is.EqualTo(context.Factory.Integer(2)));
        Assert.That(stores, Has.Length.EqualTo(2));
        Assert.That(stores[0].Target, Is.EqualTo(context.Factory.Variable(allocation.Target!.Value)));
        Assert.That(stores[0].Target, Is.EqualTo(stores[1].Target));
        Assert.That(stores[0].Index, Is.EqualTo(context.Factory.Integer(0)));
        Assert.That(stores[1].Index, Is.EqualTo(context.Factory.Integer(1)));

        var capture = instructions
            .OfType<IrAssignInstruction>()
            .Single(assignment => context.Factory.Variable(assignment.Target) == stores[0].Value);

        Assert.That(capture.Value, Is.EqualTo(context.Factory.Variable(context.Parameters[0].Current)));
        Assert.That(
            stores[1].Value,
            Is.EqualTo(CSharpOperationSemantics.Literal(context.Factory, context.Parameters[0].Parameter.Type, (byte)0))
        );
    }

    [TestCase("IEnumerable", "s => new[] { \"--set\", s }")]
    [TestCase("IReadOnlyList", "s => { return new[] { \"ACOT\", s }; }")]
    public async Task AnonymousStringArrayReturnKeepsOrderedStores(string target, string lambda)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(lambda);

        var (context, lowered) = await LowerAnonymousAsync(
            "using System.Collections.Generic; public class C { "
                + "public System.Func<string, "
                + target
                + "<string>> Target() => "
                + lambda
                + "; }"
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var allocation = instructions.OfType<IrAllocationInstruction>().Single();
        var stores = instructions.OfType<IrWriteInstruction>().Where(static write => write.Region == IrWriteRegion.Element).ToArray();

        Assert.That(allocation.Length, Is.EqualTo(context.Factory.Integer(2)));
        Assert.That(stores, Has.Length.EqualTo(2));
        Assert.That(stores[0].Target, Is.EqualTo(context.Factory.Variable(allocation.Target!.Value)));
        Assert.That(stores[1].Target, Is.EqualTo(stores[0].Target));
        Assert.That(stores[0].Operation, Is.Not.EqualTo(stores[1].Operation));
    }

    [TestCase("s => { var values = new[] { s, \"x\" }; return values; }")]
    [TestCase("s => { System.Collections.Generic.IEnumerable<string> values = new[] { s, \"x\" }; return values; }")]
    public async Task AnonymousStringArrayWideningLowersIndirectReturns(string lambda)
    {
        ArgumentNullException.ThrowIfNull(lambda);

        var (_, lowered) = await LowerAnonymousAsync(
            "public class C { public System.Func<string, System.Collections.Generic.IEnumerable<string>> Target() => " + lambda + "; }"
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrAllocationInstruction>().Count(), Is.EqualTo(1));
        Assert.That(instructions.OfType<IrWriteInstruction>().Count(static write => write.Region == IrWriteRegion.Element), Is.EqualTo(2));
    }

    [TestCase("foreach (var value in new[] { 1, 2, 4, 8 }) sink.Add(value);", 4)]
    [TestCase("foreach (var value in new[] { -10, 0, 10 }) sink.Add(value);", 3)]
    [TestCase("foreach (var value in new[] { 1, 2, 4, 8 }) { if (value == 4) break; sink.Add(value); }", 4)]
    public async Task AnonymousArrayLoopRetainsInitializationAndCalls(string loop, int length)
    {
        ArgumentNullException.ThrowIfNull(loop);

        var (_, lowered) = await LowerAnonymousAsync(
            "public class Sink { public void Add(int value) { } } "
                + "public class C { public System.Action<Sink> Target() => sink => { "
                + loop
                + " }; }"
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var allocation = instructions.OfType<IrAllocationInstruction>().Single();

        Assert.That(allocation.InitialValues, Has.Length.EqualTo(length));
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Not.Empty);
    }

    [TestCase("var values = new[] { 1, 2 }; foreach (var value in values) System.Console.WriteLine(value);")]
    [TestCase("System.Collections.IEnumerable values = new[] { 1, 2 }; System.Console.WriteLine(values);")]
    public async Task AnonymousArrayLoopLowersIndirectEnumerationWithOpaqueCalls(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var (_, lowered) = await LowerAnonymousAsync("public class C { public System.Action Target() => () => { " + body + " }; }");

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Not.Empty);
    }

    [Test]
    public async Task AnonymousArrayLoopRejectsEnumeratorWideningWithoutOpaqueOrUnknownCalls()
    {
        var (compilation, tree) = Compile(
            "public class C { public System.Action Target() => () => { var values = new[] { 1, 2 }; foreach (var value in values) { } }; }"
        );
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<AnonymousFunctionExpressionSyntax>()
            .Single();
        var owner = SourceBodyGraphs.BodySymbol(syntax, model, Token)!;
        var context = new TotalLoweringContext(new IrFactory(), owner) { Compilation = compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(syntax, owner, model, Token, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);
        var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, Token, opaqueCalls: false);
        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase("b => { var values = new byte[] { b, 0 }; return values; }")]
    [TestCase("b => { System.Collections.Generic.IEnumerable<byte> values = new byte[] { b, 0 }; return values; }")]
    public async Task AnonymousArrayWideningLowersIndirectReturns(string lambda)
    {
        ArgumentNullException.ThrowIfNull(lambda);

        var (_, lowered) = await LowerEnumerableLambdaAsync(lambda);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("string, IEnumerable<byte[]>", "name => new[] { System.Text.Encoding.ASCII.GetBytes(name), System.Text.Encoding.Unicode.GetBytes(name) }")]
    [TestCase("string, IEnumerable<byte[]>", "name => { return new[] { new byte[] { 1 }, new byte[] { 2 } }; }")]
    [TestCase("int[], IEnumerable<int[]>", "row => new[] { row, row }")]
    [TestCase("int, IReadOnlyList<int>", "x => new[] { x, 0 }")]
    [TestCase("int[][], IReadOnlyCollection<int[][]>", "rows => { return new[] { rows, rows }; }")]
    public async Task AnonymousArrayResultPreservesArrayWrites(string signature, string lambda)
    {
        ArgumentNullException.ThrowIfNull(signature);
        ArgumentNullException.ThrowIfNull(lambda);

        var (_, lowered) = await LowerAnonymousAsync(
            "using System.Collections.Generic; public class C { public System.Func<" + signature + "> Target() => " + lambda + "; }"
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var writes = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrWriteInstruction>()
            .Where(static write => write.Region == IrWriteRegion.Element)
            .ToArray();

        Assert.That(writes, Has.Length.EqualTo(2));
        Assert.That(writes[0].Target, Is.EqualTo(writes[1].Target));
        Assert.That(writes[0].Operation, Is.Not.EqualTo(writes[1].Operation));
    }

    [Test]
    public async Task AnonymousByteRowSelectorLowersIndirectReturn()
    {
        var (_, lowered) = await LowerAnonymousAsync(
            "using System.Linq; public class C { "
                + "public System.Func<string, System.Collections.Generic.IEnumerable<byte[]>> Target() => "
                + "name => { var rows = new[] { new byte[] { 1 } }; return rows; }; }"
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task AnonymousByteRowSelectorAsEnumerableStaysRejected()
    {
        var (_, lowered) = await LowerAnonymousAsync(
            "using System.Linq; public class C { "
                + "public System.Func<string, System.Collections.Generic.IEnumerable<byte[]>> Target() => "
                + "name => new[] { new byte[] { 1 } }.AsEnumerable(); }"
        );

        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase("IActivity", "x => new[] { x.Entry, x.Exit }")]
    [TestCase("Activity", "x => new[] { x.First, x.Second }")]
    public async Task AnonymousReferenceArrayReturnRetainsItsAllocation(string type, string lambda)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(lambda);

        var (_, lowered) = await LowerAnonymousAsync(
            """
            public interface IActivity { }
            public class Activity : IActivity { }
            public class State
            {
                public IActivity Entry { get; set; }
                public IActivity Exit { get; set; }
                public Activity First { get; set; }
                public Activity Second { get; set; }
            }
            """
                + "public class C { public System.Func<State, System.Collections.Generic.IEnumerable<"
                + type
                + ">> Target() => "
                + lambda
                + "; }"
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();

        Assert.That(instructions.OfType<IrAllocationInstruction>().Count(), Is.EqualTo(1));
        Assert.That(instructions.OfType<IrWriteInstruction>().Count(static write => write.Region == IrWriteRegion.Element), Is.EqualTo(2));
    }

    [TestCase("object", "x => new[] { x, x }")]
    [TestCase("A", "x => { var values = new[] { x, x }; return values; }")]
    public async Task AnonymousReferenceArrayReturnLowersCovariantAndIndirectReturns(string type, string lambda)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(lambda);

        var (_, lowered) = await LowerAnonymousAsync(
            "public class A { } public class C { "
                + "public System.Func<A, System.Collections.Generic.IEnumerable<"
                + type
                + ">> Target() => "
                + lambda
                + "; }"
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrAllocationInstruction>().Count(), Is.EqualTo(1));
        Assert.That(instructions.OfType<IrWriteInstruction>().Count(static write => write.Region == IrWriteRegion.Element), Is.EqualTo(2));
    }

    [Test]
    public async Task AnonymousWidenedArrayMutationPreservesWriteEffect()
    {
        var (_, lowered) = await LowerAnonymousAsync(
            "using System.Collections.Generic; public class C { "
                + "public System.Func<string, IEnumerable<string>> Target() => "
                + "s => { IList<string> values = new[] { s, \"x\" }; values[0] = \"z\"; return values; }; }"
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Not.Empty);
    }

    [TestCase("implicit")]
    [TestCase("explicit")]
    public async Task AnonymousConversionRetainsTheSourceOperatorEffects(string conversion)
    {
        ArgumentNullException.ThrowIfNull(conversion);

        var (context, lowered) = await LowerAnonymousAsync(
            "public class Reply { public static "
                + conversion
                + " operator double(Reply value) => throw new System.InvalidCastException(); "
                + "public static System.Func<Reply, double> Target() => r => (double)r; }"
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();

        Assert.That(IrOpaqueCallSite.Effects(context.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [Test]
    public async Task AnonymousConversionRetainsTheStaticInitializerGuard()
    {
        var (_, lowered) = await LowerAnonymousAsync(
            """
            public class Reply
            {
                static Reply() => throw new System.InvalidOperationException();
                public static implicit operator double(Reply value) => 0;
            }
            public class C { public static System.Func<Reply, double> Target() => r => (double)r; }
            """
        );

        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase("ref", "(ref Cell value, Cell replacement, ref int field) => value = replacement")]
    [TestCase("out", "(out Cell value, Cell replacement, ref int field) => value = replacement")]
    [TestCase("ref", "delegate(ref Cell value, Cell replacement, ref int field) { value = replacement; }")]
    public async Task AnonymousReferenceWriteInvalidatesAliasedInputs(string modifier, string body)
    {
        var (context, lowered) = await LowerAnonymousAsync($$"""
            public struct Cell { public int Number; }
            public delegate void Store({{modifier}} Cell value, Cell replacement, ref int field);
            public static class C { public static Store Target() => {{body}}; }
            """);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static b => b.Instructions).ToArray();
        var field = context.Parameters.Single(static b => b.Parameter.Name == "field").Current;
        var forgotten = instructions.OfType<IrHavocInstruction>()
            .Where(static h => h.Origin == IrHavocOrigin.Approximation)
            .SelectMany(static h => h.Variables)
            .ToHashSet();

        Assert.That(instructions.OfType<IrWriteInstruction>().Count(static w => w.Region == IrWriteRegion.Parameter), Is.EqualTo(1));
        Assert.That(instructions.OfType<IrAssignInstruction>().Any(a =>
            a.Target == field && a.Value is IrVariableTerm variable && forgotten.Contains(variable.Variable)), Is.True);
    }

    [Test]
    public async Task AnonymousRefCallWritesTheLocalCopyOfAValueParameter()
    {
        var (context, lowered) = await LowerAnonymousAsync("""
            public class C<T> {
                public System.Func<T, T> Target() => value => { Replace(ref value); return value; };
                private void Replace(ref T value) { value = default; }
            }
            """);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static b => b.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(context.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.Allocates));
        var value = context.Parameters.Single(static b => b.Parameter.Name == "value").Current;
        var forgotten = instructions.OfType<IrHavocInstruction>()
            .Where(static h => h.Origin == IrHavocOrigin.Approximation)
            .SelectMany(static h => h.Variables)
            .ToHashSet();
        Assert.That(instructions.OfType<IrAssignInstruction>().Any(a =>
            a.Target == value && a.Value is IrVariableTerm variable && forgotten.Contains(variable.Variable)), Is.True);
        Assert.That(instructions.OfType<IrWriteInstruction>().Any(static w => w.Region == IrWriteRegion.Parameter), Is.False);
    }

    [Test]
    public async Task AnonymousRefCallWithARepeatedSlotStaysUnexpanded()
    {
        var (context, lowered) = await LowerAnonymousAsync("""
            public class C {
                public System.Action<int> Target() => value => Write(ref value, ref value);
                private void Write(ref int x, ref int y) { }
            }
            """);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(context.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("void Write(ref int x, in int y) { }", "Write(ref value, in value)")]
    [TestCase("ref int Write(ref int x) => ref x;", "Write(ref value)")]
    public async Task AnonymousRefCallRequiresAnUnaliasedLocalCopy(string declaration, string call)
    {
        var (_, lowered) = await LowerAnonymousAsync($$"""
            public class C {
                public System.Action<int> Target() => value => {{call}};
                private {{declaration}}
            }
            """);

        Assert.That(lowered.IsExact, Is.False);
    }

    [Test]
    public async Task AnonymousInterfaceCallInvalidatesForwardedState()
    {
        var (context, lowered) = await LowerAnonymousAsync("""
            public ref struct State { public int Count; }
            public delegate void Send<T>(ref State state, T value);
            public interface ISink { void Write(ref State state, object value); }
            public static class C {
                public static Send<T> Target<T>(ISink sink) =>
                    (ref State state, T value) => sink.Write(ref state, value);
            }
            """);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static b => b.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single(c =>
            context.Factory.GetString(context.Factory.GetMemberInfo(c.Member).Name).Contains("Write", StringComparison.Ordinal));
        Assert.That(IrOpaqueCallSite.Effects(context.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(IrOpaqueCallSite.IsInductiveRootCall(context.Factory, call.Operation), Is.False);
        Assert.That(instructions.OfType<IrWriteInstruction>().Any(static w => w.Region == IrWriteRegion.Parameter), Is.True);
    }

    [TestCase("void Write(ref int x, in int y);", "sink.Write(ref value, in value)")]
    [TestCase("void Write(ref int x, ref int y);", "sink.Write(ref value, ref value)")]
    [TestCase("void Write(ref int x);", "sink.Write(ref a[0])")]
    [TestCase("ref int Write(ref int x);", "sink.Write(ref value)")]
    public async Task AnonymousInterfaceCallStillRejectsUnmodeledReferenceAliasing(string declaration, string call)
    {
        var (_, lowered) = await LowerAnonymousAsync($$"""
            public interface ISink { {{declaration}} }
            public delegate void Send(ref int value, int[] a);
            public static class C {
                public static Send Target(ISink sink) => (ref int value, int[] a) => {{call}};
            }
            """);

        Assert.That(lowered.IsExact, Is.False);
    }

    [Test]
    public async Task AnonymousReferenceReadHasNoParameterWrite()
    {
        var (_, lowered) = await LowerAnonymousAsync("""
            public struct Options<T> { public T Data; }
            public delegate bool Sample(ref Options<int> options);
            public static class C { public static Sample Target() => (ref Options<int> options) => true; }
            """);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(static b => b.Instructions).OfType<IrWriteInstruction>(), Is.Empty);
    }

    [Test]
    public async Task AnonymousReferenceReturnStillRequiresAStorageModel()
    {
        var (context, lowered) = await LowerAnonymousAsync("""
            public delegate ref int Alias(ref int p);
            public static class C { public static Alias Target() => (ref int p) => ref p; }
            """);

        Assert.That(context.HasScalarSignature, Is.False);
        Assert.That(lowered.IsExact, Is.False);
    }

    private static async Task<(TotalLoweringContext Context, FrontendProgramLoweringResult Lowered)> LowerEnumerableLambdaAsync(
        string lambda
    )
    {
        ArgumentNullException.ThrowIfNull(lambda);
        return await LowerAnonymousAsync(
            "public class C { public System.Func<byte, System.Collections.Generic.IEnumerable<byte>> Target() => " + lambda + "; }"
        );
    }

    private static async Task<(TotalLoweringContext Context, FrontendProgramLoweringResult Lowered)> LowerAnonymousAsync(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var (compilation, tree) = Compile(source);
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<AnonymousFunctionExpressionSyntax>()
            .Single();
        var owner = SourceBodyGraphs.BodySymbol(syntax, model, Token)!;
        var context = new TotalLoweringContext(new IrFactory(), owner) { Compilation = compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(syntax, owner, model, Token, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);
        var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, Token, opaqueCalls: true);
        return (context, lowered);
    }

    [TestCase("y => x + y", true)]
    [TestCase("y => y + n", false)]
    [TestCase("y => y + Field", false)]
    [TestCase("y => y + Read()", false)]
    public async Task OuterLambdaAdmitsOnlyItsOwnNestedCaptures(string inner, bool owned)
    {
        ArgumentNullException.ThrowIfNull(inner);

        var (compilation, tree) = Compile(
            "public class C { int Field; public System.Func<int, System.Func<int, int>> Target(int n) { "
                + "int Read() => n; return x => "
                + inner
                + "; } }"
        );
        var model = compilation.GetSemanticModel(tree);
        var outer = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<AnonymousFunctionExpressionSyntax>()
            .First();
        var owner = SourceBodyGraphs.BodySymbol(outer, model, Token)!;

        var graph = SourceBodyGraphs.CreateGraph(outer, owner, model, Token);
        Assert.That(graph != null, Is.EqualTo(owned));
        var creation = model.GetOperation(outer, Token)!.Descendants().OfType<IDelegateCreationOperation>().Single();
        Assert.That(AnonymousFunctionCreation.Captures(creation, compilation, Token), Is.EqualTo(owned ? true : (bool?)null));
        if (graph != null)
        {
            var context = new TotalLoweringContext(new IrFactory(), owner) { Compilation = compilation, AdmitsAnonymousFunction = true };
            var lowered = RoslynProgramLowering.LowerCandidate(graph, context);
            Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        }
    }

    [TestCase("public class C(int n) { public System.Func<int> F = () => n; }", null)]
    [TestCase("public class C(int n) { public System.Func<int> F { get; } = () => n; }", null)]
    [TestCase("public class C { public static System.Func<int> F = () => 1; }", false)]
    [TestCase("public class C { public static System.Func<int> F { get; } = () => 1; }", false)]
    [TestCase("public class C { public static event System.Action? E = delegate { }; }", false)]
    public async Task InitializerDelegateAdmissionRequiresNoCapturedStorage(string source, bool? expected)
    {
        ArgumentNullException.ThrowIfNull(source);
        var (compilation, tree) = Compile(source);
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var function = (await tree.GetRootAsync(Token)).DescendantNodes().OfType<AnonymousFunctionExpressionSyntax>().Single();
        var creation = (IDelegateCreationOperation)model.GetOperation(function, Token)!.Parent!;
        Assert.That(AnonymousFunctionCreation.Captures(creation, compilation, Token), Is.EqualTo(expected));
    }

    [Test]
    public async Task FieldInitializerHasNoMethodOwnerForNestedDelegateAdmission()
    {
        var (compilation, tree) = Compile("public static class C { public static System.Func<System.Func<int>> F = () => () => 1; }");
        var model = compilation.GetSemanticModel(tree);
        var outer = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<AnonymousFunctionExpressionSyntax>()
            .First();
        var owner = SourceBodyGraphs.BodySymbol(outer, model, Token)!;

        Assert.That(SourceBodyGraphs.CreateGraph(outer, owner, model, Token), Is.Null);

        var creation = model.GetOperation(outer, Token)!.Descendants().OfType<IDelegateCreationOperation>().Single();

        Assert.That(AnonymousFunctionCreation.Captures(creation, compilation, Token), Is.Null);
    }

    [TestCase("Target() => () => () => 1", false)]
    [TestCase("Target(int value) => () => () => value", null)]
    public async Task NestedExpressionTreesRequireAFrameOnlyForCaptures(string body, bool? expected)
    {
        var (compilation, tree) = Compile(
            "public static class C { public static System.Func<System.Linq.Expressions.Expression<System.Func<int>>> "
                + body + "; }"
        );
        var model = compilation.GetSemanticModel(tree);
        var inner = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<AnonymousFunctionExpressionSyntax>()
            .Last();
        var conversion = (IConversionOperation)model.GetOperation(inner, Token)!.Parent!;

        Assert.That(AnonymousFunctionCreation.Captures(conversion, compilation, Token), Is.EqualTo(expected));
    }

    [Test]
    public async Task ExpressionBodiedIndexerCapturesItsParameter()
    {
        var (compilation, tree) = Compile("public sealed class C { public int this[int i] => ((System.Func<int>)(() => i))(); }");
        var indexer = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<IndexerDeclarationSyntax>()
            .Single();
        var getter = ((IPropertySymbol)compilation.GetSemanticModel(tree).GetDeclaredSymbol(indexer)!).GetMethod!;
        var captured = AnonymousFunctionCreation.OwnerCapturedStorage(getter, compilation, static () => { }, Token);

        Assert.That(captured.Select(static symbol => symbol.Name).ToArray(), Is.EqualTo(IndexerCapture));
    }

    [Test]
    public async Task ExpressionBodiedPropertyWithoutCapturesHasEmptyStorage()
    {
        var (compilation, tree) = Compile("public sealed class C { public int P => ((System.Func<int>)(() => 1))(); }");
        var captured = AnonymousFunctionCreation.OwnerCapturedStorage(
            await GetterOfAsync(compilation, tree, "P"),
            compilation,
            static () => { },
            Token
        );

        Assert.That(captured.IsDefault, Is.False);
        Assert.That(captured, Is.Empty);
    }

    [Test]
    public async Task DestructorHasNoAnalyzableBodyAndReportsNoStorage()
    {
        var (compilation, tree) = Compile("public sealed class C { ~C() { System.Action a = () => { }; } }");
        var destructor = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<DestructorDeclarationSyntax>()
            .Single();
        var owner = (IMethodSymbol)compilation.GetSemanticModel(tree).GetDeclaredSymbol(destructor)!;
        var captured = AnonymousFunctionCreation.OwnerCapturedStorage(owner, compilation, static () => { }, Token);

        Assert.That(captured.IsDefault, Is.True);
    }

    [Test]
    public async Task DestructorSignatureRequiresCensusOptIn()
    {
        var (compilation, tree) = Compile("public sealed class C { ~C() { } }");
        var declaration = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<DestructorDeclarationSyntax>()
            .Single();
        var method = (IMethodSymbol)compilation.GetSemanticModel(tree).GetDeclaredSymbol(declaration)!;
        var context = new TotalLoweringContext(new IrFactory(), method);
        var censusContext = new TotalLoweringContext(new IrFactory(), method) { AdmitsDestructor = true };

        Assert.That(context.HasScalarSignature, Is.False);
        Assert.That(censusContext.HasScalarSignature, Is.True);
        Assert.That(SourceBodyGraphs.IsBodyDeclaration(declaration), Is.False);
    }

    [Test]
    public void ClassIsNotAProvenSafeDelegateConstruction()
    {
        var (compilation, _) = Compile("public sealed class C { }");
        var type = compilation.GetTypeByMetadataName("C")!;

        Assert.That(DelegateConstructionPolicy.HasSafeConstruction(type, Token), Is.False);
    }

    [Test]
    public void SourceDelegateIsAProvenSafeDelegateConstruction()
    {
        var (compilation, _) = Compile("public delegate void D(); public sealed class C { }");
        var type = compilation.GetTypeByMetadataName("D")!;

        Assert.That(DelegateConstructionPolicy.HasSafeConstruction(type, Token), Is.True);
    }

    [Test]
    public async Task MethodGroupReturnIsNotAnImmediateUnexposedReturn()
    {
        var (compilation, tree) = Compile(
            "public static class C { public static System.Func<int> Target() { return M; } private static int M() => 1; }"
        );
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static item => item.Identifier.ValueText == "Target");
        var creation = compilation
            .GetSemanticModel(tree)
            .GetOperation(method.Body!)!
            .DescendantsAndSelf()
            .OfType<IDelegateCreationOperation>()
            .Single();

        Assert.That(
            AnonymousFunctionCreation.IsUnexposedImmediateReturn(creation, await MethodOfAsync(compilation, tree, "Target"), null, Token),
            Is.False
        );
    }

    [Test]
    public async Task ReadonlyRefOwnerParameterStillAllowsAnImmediateReturn()
    {
        var (compilation, tree) = Compile(
            "public static class C { public static System.Func<int> Target(in int n) { var copy = n; return () => copy; } }"
        );
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static item => item.Identifier.ValueText == "Target");
        var creation = compilation
            .GetSemanticModel(tree)
            .GetOperation(method.Body!)!
            .DescendantsAndSelf()
            .OfType<IDelegateCreationOperation>()
            .Single();

        Assert.That(
            AnonymousFunctionCreation.IsUnexposedImmediateReturn(creation, await MethodOfAsync(compilation, tree, "Target"), null, Token),
            Is.True
        );
    }

    [Test]
    public async Task WritableRefOwnerParameterRejectsAnImmediateReturn()
    {
        var (compilation, tree) = Compile(
            "public static class C { public static System.Func<int> Target(ref int n) { var copy = n; return () => copy; } }"
        );
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static item => item.Identifier.ValueText == "Target");
        var creation = compilation
            .GetSemanticModel(tree)
            .GetOperation(method.Body!)!
            .DescendantsAndSelf()
            .OfType<IDelegateCreationOperation>()
            .Single();

        Assert.That(
            AnonymousFunctionCreation.IsUnexposedImmediateReturn(creation, await MethodOfAsync(compilation, tree, "Target"), null, Token),
            Is.False
        );
    }

    [Test]
    public async Task ReferenceStorageIsRejectedWithoutACompilation()
    {
        var (compilation, tree) = Compile("public static class C { public static void Target(string s) { System.GC.KeepAlive(s); } }");
        var owner = await MethodOfAsync(compilation, tree, "Target");

        Assert.That(
            AnonymousFunctionCreation.ReferenceStorageUnreadAfterExposure(
                owner,
                ImmutableArray.Create<ISymbol>(owner.Parameters[0]),
                null,
                static () => { },
                Token
            ),
            Is.False
        );
    }

    [Test]
    public async Task ScalarOnlyStorageNeedsNoExposureCheck()
    {
        var (compilation, tree) = Compile("public static class C { public static void Target(int n) { System.GC.KeepAlive(n); } }");
        var owner = await MethodOfAsync(compilation, tree, "Target");

        Assert.That(
            AnonymousFunctionCreation.ReferenceStorageUnreadAfterExposure(
                owner,
                ImmutableArray.Create<ISymbol>(owner.Parameters[0]),
                compilation,
                static () => { },
                Token
            ),
            Is.True
        );
    }

    [Test]
    public async Task UnsafeOwnerIsRejectedForReferenceStorage()
    {
        var (compilation, tree) = Compile(
            "public static class C { public static unsafe void Target(string s) { System.GC.KeepAlive(s); } }"
        );
        var owner = await MethodOfAsync(compilation, tree, "Target");

        Assert.That(
            AnonymousFunctionCreation.ReferenceStorageUnreadAfterExposure(
                owner,
                ImmutableArray.Create<ISymbol>(owner.Parameters[0]),
                compilation,
                static () => { },
                Token
            ),
            Is.False
        );
    }

    [Test]
    public async Task AccessorStorageWithoutAnExposedReadIsSafe()
    {
        var (compilation, tree) = Compile(
            "public sealed class C { public string this[string key] { get { System.Action a = () => { }; return key; } } }"
        );
        var indexer = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<IndexerDeclarationSyntax>()
            .Single();
        var getter = ((IPropertySymbol)compilation.GetSemanticModel(tree).GetDeclaredSymbol(indexer)!).GetMethod!;

        Assert.That(
            AnonymousFunctionCreation.ReferenceStorageUnreadAfterExposure(
                getter,
                ImmutableArray.Create<ISymbol>(getter.Parameters[0]),
                compilation,
                static () => { },
                Token
            ),
            Is.True
        );
    }

    [Test]
    public async Task ExpressionBodiedPropertyGetterWithoutExposureIsSafe()
    {
        var (compilation, tree) = Compile("public sealed class C { public string P => \"\"; public static void Target(string s) { } }");
        var getter = await GetterOfAsync(compilation, tree, "P");
        var parameter = (await MethodOfAsync(compilation, tree, "Target")).Parameters[0];

        Assert.That(
            AnonymousFunctionCreation.ReferenceStorageUnreadAfterExposure(
                getter,
                ImmutableArray.Create<ISymbol>(parameter),
                compilation,
                static () => { },
                Token
            ),
            Is.True
        );
    }

    [Test]
    public async Task AbstractMethodHasNoBodyToAnalyze()
    {
        var (compilation, tree) = Compile("public abstract class C { public abstract void Target(string s); }");
        var owner = await MethodOfAsync(compilation, tree, "Target");

        Assert.That(
            AnonymousFunctionCreation.ReferenceStorageUnreadAfterExposure(
                owner,
                ImmutableArray.Create<ISymbol>(owner.Parameters[0]),
                compilation,
                static () => { },
                Token
            ),
            Is.False
        );
    }

    [TestCase("Take(() => s = null, s);", true)]
    [TestCase("Take(() => s = null, s); System.GC.KeepAlive(s);", false)]
    [TestCase("System.GC.KeepAlive(s); Take(() => s = null, s);", false)]
    [TestCase("for (int i = 0; i < 2; i++) Take(() => s = null, s);", false)]
    [TestCase("Take(() => s = null, Read(s));", false)]
    [TestCase("Edit(() => s = null, ref s);", false)]
    [TestCase("Take(Wrap(() => s = null), s);", false)]
    public async Task ADirectDelegateArgumentIsNotExposedToItsByValueSibling(string body, bool safe)
    {
        var (compilation, tree) = Compile(
            "public static class C { static void Take(System.Action a, string b) { a(); } "
                + "static void Edit(System.Action a, ref string b) { a(); } "
                + "static string Read(string s) => s; static System.Action Wrap(System.Action a) { a(); return a; } "
                + "public static void Target(string s) { " + body + " } }"
        );
        var owner = await MethodOfAsync(compilation, tree, "Target");
        var storage = ImmutableArray.Create<ISymbol>(owner.Parameters[0]);

        Assert.That(AnonymousFunctionCreation.StorageUnreadAfterExposure(owner, storage, storage, compilation, null, Token), Is.EqualTo(safe));
    }

    [Test]
    public async Task ParenthesizedDelegateInitializerIsTrackedThroughItsLocal()
    {
        var (compilation, tree) = Compile(
            "public static class C { public static void Target(string s) { System.Action a = (() => System.GC.KeepAlive(s)); System.GC.KeepAlive(a); } }"
        );
        var owner = await MethodOfAsync(compilation, tree, "Target");

        Assert.That(
            AnonymousFunctionCreation.ReferenceStorageUnreadAfterExposure(
                owner,
                ImmutableArray.Create<ISymbol>(owner.Parameters[0]),
                compilation,
                static () => { },
                Token
            ),
            Is.True
        );
    }

    [Test]
    public async Task ParenthesizedDelegateConstructionIsTrackedThroughItsLocal()
    {
        var (compilation, tree) = Compile(
            "public static class C { public static void Target(string s) { System.Action a = (new System.Action(() => System.GC.KeepAlive(s))); System.GC.KeepAlive(a); } }"
        );
        var owner = await MethodOfAsync(compilation, tree, "Target");

        Assert.That(
            AnonymousFunctionCreation.ReferenceStorageUnreadAfterExposure(
                owner,
                ImmutableArray.Create<ISymbol>(owner.Parameters[0]),
                compilation,
                static () => { },
                Token
            ),
            Is.True
        );
    }

    [Test]
    public async Task LargeDelegateLocalSearchExhaustsItsWorkBudget()
    {
        var reads = string.Concat(Enumerable.Repeat("System.GC.KeepAlive(s); ", 1100));
        var (compilation, tree) = Compile(
            "public static class C { public static void Target(string s) { System.Action a = () => System.GC.KeepAlive(s); " + reads + "} }"
        );
        var owner = await MethodOfAsync(compilation, tree, "Target");

        Assert.That(
            AnonymousFunctionCreation.ReferenceStorageUnreadAfterExposure(
                owner,
                ImmutableArray.Create<ISymbol>(owner.Parameters[0]),
                compilation,
                static () => { },
                Token
            ),
            Is.False
        );
    }

    [TestCase("using var d = new System.IO.MemoryStream(); System.Action a = () => System.GC.KeepAlive(d);")]
    [TestCase("using (var d = new System.IO.MemoryStream()) { System.Action a = () => System.GC.KeepAlive(d); }")]
    public async Task CapturedUsingLocalIsRefusedAsUnreadStorage(string body)
    {
        var (compilation, tree) = Compile("public static class C { public static void Target() { " + body + " } }");
        var owner = await MethodOfAsync(compilation, tree, "Target");
        var captured = AnonymousFunctionCreation.OwnerCapturedStorage(owner, compilation, static () => { }, Token);

        Assert.That(
            AnonymousFunctionCreation.ReferenceStorageUnreadAfterExposure(owner, captured, compilation, static () => { }, Token),
            Is.False
        );
    }

    [Test]
    public async Task DefaultStorageIsRejectedByReferenceStorageCheck()
    {
        var (compilation, tree) = Compile("public static class C { public static void Target(string s) { System.GC.KeepAlive(s); } }");
        var owner = await MethodOfAsync(compilation, tree, "Target");

        Assert.That(
            AnonymousFunctionCreation.ReferenceStorageUnreadAfterExposure(owner, default, compilation, static () => { }, Token),
            Is.False
        );
    }

    [Test]
    public async Task LargeReferenceUseExhaustsItsWorkBudget()
    {
        var reads = string.Concat(Enumerable.Repeat("System.GC.KeepAlive(s); ", 330));
        var (compilation, tree) = Compile("public static class C { public static void Target(string s) { " + reads + "} }");
        var owner = await MethodOfAsync(compilation, tree, "Target");

        Assert.That(
            AnonymousFunctionCreation.ReferenceStorageUnreadAfterExposure(
                owner,
                ImmutableArray.Create<ISymbol>(owner.Parameters[0]),
                compilation,
                static () => { },
                Token
            ),
            Is.False
        );
    }

    [Test]
    public async Task ACapturingLocalFunctionBesideALambdaMayExposeTheFrame()
    {
        var (compilation, tree) = Compile(
            "public static class C { public static int Target(int n) { int One() => n; System.Func<int> f = () => 0; return One() + f(); } }"
        );
        var body = compilation.GetSemanticModel(tree).GetOperation(await MethodBodyAsync(tree, "Target"))!;

        Assert.That(
            AnonymousFunctionCreation.FrameCapture(
                body,
                await MethodOfAsync(compilation, tree, "Target"),
                null,
                Token,
                includeAnonymous: false
            ),
            Is.Not.Null
        );
    }

    [Test]
    public async Task LargeLocalFunctionExhaustsTheFrameCaptureBudget()
    {
        var declarations = string.Concat(Enumerable.Range(0, 1500).Select(static index => $"int x{index} = {index}; "));
        var (compilation, tree) = Compile(
            "public static class C { public static void Target(int n) { void Local() { " + declarations + "} Local(); } }"
        );
        var body = compilation.GetSemanticModel(tree).GetOperation(await MethodBodyAsync(tree, "Target"))!;

        Assert.That(
            AnonymousFunctionCreation.FrameCapture(body, await MethodOfAsync(compilation, tree, "Target"), null, Token),
            Is.Not.Null
        );
    }

    [Test]
    public async Task LocalFunctionCapturingAParameterExhaustsTheFrameCaptureWorkBudget()
    {
        var reads = string.Concat(Enumerable.Repeat("System.GC.KeepAlive(n); ", 250));
        var (compilation, tree) = Compile(
            "public static class C { public static void Target(int n) { void Local() { System.GC.KeepAlive(n); } " + reads + "} }"
        );
        var body = compilation.GetSemanticModel(tree).GetOperation(await MethodBodyAsync(tree, "Target"))!;

        Assert.That(
            AnonymousFunctionCreation.FrameCapture(body, await MethodOfAsync(compilation, tree, "Target"), null, Token),
            Is.Not.Null
        );
    }

    [Test]
    public async Task ConstructorLambdaThatUsesItsReceiverIsNotCaptured()
    {
        var (compilation, tree) = Compile(
            "public sealed class C { int f; public C() { System.Action a = () => System.GC.KeepAlive(f); } }"
        );
        var model = compilation.GetSemanticModel(tree);
        var constructor = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<ConstructorDeclarationSyntax>()
            .Single();
        var creation = model.GetOperation(constructor)!.Descendants().OfType<IDelegateCreationOperation>().Single();

        Assert.That(AnonymousFunctionCreation.Captures(creation, compilation, Token), Is.Null);
    }

    [Test]
    public async Task LargeOwnerBodyExhaustsTheCaptureWorkBudget()
    {
        var reads = string.Concat(Enumerable.Repeat("System.GC.KeepAlive(n); ", 1100));
        var (compilation, tree) = Compile(
            "public static class C { public static void Target(int n) { System.Action a = () => System.GC.KeepAlive(n); " + reads + "} }"
        );
        var model = compilation.GetSemanticModel(tree);
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static item => item.Identifier.ValueText == "Target");
        var creation = model.GetOperation(method)!.Descendants().OfType<IDelegateCreationOperation>().Single();

        Assert.That(AnonymousFunctionCreation.Captures(creation, compilation, Token), Is.Null);
    }

    [Test]
    public async Task LargeFunctionCountExhaustsTheFrameCaptureBudget()
    {
        var statements = string.Concat(Enumerable.Repeat("x = 0; ", 1000));
        var functions = string.Concat(Enumerable.Range(0, 100).Select(static index => $"System.Func<int> f{index} = () => 0; "));
        var (compilation, tree) = Compile(
            "public static class C { public static void Target(int n) { void Local() { int x; " + statements + "} " + functions + "} }"
        );
        var body = compilation.GetSemanticModel(tree).GetOperation(await MethodBodyAsync(tree, "Target"))!;

        Assert.That(
            AnonymousFunctionCreation.FrameCapture(body, await MethodOfAsync(compilation, tree, "Target"), null, Token),
            Is.SameAs(body)
        );
    }

    [Test]
    public async Task LocalFunctionFramePlacementWithALaterLambdaIsKept()
    {
        var (compilation, tree) = Compile(
            "public static class C { public static void Target(int n) { void Local() { System.GC.KeepAlive(n); } System.Action a = () => { }; Local(); } }"
        );
        var body = compilation.GetSemanticModel(tree).GetOperation(await MethodBodyAsync(tree, "Target"))!;

        Assert.That(
            AnonymousFunctionCreation.FrameCapture(body, await MethodOfAsync(compilation, tree, "Target"), null, Token),
            Is.Not.Null
        );
    }

    [Test]
    public async Task LargeAttributedOwnerReturningItsCapturingDelegateIsNotExact()
    {
        var values = string.Join(", ", Enumerable.Repeat("0", 2100));
        var (compilation, tree) = Compile(
            "[System.AttributeUsage(System.AttributeTargets.Method, AllowMultiple = true)] public sealed class ProbeAttribute : System.Attribute { public ProbeAttribute(int[] values) { } } "
                + "public static class C { [Probe(new int[] { "
                + values
                + " }), Probe(new int[] { "
                + values
                + " })] "
                + "public static System.Func<int> Target(int n) { return () => n; } }"
        );
        var model = compilation.GetSemanticModel(tree);
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static item => item.Identifier.ValueText == "Target");
        var context = new TotalLoweringContext(new IrFactory(), (IMethodSymbol)model.GetDeclaredSymbol(method)!)
        {
            Compilation = compilation,
        };
        var graph = ControlFlowGraph.Create(method, model)!;
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, Token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
    }

    [Test]
    public async Task ConstructorInitializerRegionIsAnalyzedWithItsBody()
    {
        var (compilation, tree) = Compile(
            "public sealed class C { public C() { } public C(int n) : this() { System.Action a = () => System.GC.KeepAlive(n); } }"
        );
        var constructor = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<ConstructorDeclarationSyntax>()
            .Single(static item => item.ParameterList.Parameters.Count == 1);
        var owner = (IMethodSymbol)compilation.GetSemanticModel(tree).GetDeclaredSymbol(constructor)!;
        var captured = AnonymousFunctionCreation.OwnerCapturedStorage(owner, compilation, static () => { }, Token);

        Assert.That(captured.Select(static symbol => symbol.Name).ToArray(), Is.EqualTo(ConstructorCapture));
    }

    [Test]
    public async Task LoweringContextWithoutACompilationRefusesTheStorageCheck()
    {
        var (compilation, tree) = Compile("public static class C { public static void Target(string s) { System.GC.KeepAlive(s); } }");
        var owner = await MethodOfAsync(compilation, tree, "Target");
        var context = new TotalLoweringContext(new IrFactory(), owner);

        Assert.That(context.ReferenceStorageUnreadAfterExposure(ImmutableArray.Create<ISymbol>(owner.Parameters[0]), null), Is.False);
    }

    [Test]
    public async Task LocalFunctionContainingALambdaThatCapturesAParameterIsExposed()
    {
        var (compilation, tree) = Compile(
            "public static class C { public static void Target(int n) { void Local() { System.Action b = () => System.GC.KeepAlive(n); } Local(); } }"
        );
        var body = compilation.GetSemanticModel(tree).GetOperation(await MethodBodyAsync(tree, "Target"))!;

        Assert.That(
            AnonymousFunctionCreation.FrameCapture(body, await MethodOfAsync(compilation, tree, "Target"), null, Token),
            Is.Not.Null
        );
    }

    [Test]
    public async Task LocalFunctionCapturingAnOwnerLocalKeepsItsFrame()
    {
        var (compilation, tree) = Compile(
            "public static class C { public static void Target(int n) { int x = n; void Local() { System.GC.KeepAlive(x); } System.Action a = () => { }; Local(); } }"
        );
        var body = compilation.GetSemanticModel(tree).GetOperation(await MethodBodyAsync(tree, "Target"))!;

        Assert.That(
            AnonymousFunctionCreation.FrameCapture(body, await MethodOfAsync(compilation, tree, "Target"), null, Token),
            Is.Not.Null
        );
    }

    [Test]
    public async Task PrimaryConstructorStorageHasNoBodyToAnalyze()
    {
        var (compilation, tree) = Compile("public sealed class C(string s) { public System.Func<string> F => () => s; }");
        var type = (INamedTypeSymbol)
            compilation
                .GetSemanticModel(tree)
                .GetDeclaredSymbol(
                    (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
                        .DescendantNodes()
                        .OfType<ClassDeclarationSyntax>()
                        .Single()
                )!;
        var owner = type.Constructors.Single();

        Assert.That(
            AnonymousFunctionCreation.ReferenceStorageUnreadAfterExposure(
                owner,
                ImmutableArray.Create<ISymbol>(owner.Parameters[0]),
                compilation,
                static () => { },
                Token
            ),
            Is.False
        );
    }

    [Test]
    public async Task NestedLambdaWithMultiLevelStableCapturesReplaysExactValue()
    {
        var (compilation, tree) = Compile(
            "public static class C { public static int Target(int a) { System.Func<int, System.Func<int, int>> f = x => y => a * 100 + x * 10 + y; return f(2)(3); } }"
        );
        var model = compilation.GetSemanticModel(tree);
        var inner = (await tree.GetRootAsync(Token)).DescendantNodes().OfType<AnonymousFunctionExpressionSyntax>().Last();
        var method = SourceBodyGraphs.BodySymbol(inner, model, Token)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, method) { Compilation = compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(inner, method, model, Token, standaloneContext: context);

        Assert.That(graph, Is.Not.Null);
        Assert.That(context.Inputs, Has.Length.EqualTo(3));
        Assert.That(context.EntryVariables.Distinct().Count(), Is.EqualTo(3));

        var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, Token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task LocalFunctionInsideALambdaCreatesItsOwnControlFlowGraph()
    {
        var (compilation, tree) = Compile(
            "public static class C { public static System.Func<int, int> Target() => x => { static int Double(int y) => y + y; return Double(x); }; }"
        );
        var model = compilation.GetSemanticModel(tree);
        var local = (await tree.GetRootAsync(Token)).DescendantNodes().OfType<LocalFunctionStatementSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(local, model, Token)!;
        var context = new TotalLoweringContext(new IrFactory(), method) { Compilation = compilation };
        var graph = SourceBodyGraphs.CreateGraph(local, method, model, Token, standaloneContext: context);

        Assert.That(graph, Is.Not.Null);
        Assert.That(RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, Token, opaqueCalls: true).IsExact, Is.True);
    }

    [Test]
    public async Task EventAccessorWithALambdaLowersExactly()
    {
        var (compilation, tree) = Compile(
            "public sealed class C { private System.Action _e; public event System.Action E { add { _e = () => System.GC.KeepAlive(value); } remove { } } }"
        );
        var model = compilation.GetSemanticModel(tree);
        var accessor = (await tree.GetRootAsync(Token)).DescendantNodes().OfType<AccessorDeclarationSyntax>().First();
        var method = SourceBodyGraphs.BodySymbol(accessor, model, Token)!;
        var context = new TotalLoweringContext(new IrFactory(), method) { Compilation = compilation, BindsEventAccessorContract = true };
        context.ModelReceiver();
        var graph = SourceBodyGraphs.CreateGraph(accessor, method, model, Token, standaloneContext: context);

        Assert.That(graph, Is.Not.Null);
        Assert.That(RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, Token, opaqueCalls: true).IsExact, Is.True);
    }

    [Test]
    public async Task LoweringContextRefusesStorageReadAfterItsDelegateIsExposed()
    {
        var (compilation, tree) = Compile(
            "public static class C { public static void Target(string s) { System.GC.KeepAlive((System.Action)(() => System.GC.KeepAlive(s))); System.GC.KeepAlive(s); } }"
        );
        var owner = await MethodOfAsync(compilation, tree, "Target");
        var context = new TotalLoweringContext(new IrFactory(), owner) { Compilation = compilation };

        Assert.That(context.ReferenceStorageUnreadAfterExposure(ImmutableArray.Create<ISymbol>(owner.Parameters[0]), null), Is.False);
    }

    [TestCase("public readonly struct Pair { public readonly int A; public Pair(int a) => A = a; } public sealed class C(Pair p) { public System.Func<Pair> Target() => () => p; }", true)]
    [TestCase("public readonly struct Pair { public readonly int A; public Pair(int a) => A = a; } public sealed class C(Pair p) { public System.Action Target() => () => System.GC.KeepAlive(p); }", true)]
    [TestCase("public readonly struct Pair { public readonly int A; public Pair(int a) => A = a; } public sealed class C(Pair? p) { public System.Func<bool> Target() => () => p.HasValue; }", true)]
    public async Task PrimaryConstructorReadOnlyStructInputBindsTheReceiver(string source, bool lowersExact)
    {
        var (compilation, tree) = Compile(source);
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(Token))
            .DescendantNodes()
            .OfType<AnonymousFunctionExpressionSyntax>()
            .Single();
        var owner = SourceBodyGraphs.BodySymbol(syntax, model, Token)!;
        var context = new TotalLoweringContext(new IrFactory(), owner) { Compilation = compilation, AdmitsAnonymousFunction = true };

        var graph = SourceBodyGraphs.CreateGraph(syntax, owner, model, Token, standaloneContext: context);

        Assert.That(graph, Is.Not.Null);
        Assert.That(context.Receiver, Is.Not.Null);
        var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, Token, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.EqualTo(lowersExact), lowered.Classification.Abstention.ToString());
        if (!lowersExact)
        {
            Assert.That(lowered.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedOperationKind));
        }
    }

    [TestCase("public struct Counter { public int Value; public void Bump() { Value++; } } public sealed class C(Counter p) { public System.Func<int> Target() => () => p.Value; }")]
    [TestCase("public struct Counter { public int Value; public void Bump() { Value++; } } public sealed class C(Counter? p) { public System.Func<bool> Target() => () => p.HasValue; }")]
    [TestCase("public readonly struct Pair { public readonly int A; public Pair(int a) => A = a; } public sealed class C(Pair p) { public System.Func<int> Target() => () => { p = default; return p.A; }; }")]
    public async Task PrimaryConstructorMutableOrWrittenStructInputRemainsUnbound(string source)
    {
        var (compilation, tree) = Compile(source);
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(Token))
            .DescendantNodes()
            .OfType<AnonymousFunctionExpressionSyntax>()
            .Single();
        var owner = SourceBodyGraphs.BodySymbol(syntax, model, Token)!;
        var context = new TotalLoweringContext(new IrFactory(), owner) { Compilation = compilation, AdmitsAnonymousFunction = true };

        Assert.That(SourceBodyGraphs.CreateGraph(syntax, owner, model, Token, standaloneContext: context), Is.Null);
        Assert.That(context.Receiver, Is.Null);
    }

    [TestCase("try { } catch (System.Exception e) { System.Func<string> f = () => e.Message; }", true)]
    [TestCase("try { } catch (System.Exception e) { e = null; System.Func<string> f = () => e.Message; }", false)]
    [TestCase("System.Action a = () => { }; int x = 1; while (x > 0) { if (x is int y) { System.Func<int> f = () => y; } }", true)]
    [TestCase("int x = 1; while (int.TryParse(\"1\", out var y)) { System.Func<int> f = () => y; }", false)]
    public async Task StableCaptureUsesUnifiedMutationAndReentryChecks(string body, bool expected)
    {
        var (compilation, tree) = Compile("public static class C { public static void Target() { " + body + " } }");
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var owner = await MethodOfAsync(compilation, tree, "Target");
        var variable = (await tree.GetRootAsync(Token))
            .DescendantNodes()
            .OfType<AnonymousFunctionExpressionSyntax>()
            .Last()
            .Body.DescendantNodesAndSelf()
            .OfType<IdentifierNameSyntax>()
            .Select(node => model.GetSymbolInfo(node, Token).Symbol)
            .First(symbol => symbol is ILocalSymbol);

        Assert.That(SourceBodyGraphs.StableCapture(variable!, owner, model, Token), Is.EqualTo(expected));
    }

    [TestCase("static Box Helper(int x) => new Box { Value = x };", true, true)]
    [TestCase("static bool Helper(string s) => s is { Length: > 0 };", true, true)]
    [TestCase("static System.Collections.Generic.List<int> Helper(int x) => new System.Collections.Generic.List<int> { x };", true, false)]
    [TestCase("int Helper(int x) { return new Box { Value = x + local }.Value; }", false, true)]
    public async Task LocalFunctionImplicitReceiverOrPatternInputIsNotTreatedAsFrameCapture(
        string localDecl, bool expectsGraphWithoutContext, bool lowersExact)
    {
        var (compilation, tree) = Compile(
            "public sealed class Box { public int Value; } " +
            "public sealed class C { public int Field; public void Target(int local) { " + localDecl + " } }"
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var local = (await tree.GetRootAsync(Token)).DescendantNodes().OfType<LocalFunctionStatementSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(local, model, Token)!;

        var withoutContext = SourceBodyGraphs.CreateGraph(local, method, model, Token);
        Assert.That(withoutContext != null, Is.EqualTo(expectsGraphWithoutContext));

        var context = new TotalLoweringContext(new IrFactory(), method) { Compilation = compilation };
        var graph = SourceBodyGraphs.CreateGraph(local, method, model, Token, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);
        if (lowersExact)
        {
            var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, Token, opaqueCalls: true);
            Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        }
    }

    [TestCase("int Helper(int x) { local++; return new Box { Value = x + local }.Value; }", false, false)]
    [TestCase("int Helper(int x) { local++; return new Box { Value = x + local }.Value; }", true, false)]
    [TestCase("int Helper(int x) { return new Box { Value = x + this.Field }.Value; }", false, false)]
    [TestCase("int Helper(int x) { return new Box { Value = x + this.Field }.Value; }", true, true)]
    [TestCase("System.Collections.Generic.IEnumerable<int> Helper() { yield return new Box { Value = local }.Value; }", true, false)]
    public async Task LocalFunctionWithImplicitReceiverStillRejectsInvalidCaptures(string localDecl, bool withContext, bool expectsGraph)
    {
        var (compilation, tree) = Compile(
            "public sealed class Box { public int Value; } " +
            "public sealed class C { public int Field; public void Target(int local) { " + localDecl + " } }"
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var local = (await tree.GetRootAsync(Token)).DescendantNodes().OfType<LocalFunctionStatementSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(local, model, Token)!;
        var context = withContext ? new TotalLoweringContext(new IrFactory(), method) { Compilation = compilation } : null;
        var graph = SourceBodyGraphs.CreateGraph(local, method, model, Token, standaloneContext: context);

        Assert.That(graph != null, Is.EqualTo(expectsGraph));
        if (expectsGraph)
        {
            Assert.That(context!.Receiver, Is.Not.Null);
        }
    }

    private static readonly string[] IndexerCapture = ["i"];

    private static readonly string[] ConstructorCapture = ["n"];

    private static CancellationToken Token => TestContext.CurrentContext.CancellationToken;

    private static (CSharpCompilation Compilation, SyntaxTree Tree) Compile(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12));
        var compilation = CSharpCompilation.Create(
            "CreationBranches",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
        return (compilation, tree);
    }

    private static async Task<IMethodSymbol> MethodOfAsync(CSharpCompilation compilation, SyntaxTree tree, string name)
    {
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(item => item.Identifier.ValueText == name);
        return (IMethodSymbol)compilation.GetSemanticModel(tree).GetDeclaredSymbol(method)!;
    }

    private static async Task<BlockSyntax> MethodBodyAsync(SyntaxTree tree, string name)
    {
        return (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(item => item.Identifier.ValueText == name)
            .Body!;
    }

    private static async Task<IMethodSymbol> GetterOfAsync(CSharpCompilation compilation, SyntaxTree tree, string name)
    {
        var property = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<PropertyDeclarationSyntax>()
            .Single(item => item.Identifier.ValueText == name);
        return ((IPropertySymbol)compilation.GetSemanticModel(tree).GetDeclaredSymbol(property)!).GetMethod!;
    }
}
