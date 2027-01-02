using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Frontend;
using SharpProof.Ir;

namespace SharpProof.Compiler.Semantics.Test;

[TestFixture]
public sealed class ClosedContractConstructorShapeTests
{
    [TestCase("[NonNull(5)]", "string", true)]
    [TestCase("[Positive(5)]", "int", true)]
    [TestCase("[NonNull]", "string", false)]
    [TestCase("[Positive]", "int", false)]
    [TestCase("[InRange(1L, 3L)]", "int", false)]
    [TestCase("[InRange(minimum: 1L, maximum: 3L)]", "int", false)]
    public void SourceClosedAttributesWithInvalidConstructorsAreRejected(string attribute, string typeSpelling, bool rejected)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        ArgumentNullException.ThrowIfNull(typeSpelling);
        var (compilation, method) = Compile(attribute, typeSpelling);
        var api = ContractApiSymbols.TryCreate(compilation)!;
        var parameter = method.Parameters.Single();
        var factory = new IrFactory();
        var variable = factory.CreateVariable("value", new RoslynTypeMapper(factory).GetTypeId(parameter.Type));
        var value = factory.Variable(variable);

        var result = ClosedContractAttributeBinding.BindValue(
            factory,
            api.Selections,
            parameter.GetAttributes(),
            parameter.Type,
            parameter.RefKind,
            () => value,
            parameter.Name,
            BoundContractKind.Requires,
            syntax => factory.CreateOperation("held")
        );

        Assert.That(
            result.Failure == ContractBindingFailure.InvalidClosedAttribute,
            Is.EqualTo(rejected),
            $"{attribute} on {typeSpelling}: failure={result.Failure} clauses={result.Clauses.Length}");
        Assert.That(result.Clauses.IsEmpty, Is.EqualTo(rejected));
    }

    private static (CSharpCompilation Compilation, IMethodSymbol Method) Compile(string attribute, string typeSpelling)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        ArgumentNullException.ThrowIfNull(typeSpelling);
        var source = $$"""
            #nullable enable
            using SharpProof.Attributes;
            public static class Target {
                public static void M({{attribute}} {{typeSpelling}} value) { }
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            "ClosedConstructorShape",
            [tree],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var method = (IMethodSymbol)compilation.GetTypeByMetadataName("Target")!.GetMembers("M").Single();
        return (compilation, method);
    }
}
