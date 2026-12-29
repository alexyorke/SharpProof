using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ConditionalMetadataSymbolReaderTests
{
    private static readonly ImmutableArray<string> ExpectedSymbols = ["existing", "FIRST", "SECOND", "FIRST"];

    [Test]
    public void CompiledConditionalAttributesAppendSymbolsInMetadataOrder()
    {
        var compilation = TestCompilation.Create(
            "ConditionalMetadataSymbols",
            """
            using System.Diagnostics;
            public static class Subject
            {
                [Conditional("FIRST"), Conditional("SECOND"), Conditional("FIRST")]
                public static void Target() { }
            }
            """
        );

        CompilationAssert.NoErrors(compilation);

        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);

        CompilationAssert.EmitSucceeded(emitted);

        using var metadata = ModuleMetadata.CreateFromImage(
            ImmutableArray.Create<byte>(image.GetBuffer().AsSpan(0, checked((int)image.Length)))
        );
        var reader = metadata.GetMetadataReader();

        Assert.That(reader.MetadataKind, Is.EqualTo(MetadataKind.Ecma335));

        var handle = reader.MethodDefinitions.Single(candidate => reader.GetString(reader.GetMethodDefinition(candidate).Name) == "Target");
        var symbols = ImmutableArray.CreateBuilder<string>();
        symbols.Add("existing");

        ConditionalMetadataSymbolReader.AppendSymbols(reader, handle, symbols);

        Assert.That(symbols.ToImmutable(), Is.EqualTo(ExpectedSymbols));
    }

    [Test]
    public async Task SdkMethodDefinitionsPreserveExistingSymbols()
    {
        using var metadata = await LoadSdkMetadataAsync();
        var reader = metadata.GetMetadataReader();
        AssertSdkReader(reader);
        foreach (var handle in reader.MethodDefinitions)
        {
            Assert.That(reader.GetString(reader.GetMethodDefinition(handle).Name), Is.Not.Empty);
            Assert.That(
                ConditionalMethodIdentityPolicy.GetMethodDefinitionHandle(reader, MetadataTokens.GetToken(handle)),
                Is.EqualTo(handle)
            );
            var symbols = ImmutableArray.CreateBuilder<string>();
            symbols.Add("existing");

            ConditionalMetadataSymbolReader.AppendSymbols(reader, handle, symbols);

            Assert.That(symbols, Has.Count.EqualTo(1));
            Assert.That(symbols[0], Is.EqualTo("existing"));
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task UnavailableSdkMethodPreservesPreviouslyDecodedSymbols(bool nilHandle)
    {
        using var metadata = await LoadSdkMetadataAsync();
        var reader = metadata.GetMetadataReader();
        AssertSdkReader(reader);
        var handle = nilHandle ? default : MetadataTokens.MethodDefinitionHandle(reader.MethodDefinitions.Count + 2);

        Assert.Throws<BadImageFormatException>(
            new Action(() =>
            {
                _ = reader.GetMethodDefinition(handle);
            })
        );

        var token = MetadataTokens.GetToken(handle);

        Assert.Throws<BadImageFormatException>(
            new Action(() =>
            {
                _ = ConditionalMethodIdentityPolicy.GetMethodDefinitionHandle(reader, token);
            })
        );

        var symbols = ImmutableArray.CreateBuilder<string>();
        symbols.Add("existing");

        ConditionalMetadataSymbolReader.AppendSymbols(reader, handle, symbols);

        Assert.That(symbols, Has.Count.EqualTo(1));
        Assert.That(symbols[0], Is.EqualTo("existing"));
    }

    private static async Task<ModuleMetadata> LoadSdkMetadataAsync()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Windows.Media.Capture.CameraCaptureUIContract.winmd");
        var bytes = (await File.ReadAllBytesAsync(path, TestContext.CurrentContext.CancellationToken)).ToImmutableArray();
        Assert.That(bytes, Has.Length.EqualTo(3072));
        var digest = Convert.ToHexString(SHA256.HashData(bytes.AsSpan()));
        Assert.That(digest, Does.Match("^[0-9A-F]{64}$"));
        Assert.That(Convert.ToHexString(SHA256.HashData(bytes.AsSpan())), Is.EqualTo(digest));
        return ModuleMetadata.CreateFromImage(bytes);
    }

    private static void AssertSdkReader(MetadataReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        Assert.That(reader.MetadataVersion, Is.EqualTo("WindowsRuntime 1.4"));
        Assert.That(reader.MetadataKind, Is.EqualTo(MetadataKind.WindowsMetadata));
        Assert.That(reader.MethodDefinitions, Has.Count.EqualTo(2));
        Assert.That(reader.GetTableRowCount(TableIndex.MethodPtr), Is.Zero);
    }
}
