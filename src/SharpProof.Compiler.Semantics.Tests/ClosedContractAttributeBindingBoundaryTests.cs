using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Compiler.Semantics.Test;

[TestFixture]
public sealed class ClosedContractAttributeBindingBoundaryTests
{
    [Test]
    public async Task MetadataProjectionRejectsAnInvalidCompilerAttributeConstructorBeforeCreatingAValue()
    {
        var admitted = TestCompilation.Create(
            "InvalidAttributeConstructorProjection",
            "using SharpProof.Attributes; public static class Target { public static int Read([Positive] int value) => value; }"
        );
        var original = admitted.SyntaxTrees.Single();
        var invalid = original.WithChangedText(
            Microsoft.CodeAnalysis.Text.SourceText.From(
                (await original.GetTextAsync(TestContext.CurrentContext.CancellationToken))
                    .ToString()
                    .Replace("[Positive]", "[Positive(0)]", StringComparison.Ordinal)
            )
        );
        var compilation = admitted.ReplaceSyntaxTree(original, invalid);

        Assert.That(compilation.GetDiagnostics().Any(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.True);

        var target = compilation.GetTypeByMetadataName("Target")!.GetMembers("Read").OfType<IMethodSymbol>().Single();
        var parameter = target.Parameters.Single();
        var api = ContractApiSymbols.TryCreate(compilation)!;
        var attribute = parameter.GetAttributes().Single();

        Assert.That(
            ClosedContractAttributeValidator
                .Validate(attribute, parameter.Type, parameter.RefKind, api.Selections, includeUnsigned64: true)
                .IsValid,
            Is.True
        );

        var factory = new IrFactory();
        var bound = ClosedContractAttributeBinding.BindMetadataValueSites(
            factory,
            api.Selections,
            [
                new ContractMetadataValueSite(parameter, static () =>
                    throw new InvalidOperationException("Invalid attributes must not create an IR value.")
                ),
            ],
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(bound.Failure, Is.EqualTo(ContractBindingFailure.InvalidClosedAttribute));
    }

    // A closed attribute that names SharpProof's contract API but is not the one this compilation
    // resolved, here from a different assembly version, is neither ignored nor bound.
    [Test]
    public void ALookalikeClosedAttributeFailsTheBindingBeforeCreatingAValue()
    {
        var lookalike = CSharpCompilation.Create(
            "SharpProof.Attributes",
            [
                CSharpSyntaxTree.ParseText(
                    """
                    using System.Reflection;
                    [assembly: AssemblyVersion("2.0.0.0")]
                    namespace SharpProof.Attributes {
                        [System.AttributeUsage(System.AttributeTargets.Parameter)]
                        public sealed class PositiveAttribute : System.Attribute { }
                    }
                    """,
                    new CSharpParseOptions(LanguageVersion.CSharp12)
                ),
            ],
            WithoutContractApi,
            TestCompilation.CreateOptions(OutputKind.DynamicallyLinkedLibrary, NullableContextOptions.Enable)
        );
        using var image = new MemoryStream();

        Assert.That(lookalike.Emit(image).Success, Is.True);

        var consumer = CSharpCompilation.Create(
            "LookalikeConsumer",
            [
                CSharpSyntaxTree.ParseText(
                    "public static class Target { public static int Read([SharpProof.Attributes.Positive] int value) => value; }",
                    new CSharpParseOptions(LanguageVersion.CSharp12)
                ),
            ],
            WithoutContractApi.Add(
                MetadataReference.CreateFromImage(ImmutableArray.Create(image.GetBuffer(), 0, checked((int)image.Length)))
            ),
            TestCompilation.CreateOptions(OutputKind.DynamicallyLinkedLibrary, NullableContextOptions.Enable)
        );
        TestCompilation.AssertNoErrors(consumer);
        var parameter = consumer.GetTypeByMetadataName("Target")!.GetMembers("Read").OfType<IMethodSymbol>().Single().Parameters.Single();
        var attribute = parameter.GetAttributes().Single();
        var symbols = ContractSelectionInventory.ForCompilation(consumer);

        Assert.That(symbols.IsRejectedClosedContract(attribute), Is.True);

        var bound = ClosedContractAttributeBinding.BindValue(
            new IrFactory(),
            symbols,
            [attribute],
            parameter.Type,
            parameter.RefKind,
            static () => throw new InvalidOperationException("A rejected attribute must not create an IR value."),
            "value",
            BoundContractKind.Requires,
            static _ => throw new InvalidOperationException("A rejected attribute must not create an operation.")
        );

        Assert.That(bound.Failure, Is.EqualTo(ContractBindingFailure.InvalidClosedAttribute));
        Assert.That(bound.Clauses, Is.Empty);
    }

    private static ImmutableArray<MetadataReference> WithoutContractApi { get; } =
    [
        .. TestMetadataReferences.Platform.Where(static reference =>
            reference.Display is not { } display
            || !string.Equals(Path.GetFileNameWithoutExtension(display), "SharpProof.Attributes", StringComparison.OrdinalIgnoreCase)
        ),
    ];
}
