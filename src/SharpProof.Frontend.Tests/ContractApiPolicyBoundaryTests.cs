using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ContractApiPolicyBoundaryTests
{
    private const string ResultMethod = "public static T Result<T>() => throw new System.InvalidOperationException();";
    private const string OldMethod = "public static T Old<T>(T value) => value;";
    private const string RequiresMethod = "[System.Diagnostics.Conditional(ConditionalSymbol)] public static void Requires(bool condition) { }";

    [Test]
    public void OwnerWithoutEmbeddedContractsRejectsFileAndImage()
    {
        var policy = ContractApiPayloadPolicy.FromRuntimeOwner(typeof(ContractApiPolicyBoundaryTests).Assembly);
        Assert.That(policy.MatchesImagePayload(AttributesReference(), out var reason), Is.False);
        Assert.That(reason, Is.Null);
        Assert.That(policy.MatchesBoundFilePayload(AttributesPath, AttributesReference(), out reason), Is.False);
        Assert.That(reason, Is.Null);
    }

    [Test]
    public void ActualRuntimeOwnerAcceptsItsFileAndImage()
    {
        var policy = ActualPolicy();
        Assert.That(policy.ExpectedAssemblyVersion, Is.EqualTo(typeof(ContractApiIdentityResolver).Assembly.GetName().Version));
        AssertPayloadAccepted(policy);
    }

    [TestCase("net35")]
    [TestCase("net40")]
    [TestCase("net45")]
    [TestCase("netstandard2.0")]
    [TestCase("net8.0")]
    public void EmbeddedContractMatchesTheBuiltFileAndImage(string framework)
    {
        var owner = typeof(ContractApiIdentityResolver).Assembly;
        var configuration = owner.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var path = Path.Combine(TestRepository.FindRoot(), "src", "SharpProof.Attributes", "bin",
            configuration, framework, "SharpProof.Attributes.dll");
        using var resource = owner.GetManifestResourceStream($"SharpProof.Attributes.{framework}.dll");
        Assert.That(resource, Is.Not.Null);
        var bytes = File.ReadAllBytes(path);
        Assert.That(SHA256.HashData(resource!), Is.EqualTo(SHA256.HashData(bytes)));
        var policy = ActualPolicy();
        var image = MetadataReference.CreateFromImage(bytes);
        Assert.That(policy.MatchesImagePayload(image, out var reason), Is.True);
        Assert.That(reason, Is.Null);
        Assert.That(policy.MatchesBoundFilePayload(path, image, out reason), Is.True);
        Assert.That(reason, Is.Null);
    }

    [Test]
    public void GenuineNetmoduleIsRejectedAsAnAssemblyImage()
    {
        var image = Emit("public static class StandaloneModule { }", OutputKind.NetModule);
        var reference = MetadataReference.CreateFromImage(image, properties: MetadataReferenceProperties.Module);
        Assert.That(reference.GetMetadata(), Is.InstanceOf<ModuleMetadata>());
        Assert.That(ActualPolicy().MatchesImagePayload(reference, out var reason), Is.False);
        Assert.That(reason, Is.Null);
    }

    [Test]
    public void GenuineNativePeIsAReadableUnsupportedPayload()
    {
        var nativePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "libz3.dll");
        using (var stream = File.OpenRead(nativePath))
        using (var reader = new PEReader(stream))
        {
            Assert.That(reader.HasMetadata, Is.False);
        }
        var bound = AttributesReference();
        Assert.That(bound.FilePath, Is.Null);
        Assert.That(bound.GetMetadata(), Is.InstanceOf<AssemblyMetadata>());
        Assert.That(ActualPolicy().MatchesBoundFilePayload(nativePath, bound, out var reason), Is.False);
        Assert.That(reason, Is.Null, "A real native PE is readable and incompatible, rather than an I/O failure.");
    }

    [Test]
    public void DifferentRealBoundImageRejectsTheReadableFile()
    {
        var other = MetadataReference.CreateFromImage(File.ReadAllBytes(typeof(Compilation).Assembly.Location));
        Assert.That(AttributesMvid(), Is.Not.EqualTo(OtherAssemblyMvid()));
        Assert.That(ActualPolicy().MatchesBoundFilePayload(AttributesPath, other, out var reason), Is.False);
        Assert.That(reason, Is.Null);
    }

    [Test]
    public void ChangedFileWithTheSameModuleIdIsRejected()
    {
        using var temporary = new TempDirectory("SharpProofPayloadPolicy-");
        var changed = Path.Combine(temporary.FullName, "SharpProof.Attributes.dll");
        File.Copy(AttributesPath, changed);
        File.AppendAllText(changed, "extra bytes");
        Assert.That(ModuleVersionId(changed), Is.EqualTo(AttributesMvid()));
        Assert.That(ActualPolicy().MatchesBoundFilePayload(changed, AttributesReference(), out var reason), Is.False);
        Assert.That(reason, Is.Null);
    }

    [Test]
    public void AbsentFilePreservesTheUnreadableReason()
    {
        using var temporary = new TempDirectory("SharpProofPayloadPolicy-");
        var missing = Path.Combine(temporary.FullName, "absent.dll");
        Assert.That(ActualPolicy().MatchesBoundFilePayload(missing, AttributesReference(), out var reason), Is.False);
        Assert.That(reason, Is.Not.Null.And.Not.Empty);
    }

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
        AssertShape("public static T Result<T>() where T : class => throw new System.InvalidOperationException();",
            OldMethod, RequiresMethod, accepted: false);
    }

    [Test]
    public void RefIdentityParameterShapeIsRejected()
    {
        AssertShape(ResultMethod, "public static T Old<T>(ref T value) => value;", RequiresMethod, accepted: false);
    }

    [Test]
    public void InternalIdentityMethodShapeIsRejected()
    {
        AssertShape("internal static T Result<T>() => throw new System.InvalidOperationException();",
            OldMethod, RequiresMethod, accepted: false);
    }

    [Test]
    public void DistinctResultOverloadsAreRejected()
    {
        AssertShape(ResultMethod + " public static T Result<T>(int unused) => throw new System.InvalidOperationException();",
            OldMethod, RequiresMethod, accepted: false);
    }

    [Test]
    public void DistinctClauseOverloadsAreRejected()
    {
        AssertShape(ResultMethod, OldMethod,
            RequiresMethod + " [System.Diagnostics.Conditional(ConditionalSymbol)] public static void Requires(object condition) { }",
            accepted: false);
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
    public void ResolverStillAcceptsTheShippedAssembly()
    {
        var reference = AttributesReference();
        var consumer = Consumer(reference);
        var resolver = ContractApiIdentityResolver.ForCompilation(consumer);
        Assert.That(resolver.Contract, Is.Not.Null);
        Assert.That(resolver.ResolveAttribute(ContractApiMetadata.NonNull), Is.Not.Null);
        Assert.That(resolver.UnreadableContractApiReason, Is.Null);
        Assert.That(ContractApiIdentityResolver.ForCompilation(consumer), Is.SameAs(resolver));
    }

    private static string AttributesPath => typeof(SharpProof.Attributes.Contract).Assembly.Location;
    private static ContractApiPayloadPolicy ActualPolicy()
    {
        return ContractApiPayloadPolicy.FromRuntimeOwner(typeof(ContractApiIdentityResolver).Assembly);
    }

    private static PortableExecutableReference AttributesReference()
    {
        return MetadataReference.CreateFromImage(File.ReadAllBytes(AttributesPath));
    }

    private static string AttributesMvid()
    {
        return ModuleVersionId(AttributesPath);
    }

    private static string OtherAssemblyMvid()
    {
        return ModuleVersionId(typeof(Compilation).Assembly.Location);
    }

    private static string ModuleVersionId(string path)
    {
        System.ArgumentNullException.ThrowIfNull(path);
        using var stream = File.OpenRead(path);
        using var reader = new PEReader(stream);
        var metadata = reader.GetMetadataReader();
        return metadata.GetGuid(metadata.GetModuleDefinition().Mvid).ToString("D");
    }

    private static CSharpCompilation Consumer(PortableExecutableReference reference)
    {
        System.ArgumentNullException.ThrowIfNull(reference);
        return CSharpCompilation.Create("ContractPolicyConsumer", references: TestMetadataReferences.WithoutSharpProof.Add(reference),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static void AssertPayloadAccepted(ContractApiPayloadPolicy policy)
    {
        System.ArgumentNullException.ThrowIfNull(policy);
        var image = AttributesReference();
        var consumer = Consumer(image);
        var assembly = consumer.GetTypeByMetadataName(ContractApiMetadata.Contract)!.ContainingAssembly;
        Assert.That(policy.HasTrustedPayload(consumer, assembly, out var reason), Is.True);
        Assert.That(reason, Is.Null);
        Assert.That(policy.MatchesBoundFilePayload(AttributesPath, image, out reason), Is.True);
        Assert.That(reason, Is.Null);
        var fileConsumer = Consumer(MetadataReference.CreateFromFile(AttributesPath));
        var fileAssembly = fileConsumer.GetTypeByMetadataName(ContractApiMetadata.Contract)!.ContainingAssembly;
        Assert.That(policy.HasTrustedPayload(fileConsumer, fileAssembly, out reason), Is.True);
        Assert.That(reason, Is.Null);
    }

    private static ImmutableArray<byte> Emit(string source, OutputKind kind = OutputKind.DynamicallyLinkedLibrary)
    {
        System.ArgumentNullException.ThrowIfNull(source);
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12),
            path: "contract-policy-evidence.cs");
        var compilation = CSharpCompilation.Create("ContractPolicyEvidence_" + Guid.NewGuid().ToString("N"),
            [tree], TestMetadataReferences.Platform,
            new CSharpCompilationOptions(kind, optimizationLevel: OptimizationLevel.Release));
        var errors = compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToImmutableArray();
        Assert.That(errors, Is.Empty, string.Join(Environment.NewLine, errors.Select(error => error.ToString())));
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        Assert.That(emitted.Success, Is.True, string.Join(Environment.NewLine, emitted.Diagnostics));
        Assert.That(emitted.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        return ImmutableArray.Create<byte>(image.GetBuffer().AsSpan(0, checked((int)image.Length)));
    }

    private static CSharpCompilation ShapeConsumer(string source)
    {
        System.ArgumentNullException.ThrowIfNull(source);
        return CSharpCompilation.Create("ContractShapeConsumer",
            references: TestMetadataReferences.WithoutSharpProof.Add(MetadataReference.CreateFromImage(Emit(source))),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static ContractApiShapeValidator ShapeValidator(Compilation compilation)
    {
        System.ArgumentNullException.ThrowIfNull(compilation);
        // These fixtures resolve ConditionalAttribute from metadata, so no attributes-assembly reader is needed.
        return new(compilation.GetTypeByMetadataName(ContractApiMetadata.ConditionalAttribute), new ContractApiMetadataNameMatcher(), null);
    }

    private static void AssertShape(string result, string old, string requires, bool accepted)
    {
        System.ArgumentNullException.ThrowIfNull(requires);
        System.ArgumentNullException.ThrowIfNull(old);
        System.ArgumentNullException.ThrowIfNull(result);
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
        System.ArgumentNullException.ThrowIfNull(namespaceName);
        System.ArgumentNullException.ThrowIfNull(requires);
        System.ArgumentNullException.ThrowIfNull(old);
        System.ArgumentNullException.ThrowIfNull(result);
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
