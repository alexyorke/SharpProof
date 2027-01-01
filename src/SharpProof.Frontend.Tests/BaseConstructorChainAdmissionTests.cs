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
        public class OnlyOptional { public OnlyOptional(int x = 0) { } }
        public class OnOnlyOptional : OnlyOptional { }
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
        public class F3 { public F3() { _ = true ? Size : 0; } public virtual int Size => 1; }
        public class F4Other { public virtual int Size => 1; }
        public class F4 { public F4() : this(true ? new F4Other().Size : 0) { } public F4(int x) { } }
        public class F6 { public F6() : this(true ? 1 : 0) { } public F6(int x) { M(); } public virtual void M() { } }
        public class F7 { public F7() { _ = true ? M() : 0; } public virtual int M() => 1; }
        public class F9Base { public F9Base(int x) { } }
        public class F9 : F9Base { public F9() : base(true ? 1 : 0) { } }
        public class F10 { public F10() : this(1) { } public F10(int x) { M(); } public virtual void M() { } }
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
    [TestCase("OnOnlyOptional", false, "")]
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
    [TestCase("OnPrimary", true)]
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
    [TestCase("Parent", ": base(3)", 1,
        "public class Parent { string item = Registry.Value; public Parent(int n) { Registry.Last = this; } } " +
        "static class Registry { public static readonly string Value = System.Environment.MachineName; public static object Last; }")]
    public void OpaqueBasesKeepAnEffectfulCallBetweenInitializersAndBody(string baseType, string initializer, int argumentCount, string support = "")
    {
        ArgumentNullException.ThrowIfNull(baseType);
        ArgumentNullException.ThrowIfNull(initializer);
        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            support + $"public sealed class C : {baseType} {{ int value = 1; public C() {initializer} {{ value = 2; }} }}"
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

    [TestCase("2", false, true, 1)]
    [TestCase("2", true, false, 1)]
    [TestCase("Zero()", false, false, 0)]
    [TestCase("2", false, true, 1, true)]
    [TestCase("2", true, false, 1, true)]
    [TestCase("Zero()", false, false, 0, true)]
    public void PrimaryCallEvaluatesArgumentsBeforeTheCallAndRunsTheCallerBodyOnlyOnReturn(
        string divisor, bool throws, bool returned, int calls, bool baseCall = false)
    {
        ArgumentNullException.ThrowIfNull(divisor);
        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            $$"""
            public class Parent(int value) { protected int Value { get; } = value; }
            public sealed class C{{(baseCall ? " : Parent" : "(int seed)")}}
            {
                int stored{{(baseCall ? "" : " = seed")}};
                public C() : {{(baseCall ? "base" : "this")}}(8 / {{divisor}}) { stored = 71; }
                static int Zero() => 0;
            }
            """,
            languageVersion: LanguageVersion.CSharp13
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var constructor = subject.Compilation.GetTypeByMetadataName("C")!.InstanceConstructors.Single(static method => method.Parameters.IsEmpty);
        var syntax = constructor.DeclaringSyntaxReferences.Single().GetSyntax(token);
        var graph = SourceBodyGraphs.CreateGraph(syntax, constructor, subject.Compilation.GetSemanticModel(syntax.SyntaxTree), token);
        Assert.That(graph, Is.Not.Null);
        var context = new TotalLoweringContext(subject.Factory, constructor) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var factory = subject.Factory;
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(call.Arguments, Has.Length.EqualTo(1));

        var receiver = context.Receiver!.Entry;
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
            receiver,
            factory.CreateReferenceValue(factory.GetVariableInfo(receiver).Type, new object())
        );
        var completed = new List<IrInstruction>();
        var replay = new IrProgramReplayOptions(_ => factory.CreateBooleanValue(throws))
        {
            CompletedInstructionObserver = (instruction, _, _) => completed.Add(instruction)
        };
        var result = new IrProgramInterpreter(factory).Execute(lowered.Program, inputs, 1000, replay, token);
        Assert.That(result.Status, Is.EqualTo(returned ? IrProgramExecutionStatus.Returned : IrProgramExecutionStatus.Exception), result.Unsupported?.Detail);
        Assert.That(completed.OfType<IrCallInstruction>().Count(), Is.EqualTo(calls));
        var writes = completed.OfType<IrWriteInstruction>().ToArray();
        Assert.That(writes, Has.Length.EqualTo(returned ? 1 : 0));
        if (writes.Length > 0)
        {
            Assert.That(completed.IndexOf(call), Is.LessThan(completed.IndexOf(writes[0])));
            Assert.That(IrWriteSites.IsObservable(factory, writes[0]), Is.True);
        }
        var strict = new TotalLoweringContext(new IrFactory(), constructor);
        strict.ModelReceiver();
        Assert.That(RoslynProgramLowering.LowerCandidate(graph!, strict, static _ => true, null, token, opaqueCalls: false).IsExact, Is.False);
    }

    // P2 probes: Roslyn saves `this` in a flow capture before evaluating a
    // branching constructor-initializer argument (pinned Roslyn 4.14.0,
    // Directory.Packages.props: `IFlowCaptureReferenceOperation` on the
    // chained call's Instance). A this(...) call reached through that
    // capture must still be followed into the dispatching constructor.
    // Shapes probed and found ill-formed (never occur): unqualified virtual
    // member in an initializer argument (CS0120) and explicit `this.` there
    // (CS0027) — `this` is unavailable in initializer arguments.
    [TestCase("F3", true)]
    [TestCase("F4", false)]
    [TestCase("F6", true)]
    [TestCase("F7", true)]
    [TestCase("F9", false)]
    [TestCase("F10", true)]
    public void FlowCapturedThisVirtualMembersAreDispatches(string name, bool expected)
    {
        var constructor = Type(name).InstanceConstructors.First(static candidate => candidate.Parameters.IsEmpty);

        Assert.That(
            CSharpOperationSemantics.ConstructorDispatchesOnThis(constructor, Compilation, TestContext.CurrentContext.CancellationToken),
            Is.EqualTo(expected)
        );
    }

    // P1 flips: the previous depth-16 bound refused a 32-deep source base
    // chain and stopped following a 20-hop this(...) chain (conservatively
    // reporting dispatch). Both walks are acyclic by construction, so both
    // now run to their end.
    [Test]
    public void DeepSourceBaseChainsAreNotDepthRefused()
    {
        var declarations = "public class L0 { }";
        for (var i = 1; i <= 32; i++)
        { declarations += $" public class L{i} : L{i - 1} {{ }}"; }
        using var subject = TypedProgramSubject.Create("int Target() => 0;", declarations);
        var token = TestContext.CurrentContext.CancellationToken;
        var leaf = subject.Compilation.GetTypeByMetadataName("L32")!;

        Assert.That(CSharpOperationSemantics.HasSourceBaseChain(leaf, token), Is.True);
        Assert.That(CSharpOperationSemantics.TryImplicitBaseConstructor(leaf, token, out var implicitBase), Is.True);
        Assert.That(implicitBase?.ContainingType.Name, Is.EqualTo("L31"));
    }

    [Test]
    public void LongThisConstructorChainsAreFollowedToTheirEnd()
    {
        var members = "public C() : this(0) { }";
        for (var arity = 1; arity < 20; arity++)
        {
            var parameters = string.Join(", ", Enumerable.Range(0, arity).Select(static i => $"int x{i}"));
            var arguments = string.Join(", ", Enumerable.Range(0, arity + 1).Select(static _ => "0"));
            members += $" public C({parameters}) : this({arguments}) {{ }}";
        }
        members += $" public C({string.Join(", ", Enumerable.Range(0, 20).Select(static i => $"int x{i}"))}) {{ }}";
        using var subject = TypedProgramSubject.Create("int Target() => 0;", $"public class C {{ {members} }}");
        var token = TestContext.CurrentContext.CancellationToken;
        var constructor = subject.Compilation.GetTypeByMetadataName("C")!
            .InstanceConstructors.Single(static candidate => candidate.Parameters.IsEmpty);

        Assert.That(CSharpOperationSemantics.ConstructorDispatchesOnThis(constructor, subject.Compilation, token), Is.False);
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

    [TestCase("", true, 0)]
    [TestCase("int first = 2;", true, 0)]
    [TestCase("static Split() { System.Console.WriteLine(1); }", false, 0)]
    public void PartialDerivedConstructionExpandsIndependentInitializerParts(string typeInitializer, bool admitted, int opaqueCalls)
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

        Assert.That(lowering.IsExact, Is.EqualTo(admitted));
        if (admitted)
        {
            Assert.That(
                lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(),
                Has.Exactly(opaqueCalls).Items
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

    [TestCase("2", false, true, 1)]
    [TestCase("2", true, false, 1)]
    [TestCase("Zero()", false, false, 0)]
    public void PositionalRecordSecondaryConstructorRunsPrimaryCallBeforeBody(
        string divisor, bool throws, bool returned, int calls)
    {
        ArgumentNullException.ThrowIfNull(divisor);
        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            $$"""
            public record Parent(int Value);
            public sealed record C(int Seed, int Extra) : Parent(Seed)
            {
                int stored = Seed;
                public C() : this(8 / {{divisor}}, 1) { stored = 71; }
                static int Zero() => 0;
            }
            """,
            languageVersion: LanguageVersion.CSharp13
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var constructor = subject.Compilation.GetTypeByMetadataName("C")!.InstanceConstructors.Single(
            static method => !method.IsImplicitlyDeclared && method.Parameters.IsEmpty);
        var syntax = constructor.DeclaringSyntaxReferences.Single().GetSyntax(token);
        var graph = SourceBodyGraphs.CreateGraph(syntax, constructor, subject.Compilation.GetSemanticModel(syntax.SyntaxTree), token);
        Assert.That(graph, Is.Not.Null);
        Assert.That(CSharpOperationSemantics.IsDirectObjectConstructor(constructor, true, token), Is.False);

        var context = new TotalLoweringContext(subject.Factory, constructor) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var factory = subject.Factory;
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(call.Arguments, Has.Length.EqualTo(2));

        var receiver = context.Receiver!.Entry;
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
            receiver,
            factory.CreateReferenceValue(factory.GetVariableInfo(receiver).Type, new object())
        );
        var completed = new List<IrInstruction>();
        var replay = new IrProgramReplayOptions(_ => factory.CreateBooleanValue(throws))
        {
            CompletedInstructionObserver = (instruction, _, _) => completed.Add(instruction)
        };
        var result = new IrProgramInterpreter(factory).Execute(lowered.Program, inputs, 1000, replay, token);
        Assert.That(result.Status, Is.EqualTo(returned ? IrProgramExecutionStatus.Returned : IrProgramExecutionStatus.Exception), result.Unsupported?.Detail);
        Assert.That(completed.OfType<IrCallInstruction>().Count(), Is.EqualTo(calls));
        var writes = completed.OfType<IrWriteInstruction>().ToArray();
        Assert.That(writes, Has.Length.EqualTo(returned ? 1 : 0));
        if (writes.Length > 0)
        {
            Assert.That(completed.IndexOf(call), Is.LessThan(completed.IndexOf(writes[0])));
            Assert.That(IrWriteSites.IsObservable(factory, writes[0]), Is.True);
        }

        var strict = new TotalLoweringContext(new IrFactory(), constructor);
        strict.ModelReceiver();
        Assert.That(RoslynProgramLowering.LowerCandidate(graph!, strict, static _ => true, null, token, opaqueCalls: false).IsExact, Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void DerivedRecordCopyConstructorKeepsSynthesizedBaseCallAndSkipsMemberInitializers(bool positional)
    {
        var source = positional
            ? """
              public record Base(int Seed);
              public sealed record C(int Seed, int Extra) : Base(Seed)
              {
                  int stored = 1;
                  public C(C other) : base(other) { stored = 2; }
              }
              """
            : """
              public record Base { public int Seed { get; init; } }
              public sealed record C : Base
              {
                  int stored = 1;
                  public C(C other) : base(other) { stored = 2; }
              }
              """;
        using var subject = TypedProgramSubject.Create("int Target() => 0;", source, languageVersion: LanguageVersion.CSharp13);
        var token = TestContext.CurrentContext.CancellationToken;
        var type = subject.Compilation.GetTypeByMetadataName("C")!;
        var constructor = type.InstanceConstructors.Single(
            candidate => !candidate.IsImplicitlyDeclared && candidate.Parameters.Length == 1 &&
                SymbolEqualityComparer.Default.Equals(candidate.Parameters[0].Type, type));
        var syntax = constructor.DeclaringSyntaxReferences.Single().GetSyntax(token);
        var graph = SourceBodyGraphs.CreateGraph(syntax, constructor, subject.Compilation.GetSemanticModel(syntax.SyntaxTree), token);
        Assert.That(graph, Is.Not.Null);

        var context = new TotalLoweringContext(subject.Factory, constructor) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(call.Arguments, Has.Length.EqualTo(1));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        var writes = instructions.OfType<IrWriteInstruction>().Where(static write => write.IsFieldStore).ToArray();
        Assert.That(writes, Has.Length.EqualTo(1));
        Assert.That(Array.IndexOf(instructions, call), Is.LessThan(Array.IndexOf(instructions, writes[0])));
        Assert.That(IrWriteSites.IsObservable(subject.Factory, writes[0]), Is.True);

        var strict = new TotalLoweringContext(new IrFactory(), constructor);
        strict.ModelReceiver();
        Assert.That(RoslynProgramLowering.LowerCandidate(graph!, strict, static _ => true, null, token, opaqueCalls: false).IsExact, Is.False);
    }

    [TestCase(
        "public class Grand(int v) { public int V => v; } public class Mid : Grand { public Mid(int v) : base(v) { } } public sealed class C : Mid { int x = 1; public C() : base(2) { x = 3; } }",
        2
    )]
    [TestCase(
        "public record Base(int V); public sealed record C : Base { int x = 1; public C() : base(2) { x = 3; } }",
        2
    )]
    [TestCase(
        "public class Mid : System.EventArgs { int m = 1; } public sealed class C : Mid { int x = 2; public C() { x = 3; } }",
        3
    )]
    [TestCase(
        "public class Base { protected Base() { Init(); } protected virtual void Init() { } } public sealed class C : Base { int x = 1; public C() { x = 2; } }",
        2
    )]
    public void DerivedClassAndRecordChainsPreserveInitializerOrderAroundOpaqueBaseCalls(string declarations, int expectedWrites)
    {
        ArgumentNullException.ThrowIfNull(declarations);
        using var subject = TypedProgramSubject.Create("int Target() => 0;", declarations, languageVersion: LanguageVersion.CSharp13);
        var token = TestContext.CurrentContext.CancellationToken;
        var constructor = subject.Compilation.GetTypeByMetadataName("C")!.InstanceConstructors.Single(
            static candidate => !candidate.IsImplicitlyDeclared);
        var syntax = constructor.DeclaringSyntaxReferences.Single().GetSyntax(token);
        var graph = SourceBodyGraphs.CreateGraph(syntax, constructor, subject.Compilation.GetSemanticModel(syntax.SyntaxTree), token);
        Assert.That(graph, Is.Not.Null);

        var context = new TotalLoweringContext(subject.Factory, constructor) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        var writes = instructions.OfType<IrWriteInstruction>().Where(static write => write.IsFieldStore).ToArray();
        Assert.That(writes, Has.Length.EqualTo(expectedWrites));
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
            Assert.That(result.Status, Is.EqualTo(throws ? IrProgramExecutionStatus.Exception : IrProgramExecutionStatus.Returned), result.Unsupported?.Detail);
            var executedCalls = executed.OfType<IrCallInstruction>().ToArray();
            Assert.That(executedCalls, Is.EqualTo(new[] { call }));
            var executedWrites = executed.OfType<IrWriteInstruction>().Where(static write => write.IsFieldStore).ToArray();
            if (throws)
            {
                Assert.That(executedWrites, Has.Length.EqualTo(expectedWrites - 1));
                Assert.That(executed.IndexOf(call), Is.EqualTo(executed.Count - 1));
            }
            else
            {
                Assert.That(executedWrites, Has.Length.EqualTo(expectedWrites));
                Assert.That(executed.IndexOf(executedWrites[0]), Is.LessThan(executed.IndexOf(call)));
                Assert.That(executed.IndexOf(call), Is.LessThan(executed.IndexOf(executedWrites[^1])));
                Assert.That(IrWriteSites.IsObservable(subject.Factory, executedWrites[^1]), Is.True);
            }
        }

        var strict = new TotalLoweringContext(new IrFactory(), constructor);
        strict.ModelReceiver();
        Assert.That(RoslynProgramLowering.LowerCandidate(graph!, strict, static _ => true, null, token, opaqueCalls: false).IsExact, Is.False);
    }

    [Test]
    public void FinalizingPositionalRecordRemainsRejected()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            "public sealed record C(int Seed) { public C() : this(1) { } ~C() { } }",
            languageVersion: LanguageVersion.CSharp13
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var constructor = subject.Compilation.GetTypeByMetadataName("C")!.InstanceConstructors.Single(
            static candidate => !candidate.IsImplicitlyDeclared && candidate.Parameters.IsEmpty);
        var syntax = constructor.DeclaringSyntaxReferences.Single().GetSyntax(token);

        Assert.That(
            SourceBodyGraphs.CreateGraph(syntax, constructor, subject.Compilation.GetSemanticModel(syntax.SyntaxTree), token),
            Is.Null
        );
    }

    [Test]
    public void GenericDerivedAndRecordConstructorsLowerOwnFieldInitializers()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            """
            public sealed class DerivedBox<T> : System.EventArgs
            {
                private int count = 1;
                private double scale = 1.5;
                private T? item = default;
                private string? label = null;
                public DerivedBox() { count = 2; }
            }
            public sealed record RecordBox<T>
            {
                public T? Value { get; } = default;
                public double Weight { get; } = 2.5;
                public RecordBox() { }
            }
            """,
            languageVersion: LanguageVersion.CSharp13
        );
        var token = TestContext.CurrentContext.CancellationToken;
        foreach (var typeName in new[] { "DerivedBox`1", "RecordBox`1" })
        {
            var constructor = subject.Compilation.GetTypeByMetadataName(typeName)!.InstanceConstructors.Single(
                static candidate => !candidate.IsImplicitlyDeclared);
            var syntax = constructor.DeclaringSyntaxReferences.Single().GetSyntax(token);
            var graph = SourceBodyGraphs.CreateGraph(syntax, constructor, subject.Compilation.GetSemanticModel(syntax.SyntaxTree), token);
            Assert.That(graph, Is.Not.Null, typeName);
            var context = new TotalLoweringContext(new IrFactory(), constructor) { AdmitsUnknownInitializerCalls = true };
            context.ModelReceiver();
            var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
            Assert.That(lowered.IsExact, Is.True, typeName + ": " + lowered.Classification.Abstention);
        }
    }

    [TestCase("public readonly struct S(int x) { public readonly int X = x; public S() : this(1) { } }", "S")]
    [TestCase("public readonly struct S(int x, int y) { public readonly int X = x; public readonly int Y = y; public S() : this(1) { } public S(int x) : this(x, 2) { } }", "S")]
    [TestCase("public record S(int X) { public S() : this(1) { } }", "S")]
    [TestCase("public record S(int X) { protected S(S other) { X = other.X; } }", "S")]
    [TestCase("public record Base(int X); public record S(int X, int Y) : Base(X) { public S(int x) : this(x, 0) { } }", "S")]
    [TestCase("public record Base(int X); public record S : Base { public S(int x) : base(x) { } }", "S")]
    [TestCase("public record Base(int X); public record S(int X, int Y) : Base(X) { protected S(S other) : base(other) { Y = other.Y; } }", "S")]
    public async Task SecondaryAndDerivedConstructorsBesidePrimaryConstructorsLowerOpaquePrimaryCalls(string source, string typeName)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(typeName);

        using var subject = TypedProgramSubject.Create("int Target() => 0;", source, languageVersion: LanguageVersion.CSharp13);
        var token = TestContext.CurrentContext.CancellationToken;
        var type = subject.Compilation.GetTypeByMetadataName(typeName)!;
        var constructors = type.InstanceConstructors.Where(static candidate =>
            !candidate.IsImplicitlyDeclared &&
            candidate.DeclaringSyntaxReferences.Length == 1 &&
            candidate.DeclaringSyntaxReferences[0].GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax).ToArray();
        Assert.That(constructors, Is.Not.Empty);
        foreach (var constructor in constructors)
        {
            var syntax = await constructor.DeclaringSyntaxReferences.Single().GetSyntaxAsync(token);
            var model = subject.Compilation.GetSemanticModel(syntax.SyntaxTree);
            var graph = SourceBodyGraphs.CreateGraph(syntax, constructor, model, token);

            Assert.That(graph, Is.Not.Null);

            var context = new TotalLoweringContext(subject.Factory, constructor) { AdmitsUnknownInitializerCalls = true };
            context.ModelReceiver();
            var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);

            Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        }
    }

    [TestCase("class", "int _value = Source.Number; public Item() { }", true, true)]
    [TestCase("class", "int _value; public Item() { _value = Source.Number; }", true, true)]
    [TestCase("record", "int X { get; } public Item() : base() { this.X = Source.Value; }", true, true)]
    [TestCase("class", "int _value; public Item() { _value = Source.Number; }", false, false)]
    [TestCase("class", "int _prior = System.Console.Read(); int _value; public Item() { _value = Source.Number; }", true, false)]
    [TestCase("class", "int _value; public Item() { System.Console.Read(); _value = Source.Number; }", true, false)]
    [TestCase("class", "int _value; ref int X => ref _value; public Item() { X = Source.Number; }", true, false)]
    [TestCase("class", "int this[int i] { set { } } public Item() { this[System.Console.Read()] = Source.Number; }", true, false)]
    [TestCase("record", "int _value = Source.Number; public Item() { }", true, true)]
    [TestCase("record", "int _value = Source.Value; public Item() { }", true, true)]
    [TestCase("record", "int _prior = System.Console.Read(); int _value = Source.Number; public Item() { }", true, false)]
    [TestCase("class", "int _value = Source.Number; public Item() { }", false, false)]
    [TestCase("record", "int _value; public Item() : this(Source.Number) { } Item(int n) => _value = n;", true, true)]
    [TestCase("class", "int _value; public Item() : this(System.Console.Read(), Source.Number) { } Item(int n, int x) => _value = x;", true, false)]
    public async Task OnlyALeadingConstructorReadCanRetainAnUnknownStaticInitialization(
        string kind, string members, bool allowUnknown, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(members);
        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            $$"""
            public static class Source {
                public static readonly int Number = System.Console.Read();
                public static int Value { get; } = System.Console.Read();
            }
            public sealed {{kind}} Item { {{members}} }
            """
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var type = subject.Compilation.GetTypeByMetadataName("Item")!;
        var constructor = type.InstanceConstructors.Single(static member => member.Parameters.IsEmpty);
        var syntax = await constructor.DeclaringSyntaxReferences.Single().GetSyntaxAsync(token);
        var model = subject.Compilation.GetSemanticModel(syntax.SyntaxTree);
        var graph = SourceBodyGraphs.CreateGraph(syntax, constructor, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, constructor) { AdmitsUnknownInitializerCalls = allowUnknown };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (!admitted)
        { return; }

        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        var read = instructions.OfType<IrHavocInstruction>().Single(havoc => IrOperationSites.ReadsStaticField(subject.Factory, havoc.Operation));
        var store = instructions.OfType<IrWriteInstruction>().Single(static write => write.IsFieldStore);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(instructions.OfType<IrThrowInstruction>().Single().ExceptionKind, Is.EqualTo(IrExceptionKind.Unknown));
        Assert.That(read.Id.Value, Is.GreaterThan(call.Id.Value));
        Assert.That(store.Id.Value, Is.GreaterThan(read.Id.Value));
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
