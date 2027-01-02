using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ContractApiIdentityResolverTests
{
    [Test]
    public async Task ConcurrentResolutionRetainsOneCompilationOwnerAndAllAttributeResults()
    {
        var compilation = CreateConsumer(MetadataReference.CreateFromFile(typeof(SharpProof.Attributes.Contract).Assembly.Location));
        var names = ContractApiMetadata.AttributeMetadataNames;
        var results = (
            await Task.WhenAll(
                Enumerable
                    .Range(0, 64)
                    .Select(_ =>
                        Task.Run(
                            () =>
                            {
                                var resolver = ContractApiIdentityResolver.ForCompilation(compilation);
                                return (
                                    Resolver: resolver,
                                    Symbols: names.Select(name => resolver.ResolveAttribute(name)).ToImmutableArray()
                                );
                            },
                            TestContext.CurrentContext.CancellationToken
                        )
                    )
            )
        ).ToImmutableArray();
        var owner = ContractApiIdentityResolver.ForCompilation(compilation);
        var expected = names.Select(name => owner.ResolveAttribute(name)).ToImmutableArray();
        foreach (var result in results)
        {
            Assert.That(result.Resolver, Is.SameAs(owner));
            Assert.That(result.Symbols, Is.EqualTo(expected));
        }
    }

    [Test]
    public void FileReferenceResolvesContractAndAttributes()
    {
        var assembly = typeof(SharpProof.Attributes.Contract).Assembly;
        var reference = MetadataReference.CreateFromFile(assembly.Location);
        var resolver = ContractApiIdentityResolver.ForCompilation(CreateConsumer(reference));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolver.Contract, Is.Not.Null);
            Assert.That(resolver.ResolveAttribute(ContractApiMetadata.NonNull), Is.Not.Null);
        }
    }

    [Test]
    public async Task ExactInMemoryPackagePayloadIsAccepted()
    {
        var assembly = typeof(SharpProof.Attributes.Contract).Assembly;
        var reference = MetadataReference.CreateFromImage(
            await File.ReadAllBytesAsync(assembly.Location, TestContext.CurrentContext.CancellationToken)
        );
        var resolver = ContractApiIdentityResolver.ForCompilation(CreateConsumer(reference));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reference.FilePath, Is.Null);
            Assert.That(resolver.Contract, Is.Not.Null);
            Assert.That(resolver.ResolveAttribute(ContractApiMetadata.NonNull), Is.Not.Null);
        }
    }

    [Test]
    public void DuplicateAuthenticReferenceViewsRemainAccepted()
    {
        var assembly = typeof(SharpProof.Attributes.Contract).Assembly;
        var reference = MetadataReference.CreateFromFile(assembly.Location);
        var resolver = ContractApiIdentityResolver.ForCompilation(CreateConsumer(reference, duplicateReference: true));

        Assert.That(resolver.Contract, Is.Not.Null);
    }

    [Test]
    public void CompatibleContractMetadataDoesNotRequireAnEmbeddedCopy()
    {
        var reference = MetadataReference.CreateFromImage(EmitContractImage(validContractShape: true));
        var resolver = ContractApiIdentityResolver.ForCompilation(CreateConsumer(reference));

        Assert.That(resolver.Contract, Is.Not.Null);
        Assert.That(resolver.ResolveAttribute(ContractApiMetadata.NonNull), Is.Not.Null);
    }

    [TestCase("2.9.9.9", null)]
    [TestCase(null, "de")]
    public void VersionOrCultureSkewedCompatibleContractMetadataIsAccepted(string? version, string? culture)
    {
        var reference = MetadataReference.CreateFromImage(EmitContractImage(validContractShape: true, version, culture));
        var resolver = ContractApiIdentityResolver.ForCompilation(CreateConsumer(reference));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolver.Contract, Is.Not.Null);
            Assert.That(resolver.Result, Is.Not.Null);
            Assert.That(resolver.Old, Is.Not.Null);
            Assert.That(resolver.ResolveAttribute(ContractApiMetadata.NonNull), Is.Not.Null);
        }
    }

    [Test]
    public void FarFutureVersionContractMetadataIsRejected()
    {
        var reference = MetadataReference.CreateFromImage(EmitContractImage(validContractShape: true, "9.0.0.0"));
        var resolver = ContractApiIdentityResolver.ForCompilation(CreateConsumer(reference));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolver.Contract, Is.Null);
            Assert.That(resolver.ResolveAttribute(ContractApiMetadata.NonNull), Is.Null);
        }
    }

    [Test]
    public void VersionSkewedInvalidContractShapeIsStillRejected()
    {
        var reference = MetadataReference.CreateFromImage(EmitContractImage(validContractShape: false, "9.9.9.9"));
        var resolver = ContractApiIdentityResolver.ForCompilation(CreateConsumer(reference));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolver.Contract, Is.Null);
            Assert.That(resolver.Result, Is.Null);
            Assert.That(resolver.ResolveAttribute(ContractApiMetadata.NonNull), Is.Null);
        }
    }

    [Test]
    public async Task InvalidContractShapeRejectsSamePackageAttributes()
    {
        using var temporary = new TempDirectory("SharpProof.Frontend.Test-");
        var path = Path.Combine(temporary.FullName, "SharpProof.Attributes.dll");
        await File.WriteAllBytesAsync(
            path,
            EmitContractImage(validContractShape: false).ToArray(),
            TestContext.CurrentContext.CancellationToken
        );
        var reference = MetadataReference.CreateFromFile(path);
        var compilation = CreateConsumer(reference);
        var resolver = ContractApiIdentityResolver.ForCompilation(compilation);
        var method = compilation.GetTypeByMetadataName("Target")!.GetMembers("Read").OfType<IMethodSymbol>().Single();
        var attributes = method
            .GetAttributes()
            .Concat(method.Parameters.SelectMany(static parameter => parameter.GetAttributes()))
            .Concat(method.GetReturnTypeAttributes())
            .ToImmutableArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolver.Contract, Is.Null);
            Assert.That(resolver.ResolveAttribute(ContractApiMetadata.NonNull), Is.Null);
            Assert.That(resolver.ResolveAttribute(ContractApiMetadata.Positive), Is.Null);
            Assert.That(resolver.ResolveAttribute(ContractApiMetadata.InRange), Is.Null);
            Assert.That(resolver.ResolveAttribute(ContractApiMetadata.EffectContract), Is.Null);
            Assert.That(resolver.ResolveAttribute(ContractApiMetadata.Trusted), Is.Null);
        }

        var rejected = attributes.Select(attribute =>
        {
            ArgumentNullException.ThrowIfNull(attribute);
            Assert.That(resolver.TryGetRejectedAttributeMetadataName(attribute, out var metadataName), Is.True);
            return metadataName;
        });

        Assert.That(
            rejected,
            Is.EquivalentTo(
                ImmutableArray.Create(
                    ContractApiMetadata.Trusted,
                    ContractApiMetadata.EffectContract,
                    ContractApiMetadata.NonNull,
                    ContractApiMetadata.Positive,
                    ContractApiMetadata.InRange,
                    ContractApiMetadata.NonNull
                )
            )
        );
    }

    private static CSharpCompilation CreateConsumer(PortableExecutableReference contractReference, bool duplicateReference = false)
    {
        ArgumentNullException.ThrowIfNull(contractReference);
        var tree = CSharpSyntaxTree.ParseText(
            """
            public static class Target {
                [SharpProof.Attributes.SharpProofTrusted("reviewed")]
                [SharpProof.Attributes.EffectContract(
                    SharpProof.Attributes.SharpProofEffect.None,
                    Complete = true)]
                [return: SharpProof.Attributes.NonNull]
                public static string Read(
                    [SharpProof.Attributes.NonNull] string text,
                    [SharpProof.Attributes.Positive] int positive,
                    [SharpProof.Attributes.InRange(1, 5)] int range) =>
                    text;
            }
            """,
            new CSharpParseOptions(LanguageVersion.CSharp12),
            "Consumer.cs"
        );
        var compilation = CSharpCompilation.Create(
            "MalformedContractConsumer",
            [tree],
            duplicateReference
                ? TestMetadataReferences.WithoutSharpProof.Add(contractReference).Add(contractReference)
                : TestMetadataReferences.WithoutSharpProof.Add(contractReference),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        CompilationAssert.NoErrors(compilation);
        return compilation;
    }

    private static ImmutableArray<byte> EmitContractImage(bool validContractShape, string? version = null, string? culture = null)
    {
        version ??= (typeof(ContractApiIdentityResolver).Assembly.GetName().Version
            ?? throw new InvalidOperationException("SharpProof.Frontend has no assembly version.")).ToString();
        var conditional = validContractShape
            ? """
                [System.Diagnostics.Conditional(
                    ConditionalSymbol)]
                """
            : string.Empty;
        var cultureAttribute = culture == null ? string.Empty : "[assembly: AssemblyCulture(\"" + culture + "\")]";
        var source = $$"""
            using System.Reflection;

            [assembly: AssemblyVersion("{{version}}")]
            {{cultureAttribute}}

            namespace SharpProof.Attributes {
                public static class Contract {
                    public const string ConditionalSymbol =
                        "{{SharpProof.Attributes.Contract.ConditionalSymbol}}";

                    {{conditional}}
                    public static void Requires(bool condition) {
                    }

                    {{conditional}}
                    public static void Ensures(bool condition) {
                    }

                    {{conditional}}
                    public static void Assume(bool condition) {
                    }

                    public static T Result<T>() => default!;
                    public static T Old<T>(T value) => value;
                }

                public enum SharpProofEffect {
                    None = 0
                }

                [System.AttributeUsage(
                    System.AttributeTargets.Parameter |
                    System.AttributeTargets.ReturnValue)]
                public sealed class NonNullAttribute : System.Attribute {
                }

                [System.AttributeUsage(
                    System.AttributeTargets.Parameter |
                    System.AttributeTargets.ReturnValue)]
                public sealed class PositiveAttribute : System.Attribute {
                }

                [System.AttributeUsage(
                    System.AttributeTargets.Parameter |
                    System.AttributeTargets.ReturnValue)]
                public sealed class InRangeAttribute : System.Attribute {
                    public InRangeAttribute(
                        long minimum,
                        long maximum) {
                    }
                }

                [System.AttributeUsage(System.AttributeTargets.Method)]
                public sealed class EffectContractAttribute :
                    System.Attribute {
                    public EffectContractAttribute(
                        SharpProofEffect effects) {
                    }

                    public bool Complete {
                        get;
                        set;
                    }
                }

                [System.AttributeUsage(System.AttributeTargets.Method)]
                public sealed class SharpProofTrustedAttribute :
                    System.Attribute {
                    public SharpProofTrustedAttribute(string reason) {
                    }
                }
            }
            """;
        var compilation = CSharpCompilation.Create(
            "SharpProof.Attributes",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), "SharpProof.Attributes.cs")],
            TestMetadataReferences.WithoutSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        CompilationAssert.NoErrors(compilation);
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        Assert.That(
            result.Success,
            Is.True,
            string.Join(Environment.NewLine, result.Diagnostics.Select(static diagnostic => diagnostic.ToString()))
        );
        return ImmutableArray.Create<byte>(stream.GetBuffer().AsSpan(0, checked((int)stream.Length)));
    }
}
