using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// Independent constant and default stores commute across partial declarations.
// Only one part may contain potentially effectful evaluations.
[TestFixture]
public sealed class PartialStructConstructorInitializerTests
{
    [Test]
    public async Task TwoPurePartsLowerExactlyWithBothInitializers()
    {
        const string source =
            "public partial struct C { public int A = 1; } "
            + "public partial struct C { public int B = 2; public C() { } }";

        var (context, lowered) = await LowerConstructorAsync(source);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        AssertFinalFieldValues(context, lowered, source, ("= 1", 1), ("= 2", 2));
    }

    [Test]
    public async Task PurePartsWithAnEmptyPartAndAutoPropertyLowerExactly()
    {
        const string source =
            "public partial struct C { public int A = 1; } "
            + "public partial struct C { private static int Seed() => 0; } "
            + "public partial struct C { public int B = default; public int P { get; } = 3; public C() { } }";

        var (context, lowered) = await LowerConstructorAsync(source);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        AssertFinalFieldValues(context, lowered, source, ("= 1", 1), ("= default", 0), ("= 3", 3));
    }

    [Test]
    public async Task ReadonlyFieldsInPurePartsLowerExactly()
    {
        const string source =
            "public partial struct C { public readonly int A = 1; } "
            + "public partial struct C { public readonly int B = 2; public C() { } }";

        var (context, lowered) = await LowerConstructorAsync(source);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        AssertFinalFieldValues(context, lowered, source, ("= 1", 1), ("= 2", 2));
    }

    [Test]
    public async Task MultiVariablePartPlusPurePartLowersExactly()
    {
        const string source =
            "public partial struct C { public int A = 1, B = 2; } "
            + "public partial struct C { public int D = 3; public C() { } }";

        var (context, lowered) = await LowerConstructorAsync(source);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        AssertFinalFieldValues(context, lowered, source, ("= 1", 1), ("= 2", 2), ("= 3", 3));
    }

    [Test]
    public async Task EffectfulPartMixedWithPurePartPreservesBothValues()
    {
        const string source =
            "public partial struct C { public int A = Seed(); public static int Seed() => 1; } "
            + "public partial struct C { public int B = 2; public C() { } }";

        var (context, lowered) = await LowerConstructorAsync(source);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        AssertFinalFieldValues(context, lowered, source, ("= Seed()", 1), ("= 2", 2));
    }

    [TestCase("Seed()")]
    [TestCase("default(dynamic)")]
    public async Task TwoEffectfulPartsStillAbstain(string secondInitializer)
    {
        ArgumentNullException.ThrowIfNull(secondInitializer);
        var source =
            "public partial struct C { public int A = Seed(); public static int Seed() => 1; } "
            + "public partial struct C { public int B = " + secondInitializer + "; public C() { } }";

        var (_, lowered) = await LowerConstructorAsync(source);

        Assert.That(lowered.IsExact, Is.False);
    }

    private static void AssertFinalFieldValues(
        TotalLoweringContext context,
        FrontendProgramLoweringResult lowered,
        string source,
        params (string Marker, int Expected)[] expected)
    {
        var factory = context.Factory;
        var receiver = context.Receiver!.Entry;
        var instance = new object();
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
            receiver,
            factory.CreateReferenceValue(factory.GetVariableInfo(receiver).Type, instance)
        );
        var writes = ImmutableArray.CreateBuilder<IrWriteInstruction>();
        var replay = new IrProgramInterpreter(factory).Execute(
            lowered.Program,
            inputs,
            1000,
            new IrProgramReplayOptions(static _ => null) { WriteObserver = writes.Add },
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        Assert.That(replay.ConsumedApproximation, Is.False);
        var fieldStores = writes.Where(static write => write.IsFieldStore).ToArray();
        // Struct defaults plus one store per initializer.
        Assert.That(fieldStores, Has.Length.EqualTo(expected.Length * 2));

        var lastWriteByField = new Dictionary<IrMemberId, IrWriteInstruction>();
        foreach (var write in fieldStores)
        {
            lastWriteByField[write.Field!.Value] = write;
        }

        foreach (var (marker, value) in expected)
        {
            // The store site span is the initializer value itself ("= 1" -> "1").
            var span = source.IndexOf(marker, StringComparison.Ordinal) + 2;
            var write = fieldStores.Last(candidate =>
            {
                var candidateSpan = factory.GetOperationInfo(candidate.Operation).SourceSpan!;
                return candidateSpan.Start <= span && span < candidateSpan.Start + candidateSpan.Length;
            });
            Assert.That(lastWriteByField[write.Field!.Value], Is.SameAs(write));
            Assert.That(replay.Heap!.Fields[(instance, write.Field!.Value)].Integer, Is.EqualTo(value));
        }
    }

    private static async Task<(TotalLoweringContext Context, FrontendProgramLoweringResult Lowered)> LowerConstructorAsync(
        string source
    )
    {
        ArgumentNullException.ThrowIfNull(source);

        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), "C.cs");
        var compilation = CSharpCompilation.Create(
            "PartialStructConstructor",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<ConstructorDeclarationSyntax>()
            .Single(constructor => constructor.Identifier.ValueText == "C");
        var target = model.GetDeclaredSymbol(syntax)!;
        var graph = SourceBodyGraphs.CreateGraph(syntax, target, model, TestContext.CurrentContext.CancellationToken);
        Assert.That(graph, Is.Not.Null);
        var context = new TotalLoweringContext(new IrFactory(), target);
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(
            graph!,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
        return (context, lowered);
    }
}
