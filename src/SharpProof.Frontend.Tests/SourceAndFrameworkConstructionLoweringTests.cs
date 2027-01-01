using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class SourceAndFrameworkConstructionLoweringTests
{
    [TestCase("null", "\"default\"")]
    [TestCase("\"user\"", "\"default\"")]
    [TestCase("null", "(Enabled() && Available() ? \"backup\" : \"disabled\")")]
    [TestCase("\"user\"", "new[] { \"backup\" }[1]")]
    public void AConstructedFieldUsesItsSelectedValue(string primary, string fallback)
    {
        using var subject = TypedProgramSubject.Create(
            "string Target() => new Box().Name;",
            $$"""
            public sealed class Box
            {
                static string Primary() => {{primary}};
                static bool Enabled() => true;
                static bool Available() => false;
                public string Name = Primary() ?? {{fallback}};
                public Box() { }
            }
            """
        );
        var lowered = subject.LowerSourceCalls(arrayModels: true, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var replay = subject.Execute(lowered, []);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.String, Is.EqualTo(subject.Invoke([])));
    }

    [TestCase("33", false)]
    [TestCase("1 / Zero()", true)]
    public async Task DirectConstructorRunsMemberInitializersBeforeItsBody(string property, bool throws)
    {
        ArgumentNullException.ThrowIfNull(property);

        var source =
            "public sealed class C { int First = 11, Second = 22; public int Value { get; } = "
            + property
            + "; int Last = 44; static int Zero() => 0; public C() { try { Last = 55; } catch { Last = 66; } } }";
        var (context, lowered) = await LowerConstructorAsync(source, modelReceiver: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var factory = context.Factory;
        var entry = context.Receiver!.Entry;
        var receiver = factory.CreateReferenceValue(factory.GetVariableInfo(entry).Type, new object());
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, receiver);
        var writes = ImmutableArray.CreateBuilder<IrWriteInstruction>();
        var replay = new IrProgramInterpreter(factory).Execute(
            lowered.Program,
            inputs,
            1000,
            new IrProgramReplayOptions(static _ => null) { WriteObserver = writes.Add },
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(replay.Status, Is.EqualTo(throws ? IrProgramExecutionStatus.Exception : IrProgramExecutionStatus.Returned));
        Assert.That(replay.Exception?.Kind, Is.EqualTo(throws ? IrExceptionKind.DivideByZero : (IrExceptionKind?)null));
        Assert.That(writes, Has.Count.EqualTo(throws ? 2 : 5));
        Assert.That(writes.Select(write => factory.GetOperationInfo(write.Operation).SourceSpan!.Start), Is.Ordered);
        Assert.That(writes.All(write => write.IsFieldStore && !IrWriteSites.IsObservable(factory, write)), Is.True);
    }

    [Test]
    public async Task DynamicConstructionInAFieldInitializerStoresTheInnerMemberBeforeTheOuterField()
    {
        const string source = """
            public sealed class Box
            {
                public Box(object data) { }
                public int Value;
            }
            public sealed class C
            {
                public Box Item = new Box((dynamic)"a") { Value = 4 };
                public C() { }
            }
            """;
        var (context, lowered) = await LowerConstructorAsync(source, modelReceiver: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(context.Factory.GetString(context.Factory.GetMemberInfo(call.Member).Name), Is.EqualTo("opaque-call:dynamic-construction"));
        var writes = instructions.OfType<IrWriteInstruction>().ToArray();
        Assert.That(writes, Has.Length.EqualTo(2));
        Assert.That(writes[0].Id.Value, Is.GreaterThan(call.Id.Value));
        Assert.That(writes[1].Id.Value, Is.GreaterThan(writes[0].Id.Value));
    }

    [TestCase("System.TimeSpan Interval { get; } = System.TimeSpan.FromSeconds(30);")]
    [TestCase("System.DateTimeOffset expiry = System.DateTimeOffset.MinValue;")]
    [TestCase("Cell<int> cell = new Cell<int>(2);")]
    [TestCase("Cell<string> cell = new Cell<string>(\"a\");")]
    [TestCase("System.Threading.CancellationToken token = default;")]
    [TestCase("(string Name, int Count) pair = (\"a\", 1);")]
    [TestCase("System.Collections.Generic.KeyValuePair<string, int> entry = default;")]
    [TestCase("float rate = 1.5f;")]
    [TestCase("double Ratio { get; } = 0.5;")]
    [TestCase("decimal total = 2m;")]
    public async Task UnmodeledValueInitializersRecordOnlyTheReceiverWrite(string initializer)
    {
        ArgumentNullException.ThrowIfNull(initializer);
        var (context, lowered) = await LowerConstructorAsync(
            "public readonly record struct Cell<T>(T Value); public class C { " + initializer + " public C() { } }",
            modelReceiver: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var writes = lowered.Program.Blocks.SelectMany(block => block.Instructions)
            .OfType<IrWriteInstruction>().Where(write => write.Region == IrWriteRegion.Field).ToArray();
        Assert.That(writes, Has.Length.EqualTo(1));
        Assert.That(writes[0].IsFieldStore, Is.False);
        Assert.That(writes[0].Target, Is.Not.Null);
        Assert.That(IrWriteSites.IsObservable(context.Factory, writes[0]), Is.False);
    }

    [TestCase("public class C { public volatile float rate = 1.5f; public C() { } }")]
    [TestCase("using System.Runtime.InteropServices; [StructLayout(LayoutKind.Explicit)] public class C { [FieldOffset(0)] float rate = 1.5f; [FieldOffset(0)] int bits; public C() { } }")]
    public async Task EffectOnlyInitializerRequiresAnIndependentField(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var (_, lowered) = await LowerConstructorAsync(source, modelReceiver: true);
        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase("public class C<T> { private T _value = default!; public C() { } }")]
    [TestCase("public class C<T> where T : class { private T? _value = null; public C() { } }")]
    [TestCase("public class C<T> { public T Value { get; set; } = default!; public C() { } }")]
    [TestCase("public class C { private dynamic _value = \"hello\"; private dynamic _empty = null; public C() { } }")]
    [TestCase("public class C { private readonly System.Collections.Generic.List<int> _items = []; public C() { } }")]
    [TestCase("public class C { private readonly System.Collections.Generic.HashSet<int> _items = []; public C() { } }")]
    [TestCase("public class C { private readonly System.Collections.Generic.List<int> _items = new() { 1, 2, 3 }; public C() { } }")]
    [TestCase("public class C { private readonly System.Collections.Generic.Dictionary<string, int> _map = new() { [\"a\"] = 1 }; public C() { } }")]
    [TestCase("public class Opts { public int Timeout { get; set; } } public class C { private readonly Opts _opts = new Opts { Timeout = 5 }; public C() { } }")]
    [TestCase("public class C { private readonly string[] _names = [\"a\", \"b\"]; public C() { } }")]
    [TestCase("public class C { private static string? Fallback() => null; private readonly string _s = Fallback() ?? \"default\"; public C() { } }")]
    [TestCase("public class C { int first = 1; public event System.Action Changed = () => { }; public C() { } }")]
    [TestCase("public partial class C { int first = 1; } public partial class C { int Second { get; } = 2; public C() { } }")]
    [TestCase("public class Parent { } public partial class C : Parent { int first = 1; } public partial class C { private readonly System.Collections.Generic.List<int> _items = new(); public C() { } }")]
    public async Task DirectConstructorLowersExpandedInitializersAndInventory(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var (_, lowered) = await LowerConstructorAsync(source, modelReceiver: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task FaultInOpaqueInitializerPrecedesTheReceiverWrite()
    {
        var (context, lowered) = await LowerConstructorAsync(
            "public readonly record struct Cell<T>(T Value); public class C { Cell<int> cell = new Cell<int>(1 / Zero()); static int Zero() => 0; public C() { } }",
            modelReceiver: true
        );
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var factory = context.Factory;
        var receiver = context.Receiver!.Entry;
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
            receiver,
            factory.CreateReferenceValue(factory.GetVariableInfo(receiver).Type, new object())
        );
        var writes = new List<IrWriteInstruction>();
        var replay = new IrProgramInterpreter(factory).Execute(
            lowered.Program,
            inputs,
            1000,
            new IrProgramReplayOptions(static _ => null) { WriteObserver = writes.Add },
            TestContext.CurrentContext.CancellationToken
        );
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(replay.Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));
        Assert.That(writes, Is.Empty);
    }

    [TestCase("public System.Func<int, int> Fn = x => x + 1;")]
    [TestCase("public System.Func<int> Fn { get; } = () => ++Count;")]
    [TestCase("public System.Func<string> Fn = static () => throw new System.Exception();")]
    [TestCase("public System.Action Fn { get; } = delegate { ++Count; };")]
    public async Task NonCapturingMemberInitializerCreatesTheDelegateWithoutRunningItsBody(string initializer)
    {
        ArgumentNullException.ThrowIfNull(initializer);
        var (context, lowered) = await LowerConstructorAsync(
            "public class C { public static int Count; " + initializer + " public C() { } }",
            modelReceiver: true
        );
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        var writes = instructions.OfType<IrWriteInstruction>().ToArray();
        Assert.That(writes, Has.Length.EqualTo(1));
        Assert.That(writes[0].IsFieldStore, Is.True);
        Assert.That(IrWriteSites.IsObservable(context.Factory, writes[0]), Is.False);
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(context.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.Allocates));
    }

    [TestCase("Value = input ?? throw new System.ArgumentNullException(nameof(input));")]
    [TestCase("this.Value = input ?? fallback;")]
    public async Task ConstructorStoresToTheGetOnlyPropertyAcrossAFlowCapture(string assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        var (context, lowered) = await LowerConstructorAsync(
            "public interface IValue { } public class C { public IValue Value { get; } public C(IValue input, IValue fallback) { " + assignment + " } }",
            modelReceiver: true
        );
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var write = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>().Single();
        Assert.That(write.IsFieldStore, Is.True);
        Assert.That(IrWriteSites.IsObservable(context.Factory, write), Is.False);
    }

    [TestCase("Read")]
    [TestCase("new System.Func<int>(this.Read)")]
    public async Task ConstructorMethodGroupsRetainTheActualReceiverAndAllowEscape(string group)
    {
        ArgumentNullException.ThrowIfNull(group);
        var (context, lowered) = await LowerConstructorAsync(
            "public class C { public System.Func<int> Callback { get; } public int Value; " +
            "int Read() => Value; public C() { Callback = " + group + "; Value = 7; } }",
            modelReceiver: true
        );
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var factory = context.Factory;
        var receiver = context.Receiver!.Entry;
        var instance = new object();
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
            receiver,
            factory.CreateReferenceValue(factory.GetVariableInfo(receiver).Type, instance)
        );
        var writes = new List<IrWriteInstruction>();
        var replay = new IrProgramInterpreter(factory).Execute(
            lowered.Program,
            inputs,
            1000,
            new IrProgramReplayOptions(static _ => null) { WriteObserver = writes.Add },
            TestContext.CurrentContext.CancellationToken
        );
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        Assert.That(writes, Has.Count.EqualTo(3));
        var fields = replay.Heap!.Fields;
        var callback = fields[(instance, writes[1].Field!.Value)].Reference;
        Assert.That(fields[(callback, writes[0].Field!.Value)].Reference, Is.SameAs(instance));
        Assert.That(fields[(instance, writes[2].Field!.Value)].Integer, Is.EqualTo(7));
        Assert.That(IrWriteSites.IsObservable(factory, writes[0]), Is.False);
        Assert.That(IrWriteSites.IsObservable(factory, writes[2]), Is.True);
    }

    [Test]
    public async Task ImplicitStructChainZeroesFieldsBeforeItsSingleInitializerAndBody()
    {
        var (context, lowered) = await LowerConstructorAsync(
            """
            public readonly struct C
            {
                private readonly int zero;
                private readonly int value = 11;
                public C(int n) : this() { value = value + zero + n; }
            }
            """,
            modelReceiver: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var factory = context.Factory;
        var receiver = context.Receiver!.Entry;
        var argument = context.Parameters.Single().Entry;
        var instance = new object();
        var inputs = ImmutableDictionary<IrVarId, IrValue>
            .Empty.Add(receiver, factory.CreateReferenceValue(factory.GetVariableInfo(receiver).Type, instance))
            .Add(argument, factory.CreateIntegerValue(factory.GetVariableInfo(argument).Type, 2));
        var writes = ImmutableArray.CreateBuilder<IrWriteInstruction>();
        var replay = new IrProgramInterpreter(factory).Execute(
            lowered.Program,
            inputs,
            1000,
            new IrProgramReplayOptions(static _ => null) { WriteObserver = writes.Add },
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        Assert.That(writes, Has.Count.EqualTo(4));
        Assert.That(writes.All(write => write.IsFieldStore && !IrWriteSites.IsObservable(factory, write)), Is.True);
        Assert.That(replay.Heap!.Fields[(instance, writes[^1].Field!.Value)].Integer, Is.EqualTo(13));
    }

    [TestCase("11", "44", false, 5)]
    [TestCase("11", "44", true, 6)]
    [TestCase("1 / Zero()", "44", false, 0)]
    [TestCase("11", "1 / Zero()", false, 2)]
    [TestCase("11", "1 / Zero()", true, 2)]
    public async Task DerivedConstructorRunsInitializersOnceBeforeBaseArguments(
        string initial,
        string argument,
        bool delegateFirst,
        int count
    )
    {
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentNullException.ThrowIfNull(argument);

        var chain = delegateFirst ? "public C() : this(7) { last = 66; } private C(int n)" : "public C()";
        var source =
            "public class Parent { int parent = 22; public Parent(int v) { parent = v; } } "
            + "public sealed class C : Parent { int first = "
            + initial
            + "; int last = 33; static int Zero() => 0; "
            + chain
            + " : base("
            + argument
            + ") { last = 55; } }";
        var (context, lowered) = await LowerConstructorAsync(source, modelReceiver: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var factory = context.Factory;
        var entry = context.Receiver!.Entry;
        var receiver = factory.CreateReferenceValue(factory.GetVariableInfo(entry).Type, new object());
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, receiver);
        var writes = ImmutableArray.CreateBuilder<IrWriteInstruction>();
        var replay = new IrProgramInterpreter(factory).Execute(
            lowered.Program,
            inputs,
            1000,
            new IrProgramReplayOptions(static _ => null) { WriteObserver = writes.Add },
            TestContext.CurrentContext.CancellationToken
        );
        var fault = count < 5;

        Assert.That(replay.Status, Is.EqualTo(fault ? IrProgramExecutionStatus.Exception : IrProgramExecutionStatus.Returned));
        Assert.That(replay.Exception?.Kind, Is.EqualTo(fault ? IrExceptionKind.DivideByZero : (IrExceptionKind?)null));

        var stores = writes.Where(write => write.IsFieldStore).ToArray();

        Assert.That(stores, Has.Length.EqualTo(count));

        var order = new[] { initial, "33", "22", "parent = v", "last = 55", "last = 66" };

        Assert.That(
            stores.Select(write => factory.GetOperationInfo(write.Operation).SourceSpan!.Start),
            Is.EqualTo(order.Take(count).Select(text => source.IndexOf(text, StringComparison.Ordinal)))
        );
    }

    [TestCase("public class C<T> { int a = 1; int B { get; } = 2; public C() { a = 3; } }")]
    [TestCase("public class C { int a = 1; public event System.Action Changed; int B { get; } = 2; public C() { a = 3; } }")]
    [TestCase("public class C { int a = 1; public static event System.Action Changed = () => { }; int B { get; } = 2; public C() { a = 3; } }")]
    [TestCase("public partial class C { int a = 1; int B { get; } = 2; } public partial class C { public C() { a = 3; } }")]
    [TestCase("public class Root { } public partial class C : Root { public C() { a = 3; } } public partial class C { int a = 1; int B { get; } = 2; }")]
    [TestCase("public partial class C<T> { public C() { a = 3; } }", "public partial class C<T> { int a = 1; int B { get; } = 2; }")]
    public async Task DirectConstructorUsesTheOnlyPartWithInstanceInitializers(string source, string? otherPart = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var (context, lowered) = await LowerConstructorAsync(source, modelReceiver: true, otherPart);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var factory = context.Factory;
        var receiver = context.Receiver!.Entry;
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
            receiver,
            factory.CreateReferenceValue(factory.GetVariableInfo(receiver).Type, new object())
        );
        var writes = new List<IrWriteInstruction>();
        var replay = new IrProgramInterpreter(factory).Execute(
            lowered.Program,
            inputs,
            1000,
            new IrProgramReplayOptions(static _ => null) { WriteObserver = writes.Add },
            TestContext.CurrentContext.CancellationToken
        );
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        var initializerSource = otherPart ?? source;
        Assert.That(
            writes.Select(write => factory.GetOperationInfo(write.Operation).SourceSpan!.Start),
            Is.EqualTo(new[]
            {
                initializerSource.IndexOf("1;", StringComparison.Ordinal),
                initializerSource.IndexOf("2;", StringComparison.Ordinal),
                source.IndexOf("a = 3", StringComparison.Ordinal)
            })
        );
    }

    [TestCase("public class Parent { } public class C : Parent { int first = 1; public C() { } }", false)]
    [TestCase("public class Parent { } public partial class C : Parent { static int Seed() => 1; int first = Seed(); } public partial class C { int second = Seed(); public C() { } }", true)]
    [TestCase("public class C { int first = 1; public C() { } }", false)]
    [TestCase("public readonly struct C { private readonly int first = 1; public C(int n) : this() { } }", false)]
    [TestCase("public partial class C { static int Seed() => 1; int first = Seed(); } public partial class C { int Second { get; } = Seed(); public C() { } }", true)]
    public async Task DirectConstructorRequiresItsReceiverAndCompleteMemberInventory(string source, bool modelReceiver)
    {
        ArgumentNullException.ThrowIfNull(source);

        Assert.That((await LowerConstructorAsync(source, modelReceiver)).Lowered.IsExact, Is.False);
    }

    [TestCase("public Box() { }")]
    [TestCase("public Box() : this(0) { } private Box(int n) { }")]
    public void ExpandedConstructorRunsItsMemberInitializerOnlyOnce(string constructors)
    {
        ArgumentNullException.ThrowIfNull(constructors);

        using var subject = TypedProgramSubject.Create(
            "int Target() => new Box().Value;",
            "public sealed class Box { public int Value = 43; " + constructors + " }"
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var initializer = subject.Source.IndexOf("43", StringComparison.Ordinal);
        var stores = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrWriteInstruction>()
            .Where(write => subject.Factory.GetOperationInfo(write.Operation).SourceSpan?.Start == initializer);

        Assert.That(stores, Has.Exactly(1).Items);
        Assert.That(subject.Execute(lowered, []).ReturnValue!.Integer, Is.EqualTo(43));
    }

    [Test]
    public async Task EscapingReceiverPreventsAnExactFreshConstructor()
    {
        var (context, lowered) = await LowerConstructorAsync(
            "public sealed class C { int value = 1; public C() { Keep(this); value = 2; } static void Keep(C c) { } }",
            modelReceiver: true
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var syntax = await context.Target.DeclaringSyntaxReferences.Single().GetSyntaxAsync(token);
        var body = context.Compilation!.GetSemanticModel(syntax.SyntaxTree).GetOperation(syntax, token)!;

        Assert.That(RoslynTotalProgramLowerer.KeepsConstructedReceiver(body, context.Compilation, 0, token), Is.False);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var writes = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrWriteInstruction>()
            .Where(static write => write.IsFieldStore)
            .ToArray();
        Assert.That(writes, Has.Length.EqualTo(2));
        Assert.That(writes.All(write => IrWriteSites.IsObservable(context.Factory, write)), Is.True);
        Assert.That(writes.All(write => IrWriteSites.IsMayBeFresh(context.Factory, write)), Is.True);
    }

    private static async Task<(TotalLoweringContext Context, FrontendProgramLoweringResult Lowered)> LowerConstructorAsync(
        string source,
        bool modelReceiver,
        string? otherPart = null
    )
    {
        ArgumentNullException.ThrowIfNull(source);
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), "C.cs");
        var compilation = CSharpCompilation.Create(
            "Constructor",
            otherPart == null ? [tree] : [tree, CSharpSyntaxTree.ParseText(otherPart, (CSharpParseOptions)tree.Options, "Fields.cs")],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<ConstructorDeclarationSyntax>()
            .Single(constructor => constructor.Identifier.ValueText == "C" && constructor.Modifiers.Any(SyntaxKind.PublicKeyword));
        var target = model.GetDeclaredSymbol(syntax)!;
        var token = TestContext.CurrentContext.CancellationToken;
        var graph = SourceBodyGraphs.CreateGraph(syntax, target, model, token);
        Assert.That(graph, Is.Not.Null);
        var context = new TotalLoweringContext(new IrFactory(), target);
        if (modelReceiver)
        {
            context.ModelReceiver();
        }
        var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        return (context, lowered);
    }

    private const string SourceStructs = """
        public struct MutableDouble { public double Total; public int Count; }
        public struct MutableGeneric<T> { public T Value; public double Scale; }
        public readonly record struct TypePair(System.Type Source, System.Type Destination);
        public record struct MutableRecord(int Id, double Weight);
        public struct PrimaryStruct(int x, double y) { public int X => x; public double Y => y; }
        public readonly struct ReadonlyPrimaryModeled(int x) { public int X => x; }
        public struct ModeledFallback { public int Value; public ModeledFallback(int x) { Value = (int)System.Math.Sin(x); } }
        public struct ModeledFallbackWithIn { public int Value; public ModeledFallbackWithIn(in int x) { int[][]? a = null; Value = a == null ? x : 0; } }
        public readonly struct GenericDeclared<T> { public T Item { get; } public GenericDeclared(T item) { Item = item; } }
        public readonly struct StructWithParams { public double V { get; } public StructWithParams(double v, params string[] tags) { V = v; } }
        public readonly struct StructWithIn { public double V { get; } public StructWithIn(in double v) { V = v; } }
        public readonly struct StructWithRef { public double V { get; } public StructWithRef(ref double v) { V = v; } }
        public readonly struct StructWithJagged { public double V { get; } public StructWithJagged(int[][] data) { V = data.Length; } }
        public ref struct SafeRefStruct { private int _n; public SafeRefStruct(int[] items, int start) { _n = items.Length - start; } }
        public ref struct RefStructWithIn { public RefStructWithIn(in int x) { } }
        public ref struct RefStructWithRef { public RefStructWithRef(ref int x) { } }
        public ref struct RefStructWithParams { public RefStructWithParams(params string[] items) { } }
        public readonly struct Point
        {
            public readonly uint Value;
            public Point(uint value) { Value = value; }
            public static implicit operator Point(uint value) => new Point(value);
        }
        public struct PointSequence
        {
            private static readonly char[] Separators = new[] { ',', ' ' };
            private readonly Point[] values;
            public PointSequence(params Point[] points) { values = points; }
        }
        """;

    [TestCase("TypePair Target(System.Type a, System.Type b) => new TypePair(a, b);", 2)]
    [TestCase("TypePair Target(System.Type a, System.Type b) => new(a, b);", 2)]
    [TestCase("TypePair Target() => new TypePair();", 0)]
    public void PositionalStructConstructionStoresTheArgumentsWithoutAnOpaqueCall(string member, int initializedFields)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, SourceStructs, languageVersion: LanguageVersion.CSharp13);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: false);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        var stores = instructions.OfType<IrWriteInstruction>().Where(static write => write.IsFieldStore).ToArray();
        Assert.That(stores.Select(static store => store.Field).Distinct().Count(), Is.EqualTo(initializedFields));
        Assert.That(stores.Count(static store => store.Value is not IrNullTerm), Is.EqualTo(initializedFields));
    }

    [TestCase("MutableDouble Target() => new MutableDouble();", true)]
    [TestCase("MutableDouble Target() => new();", true)]
    [TestCase("MutableGeneric<string> Target() => new MutableGeneric<string>();", true)]
    [TestCase("MutableGeneric<string> Target() => new();", true)]
    [TestCase("System.Span<int> Target() => new System.Span<int>();", true)]
    [TestCase("System.ReadOnlySpan<byte> Target() => new();", true)]
    public void ImplicitParameterlessStructCreationsEmitOnlyApproximationHavoc(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, SourceStructs, languageVersion: LanguageVersion.CSharp13);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);

        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();
            Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
            Assert.That(instructions.OfType<IrAllocationInstruction>(), Is.Empty);
        }
    }

    [TestCase("string Target(char[] chars) => new string(chars);", true)]
    [TestCase("string Target(char[] chars, int start, int len) => new string(chars, start, len);", true)]
    [TestCase("string Target(char c, int count) => new string(c, count);", true)]
    [TestCase("string Target(int count) => new string('\\uD800', count);", true)]
    [TestCase("string Target(System.ReadOnlySpan<char> chars) => new string(chars);", true)]
    [TestCase("string Target(char[] chars) => new(chars);", true)]
    public void OpaqueStringConstructionsLowerWithoutDefiniteAllocation(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, languageVersion: LanguageVersion.CSharp13);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();
        var call = instructions.OfType<IrCallInstruction>().Single();

        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(instructions.OfType<IrAllocationInstruction>(), Is.Empty);
    }

    [TestCase("unsafe string Target(char* p) => new string(p);")]
    [TestCase("unsafe System.Span<byte> Target(byte* p, int n) => new System.Span<byte>(p, n);")]
    [TestCase("unsafe System.ReadOnlySpan<byte> Target(byte* p, int n) => new System.ReadOnlySpan<byte>(p, n);")]
    public async Task UnsafePointerConstructorsStayRefused(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var source = "public static class Subject { public static " + member + " }";
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), "unsafe.cs");
        var compilation = CSharpCompilation.Create(
            "UnsafeSubject",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );

        CompilationAssert.NoErrors(compilation);

        var lowered = await LowerMethodAsync(compilation, tree, "Target");

        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase("MutableRecord Target(int id, double w) => new MutableRecord(id, w);", true)]
    [TestCase("PrimaryStruct Target(int x, double y) => new PrimaryStruct(x, y);", true)]
    [TestCase("PrimaryStruct Target(int x, double y) => new(x, y);", true)]
    [TestCase("ReadonlyPrimaryModeled Target(int x) => new ReadonlyPrimaryModeled(x);", true)]
    [TestCase("ReadonlyPrimaryModeled Target(int x) => new(x);", true)]
    [TestCase("ModeledFallbackWithIn Target(int x) => new ModeledFallbackWithIn(in x);", true)]
    [TestCase("ModeledFallback Target(int x) => new ModeledFallback(x);", true)]
    [TestCase("GenericDeclared<int> Target(int x) => new GenericDeclared<int>(x);", true)]
    [TestCase("GenericDeclared<T> Target<T>(T x) => new(x);", true)]
    [TestCase("StructWithParams Target(double v) => new StructWithParams(v);", true)]
    [TestCase("StructWithParams Target(double v, string a, string b) => new StructWithParams(v, a, b);", true)]
    [TestCase("StructWithIn Target(in double v) => new StructWithIn(in v);", true)]
    [TestCase("StructWithIn Target(double v) => new StructWithIn(v + 1.0);", true)]
    [TestCase("SafeRefStruct Target(int[] items) => new SafeRefStruct(items, 0);", true)]
    [TestCase("SafeRefStruct Target(int[] items) => new(items, 0);", true)]
    [TestCase("RefStructWithParams Target(string a, string b) => new RefStructWithParams(a, b);", true)]
    [TestCase("StructWithRef Target(double v) => new StructWithRef(ref v);", false)]
    [TestCase("StructWithJagged Target(int[][] d) => new StructWithJagged(d);", true)]
    [TestCase("int Target(int x) { var r = new RefStructWithIn(in x); return x; }", false)]
    [TestCase("int Target(int x) { var r = new RefStructWithRef(ref x); return x; }", false)]
    [TestCase("ModeledFallbackWithIn Target(int x) { try { return new ModeledFallbackWithIn(in x); } catch { return default; } }", false)]
    [TestCase("ModeledFallbackWithIn Target(int[] a) => new ModeledFallbackWithIn(in a[0]);", true)]
    public void DeclaredSourceStructConstructorsLowerSoundly(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, SourceStructs, languageVersion: LanguageVersion.CSharp13);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();
            var call = instructions.OfType<IrCallInstruction>().Single();
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        }
    }

    [TestCase("PointSequence Target(Point value) => new PointSequence(value);", 1)]
    [TestCase("PointSequence Target() => new PointSequence(0x1F600);", 1)]
    [TestCase("PointSequence Target() => new PointSequence(0x1F600, 0x1F601);", 2)]
    [TestCase("PointSequence Target(uint value) => new PointSequence(value);", 1)]
    [TestCase("PointSequence Target(Point[] values) => new PointSequence(values);", 0)]
    public void StructConstructorWithPointArguments(string member, int elementCount)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, SourceStructs, languageVersion: LanguageVersion.CSharp13);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>()
            .Any(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.False);
        var stores = instructions.OfType<IrWriteInstruction>().Where(static write => write.IsElementStore)
            .OrderBy(static write => write.Id.Value).ToArray();
        Assert.That(stores, Has.Length.EqualTo(elementCount));
        Assert.That(stores.All(write => !IrWriteSites.IsObservable(subject.Factory, write)), Is.True);
        Assert.That(stores.Select(static write => write.Index).OfType<IrIntegerTerm>().Select(static index => index.Value),
            Is.EqualTo(Enumerable.Range(0, elementCount)));
    }

    [Test]
    public void SourceStructWithEmptyParamsUsesArrayModelWhenProvided()
    {
        using var subject = TypedProgramSubject.Create(
            "StructWithParams Target(double v) => new StructWithParams(v);",
            SourceStructs,
            languageVersion: LanguageVersion.CSharp13
        );
        var withModel = subject.LowerSourceCalls(arrayModels: true, opaqueCalls: true);

        Assert.That(withModel.IsExact, Is.True, withModel.Classification.Abstention.ToString());
        Assert.That(withModel.Program.Blocks.SelectMany(static b => b.Instructions).OfType<IrAllocationInstruction>(), Is.Empty);

        var withoutModel = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(withoutModel.IsExact, Is.True, withoutModel.Classification.Abstention.ToString());
        Assert.That(withoutModel.Program.Blocks.SelectMany(static b => b.Instructions).OfType<IrAllocationInstruction>(), Is.Empty);
    }

    [Test]
    public void SourceConstructorFallbackRefusesWhenCalleeHasPreconditions()
    {
        using var subject = TypedProgramSubject.Create(
            "GenericDeclared<int> Target(int x) => new GenericDeclared<int>(x);",
            SourceStructs,
            languageVersion: LanguageVersion.CSharp13
        );
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            static _ => false,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase("new System.AggregateException(\"outer\", a, b)", true)]
    [TestCase("new System.AggregateException(\"outer\", a)", true)]
    [TestCase("new System.AggregateException(innerExceptions: [a, b], message: \"outer\")", true)]
    public void FrameworkParamsConstructorsLowerWithArgumentOrdering(string expression, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(expression);

        using var subject = TypedProgramSubject.Create(
            $"object Target(System.Exception a, System.Exception b) => {expression};",
            languageVersion: LanguageVersion.CSharp13
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [TestCase("object Target(in MetaTarget t) => new MetaOrder(\"id\", in t, true);", true, 1)]
    [TestCase("object Target(MetaTarget t) => new MetaOrder(\"id\", t, true);", true, 1)]
    [TestCase("object Target() => new MetaOrder(\"id\", new MetaTarget(1), false);", true, 1)]
    [TestCase("object Target(in MetaTarget t) => new MetaRefReadOnlyOrder(in t);", true, 1)]
    [TestCase("object Target(MetaTarget t) => new MetaRefReadOnlyOrder(in t);", true, 1)]
    [TestCase("MetaInStruct Target(in int x) => new MetaInStruct(in x);", true, 0)]
    [TestCase("object Target(string a, string b) => new MetaParams(\"head\", a, b);", true, 2)]
    [TestCase("object Target() => new MetaParams(\"head\");", true, 1)]
    [TestCase("object Target(string a) => new MetaParams(items: new[] { a }, head: \"h\");", true, 2)]
    [TestCase("object Target() => new MetaParamsNamed(second: \"s\", first: \"f\");", true, 1)]
    [TestCase("MetaParamsStruct Target() => new MetaParamsStruct(\"head\");", true, 0)]
    [TestCase("MetaParamsStruct Target(string a, string b) => new MetaParamsStruct(\"head\", a, b);", true, 1)]
    [TestCase("MetaSuppressor Target() => new MetaSuppressor();", true, 0)]
    [TestCase("MetaSuppressor Target(System.ReadOnlySpan<byte> s) => new MetaSuppressor(s);", true, 0)]
    [TestCase("object Target(MetaTarget t) { try { return new MetaOrder(\"id\", in t, true); } catch { return null!; } }", true, 1)]
    [TestCase("object Target(MetaTarget[] arr) => new MetaOrder(\"id\", in arr[0], true);", true, 1)]
    [TestCase("object Target(int x) => new MetaRefOrder(ref x);", false, 0)]
    [TestCase("object Target(int x, int[][] bad) => new MetaInBadParam(in x, bad);", false, 0)]
    [TestCase("int Target(int x) { var r = new MetaRefStructWithIn(in x); return x; }", false, 0)]
    [TestCase("object Target(int a, int b) => new MetaParamsCollection(a, b);", true, 2)]
    public async Task ReferencedMetadataConstructorsHandleInRefReadOnlyParamsAndRefStructs(
        string member,
        bool admitted,
        int expectedAllocations
    )
    {
        ArgumentNullException.ThrowIfNull(member);

        const string externalSource = """
            public readonly struct MetaTarget { public readonly int Code; public MetaTarget(int code) { Code = code; } }
            public sealed class MetaOrder { public MetaOrder(string id, in MetaTarget target, bool queued) { } }
            public sealed class MetaRefReadOnlyOrder { public MetaRefReadOnlyOrder(ref readonly MetaTarget target) { } }
            public sealed class MetaRefOrder { public MetaRefOrder(ref int x) { x = 1; } }
            public sealed class MetaInBadParam { public MetaInBadParam(in int x, int[][] bad) { } }
            public readonly struct MetaInStruct { public MetaInStruct(in int x) { } }
            public sealed class MetaParams { public MetaParams(string head, params string[] items) { } }
            public sealed class MetaParamsNamed { public MetaParamsNamed(string first, string second, params string[] items) { } }
            public readonly struct MetaParamsStruct { public MetaParamsStruct(string head, params string[] items) { } }
            public sealed class MetaParamsCollection { public MetaParamsCollection(params System.Collections.Generic.IEnumerable<int> items) { } }
            public ref struct MetaSuppressor { public MetaSuppressor() { } public MetaSuppressor(System.ReadOnlySpan<byte> data) { } }
            public ref struct MetaRefStructWithIn { public MetaRefStructWithIn(in int x) { } }
            """;
        var externalRef = EmitReference("MetaCtorLib", externalSource);
        var source = "public static class Subject { public static " + member + " }";
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), "consumer.cs");
        var compilation = CSharpCompilation.Create(
            "MetaConsumer",
            [tree],
            TestMetadataReferences.Platform.Add(externalRef),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        CompilationAssert.NoErrors(compilation);

        var lowered = await LowerMethodAsync(compilation, tree, "Target");

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();
            Assert.That(instructions.OfType<IrAllocationInstruction>().Count(), Is.EqualTo(expectedAllocations));
            Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.GreaterThanOrEqualTo(1));
        }
    }

    [Test]
    public async Task MetadataConstructorWithExplicitPreconditionRecordsAndChecksIt()
    {
        const string externalSource = """
            public sealed class MetaGuarded
            {
                public MetaGuarded(int x) { }
            }
            """;
        var externalRef = EmitReference("MetaGuardedLib", externalSource);
        const string source = "public static class Subject { public static object Target(int x) => new MetaGuarded(x); }";
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), "guarded.cs");
        var compilation = CSharpCompilation.Create(
            "MetaGuardedConsumer",
            [tree],
            TestMetadataReferences.Platform.Add(externalRef),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static m => m.Identifier.ValueText == "Target");
        var model = compilation.GetSemanticModel(tree);
        var context = new TotalLoweringContext(new IrFactory(), (IMethodSymbol)model.GetDeclaredSymbol(syntax)!)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        var graph = ControlFlowGraph.Create(syntax, model)!;
        var lowered = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static frame => frame.HasScalarSignature,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true,
            prepareMetadataCallee: frame =>
            {
                frame.SourceCallPreconditions =
                [
                    new TotalSourcePrecondition(
                        frame.Factory.Boolean(true),
                        frame.Factory.Boolean(true),
                        frame.Factory.CreateOperation("clause", new IrSourceSpan("meta.cs", 1, 1, 1, 2))
                    ),
                ];
                return true;
            }
        );

        Assert.That(lowered.IsExact, Is.True);
        Assert.That(lowered.CallPreconditions, Is.Not.Empty);
    }

    [TestCase("Outer", "CreateInner", true)]
    [TestCase("Outer", "CreateDerivedInner", true)]
    [TestCase("Outer", "CreateNestedStruct", true)]
    [TestCase("SiblingA", "CreateSiblingB", true)]
    [TestCase("Outer", "CreateInnerWithOwnStatic", true)]
    [TestCase("Outer", "CreateInnerWithOwnFieldInit", true)]
    [TestCase("Outer", "CreateDerivedFromLoudBase", false)]
    [TestCase("GenericOuter", "CreateOtherInstantiation", false)]
    [TestCase("ExternalCaller", "CallUncheckedBeforeFieldInitGetter", false)]
    public async Task NestedTypesWithinCallerEnclosingTypeRespectTypeInitializationBoundaries(
        string typeName,
        string methodName,
        bool admitted
    )
    {
        ArgumentNullException.ThrowIfNull(typeName);
        ArgumentNullException.ThrowIfNull(methodName);

        const string source = """
            public class LoudBase
            {
                public static readonly System.DateTime Stamp = System.DateTime.Now;
                public LoudBase() { }
            }
            public class Outer
            {
                public static readonly System.DateTime Started = System.DateTime.Now;
                public sealed record Inner(int Value);
                public sealed class DerivedInner : Outer { public DerivedInner(int x) { } }
                public readonly record struct NestedState(int Value);
                public sealed class InnerWithOwnStatic
                {
                    static InnerWithOwnStatic() { System.Console.WriteLine(); }
                    public InnerWithOwnStatic(int x) { }
                }
                public sealed class InnerWithOwnFieldInit
                {
                    public static readonly System.DateTime Own = System.DateTime.Now;
                    public InnerWithOwnFieldInit(int x) { }
                }
                public sealed class DerivedFromLoudBase : LoudBase
                {
                    public DerivedFromLoudBase(int x) { }
                }
                public object CreateInner(int x) => new Inner(x);
                public object CreateDerivedInner(int x) => new DerivedInner(x);
                public NestedState CreateNestedStruct(int x) => new NestedState(x);
                public object CreateInnerWithOwnStatic(int x) => new InnerWithOwnStatic(x);
                public object CreateInnerWithOwnFieldInit(int x) => new InnerWithOwnFieldInit(x);
                public object CreateDerivedFromLoudBase(int x) => new DerivedFromLoudBase(x);
                public object UncheckedProp => new Inner(1);
            }
            public sealed class SiblingHost
            {
                public static readonly System.DateTime Stamp = System.DateTime.Now;
                public sealed class SiblingB(int x) { public int X => x; }
                public sealed class SiblingA
                {
                    public object CreateSiblingB(int x) => new SiblingB(x);
                }
            }
            public sealed class GenericOuter<T>
            {
                public static readonly System.DateTime Stamp = System.DateTime.Now;
                public sealed class Inner(int x) { public int X => x; }
                public object CreateOtherInstantiation(int x) => new GenericOuter<string>.Inner(x);
            }
            public static class ExternalCaller
            {
                public static object CallUncheckedBeforeFieldInitGetter(Outer o) => o.UncheckedProp;
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), "nested.cs");
        var compilation = CSharpCompilation.Create(
            "NestedSubject",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        CompilationAssert.NoErrors(compilation);

        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m =>
                m.Identifier.ValueText == methodName
                && m.Ancestors().OfType<TypeDeclarationSyntax>().First().Identifier.ValueText == typeName
            );
        var model = compilation.GetSemanticModel(tree);
        var context = new TotalLoweringContext(new IrFactory(), (IMethodSymbol)model.GetDeclaredSymbol(syntax)!)
        {
            AdmitsUnknownInitializerCalls = true,
        };
        var graph = ControlFlowGraph.Create(syntax, model)!;
        var lowered = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static frame => frame.HasScalarSignature,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (methodName is "CreateInnerWithOwnStatic" or "CreateInnerWithOwnFieldInit")
        {
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
            Assert.That(lowered.HasUncheckedStaticInitializer, Is.EqualTo(methodName == "CreateInnerWithOwnFieldInit"));
            var withoutUnknownInit = RoslynProgramLowering.LowerCandidate(
                graph,
                new TotalLoweringContext(new IrFactory(), (IMethodSymbol)model.GetDeclaredSymbol(syntax)!),
                static frame => frame.HasScalarSignature,
                null,
                TestContext.CurrentContext.CancellationToken,
                opaqueCalls: true
            );
            Assert.That(withoutUnknownInit.IsExact, Is.False);
        }
    }

    [Test]
    public async Task UnmodeledStructFieldReadAbstainsWhenReceiverDoesNotLower()
    {
        var metadata = EmitReference(
            "ExternalUnmodeledReceiver",
            """
            public struct UnmodeledBox
            {
                public int Value;
                public object? Payload;
                public UnmodeledBox(ref int value)
                {
                    Value = value;
                    Payload = null;
                }
            }
            """
        );
        var tree = CSharpSyntaxTree.ParseText(
            """
            public static class Caller
            {
                public static int Read(int flag) => new UnmodeledBox(ref flag).Value;
            }
            """,
            new CSharpParseOptions(LanguageVersion.CSharp13),
            "Caller.cs"
        );
        var compilation = CSharpCompilation.Create(
            "CallerAssembly",
            [tree],
            [.. TestMetadataReferences.Platform, metadata],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var lowered = await LowerMethodAsync(compilation, tree, "Read");

        Assert.That(lowered.IsExact, Is.False);
    }

    private static PortableExecutableReference EmitReference(string assemblyName, string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), assemblyName + ".cs");
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        CompilationAssert.EmitSucceeded(emitted);
        return MetadataReference.CreateFromImage(image.ToArray());
    }

    private static async Task<FrontendProgramLoweringResult> LowerMethodAsync(
        CSharpCompilation compilation,
        SyntaxTree tree,
        string methodName
    )
    {
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == methodName);
        var model = compilation.GetSemanticModel(tree);
        var context = new TotalLoweringContext(new IrFactory(), (IMethodSymbol)model.GetDeclaredSymbol(syntax)!)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        var graph = ControlFlowGraph.Create(syntax, model)!;
        return RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static frame => frame.HasScalarSignature,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
    }

    private static FrontendProgramLoweringResult LowerClaim(TypedProgramSubject subject)
    {
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        return RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static frame => frame.HasScalarSignature,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
    }
}
