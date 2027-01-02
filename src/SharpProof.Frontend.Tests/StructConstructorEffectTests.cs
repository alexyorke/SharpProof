using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class StructConstructorEffectTests
{
    [TestCase("struct", false)]
    [TestCase("record struct", false)]
    [TestCase("record struct", true)]
    public async Task OpenStructConstructorsKeepDefaultStoresAndOneEffectfulPart(string kind, bool splitInitializers)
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
        var (constructor, graph) = await ConstructorGraph(subject, "Option`1");
        Assert.That(graph, Is.Not.Null);
        var lowered = Lower(subject.Factory, constructor, graph!, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var writes = instructions.OfType<IrWriteInstruction>().Where(static write => write.Region == IrWriteRegion.Field).ToArray();
        var names = instructions.OfType<IrCallInstruction>()
            .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name));

        Assert.That(names.Count(static name => name.Contains("Read", StringComparison.Ordinal)), Is.EqualTo(1));
        Assert.That(writes, Has.Length.EqualTo(5));
        Assert.That(writes.All(static write => !write.IsFieldStore), Is.True);
    }

    [TestCase("public struct Option<T> { public Option(T value) { } }", 0)]
    [TestCase("public readonly ref struct Option<T> { public Option(T value) { } }", 0)]
    [TestCase("public readonly struct Option<T> { public Option(T value) : this() { } }", 0)]
    [TestCase("""
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)]
        public readonly struct Option<T> {
            [System.Runtime.InteropServices.FieldOffset(0)] readonly int _one;
            [System.Runtime.InteropServices.FieldOffset(0)] readonly int _two;
            public Option(T value) { _one = 1; _two = 2; }
        }
        """, 2)]
    public async Task UnmodeledOpenStructConstructorsLowerAsOpaqueFieldEffects(string source, int expectedWrites)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var subject = TypedProgramSubject.Create("int Target() => 0;", source);
        var (constructor, graph) = await ConstructorGraph(subject, "Option`1");
        Assert.That(graph, Is.Not.Null);
        var lowered = Lower(subject.Factory, constructor, graph!, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var writes = lowered.Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrWriteInstruction>()
            .Where(static write => write.Region == IrWriteRegion.Field)
            .ToArray();
        Assert.That(writes, Has.Length.EqualTo(expectedWrites));
        Assert.That(writes.All(static write => !write.IsFieldStore), Is.True);
    }

    [TestCase("Entry", """
        public record struct Entry(System.DateTimeOffset date, int count) {
            public Entry(System.DateTimeOffset date) : this(date, System.Console.Read()) { }
        }
        """)]
    [TestCase("Entry", """
        public struct Entry(System.DateTimeOffset date, int count) {
            public Entry(System.DateTimeOffset date) : this(date, System.Console.Read()) { }
        }
        """)]
    [TestCase("Entry`1", """
        public readonly struct Entry<T> {
            private readonly int _counter = System.Console.Read();
            public Entry(T item) : this(item, System.Console.Read()) { }
            private Entry(T item, int count) { }
        }
        """)]
    public async Task DelegatingUnmodeledStructConstructorsKeepTheCalleeEffects(string name, string source)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(source);
        using var subject = TypedProgramSubject.Create("int Target() => 0;", source);
        var (constructor, graph) = await ConstructorGraph(subject, name);
        Assert.That(graph, Is.Not.Null);
        var lowered = Lower(subject.Factory, constructor, graph!, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        var chained = calls.Single(static call => call.Arguments.Length == 2);
        var read = calls.Single(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)
            .Contains("Read", StringComparison.Ordinal));
        Assert.That(read.Id.Value, Is.LessThan(chained.Id.Value));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, chained.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(Lower(new IrFactory(), constructor, graph!, opaqueCalls: false).IsExact, Is.False);
    }

    [TestCase("ref readonly Cell", "ref readonly Cell")]
    [TestCase("in Cell", "ref readonly Cell")]
    [TestCase("ref int", "ref int")]
    [TestCase("ref int", "ref readonly int")]
    public async Task RefFieldInitializationStoresTheAddressWithoutReadingThePointee(string parameter, string field)
    {
        using var subject = TypedProgramSubject.Create("int Target() => 0;", $$"""
            public struct Cell { public int[] Data; }
            public readonly ref struct Holder
            {
                private readonly {{field}} slot;
                public Holder({{parameter}} source) { slot = ref source; }
            }
            """);
        var (constructor, graph) = await ConstructorGraph(subject, "Holder");
        var lowered = Lower(subject.Factory, constructor, graph!, opaqueCalls: true, admitsReferences: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var write = instructions.OfType<IrWriteInstruction>().Single();
        Assert.That(write.Region, Is.EqualTo(IrWriteRegion.Field));
        Assert.That(write.IsFieldStore, Is.False);
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrThrowInstruction>(), Is.Empty);
    }

    [Test]
    public async Task AChainedConstructorForwardsTheNullAddressWithoutDereferencingIt()
    {
        using var subject = TypedProgramSubject.Create("int Target() => 0;", """
            public readonly ref struct Holder
            {
                private readonly ref readonly int slot;
                private readonly ref int other;
                public Holder(ref readonly int source)
                    : this(in source, ref System.Runtime.CompilerServices.Unsafe.NullRef<int>()) { }
                private Holder(ref readonly int source, ref int second)
                {
                    slot = ref source;
                    other = ref second;
                }
            }
            """);
        var (constructor, graph) = await ConstructorGraph(subject, "Holder");
        var lowered = Lower(subject.Factory, constructor, graph!, opaqueCalls: true, admitsReferences: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name), Does.Contain("Holder"));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(Lower(new IrFactory(), constructor, graph!, opaqueCalls: false, admitsReferences: true).IsExact, Is.False);
    }

    [Test]
    public async Task ASourceNullRefWithAnObservableBodyCannotBeElided()
    {
        using var subject = TypedProgramSubject.Create("int Target() => 0;", """
            public static class Unsafe
            {
                static int storage;
                public static ref int NullRef<T>() { storage++; return ref storage; }
            }
            public readonly ref struct Holder
            {
                private readonly ref readonly int slot;
                private readonly ref int other;
                public Holder(ref readonly int source) : this(in source, ref Unsafe.NullRef<int>()) { }
                private Holder(ref readonly int source, ref int second)
                {
                    slot = ref source;
                    other = ref second;
                }
            }
            """);
        var (constructor, graph) = await ConstructorGraph(subject, "Holder");
        var lowered = Lower(subject.Factory, constructor, graph!, opaqueCalls: true, admitsReferences: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var write = instructions.OfType<IrWriteInstruction>().Single(static w => w.Region != IrWriteRegion.Local);
        var chained = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(write.Region, Is.EqualTo(IrWriteRegion.Field).Or.EqualTo(IrWriteRegion.Static));
        Assert.That(subject.Factory.GetString(subject.Factory.GetMemberInfo(chained.Member).Name), Does.Contain("Holder"));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, chained.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(Lower(new IrFactory(), constructor, graph!, opaqueCalls: false, admitsReferences: true).IsExact, Is.False);
    }

    [TestCase("""
        public ref struct Holder
        {
            private ref int slot;
            private ref int other;
            public Holder(ref int source)
                : this(ref source, ref System.Runtime.CompilerServices.Unsafe.NullRef<int>()) { }
            private Holder(ref int source, ref int second) { slot = ref source; other = ref second; }
        }
        """)]
    [TestCase("""
        public readonly ref struct Holder
        {
            private readonly ref readonly int slot;
            private readonly int tag;
            private readonly ref readonly int other;
            public Holder(ref int source)
                : this(in source, 0, in System.Runtime.CompilerServices.Unsafe.NullRef<int>()) { }
            private Holder(ref readonly int source, int tag, ref readonly int second) { slot = ref source; this.tag = tag; other = ref second; }
        }
        """)]
    [TestCase("""
        public struct Holder
        {
            private readonly System.DateTimeOffset stamp;
            public Holder(scoped ref int source) : this(ref source, 0) { }
            private Holder(scoped ref int source, int tag) { source = 99; }
        }
        """)]
    public async Task ChainedUnmodeledStructConstructorsForwardReferenceLocationsWithFullEffects(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var subject = TypedProgramSubject.Create("int Target() => 0;", source);
        var (constructor, graph) = await ConstructorGraph(subject, "Holder");
        var lowered = Lower(subject.Factory, constructor, graph!, opaqueCalls: true, admitsReferences: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name), Does.Contain("Holder"));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(Lower(new IrFactory(), constructor, graph!, opaqueCalls: false, admitsReferences: true).IsExact, Is.False);
    }

    [TestCase("""
        public struct Holder
        {
            private readonly System.DateTimeOffset stamp;
            public Holder(ref int source) : this(ref source, 0) { }
            private Holder(ref int source, int tag) { source = 99; }
        }
        """)]
    [TestCase("""
        public struct Holder
        {
            private readonly System.DateTimeOffset stamp;
            public Holder(in int source) : this(in source, 0) { }
            private Holder(in int source, int tag) { System.Runtime.CompilerServices.Unsafe.AsRef(in source) = 99; }
        }
        """)]
    [TestCase("""
        public struct Holder
        {
            private readonly System.DateTimeOffset stamp;
            public Holder(ref readonly int source) : this(in source, 0) { }
            private Holder(ref readonly int source, int tag) { System.Runtime.CompilerServices.Unsafe.AsRef(in source) = 99; }
        }
        """)]
    [TestCase("""
        public readonly ref struct Holder
        {
            private readonly ref readonly int slot;
            private readonly ref int other;
            public Holder(ref readonly int source)
                : this(in source, ref System.Runtime.CompilerServices.Unsafe.NullRef<int>()) { }
            private Holder(ref readonly int source, ref int second)
            {
                slot = ref source;
                other = ref second;
                System.Runtime.CompilerServices.Unsafe.AsRef(in source) = 99;
            }
        }
        """)]
    [TestCase("""
        public readonly ref struct Holder
        {
            private readonly ref int slot;
            private readonly ref int other;
            public Holder(ref int source)
                : this(ref source, ref System.Runtime.CompilerServices.Unsafe.NullRef<int>()) { }
            private Holder(ref int source, ref int second) { slot = ref source; other = ref second; source = 99; }
        }
        """)]
    public async Task ChainedConstructorInvalidatesForwardedByRefParameterAfterOpaqueCall(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var subject = TypedProgramSubject.Create("int Target() => 0;", source);
        var (constructor, graph) = await ConstructorGraph(subject, "Holder");
        var lowered = Lower(subject.Factory, constructor, graph!, opaqueCalls: true, admitsReferences: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var callIndex = Array.FindIndex(instructions, static instruction => instruction is IrCallInstruction);
        var sourceVar = lowered.Variables.Single(static binding => binding.Symbol.Name == "source").Variable;
        Assert.That(callIndex, Is.GreaterThanOrEqualTo(0));
        var afterCall = instructions.Skip(callIndex + 1).ToArray();
        Assert.That(afterCall.OfType<IrAssignInstruction>().Any(assign => assign.Target == sourceVar), Is.True,
            "Forwarded parameter 'source' was NOT invalidated after opaque chained ctor call.");
        Assert.That(afterCall.OfType<IrWriteInstruction>().Any(static write => write.Region == IrWriteRegion.Local), Is.True,
            "ForgetOutputs did not emit IrWriteRegion.Local for the forwarded by-ref parameter.");
    }

    [Test]
    public async Task ChainedOutConstructorForwardsTheLocationAndInvalidatesTheParameter()
    {
        using var subject = TypedProgramSubject.Create("int Target() => 0;", """
            public struct Holder
            {
                private readonly System.DateTimeOffset stamp;
                public Holder(out int source) : this(out source, 0) { }
                private Holder(out int source, int tag) { source = tag; }
            }
            """);
        var (constructor, graph) = await ConstructorGraph(subject, "Holder");
        var lowered = Lower(subject.Factory, constructor, graph!, opaqueCalls: true, admitsReferences: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name), Does.Contain("Holder"));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        var callIndex = Array.FindIndex(instructions, instruction => ReferenceEquals(instruction, call));
        var sourceVar = lowered.Variables.Single(static binding => binding.Symbol.Name == "source").Variable;
        Assert.That(instructions.Skip(callIndex + 1).OfType<IrAssignInstruction>().Any(assign => assign.Target == sourceVar), Is.True,
            "Forwarded out parameter 'source' was NOT invalidated after the opaque chained ctor call.");
        Assert.That(Lower(new IrFactory(), constructor, graph!, opaqueCalls: false, admitsReferences: true).IsExact, Is.False);
    }

    [Test]
    public async Task ChainedMixedRefAndOutConstructorForwardsBothLocations()
    {
        using var subject = TypedProgramSubject.Create("int Target() => 0;", """
            public struct Holder
            {
                private readonly System.DateTimeOffset stamp;
                public Holder(ref int source, out int other, int tag) : this(ref source, out other) { }
                private Holder(ref int source, out int other) { source = 99; other = 1; }
            }
            """);
        var (constructor, graph) = await DelegatingConstructorGraph(subject, "Holder");
        var lowered = Lower(subject.Factory, constructor, graph!, opaqueCalls: true, admitsReferences: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name), Does.Contain("Holder"));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        var callIndex = Array.FindIndex(instructions, instruction => ReferenceEquals(instruction, call));
        var afterCall = instructions.Skip(callIndex + 1).ToArray();
        foreach (var name in new[] { "source", "other" })
        {
            var variable = lowered.Variables.Single(binding => binding.Symbol.Name == name).Variable;
            Assert.That(afterCall.OfType<IrAssignInstruction>().Any(assign => assign.Target == variable), Is.True,
                $"Forwarded parameter '{name}' was NOT invalidated after the opaque chained ctor call.");
        }
        Assert.That(Lower(new IrFactory(), constructor, graph!, opaqueCalls: false, admitsReferences: true).IsExact, Is.False);
    }

    [TestCase("""
        public struct Holder
        {
            private readonly System.DateTimeOffset stamp;
            public Holder(int source) : this(in source, 0) { }
            private Holder(in int source, int tag) { }
        }
        """, false)]
    [TestCase("""
        public struct Holder
        {
            private readonly System.DateTimeOffset stamp;
            public Holder(int source) : this(out source, 0) { }
            private Holder(out int source, int tag) { source = tag; }
        }
        """, false)]
    [TestCase("""
        public readonly ref struct Holder
        {
            private readonly ref readonly int slot;
            private readonly ref int other;
            public Holder(ref readonly int source)
                : this(in source, ref System.Runtime.CompilerServices.Unsafe.NullRef<int>()) { }
            private Holder(ref readonly int source, ref int second)
            {
                slot = ref source;
                other = ref second;
            }
        }
        """, true)]
    public async Task UnsafeOrPreconditionedChainedReferenceConstructorsStayRejected(string source, bool rejectPreconditions)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var subject = TypedProgramSubject.Create("int Target() => 0;", source);
        var (constructor, graph) = await ConstructorGraph(subject, "Holder");
        var lowered = Lower(subject.Factory, constructor, graph!, opaqueCalls: true, admitsReferences: true,
            prepareCallee: rejectPreconditions ? static _ => false : null);
        Assert.That(lowered.IsExact, Is.False);
    }

    private static async Task<(IMethodSymbol, ControlFlowGraph?)> DelegatingConstructorGraph(TypedProgramSubject subject, string name)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var type = subject.Compilation.GetTypeByMetadataName(name)!;
        IMethodSymbol? constructor = null;
        SyntaxNode? syntax = null;
        foreach (var candidate in type.InstanceConstructors)
        {
            foreach (var reference in candidate.DeclaringSyntaxReferences)
            {
                if (reference.GetSyntax(token) is ConstructorDeclarationSyntax { Initializer: not null } declaration)
                {
                    constructor = candidate;
                    syntax = declaration;
                }
            }
        }
        Assert.That(constructor, Is.Not.Null);
        var model = subject.Compilation.GetSemanticModel(syntax!.SyntaxTree);
        return (constructor!, SourceBodyGraphs.CreateGraph(syntax, constructor!, model, token));
    }

    private static async Task<(IMethodSymbol, ControlFlowGraph?)> ConstructorGraph(TypedProgramSubject subject, string name)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var type = subject.Compilation.GetTypeByMetadataName(name)!;
        var constructor = type.InstanceConstructors.Single(static member => member.Parameters.Length == 1);
        var syntax = await constructor.DeclaringSyntaxReferences.Single().GetSyntaxAsync(token);
        var model = subject.Compilation.GetSemanticModel(syntax.SyntaxTree);
        return (constructor, SourceBodyGraphs.CreateGraph(syntax, constructor, model, token));
    }

    private static FrontendProgramLoweringResult Lower(
        IrFactory factory,
        IMethodSymbol constructor,
        ControlFlowGraph graph,
        bool opaqueCalls,
        bool admitsReferences = false,
        Func<TotalLoweringContext, bool>? prepareCallee = null
    )
    {
        var context = new TotalLoweringContext(factory, constructor)
        {
            AdmitsUnknownInitializerCalls = opaqueCalls,
            AdmitsReferenceParameters = admitsReferences
        };
        context.ModelReceiver();
        return RoslynProgramLowering.LowerCandidate(graph, context, prepareCallee ?? (static _ => true), null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: opaqueCalls);
    }
}
