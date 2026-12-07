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
        var result = Read(ContractSource(
            "[System.Diagnostics.Conditional(ConditionalSymbol)] public static void Requires(bool condition) { }"));

        Assert.That(result.Found, Is.True);
        Assert.That(result.Symbol, Is.EqualTo(SharpProof.Attributes.Contract.ConditionalSymbol));
    }

    [Test]
    public void OtherSymbolIsDecodedSoTheCallerCanReject()
    {
        var result = Read(ContractSource(
            "[System.Diagnostics.Conditional(\"OTHER\")] public static void Requires(bool condition) { }"));

        Assert.That(result.Found, Is.True);
        Assert.That(result.Symbol, Is.EqualTo("OTHER"));
    }

    [Test]
    public void TwoConditionalAttributesOnOneMethodAreRejected()
    {
        var result = Read(ContractSource(
            "[System.Diagnostics.Conditional(ConditionalSymbol)]" +
            "[System.Diagnostics.Conditional(\"OTHER\")] public static void Requires(bool condition) { }"));

        Assert.That(result.Found, Is.False);
        Assert.That(result.Symbol, Is.Null);
    }

    [Test]
    public void OverloadedClauseMethodIsRejected()
    {
        var result = Read(ContractSource(
            "[System.Diagnostics.Conditional(ConditionalSymbol)] public static void Requires(bool condition) { }" +
            "[System.Diagnostics.Conditional(ConditionalSymbol)] public static void Requires(int condition) { }"));

        Assert.That(result.Found, Is.False);
    }

    [Test]
    public void MissingClauseMethodIsRejected()
    {
        var result = Read(ContractSource(
            "[System.Diagnostics.Conditional(ConditionalSymbol)] public static void Ensures(bool condition) { }"));

        Assert.That(result.Found, Is.False);
    }

    [Test]
    public void ConditionalAttributeFromACoreAssemblyTheCompilationDoesNotReferenceIsRejected()
    {
        // The compilation that consumes the contract does not reference the core assembly the attribute
        // names, so the attribute cannot be bound through any reference and its metadata must not supply it.
        var result = Read(
            ContractSource(
                "[System.Diagnostics.Conditional(ConditionalSymbol)] public static void Requires(bool condition) { }"),
            System.Collections.Immutable.ImmutableHashSet.Create(StringComparer.Ordinal, "SharpProof.Attributes"));

        Assert.That(result.Found, Is.False);
    }

    [Test]
    public void ConditionalAttributeDefinedInTheAssemblyIsRejected()
    {
        // A type of the same name declared in the assembly is not the core library's type,
        // so its owner must be rejected even though the blob is well formed.
        var source =
            "namespace System.Diagnostics { public sealed class ConditionalAttribute : System.Attribute " +
            "{ public ConditionalAttribute(string condition) { } } } " +
            ContractSource(
                "[System.Diagnostics.ConditionalAttribute(ConditionalSymbol)] " +
                "public static void Requires(bool condition) { }");

        var result = Read(source);

        Assert.That(result.Found, Is.False);
    }

    private static string ContractSource(string members)
    {
        return "namespace SharpProof.Attributes { public static class Contract { " +
            "public const string ConditionalSymbol = \"SHARPPROOF_CONTRACTS\"; " +
            members +
            " } }";
    }

    private static (bool Found, string? Symbol) Read(
        string source,
        System.Collections.Immutable.ImmutableHashSet<string>? referencedAssemblyNames = null)
    {
        var tree = CSharpSyntaxTree.ParseText(
            source,
            new CSharpParseOptions(LanguageVersion.CSharp12),
            "contract-conditional-metadata.cs");
        var compilation = CSharpCompilation.Create(
            "ContractConditionalMetadata",
            [tree],
            TestMetadataReferences.WithoutSharpProof,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release));
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        Assert.That(emitted.Success, Is.True, string.Join(Environment.NewLine, emitted.Diagnostics));

        using var pe = new PEReader(new MemoryStream(image.ToArray()));
        var found = ContractApiConditionalMetadata.TryReadSingleConditionalSymbol(
            pe.GetMetadataReader(),
            ContractApiMetadata.Contract,
            "Requires",
            referencedAssemblyNames ?? ContractApiConditionalMetadata.ReferencedAssemblyNames(compilation),
            out var symbol);
        return (found, symbol);
    }
}
