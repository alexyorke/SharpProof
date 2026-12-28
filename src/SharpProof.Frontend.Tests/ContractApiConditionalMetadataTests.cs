using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ContractApiConditionalMetadataTests
{
    [Test]
    public void SingleCoreConditionalSymbolIsDecoded()
    {
        var result = Read(
            ContractSource("[System.Diagnostics.Conditional(ConditionalSymbol)] public static void Requires(bool condition) { }")
        );

        Assert.That(result.Found, Is.True);
        Assert.That(result.Symbol, Is.EqualTo(SharpProof.Attributes.Contract.ConditionalSymbol));
    }

    [Test]
    public void OtherSymbolIsDecodedSoTheCallerCanReject()
    {
        var result = Read(ContractSource("[System.Diagnostics.Conditional(\"OTHER\")] public static void Requires(bool condition) { }"));

        Assert.That(result.Found, Is.True);
        Assert.That(result.Symbol, Is.EqualTo("OTHER"));
    }

    [Test]
    public void TwoConditionalAttributesOnOneMethodAreRejected()
    {
        var result = Read(
            ContractSource(
                "[System.Diagnostics.Conditional(ConditionalSymbol)]"
                    + "[System.Diagnostics.Conditional(\"OTHER\")] public static void Requires(bool condition) { }"
            )
        );

        Assert.That(result.Found, Is.False);
        Assert.That(result.Symbol, Is.Null);
    }

    [Test]
    public void OverloadedClauseMethodIsRejected()
    {
        var result = Read(
            ContractSource(
                "[System.Diagnostics.Conditional(ConditionalSymbol)] public static void Requires(bool condition) { }"
                    + "[System.Diagnostics.Conditional(ConditionalSymbol)] public static void Requires(int condition) { }"
            )
        );

        Assert.That(result.Found, Is.False);
    }

    [Test]
    public void MissingClauseMethodIsRejected()
    {
        var result = Read(
            ContractSource("[System.Diagnostics.Conditional(ConditionalSymbol)] public static void Ensures(bool condition) { }")
        );

        Assert.That(result.Found, Is.False);
    }

    [Test]
    public void ConditionalAttributeFromACoreAssemblyTheCompilationDoesNotReferenceIsRejected()
    {
        // The compilation that consumes the contract does not reference the core assembly the attribute
        // names, so the attribute cannot be bound through any reference and its metadata must not supply it.
        var result = Read(
            ContractSource("[System.Diagnostics.Conditional(ConditionalSymbol)] public static void Requires(bool condition) { }"),
            System.Collections.Immutable.ImmutableHashSet.Create(StringComparer.Ordinal, "SharpProof.Attributes")
        );

        Assert.That(result.Found, Is.False);
    }

    [Test]
    public void ConditionalAttributeDefinedInTheAssemblyIsRejected()
    {
        // A type of the same name declared in the assembly is not the core library's type,
        // so its owner must be rejected even though the blob is well formed.
        var source =
            "namespace System.Diagnostics { public sealed class ConditionalAttribute : System.Attribute "
            + "{ public ConditionalAttribute(string condition) { } } } "
            + ContractSource(
                "[System.Diagnostics.ConditionalAttribute(ConditionalSymbol)] " + "public static void Requires(bool condition) { }"
            );

        var result = Read(source);

        Assert.That(result.Found, Is.False);
    }

    // Each patch damages one part of the compiled attribute: the blob's prolog, its
    // string, what follows the string, the constructor's signature or its name.
    private const string Symbol = "SHARPPROOF_CONTRACTS";

    [TestCase("blob-prolog")]
    [TestCase("string-past-the-end")]
    [TestCase("null-string")]
    [TestCase("named-argument-count")]
    [TestCase("static-constructor-signature")]
    [TestCase("constructor-name")]
    public void ADamagedConditionalAttributeIsRejected(string damage)
    {
        var source = ContractSource("[System.Diagnostics.Conditional(ConditionalSymbol)] public static void Requires(bool condition) { }");
        var image = Emit(source, out var compilation);
        var blob = new byte[] { 0x01, 0x00, (byte)Symbol.Length }
            .Concat(System.Text.Encoding.UTF8.GetBytes(Symbol))
            .Concat(new byte[] { 0, 0 })
            .ToArray();
        var (pattern, offset, value) = damage switch
        {
            "blob-prolog" => (blob, 0, (byte)2),
            "string-past-the-end" => (blob, 2, (byte)0x7F),
            "null-string" => (blob, 2, (byte)0xFF),
            "named-argument-count" => (blob, blob.Length - 2, (byte)1),
            // HASTHIS, one parameter, void, string.
            "static-constructor-signature" => (new byte[] { 0x20, 0x01, 0x01, 0x0E }, 0, (byte)0x00),
            _ => (System.Text.Encoding.UTF8.GetBytes(".ctor\0"), 1, (byte)'x'),
        };
        var at = image.AsSpan().IndexOf(pattern);

        Assert.That(at, Is.GreaterThanOrEqualTo(0));
        image[at + offset] = value;

        var result = Read(image, ContractApiConditionalMetadata.ReferencedAssemblyNames(compilation));

        Assert.That(result.Found, Is.False);
        Assert.That(result.Symbol, Is.Null);
    }

    [Test]
    public void AMissingContractTypeIsRejected()
    {
        Assert.That(Read("namespace Other { public sealed class Type { } }").Found, Is.False);
    }

    [TestCase("public sealed class MarkAttribute<T> : System.Attribute { }", "Mark<int>")]
    [TestCase(
        "namespace System.Diagnostics { public sealed class ConditionalAttribute : System.Attribute { public ConditionalAttribute(string c) { } } }",
        "System.Diagnostics.ConditionalAttribute(ConditionalSymbol)"
    )]
    public void AnAttributeDeclaredInTheSameAssemblyIsNotTheCoreOne(string declarations, string attribute)
    {
        var image = Emit(
            declarations + " " + ContractSource("[" + attribute + "] public static void Requires(bool condition) { }"),
            out var compilation
        );

        var result = Read(image, ContractApiConditionalMetadata.ReferencedAssemblyNames(compilation).Add("ContractConditionalMetadata"));

        Assert.That(result.Found, Is.False);
    }

    private static byte[] Emit(string source, out CSharpCompilation compilation)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), "contract-conditional-metadata.cs");
        compilation = CSharpCompilation.Create(
            "ContractConditionalMetadata",
            [tree],
            TestMetadataReferences.WithoutSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release)
        );
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        Assert.That(emitted.Success, Is.True, string.Join(Environment.NewLine, emitted.Diagnostics));
        return image.ToArray();
    }

    private static (bool Found, string? Symbol) Read(
        byte[] image,
        System.Collections.Immutable.ImmutableHashSet<string> referencedAssemblyNames
    )
    {
        using var pe = new PEReader(new MemoryStream(image));
        var found = ContractApiConditionalMetadata.TryReadSingleConditionalSymbol(
            pe.GetMetadataReader(),
            ContractApiMetadata.Contract,
            "Requires",
            referencedAssemblyNames,
            out var symbol
        );
        return (found, symbol);
    }

    private static string ContractSource(string members)
    {
        return "namespace SharpProof.Attributes { public static class Contract { "
            + "public const string ConditionalSymbol = \"SHARPPROOF_CONTRACTS\"; "
            + members
            + " } }";
    }

    private static (bool Found, string? Symbol) Read(
        string source,
        System.Collections.Immutable.ImmutableHashSet<string>? referencedAssemblyNames = null
    )
    {
        var image = Emit(source, out var compilation);
        return Read(image, referencedAssemblyNames ?? ContractApiConditionalMetadata.ReferencedAssemblyNames(compilation));
    }
}
