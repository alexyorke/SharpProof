using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class UnmodeledStructAndConstructorBodyTests
{
    [TestCase("public readonly struct Point { public double X { get; } public double Y { get; } public Point(double x, double y) { X = x; Y = y; } }")]
    [TestCase("public struct Box<T> { private T _value; public Box(T value) { _value = value; } }")]
    [TestCase("public struct Position { public (int X, int Y) Point; public Position(int x, int y) { Point.X = x; Point.Y = y; } }")]
    [TestCase("public struct S<T> { public T Value; public S(T v) { Value = v; Use(this); } static void Use(S<T> value) { } }")]
    [TestCase("public readonly struct S { public readonly System.TimeSpan Stamp; public S(System.TimeSpan v) { Stamp = v; System.Console.WriteLine(this); } }")]
    [TestCase("public class Outer<T> { public struct Inner { public int X; public Inner(int x) { X = x; } } }")]
    [TestCase(
        "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] "
            + "public struct Header { public int Kind; public System.Guid Id; public Header(int kind, System.Guid id) { Kind = kind; Id = id; } }"
    )]
    [TestCase(
        "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)] "
            + "public struct Union { [System.Runtime.InteropServices.FieldOffset(0)] public int AsInt; "
            + "[System.Runtime.InteropServices.FieldOffset(0)] public float AsFloat; public Union(int value) { AsFloat = 0f; AsInt = value; } }"
    )]
    [TestCase(
        "public ref struct SpanReader { private System.ReadOnlySpan<byte> _data; public int Position; "
            + "public SpanReader(System.ReadOnlySpan<byte> data) { _data = data; Position = 0; } }"
    )]
    [TestCase("public record struct Metric { public double Value { get; set; } public Metric(double value) { Value = value; } }")]
    [TestCase("public readonly record struct Money(decimal Amount, string Currency) { public Money(decimal amount) : this(amount, \"USD\") { } }")]
    [TestCase("public struct Primary(int x, double y) { public int X = x; public double Y = y; public Primary() : this(0, 0.0) { } }")]
    [TestCase("public struct Chained { public double X; public int Y; public Chained(int y) : this() { Y = y; } }")]
    [TestCase(
        "public readonly struct BranchingChain { public double Value { get; } "
            + "public BranchingChain(bool flag) : this(flag ? 1.0 : 2.0) { } "
            + "private BranchingChain(double value) { Value = value; } }"
    )]
    [TestCase("public struct SelfAssign { public double X; public int Y; public SelfAssign(int y) { this = default; Y = y; } }")]
    [TestCase("public struct CopyAssign { public double X; public CopyAssign(CopyAssign other) { this = other; } }")]
    [TestCase(
        "public struct Compound { public int Count; public double Total; public int Prop { get; set; } "
            + "public Compound(int a, double b) { Count = a; Count++; Total = b; Total += 1.5; Prop = a; Prop += 2; } }"
    )]
    [TestCase(
        "public struct Inner { public int A; } "
            + "public struct Outer { public Inner Nested; public double Weight; public Outer(int a, double w) { Nested.A = a; Weight = w; } }"
    )]
    [TestCase(
        "public struct WithStaticCtor { public double X { get; } public double Y { get; } "
            + "static WithStaticCtor() { System.Console.WriteLine(); } "
            + "public WithStaticCtor(double x) { X = x; Y = X; } }"
    )]
    [TestCase(
        "public struct BranchingStore { public double Value { get; set; } public double Field; "
            + "public BranchingStore(bool flag, double a, double b) { Value = flag ? a : b; Field = flag ? b : a; } }"
    )]
    public async Task UnmodeledStructConstructorsLowerExactly(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (_, lowered) = await LowerPublicConstructorAsync(source, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("11", false, 2)]
    [TestCase("1 / Zero()", true, 0)]
    public async Task UnmodeledStructInitializersRunBeforeConstructorBody(string initial, bool throws, int expectedWrites)
    {
        ArgumentNullException.ThrowIfNull(initial);

        var source =
            $$"""
            public struct Sample<T>
            {
                public int Seed = {{initial}};
                public double Scale;
                public T? Item;
                public Sample(T item) { Item = item; }
                static int Zero() => 0;
            }
            """;
        var (context, lowered) = await LowerPublicConstructorAsync(source, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var factory = context.Factory;
        var item = context.Parameters.Single().Entry;
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
            item,
            factory.CreateNullValue(factory.GetVariableInfo(item).Type)
        );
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
        Assert.That(writes, Has.Count.EqualTo(expectedWrites));
        Assert.That(writes.All(write => !IrWriteSites.IsObservable(factory, write)), Is.True);
    }

    [TestCase("readonly", "readonly")]
    [TestCase("readonly", "")]
    [TestCase("", "")]
    public async Task ConstructorDeconstructionEvaluatesBothValuesBeforeWritingFields(string firstModifier, string secondModifier)
    {
        var source = $$"""
            public class C
            {
                private {{firstModifier}} System.Guid id;
                private {{secondModifier}} int number;
                public C() { (id, this.number) = (System.Guid.NewGuid(), System.Console.Read()); }
            }
            """;
        var (context, lowered) = await LowerPublicConstructorAsync(source, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var effects = lowered.Program.Blocks.SelectMany(static block => block.Instructions)
            .Where(static instruction => instruction is IrCallInstruction or IrWriteInstruction { Region: IrWriteRegion.Field })
            .ToArray();
        Assert.That(effects, Has.Length.EqualTo(4));
        Assert.That(effects.Take(2), Is.All.InstanceOf<IrCallInstruction>());
        Assert.That(effects.Skip(2), Is.All.InstanceOf<IrWriteInstruction>());
        var calls = effects.OfType<IrCallInstruction>()
            .Select(call => context.Factory.GetString(context.Factory.GetMemberInfo(call.Member).Name)).ToArray();
        Assert.That(calls[0], Does.Contain("NewGuid"));
        Assert.That(calls[1], Does.Contain("Read"));
    }

    [TestCase("public class C { readonly System.Guid a, b; public C(System.Guid x, System.Guid y) { (a, b) = (x, y); } }")]
    [TestCase("public class C { readonly System.Guid a, b; public C((System.Guid, System.Guid) pair) { (a, b) = pair; } }")]
    public async Task ReadonlyStructFieldsAcceptTupleDeconstructionInTheirConstructor(string source)
    {
        var (_, lowered) = await LowerPublicConstructorAsync(source, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var writes = lowered.Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrWriteInstruction>().Where(static write => write.Region == IrWriteRegion.Field);
        Assert.That(writes.Count(), Is.EqualTo(2));
    }

    [Test]
    public async Task DeconstructionDoesNotTreatAnUnrelatedReceiverAsThis()
    {
        const string source =
            "public class C { readonly System.Guid a; System.Guid b; public C(C other, System.Guid x) { (a, other.b) = (x, x); } }";
        var (_, lowered) = await LowerPublicConstructorAsync(source, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
    }

    [Test]
    public async Task UnmodeledStructPartialInitializersPreserveIndependentWrites()
    {
        var partialWithInit = await LowerPublicConstructorAsync(
            "public partial struct Split { public double A = 1.0; } public partial struct Split { public double B = 2.0; public Split() { } }",
            opaqueCalls: true
        );
        Assert.That(partialWithInit.Lowered.IsExact, Is.True, partialWithInit.Lowered.Classification.Abstention.ToString());
        var writes = partialWithInit.Lowered.Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrWriteInstruction>().Where(static write => write.Region == IrWriteRegion.Field).ToArray();
        Assert.That(writes, Has.Length.EqualTo(2));
        Assert.That(writes.All(static write => !write.IsFieldStore), Is.True);

        var overlapping = await LowerPublicConstructorAsync(
            """
            using System.Runtime.InteropServices;
            [StructLayout(LayoutKind.Explicit)]
            public partial struct Split { [FieldOffset(0)] public int A = 1; }
            public partial struct Split { [FieldOffset(0)] public int B = 2; public Split() { } }
            """,
            opaqueCalls: true
        );
        Assert.That(overlapping.Lowered.IsExact, Is.False);

        var refFieldWrite = await LowerPublicConstructorAsync(
            "public ref struct RefHolder { private ref int _slot; public RefHolder(ref int x) { _slot = ref x; _slot = 1; } }",
            opaqueCalls: true
        );
        Assert.That(refFieldWrite.Lowered.IsExact, Is.False);
    }

    [Test]
    public async Task UnmodeledStructChainedConstructorKeepsStrictAndOpaqueBoundaries()
    {
        const string source = """
            public readonly struct Pair
            {
                public double First { get; }
                public double Second { get; }
                public Pair(double x) : this(x, x) { }
                private Pair(double first, double second) { First = first; Second = second; }
            }
            """;
        var opaque = await LowerPublicConstructorAsync(source, opaqueCalls: true);
        Assert.That(opaque.Lowered.IsExact, Is.True, opaque.Lowered.Classification.Abstention.ToString());
        Assert.That(
            opaque.Lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(),
            Has.Exactly(1).Items
        );

        var strict = await LowerPublicConstructorAsync(source, opaqueCalls: false);
        Assert.That(strict.Lowered.IsExact, Is.False);
    }

    [Test]
    public async Task UnmodeledStructCallingInstanceMethodMarksSubsequentWritesObservable()
    {
        const string source = """
            public struct Checked
            {
                public double Value;
                public Checked(double value) { Touch(); Value = value; }
                private void Touch() { }
            }
            """;
        var (context, lowered) = await LowerPublicConstructorAsync(source, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var writes = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrWriteInstruction>()
            .ToArray();
        Assert.That(writes, Has.Length.EqualTo(1));
        Assert.That(IrWriteSites.IsObservable(context.Factory, writes[0]), Is.True);
    }

    [TestCase(
        "public class Base { public Base() { Init(); } protected virtual void Init() { } } "
            + "public sealed class Derived : Base { int x = 1; public Derived() { x = 2; } }",
        false,
        false
    )]
    [TestCase(
        "public class Base<T> { int seed = 1; public Base() { } } "
            + "public sealed class Derived : Base<int> { int x = 1; public Derived() { x = 2; } }",
        false,
        false
    )]
    [TestCase(
        "public class Base { static Base() { System.Console.WriteLine(); } public Base() { } } "
            + "public sealed class Derived : Base { int x = 1; public Derived() { x = 2; } }",
        true,
        false
    )]
    [TestCase(
        "public class Base { private static int s = System.Environment.ProcessorCount; public Base() { } } "
            + "public sealed class Derived : Base { int x = 1; public Derived() { x = 2; } }",
        true,
        true
    )]
    [TestCase(
        "public class Base { static Base() { System.Console.WriteLine(); } } "
            + "public sealed class Derived : Base { int x = 1; public Derived() { x = 2; } }",
        true,
        false
    )]
    [TestCase(
        "public class Base { private static int s = System.Environment.ProcessorCount; } "
            + "public sealed class Derived : Base { int x = 1; public Derived() { x = 2; } }",
        true,
        true
    )]
    [TestCase(
        "public class Base { public Base(int x = 0) { Init(); } protected virtual void Init() { } } "
            + "public sealed class Derived : Base { int x = 1; public Derived() { x = 2; } }",
        false,
        false
    )]
    [TestCase(
        "public class Base { public Base() { dynamic d = 1; d.Run(ref d); } } "
            + "public sealed class Derived : Base { int x = 1; public Derived() { x = 2; } }",
        false,
        false
    )]
    public async Task ImplicitBaseConstructorCallsLowerThroughOpaqueBoundaryWhenNeeded(
        string source,
        bool incompleteInitialization,
        bool uncheckedBeforeFieldInit
    )
    {
        ArgumentNullException.ThrowIfNull(source);

        var (context, lowered) = await LowerPublicConstructorAsync(source, opaqueCalls: true, typeName: "Derived");

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.EqualTo(!incompleteInitialization));
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.EqualTo(uncheckedBeforeFieldInit));

        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(context.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        var writes = instructions.OfType<IrWriteInstruction>().Where(static write => write.IsFieldStore).ToArray();
        Assert.That(writes, Has.Length.EqualTo(2));

        var receiver = context.Receiver!.Entry;
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
            receiver,
            context.Factory.CreateReferenceValue(context.Factory.GetVariableInfo(receiver).Type, new object())
        );
        foreach (var throws in new[] { false, true })
        {
            var executed = new List<IrInstruction>();
            var options = new IrProgramReplayOptions(_ => context.Factory.CreateBooleanValue(throws))
            {
                CompletedInstructionObserver = (instruction, _, _) =>
                {
                    if (instruction is IrCallInstruction or IrWriteInstruction)
                    {
                        executed.Add(instruction);
                    }
                }
            };
            var replay = new IrProgramInterpreter(context.Factory).Execute(
                lowered.Program,
                inputs,
                1000,
                options,
                TestContext.CurrentContext.CancellationToken
            );
            Assert.That(replay.Status, Is.EqualTo(throws ? IrProgramExecutionStatus.Exception : IrProgramExecutionStatus.Returned));
            Assert.That(
                executed,
                Is.EqualTo(throws ? new IrInstruction[] { writes[0], call } : new IrInstruction[] { writes[0], call, writes[1] })
            );
        }

        var strict = await LowerPublicConstructorAsync(source, opaqueCalls: false, typeName: "Derived");
        Assert.That(strict.Lowered.IsExact, Is.False);
    }

    [Test]
    public async Task PartialBaseInitializersRunBeforeTheDerivedBody()
    {
        const string source =
            "public partial class Base { int seed = 1; public Base() { } } public partial class Base { int other = 2; } "
            + "public sealed class Derived : Base { int x = 1; public Derived() { x = 2; } }";
        var (context, lowered) = await LowerPublicConstructorAsync(source, opaqueCalls: false, typeName: "Derived");
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        var stores = instructions.OfType<IrWriteInstruction>().Where(static write => write.IsFieldStore)
            .Select(write => context.Factory.GetOperationInfo(write.Operation).SourceSpan!.Start);
        Assert.That(stores, Is.EqualTo(new[] { "1; public Derived", "1; public Base", "2; } public sealed", "x = 2" }
            .Select(marker => source.IndexOf(marker, StringComparison.Ordinal))));
    }

    [Test]
    public async Task MetadataBaseWithDefaultInParameterLowersImplicitBaseCall()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        var library = CSharpCompilation.Create(
            "ExternalBase",
            [CSharpSyntaxTree.ParseText("public abstract class External { protected External(in System.Guid id = default) { } }")],
            TestMetadataReferences.Platform,
            options
        );
        using var image = new MemoryStream();
        CompilationAssert.EmitSucceeded(library.Emit(image, cancellationToken: token));
        var tree = CSharpSyntaxTree.ParseText(
            "public sealed class Derived : External { int x; public Derived() { x = 1; } }",
            new CSharpParseOptions(LanguageVersion.CSharp13),
            "Derived.cs"
        );
        var compilation = CSharpCompilation.Create(
            "Client",
            [tree],
            TestMetadataReferences.Platform.Append(MetadataReference.CreateFromImage(image.ToArray())),
            options
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(token)).DescendantNodes().OfType<ConstructorDeclarationSyntax>().Single();
        var target = model.GetDeclaredSymbol(syntax)!;
        var graph = SourceBodyGraphs.CreateGraph(syntax, target, model, token);
        Assert.That(graph, Is.Not.Null);

        var context = new TotalLoweringContext(new IrFactory(), target) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    private static async Task<(TotalLoweringContext Context, FrontendProgramLoweringResult Lowered)> LowerPublicConstructorAsync(
        string source,
        bool opaqueCalls,
        string? typeName = null
    )
    {
        ArgumentNullException.ThrowIfNull(source);
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), "Test.cs");
        var compilation = CSharpCompilation.Create(
            "UnmodeledStructAndConstructorBody",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var constructors = (await tree.GetRootAsync(token))
            .DescendantNodes()
            .OfType<ConstructorDeclarationSyntax>()
            .Where(constructor =>
                constructor.Modifiers.Any(SyntaxKind.PublicKeyword)
                && (typeName == null || constructor.Identifier.ValueText == typeName)
            )
            .ToArray();
        var syntax = constructors.Last();
        var target = model.GetDeclaredSymbol(syntax)!;
        var graph = SourceBodyGraphs.CreateGraph(syntax, target, model, token);
        Assert.That(graph, Is.Not.Null);
        var context = new TotalLoweringContext(new IrFactory(), target) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: opaqueCalls);
        return (context, lowered);
    }
}
