using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ContractApiPolicyBoundaryTests
{
    private const string ResultMethod = "public static T Result<T>() => throw new System.InvalidOperationException();";
    private const string OldMethod = "public static T Old<T>(T value) => value;";
    private const string RequiresMethod =
        "[System.Diagnostics.Conditional(ConditionalSymbol)] public static void Requires(bool condition) { }";

    [Test]
    public void GenuineCompatibleApiShapeIsAccepted()
    {
        AssertShape(ResultMethod, OldMethod, RequiresMethod, accepted: true);
    }

    [Test]
    public void NongenericResultShapeIsRejected()
    {
        AssertShape("public static int Result() => 0;", OldMethod, RequiresMethod, accepted: false);
    }

    [Test]
    public void NonIdentityReturnShapeIsRejected()
    {
        AssertShape("public static int Result<T>() => 0;", OldMethod, RequiresMethod, accepted: false);
    }

    [Test]
    public void ConstrainedIdentityShapeIsRejected()
    {
        AssertShape(
            "public static T Result<T>() where T : class => throw new System.InvalidOperationException();",
            OldMethod,
            RequiresMethod,
            accepted: false
        );
    }

    [Test]
    public void RefIdentityParameterShapeIsRejected()
    {
        AssertShape(ResultMethod, "public static T Old<T>(ref T value) => value;", RequiresMethod, accepted: false);
    }

    [Test]
    public void InternalIdentityMethodShapeIsRejected()
    {
        AssertShape(
            "internal static T Result<T>() => throw new System.InvalidOperationException();",
            OldMethod,
            RequiresMethod,
            accepted: false
        );
    }

    [Test]
    public void ExtraResultOverloadDoesNotRejectMatchingIdentity()
    {
        AssertShape(
            ResultMethod + " public static T Result<T>(int unused) => throw new System.InvalidOperationException();",
            OldMethod,
            RequiresMethod,
            accepted: true
        );
    }

    [Test]
    public void MissingParameterlessResultIsRejected()
    {
        AssertShape(
            "public static T Result<T>(int unused) => throw new System.InvalidOperationException();",
            OldMethod,
            RequiresMethod,
            accepted: false
        );
    }

    [Test]
    public void ExtraClauseOverloadDoesNotRejectMatchingClause()
    {
        AssertShape(
            ResultMethod,
            OldMethod,
            RequiresMethod + " [System.Diagnostics.Conditional(ConditionalSymbol)] public static void Requires(object condition) { }",
            accepted: true
        );
    }

    [Test]
    public void ExtraParameterlessClauseOverloadDoesNotRejectMatchingClause()
    {
        AssertShape(
            ResultMethod,
            OldMethod,
            RequiresMethod + " public static void Requires() { }",
            accepted: true
        );
    }

    [Test]
    public void ObjectOnlyClauseIsRejected()
    {
        AssertShape(
            ResultMethod,
            OldMethod,
            "[System.Diagnostics.Conditional(ConditionalSymbol)] public static void Requires(object condition) { }",
            accepted: false
        );
    }

    [Test]
    public void AClauseWithoutTheConditionalAttributeIsRejected()
    {
        AssertShape(ResultMethod, OldMethod, "public static void Requires(bool condition) { }", accepted: false);
    }

    [Test]
    public void ShapeAcceptanceDoesNotGrantAssemblyTrust()
    {
        var consumer = ShapeConsumer(ShapeSource(ResultMethod, OldMethod, RequiresMethod, "SharpProof.Attributes"));
        var contract = consumer.GetTypeByMetadataName(ContractApiMetadata.Contract)!;

        Assert.That(contract, Is.Not.Null);
        Assert.That(ShapeValidator(consumer).TryResolve(contract), Is.Not.Null);
        Assert.That(contract.ContainingAssembly.Name, Does.StartWith("ContractPolicyEvidence_"));
        Assert.That(ContractApiIdentityResolver.ForCompilation(consumer).Contract, Is.Null);
    }

    [Test]
    public async Task ResolverStillAcceptsTheShippedAssembly()
    {
        var reference = await AttributesReferenceAsync();
        var consumer = Consumer(reference);
        var resolver = ContractApiIdentityResolver.ForCompilation(consumer);

        Assert.That(resolver.Contract, Is.Not.Null);
        Assert.That(resolver.ResolveAttribute(ContractApiMetadata.NonNull), Is.Not.Null);
        Assert.That(resolver.UnreadableContractApiReason, Is.Null);
        Assert.That(ContractApiIdentityResolver.ForCompilation(consumer), Is.SameAs(resolver));
    }

    private static string AttributesPath => typeof(SharpProof.Attributes.Contract).Assembly.Location;

    private static async Task<PortableExecutableReference> AttributesReferenceAsync()
    {
        return MetadataReference.CreateFromImage(
            await File.ReadAllBytesAsync(AttributesPath, TestContext.CurrentContext.CancellationToken)
        );
    }

    private static CSharpCompilation Consumer(PortableExecutableReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return CSharpCompilation.Create(
            "ContractPolicyConsumer",
            references: TestMetadataReferences.WithoutSharpProof.Add(reference),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
    }

    private static ImmutableArray<byte> Emit(string source, OutputKind kind = OutputKind.DynamicallyLinkedLibrary)
    {
        ArgumentNullException.ThrowIfNull(source);
        var tree = CSharpSyntaxTree.ParseText(
            source,
            new CSharpParseOptions(LanguageVersion.CSharp12),
            path: "contract-policy-evidence.cs"
        );
        var compilation = CSharpCompilation.Create(
            "ContractPolicyEvidence_" + Guid.NewGuid().ToString("N"),
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(kind, optimizationLevel: OptimizationLevel.Release)
        );
        var errors = compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToImmutableArray();
        Assert.That(errors, Is.Empty, string.Join(Environment.NewLine, errors.Select(error => error.ToString())));
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        CompilationAssert.EmitSucceeded(emitted);
        Assert.That(emitted.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        return ImmutableArray.Create<byte>(image.GetBuffer().AsSpan(0, checked((int)image.Length)));
    }

    private static CSharpCompilation ShapeConsumer(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return CSharpCompilation.Create(
            "ContractShapeConsumer",
            references: TestMetadataReferences.WithoutSharpProof.Add(MetadataReference.CreateFromImage(Emit(source))),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
    }

    private static ContractApiShapeValidator ShapeValidator(Compilation compilation)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        return new(compilation.GetTypeByMetadataName(ContractApiMetadata.ConditionalAttribute), null);
    }

    private static void AssertShape(string result, string old, string requires, bool accepted)
    {
        ArgumentNullException.ThrowIfNull(requires);
        ArgumentNullException.ThrowIfNull(old);
        ArgumentNullException.ThrowIfNull(result);
        var compilation = ShapeConsumer(ShapeSource(result, old, requires));
        var contract = compilation.GetTypeByMetadataName("Fixture.Contract")!;
        Assert.That(contract.Locations.All(location => location.IsInMetadata), Is.True);
        var shape = ShapeValidator(compilation).TryResolve(contract);
        Assert.That(shape.HasValue, Is.EqualTo(accepted));
        if (accepted)
        {
            Assert.That(shape!.Value.Result.Name, Is.EqualTo("Result"));
            Assert.That(shape.Value.Old.Name, Is.EqualTo("Old"));
        }
    }

    private static string ShapeSource(string result, string old, string requires, string namespaceName = "Fixture")
    {
        ArgumentNullException.ThrowIfNull(namespaceName);
        ArgumentNullException.ThrowIfNull(requires);
        ArgumentNullException.ThrowIfNull(old);
        ArgumentNullException.ThrowIfNull(result);
        return $$"""
            namespace {{namespaceName}}
            {
                public static class Contract
                {
                    public const string ConditionalSymbol = "SHARPPROOF_CONTRACTS";
                    {{requires}}
                    [System.Diagnostics.Conditional(ConditionalSymbol)] public static void Ensures(bool condition) { }
                    [System.Diagnostics.Conditional(ConditionalSymbol)] public static void Assume(bool condition) { }
                    {{result}}
                    {{old}}
                }
            }
            """;
    }
}
