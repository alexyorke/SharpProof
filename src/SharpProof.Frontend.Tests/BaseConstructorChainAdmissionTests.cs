using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class BaseConstructorChainAdmissionTests
{
    private const string Source = """
        public class Root { public Root() { } }
        public class Derived : Root { public Derived() { } }
        public class OwnInitializer : Root { public int Value = 1; public OwnInitializer() { } }
        public class Delegating : Root { public Delegating() : this(1) { } public Delegating(int x) { } }
        public class Mid : Root { public Mid(int x) : base() { } }
        public class Leaf : Mid { public Leaf() : base(1) { } }
        public class OverException : System.Exception { }
        public class Below : OverException { }
        public class Finalizer { ~Finalizer() { } }
        public class AfterFinalizer : Finalizer { }
        public class UnderFinalizer : Finalizer { public UnderFinalizer() { } }
        public class UnderMetadata : System.EventArgs { public UnderMetadata() { } }
        public class WithOwnFinalizer : Root { ~WithOwnFinalizer() { } }
        public record class Rec { }
        public record class RecLeaf : Rec { }
        public record class OrdinaryRecord { public OrdinaryRecord(int value) { Value = value; } public int Value { get; } }
        public sealed record SealedRecord { public SealedRecord(int value) : base() { _ = value; } }
        public record class CopyRecord { protected CopyRecord(CopyRecord other) { } }
        public record class ChainedRecord { public ChainedRecord(int value) : this() { } public ChainedRecord() { } }
        public record class PositionalRecord(int Value) { public PositionalRecord() : this(1) { } }
        public record class DerivedRecord : Rec { public DerivedRecord(int value) { } }
        public record class FinalizingRecord { public FinalizingRecord(int value) { } ~FinalizingRecord() { } }
        public record class InitializedRecord { public InitializedRecord(int value) { } public int Value { get; } = 1; }
        public class Primary(int x) { public int X => x; }
        public class OnPrimary : Primary { public OnPrimary() : base(1) { } }
        public class Optional { public Optional() { } public Optional(int x = 0) { } }
        public class OnOptional : Optional { }
        public class Hidden { private Hidden() { } public Hidden(int x) { } public class Nested : Hidden { } }
        public class Twice { public Twice() { } }
        public class OnTwice : Twice { }
        public struct Value { }
        public class D1 { public D1() { _ = Size; } public virtual int Size => 1; }
        public class D2 { public D2() { _ = base.ToString(); } }
        public class D3 { public D3() { System.Func<string> f = ToString; } }
        public class D4 { public virtual event System.Action V; public D4() { V += null; } }
        public class D5 : D1 { public D5() { _ = base.Size; } }
        public class D6 { public D6() : this(1) { } public D6(int x) { M(); } public virtual void M() { } }
        public class D7 { public D7() : this(1) { } public D7(int x) { N(); } public void N() { } }
        public class D8 { public D8() { _ = this.Size; } public int Size => 1; }
        """;

    [TestCase("Leaf", true)]
    [TestCase("Mid", true)]
    [TestCase("Root", true)]
    [TestCase("Below", false)]
    [TestCase("AfterFinalizer", false)]
    [TestCase("WithOwnFinalizer", false)]
    [TestCase("RecLeaf", true)]
    [TestCase("OnPrimary", false)]
    public void BaseChainsMustBeSourceClasses(string name, bool expected)
    {
        var type = Type(name);

        Assert.That(CSharpOperationSemantics.HasSourceBaseChain(type, TestContext.CurrentContext.CancellationToken), Is.EqualTo(expected));
    }

    [Test]
    public void OnlyCallersThatRunInitializersAdmitBaseChains()
    {
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        var leaf = Type("Leaf").InstanceConstructors.Single();

        Assert.That(CSharpOperationSemantics.IsDirectObjectConstructor(leaf, true, cancellationToken), Is.True);
        Assert.That(CSharpOperationSemantics.IsDirectObjectConstructor(leaf, false, cancellationToken), Is.False);
        Assert.That(CSharpOperationSemantics.IsPlainConstructor(leaf, cancellationToken), Is.False);
        Assert.That(
            CSharpOperationSemantics.IsDirectObjectConstructor(Type("Below").InstanceConstructors.Single(), true, cancellationToken),
            Is.False
        );
        Assert.That(
            CSharpOperationSemantics.IsDirectObjectConstructor(Type("OnPrimary").InstanceConstructors.Single(), true, cancellationToken),
            Is.False
        );
    }

    [TestCase("Root", true, "")]
    [TestCase("OnTwice", true, "Twice")]
    [TestCase("Mid", true, "Root")]
    [TestCase("Leaf", false, "")]
    [TestCase("OnOptional", false, "")]
    [TestCase("Nested", false, "")]
    [TestCase("Below", false, "")]
    [TestCase("Value", false, "")]
    public void ImplicitBaseCallsBindOneParameterlessConstructor(string name, bool expected, string target)
    {
        ArgumentNullException.ThrowIfNull(target);

        var admitted = CSharpOperationSemantics.TryImplicitBaseConstructor(
            Type(name),
            TestContext.CurrentContext.CancellationToken,
            out var constructor
        );

        Assert.That(admitted, Is.EqualTo(expected));
        if (admitted)
        {
            Assert.That(constructor?.ContainingType.Name ?? "", Is.EqualTo(target));
        }
    }

    [TestCase("OrdinaryRecord", true, true)]
    [TestCase("SealedRecord", true, true)]
    [TestCase("CopyRecord", true, true)]
    [TestCase("ChainedRecord", false, true)]
    [TestCase("DerivedRecord", false, true)]
    [TestCase("FinalizingRecord", false, false)]
    [TestCase("InitializedRecord", false, true)]
    public void RecordConstructorsRequireTheAppropriateInitializerSupport(string name, bool plain, bool direct)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var constructor = Type(name)
            .InstanceConstructors.Single(static candidate => !candidate.IsImplicitlyDeclared && candidate.Parameters.Length == 1);

        Assert.That(CSharpOperationSemantics.IsPlainConstructor(constructor, token), Is.EqualTo(plain));
        Assert.That(CSharpOperationSemantics.IsDirectObjectConstructor(constructor, true, token), Is.EqualTo(direct));
    }

    [Test]
    public void PositionalRecordsNeedTheInitializerPathAndSynthesizedCopiesRemainOutsideIt()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        foreach (var constructor in Type("PositionalRecord").InstanceConstructors)
        {
            Assert.That(CSharpOperationSemantics.IsPlainConstructor(constructor, token), Is.False);
            Assert.That(CSharpOperationSemantics.IsDirectObjectConstructor(constructor, true, token), Is.EqualTo(!constructor.IsImplicitlyDeclared));
        }
    }

    [TestCase("Derived", true)]
    [TestCase("Leaf", true)]
    [TestCase("OwnInitializer", true)]
    [TestCase("Delegating", true)]
    [TestCase("UnderFinalizer", false)]
    [TestCase("OnPrimary", false)]
    public async Task DirectGraphsRetainTheSourceConstructorCall(string name, bool expected)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var constructor = Type(name).InstanceConstructors.Single(static method => method.Parameters.IsEmpty);
        var syntax = await constructor.DeclaringSyntaxReferences.Single().GetSyntaxAsync(token);
        var graph = SourceBodyGraphs.CreateGraph(syntax, constructor, Compilation.GetSemanticModel(syntax.SyntaxTree), token);

        Assert.That(graph != null, Is.EqualTo(expected));
        if (graph != null)
        {
            var call = graph
                .Blocks.SelectMany(static block => block.Operations)
                .SelectMany(static operation => operation.DescendantsAndSelf())
                .OfType<IInvocationOperation>()
                .Single();
            Assert.That(CSharpOperationSemantics.IsChainedConstructorCall(call, constructor), Is.True);
        }
    }

    [TestCase("System.EventArgs", "", 0)]
    [TestCase("System.Collections.Generic.List<int>", ": base(3)", 1)]
    [TestCase("System.Exception", ": base(\"message\")", 1)]
    public void MetadataBasesKeepAnEffectfulCallBetweenInitializersAndBody(string baseType, string initializer, int argumentCount)
    {
        ArgumentNullException.ThrowIfNull(baseType);
        ArgumentNullException.ThrowIfNull(initializer);
        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            $"public sealed class C : {baseType} {{ int value = 1; public C() {initializer} {{ value = 2; }} }}"
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var constructor = subject.Compilation.GetTypeByMetadataName("C")!.InstanceConstructors.Single();
        var syntax = constructor.DeclaringSyntaxReferences.Single().GetSyntax(token);
        var graph = SourceBodyGraphs.CreateGraph(syntax, constructor, subject.Compilation.GetSemanticModel(syntax.SyntaxTree), token);
        Assert.That(graph, Is.Not.Null);

        var context = new TotalLoweringContext(subject.Factory, constructor) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(call.Arguments, Has.Length.EqualTo(argumentCount));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        var writes = instructions.OfType<IrWriteInstruction>().Where(static write => write.IsFieldStore).ToArray();
        Assert.That(writes, Has.Length.EqualTo(2));
        Assert.That(IrWriteSites.IsObservable(subject.Factory, writes[1]), Is.True);

        var receiver = context.Receiver!.Entry;
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
            receiver,
            subject.Factory.CreateReferenceValue(subject.Factory.GetVariableInfo(receiver).Type, new object())
        );
        foreach (var throws in new[] { false, true })
        {
            var executed = new List<IrInstruction>();
            var options = new IrProgramReplayOptions(_ => subject.Factory.CreateBooleanValue(throws))
            {
                CompletedInstructionObserver = (instruction, _, _) =>
                {
                    if (instruction is IrCallInstruction or IrWriteInstruction)
                    { executed.Add(instruction); }
                }
            };
            var result = new IrProgramInterpreter(subject.Factory).Execute(lowered.Program, inputs, 1000, options, token);
            Assert.That(result.Status, Is.EqualTo(throws ? IrProgramExecutionStatus.Exception : IrProgramExecutionStatus.Returned));
            Assert.That(executed, Is.EqualTo(throws
                ? new IrInstruction[] { writes[0], call }
                : new IrInstruction[] { writes[0], call, writes[1] }));
        }

        var strict = new TotalLoweringContext(new IrFactory(), constructor);
        strict.ModelReceiver();
        Assert.That(RoslynProgramLowering.LowerCandidate(graph!, strict, static _ => true, null, token, opaqueCalls: false).IsExact, Is.False);
    }

    [TestCase("public Item() { value = 2; }", 0, 2)]
    [TestCase("public Item() : base(3) { value = 2; }", 1, 2)]
    [TestCase("public Item(Item other) : base(other) { value = 2; }", 1, 1)]
    public void RecordConstructorsKeepTheExternalBaseCallAndOnlyTheirOwnWrites(string declaration, int arguments, int stores)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        var token = TestContext.CurrentContext.CancellationToken;
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        var library = CSharpCompilation.Create(
            "External",
            [CSharpSyntaxTree.ParseText("public abstract record Model { protected Model() { } protected Model(int n) { } }")],
            TestMetadataReferences.Platform, options
        );
        using var image = new MemoryStream();
        CompilationAssert.EmitSucceeded(library.Emit(image, cancellationToken: token));
        var tree = CSharpSyntaxTree.ParseText($"public sealed record Item : Model {{ int value = 1; {declaration} }}");
        var compilation = CSharpCompilation.Create(
            "Client", [tree], TestMetadataReferences.Platform.Append(MetadataReference.CreateFromImage(image.ToArray())), options
        );
        CompilationAssert.NoErrors(compilation);
        var constructor = compilation.GetTypeByMetadataName("Item")!.InstanceConstructors.Single(
            static candidate => !candidate.IsImplicitlyDeclared);
        var syntax = constructor.DeclaringSyntaxReferences.Single().GetSyntax(token);
        var graph = SourceBodyGraphs.CreateGraph(syntax, constructor, compilation.GetSemanticModel(tree), token);
        Assert.That(graph, Is.Not.Null);
        Assert.That(CSharpOperationSemantics.HasSourceBaseChain(constructor.ContainingType, token), Is.False);
        Assert.That(CSharpOperationSemantics.IsDirectObjectConstructor(constructor, true, token), Is.False);

        var context = new TotalLoweringContext(new IrFactory(), constructor) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(call.Arguments, Has.Length.EqualTo(arguments));
        Assert.That(IrOpaqueCallSite.Effects(context.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        var writes = instructions.OfType<IrWriteInstruction>().Where(static write => write.IsFieldStore).ToArray();
        Assert.That(writes, Has.Length.EqualTo(stores));
        Assert.That(Array.IndexOf(instructions, call), Is.LessThan(Array.IndexOf(instructions, writes[^1])));
        if (stores == 2)
        {
            Assert.That(Array.IndexOf(instructions, writes[0]), Is.LessThan(Array.IndexOf(instructions, call)));
        }

        var strict = new TotalLoweringContext(new IrFactory(), constructor);
        strict.ModelReceiver();
        Assert.That(RoslynProgramLowering.LowerCandidate(graph!, strict, static _ => true, null, token, opaqueCalls: false).IsExact, Is.False);
    }

    [TestCase("D1", true)]
    [TestCase("D2", false)]
    [TestCase("D3", true)]
    [TestCase("D4", true)]
    [TestCase("D5", false)]
    [TestCase("D6", true)]
    [TestCase("D7", false)]
    [TestCase("D8", false)]
    public void VirtualMembersOfThisAreDispatches(string name, bool expected)
    {
        var constructor = Type(name).InstanceConstructors.First(static candidate => candidate.Parameters.IsEmpty);

        Assert.That(
            CSharpOperationSemantics.ConstructorDispatchesOnThis(constructor, Compilation, TestContext.CurrentContext.CancellationToken),
            Is.EqualTo(expected)
        );
    }

    [Test]
    public void DispatchIsAssumedWithoutTheDeclaringCompilation()
    {
        var cancellationToken = TestContext.CurrentContext.CancellationToken;

        Assert.That(
            CSharpOperationSemantics.ConstructorDispatchesOnThis(Type("D7").InstanceConstructors[0], null, cancellationToken),
            Is.True
        );
        Assert.That(
            CSharpOperationSemantics.ConstructorDispatchesOnThis(Type("OnTwice").InstanceConstructors.Single(), null, cancellationToken),
            Is.False
        );
    }

    [Test]
    public void BaseConstructorCallsNameTheDirectSourceBase()
    {
        var root = Type("Root").InstanceConstructors.Single();

        Assert.That(CSharpOperationSemantics.IsSourceBaseConstructorCall(root, Type("Mid")), Is.True);
        Assert.That(CSharpOperationSemantics.IsSourceBaseConstructorCall(root, Type("Leaf")), Is.False);
        Assert.That(CSharpOperationSemantics.IsSourceBaseConstructorCall(root, Type("Root")), Is.False);
        Assert.That(CSharpOperationSemantics.IsSourceBaseConstructorCall(root, null), Is.False);

        var exception = Type("Below").BaseType!.BaseType!.InstanceConstructors.First(static candidate => candidate.Parameters.IsEmpty);

        Assert.That(CSharpOperationSemantics.IsSourceBaseConstructorCall(exception, Type("OverException")), Is.False);
    }

    [TestCase("", true)]
    [TestCase("static Split() { System.Console.WriteLine(1); }", false)]
    public void PartialDerivedConstructionKeepsItsOpaqueCallBoundary(string typeInitializer, bool hasOpaqueCall)
    {
        ArgumentNullException.ThrowIfNull(typeInitializer);

        using var subject = TypedProgramSubject.Create(
            "object Target() => new Split();",
            "public class Root { } public partial class Split : Root { public Split() { } "
                + typeInitializer
                + " } "
                + "public partial class Split { private readonly int value = 3; }"
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.EqualTo(hasOpaqueCall));
        if (hasOpaqueCall)
        {
            Assert.That(
                lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(),
                Has.Exactly(1).Items
            );
        }
    }

    [TestCase("public class Middle<T> : Root { } public class Leaf : Middle<int> { }")]
    [TestCase("public class Leaf : Root { }")]
    public void RejectedImplicitBaseChainCanUseAnOpaqueConstruction(string chain)
    {
        ArgumentNullException.ThrowIfNull(chain);

        using var subject = TypedProgramSubject.Create(
            "object Target() => new Leaf();",
            "public class Root { static Root() { System.Console.WriteLine(1); } public Root() { } } " + chain
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True);

        var effects = lowering
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrCallInstruction>()
            .Select(call => IrOpaqueCallSite.Effects(subject.Context.Factory, call.Operation));

        Assert.That(effects, Is.EquivalentTo(new[] { IrOpaqueCallEffects.All, IrOpaqueCallEffects.Writes }));
    }

    [TestCase("class")]
    [TestCase("record")]
    public async Task DelegatingRootEvaluatesArgumentsThenInitializersThenBodiesOnOneReceiver(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);

        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            $$"""
            public sealed {{kind}} C {
                private int seed = 1;
                private int inner, middle, outer;
                public C() : this(System.Console.Read()) { outer = middle + 1; }
                private C(int value) : this(value, 2) { middle = inner + 1; }
                private C(int value, int increment) { inner = seed + value + increment; }
            }
            """
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var type = subject.Compilation.GetTypeByMetadataName("C")!;
        var constructor = type.InstanceConstructors.Single(static member => member.Parameters.IsEmpty);
        var syntax = await constructor.DeclaringSyntaxReferences.Single().GetSyntaxAsync(token);
        var model = subject.Compilation.GetSemanticModel(syntax.SyntaxTree);
        var graph = SourceBodyGraphs.CreateGraph(syntax, constructor, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, constructor) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var factory = subject.Factory;
        var receiver = context.Receiver!.Entry;
        var instance = new object();
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
            receiver,
            factory.CreateReferenceValue(factory.GetVariableInfo(receiver).Type, instance)
        );
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();

        Assert.That(factory.GetString(factory.GetMemberInfo(call.Member).Name), Does.Contain("Read"));

        var options = new IrProgramReplayOptions(request =>
        {
            var resultType = factory.GetVariableInfo(request.Variable).Type;
            return factory.GetTypeInfo(resultType).Kind == IrTypeKind.Boolean
                ? factory.CreateBooleanValue(false)
                : factory.CreateIntegerValue(resultType, 5L);
        });
        var result = new IrProgramInterpreter(factory).Execute(lowered.Program, inputs, 1000, options, token);

        Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), result.Unsupported?.Detail);

        var fields = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrWriteInstruction>()
            .Where(static write => write.IsFieldStore)
            .ToDictionary(
                write => factory.GetString(factory.GetMemberInfo(write.Field!.Value).Name),
                write => result.Heap!.Fields[(instance, write.Field!.Value)].Integer
            );

        Assert.That(fields.Count, Is.EqualTo(4));

        var outer = IrFieldSites.Prefix + CompilerIdentityBridge.CreateSymbolDisplay(type.GetMembers("outer").Single());

        Assert.That(fields[outer], Is.EqualTo(10));
    }

    [TestCase("struct", false)]
    [TestCase("record struct", false)]
    [TestCase("record struct", true)]
    public async Task OpenStructConstructorsKeepWritesOnlyWhenInitializerOrderIsKnown(string kind, bool splitInitializers)
    {
        ArgumentNullException.ThrowIfNull(kind);
        const string code = "private readonly int _code = System.Console.Read();";
        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            $$"""
            public readonly partial {{kind}} Option<T> {
                private readonly T _value = default;
                {{(splitInitializers ? "" : code)}}
            }
            public readonly partial {{kind}} Option<T> {
                {{(splitInitializers ? code : "")}}
                public Option(T value) => _value = value;
            }
            """
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var type = subject.Compilation.GetTypeByMetadataName("Option`1")!;
        var constructor = type.InstanceConstructors.Single(static member => member.Parameters.Length == 1);
        var syntax = await constructor.DeclaringSyntaxReferences.Single().GetSyntaxAsync(token);
        var model = subject.Compilation.GetSemanticModel(syntax.SyntaxTree);
        var graph = SourceBodyGraphs.CreateGraph(syntax, constructor, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, constructor) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.EqualTo(!splitInitializers), lowered.Classification.Abstention.ToString());
        if (splitInitializers)
        { return; }

        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var writes = instructions.OfType<IrWriteInstruction>().Where(static write => write.Region == IrWriteRegion.Field).ToArray();
        var names = instructions.OfType<IrCallInstruction>()
            .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name));

        Assert.That(names.Count(static name => name.Contains("Read", StringComparison.Ordinal)), Is.EqualTo(1));
        Assert.That(writes, Has.Length.EqualTo(5));
        Assert.That(writes.All(static write => !write.IsFieldStore), Is.True);
    }

    [TestCase("public struct Option<T> { public Option(T value) { } }")]
    [TestCase("public readonly ref struct Option<T> { public Option(T value) { } }")]
    [TestCase("public readonly struct Option<T> { public Option(T value) : this() { } }")]
    [TestCase("""
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)]
        public readonly struct Option<T> {
            [System.Runtime.InteropServices.FieldOffset(0)] readonly int _one;
            [System.Runtime.InteropServices.FieldOffset(0)] readonly int _two;
            public Option(T value) { _one = 1; _two = 2; }
        }
        """)]
    public async Task UnsupportedOpenStructStorageDoesNotGetAConstructorGraph(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var subject = TypedProgramSubject.Create("int Target() => 0;", source);
        var token = TestContext.CurrentContext.CancellationToken;
        var type = subject.Compilation.GetTypeByMetadataName("Option`1")!;
        var constructor = type.InstanceConstructors.Single(static member => member.Parameters.Length == 1);
        var syntax = await constructor.DeclaringSyntaxReferences.Single().GetSyntaxAsync(token);
        var model = subject.Compilation.GetSemanticModel(syntax.SyntaxTree);

        Assert.That(SourceBodyGraphs.CreateGraph(syntax, constructor, model, token), Is.Null);
    }

    [TestCase("record struct")]
    [TestCase("struct")]
    [TestCase("readonly struct")]
    public async Task DelegatingUnmodeledStructConstructorsKeepTheCalleeEffects(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);
        var generic = kind == "readonly struct";
        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            generic ? """
            public readonly struct Entry<T> {
                private readonly int _counter = System.Console.Read();
                public Entry(T item) : this(item, System.Console.Read()) { }
                private Entry(T item, int count) { }
            }
            """ : $$"""
            public {{kind}} Entry(System.DateTimeOffset date, int count) {
                public Entry(System.DateTimeOffset date) : this(date, System.Console.Read()) { }
            }
            """
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var type = subject.Compilation.GetTypeByMetadataName(generic ? "Entry`1" : "Entry")!;
        var constructor = type.InstanceConstructors.Single(static member => member.Parameters.Length == 1);
        var syntax = await constructor.DeclaringSyntaxReferences.Single().GetSyntaxAsync(token);
        var model = subject.Compilation.GetSemanticModel(syntax.SyntaxTree);
        var graph = SourceBodyGraphs.CreateGraph(syntax, constructor, model, token)!;
        Assert.That(graph, Is.Not.Null);
        var context = new TotalLoweringContext(subject.Factory, constructor) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        var chained = calls.Single(static call => call.Arguments.Length == 2);
        var read = calls.Single(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name).Contains("Read", StringComparison.Ordinal));
        Assert.That(read.Id.Value, Is.LessThan(chained.Id.Value));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, chained.Operation), Is.EqualTo(IrOpaqueCallEffects.All));

        var strict = new TotalLoweringContext(new IrFactory(), constructor);
        strict.ModelReceiver();
        Assert.That(RoslynProgramLowering.LowerCandidate(graph, strict, static _ => true, null, token, opaqueCalls: false).IsExact, Is.False);
    }

    private static readonly CSharpCompilation Compilation = CSharpCompilation.Create(
        "Chains",
        [CSharpSyntaxTree.ParseText(Source, new CSharpParseOptions(LanguageVersion.CSharp12))],
        TestMetadataReferences.Platform,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
    );

    private static INamedTypeSymbol Type(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        CompilationAssert.NoErrors(Compilation);
        return Compilation.GetSymbolsWithName(name, SymbolFilter.Type).OfType<INamedTypeSymbol>().Single();
    }
}
