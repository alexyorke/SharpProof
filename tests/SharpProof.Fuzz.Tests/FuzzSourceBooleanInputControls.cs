using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Fuzz;

namespace SharpProof.Fuzz.Test;

[TestFixture]
public sealed class FuzzSourceBooleanInputControls
{
    private static readonly ImmutableArray<bool> FalsePair = [false, false];
    private const string Finite = "public static bool Target(bool left, bool right) => left || right;";
    private const string Partial = Finite + " public static bool NormalCompletion(bool left, bool right) => true;";

    [Test]
    public async Task ActualBooleanInputsPreserveAllFourClrAndInterpreterOutcomes()
    {
        await AssertActualBooleanParametersAsync(Finite, FalsePair, false);
        var positive = new GeneratedCSharpCase(GeneratedCSharpExpression.Boolean(true), 0, 0, true);
        var result = await FuzzRunner.ReplaySourceCasesAsync(
            [
                new(
                    positive,
                    Finite,
                    [false, false],
                    Partial,
                    [
                        [false, false],
                        [false, true],
                        [true, false],
                        [true, true],
                    ]
                ),
            ],
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Agreements, Is.EqualTo(1));
        Assert.That(result.Failures, Is.Empty);

        var observed = result.PartialResults.Single();

        Assert.That(observed.ScenarioCount, Is.EqualTo(4));
        Assert.That(observed.UndefinedCount, Is.Zero);
        Assert.That(observed.DefinedFalseCount, Is.EqualTo(1));
        Assert.That(observed.DefinedTrueCount, Is.EqualTo(3));
    }

    [Test]
    public async Task ActualSeventeenBooleanParametersRespectTheExistingFiniteDomainCap()
    {
        var names = Enumerable.Range(0, 17).Select(index => FormattableString.Invariant($"value{index}")).ToImmutableArray();
        var finite =
            "public static bool Target("
            + string.Join(", ", names.Select(name => "bool " + name))
            + ") => "
            + string.Join(" || ", names)
            + ";";
        var inputs = Enumerable.Repeat(false, names.Length).ToImmutableArray();
        await AssertActualBooleanParametersAsync(finite, inputs, false);
        var positive = new GeneratedCSharpCase(GeneratedCSharpExpression.Boolean(true), 0, 0, true);
        Func<Task> replay = async () =>
            await FuzzRunner.ReplaySourceCasesAsync(
                [
                    new(
                        positive,
                        finite,
                        inputs.Select(input => (object?)input).ToImmutableArray(),
                        Partial,
                        [
                            [false, false],
                        ]
                    ),
                ],
                cancellationToken: TestContext.CurrentContext.CancellationToken
            );

        await Assert.ThatAsync(
            replay,
            Throws
                .TypeOf<InvalidOperationException>()
                .With.Message.EqualTo("The finite source safety condition is not defined and true for every bounded assignment.")
        );
    }

    private static async Task AssertActualBooleanParametersAsync(string members, ImmutableArray<bool> inputs, bool expected)
    {
        if (inputs.IsDefault)
        {
            throw new ArgumentException("Array must be initialized.", nameof(inputs));
        }
        System.ArgumentNullException.ThrowIfNull(members);
        var tree = CSharpSyntaxTree.ParseText(
            "#nullable enable\npublic static class SharpProofSourceCampaignBoolean {\n" + members + "\n}\n",
            new CSharpParseOptions(LanguageVersion.CSharp12)
        );
        var compilation = CSharpCompilation.Create(
            "SharpProofSourceCampaignBoolean",
            [tree],
            TestMetadataReferences.SortedDistinctPlatform,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                checkOverflow: true,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );
        var emission = GeneratedCompilationEmitter.Emit(compilation, TestContext.CurrentContext.CancellationToken);
        using var image = emission.Image;
        Assert.That(emission.Emit.Success, Is.True, string.Join(Environment.NewLine, emission.Emit.Diagnostics));
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var symbol = compilation.GetSemanticModel(tree).GetDeclaredSymbol(method);
        Assert.That(symbol, Is.Not.Null);
        Assert.That(symbol!.IsStatic, Is.True);
        Assert.That(symbol.ReturnType.SpecialType, Is.EqualTo(SpecialType.System_Boolean));
        Assert.That(symbol.Parameters, Has.Length.EqualTo(inputs.Length));
        Assert.That(symbol.Parameters.All(parameter => parameter.Type.SpecialType == SpecialType.System_Boolean), Is.True);
        var context = new AssemblyLoadContext("SharpProofSourceCampaignBoolean", isCollectible: true);
        try
        {
            image.Position = 0;
            var runtime = context.LoadFromStream(image).GetType("SharpProofSourceCampaignBoolean");
            Assert.That(runtime, Is.Not.Null);
            var target = runtime!.GetMethod("Target", BindingFlags.Public | BindingFlags.Static);
            Assert.That(target, Is.Not.Null);
            Assert.That(target!.Invoke(null, inputs.Select(input => (object?)input).ToArray()), Is.EqualTo(expected));
        }
        finally
        {
            context.Unload();
        }
    }
}
