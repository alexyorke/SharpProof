using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;

namespace SharpProof.Worker.Test;

// Attributes of a callee in another assembly are read only from the exact image
// Roslyn bound; anything else leaves them unread.
[TestFixture]
public sealed class CompilerCapturedImageTests
{
    private const string Library =
        "public static class Remote { public static int Take<T>(int n) => n; public static int Plain(int n) => n; }";

    [TestCase("bound", true)]
    [TestCase("source", false)]
    [TestCase("constructed", false)]
    [TestCase("unreferenced", false)]
    [TestCase("in-memory", false)]
    [TestCase("deleted", false)]
    [TestCase("replaced", false)]
    public async Task AttributesComeOnlyFromTheBoundImage(string change, bool read)
    {
        System.ArgumentNullException.ThrowIfNull(change);

        var token = TestContext.CurrentContext.CancellationToken;
        using var directory = new TempDirectory("sharpproof-captured-image-");
        var path = Path.Combine(directory.FullName, "RemoteLibrary.dll");
        var image = Image(Library);
        await File.WriteAllBytesAsync(path, image, TestContext.CurrentContext.CancellationToken);
        MetadataReference reference =
            change == "in-memory" ? MetadataReference.CreateFromImage(image) : MetadataReference.CreateFromFile(path);
        var compilation = Consumer(change == "unreferenced" ? [] : [reference]);
        var owner = change == "unreferenced" ? Consumer([reference]) : compilation;
        var remote = change == "source" ? compilation.GetTypeByMetadataName("Subject")! : owner.GetTypeByMetadataName("Remote")!;
        var method = remote
            .GetMembers()
            .OfType<IMethodSymbol>()
            .Single(candidate =>
                candidate.Name
                == (
                    change == "constructed" ? "Take"
                    : change == "source" ? "Own"
                    : "Plain"
                )
            );
        if (change == "constructed")
        {
            method = method.Construct(compilation.GetSpecialType(SpecialType.System_String));
        }
        var captured = change is "deleted" or "replaced"
            ? CompilerCompilationCapture.CaptureReferences(
                compilation.References,
                CompilerCompilationCapture.ReferenceCaptureLimits.Default,
                token
            )
            : default(ImmutableArray<CompilerReferenceSnapshot>?);
        if (change is "deleted" or "replaced")
        {
            File.Delete(path);
        }
        if (change == "replaced")
        {
            await File.WriteAllBytesAsync(
                path,
                Image("public static class Remote { public static int Plain(int n) => n + 1; }"),
                TestContext.CurrentContext.CancellationToken
            );
        }

        var result = new CompilerTotalIlBodyProvider(compilation, captured).ResolveParameterAttributes(method, token);

        Assert.That(result != null, Is.EqualTo(read));
    }

    // A reference already captured is read again when its file is no longer what was captured.
    [Test]
    public async Task AChangedReferenceIsNotTakenFromTheCache()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        using var directory = new TempDirectory("sharpproof-captured-image-");
        var path = Path.Combine(directory.FullName, "RemoteLibrary.dll");
        await File.WriteAllBytesAsync(path, Image(Library), TestContext.CurrentContext.CancellationToken);
        var compilation = Consumer([MetadataReference.CreateFromFile(path)]);
        _ = compilation.GetTypeByMetadataName("Remote");
        _ = CompilerCompilationCapture.CaptureReferences(
            compilation.References,
            CompilerCompilationCapture.ReferenceCaptureLimits.Default,
            token
        );
        File.Delete(path);
        await File.WriteAllBytesAsync(
            path,
            Image("public static class Remote { public static string Plain() => \"" + new string('x', 4000) + "\"; }"),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.Catch<InvalidDataException>(
            new Action(() =>
                CompilerCompilationCapture.CaptureReferences(
                    compilation.References,
                    CompilerCompilationCapture.ReferenceCaptureLimits.Default,
                    token
                )
            )
        );
    }

    // A digest cut short must not leave its state to the next one.
    [Test]
    public void ACancelledDigestDoesNotDisturbTheNext()
    {
        byte[] bytes = [1, 2, 3];
        var expected = CompilerCompilationCapture.Hash(new MemoryStream(bytes), TestContext.CurrentContext.CancellationToken);

        Assert.Catch<OperationCanceledException>(
            new Action(() => CompilerCompilationCapture.Hash(new MemoryStream(bytes), new CancellationToken(canceled: true)))
        );
        Assert.That(
            CompilerCompilationCapture.Hash(new MemoryStream(bytes), TestContext.CurrentContext.CancellationToken),
            Is.EqualTo(expected)
        );
    }

    private static byte[] Image(string source)
    {
        System.ArgumentNullException.ThrowIfNull(source);
        var compilation = CSharpCompilation.Create(
            "RemoteLibrary",
            [CSharpSyntaxTree.ParseText(source)],
            TestMetadataReferences.WithoutSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        using var stream = new MemoryStream();
        Assert.That(compilation.Emit(stream).Success, Is.True);
        return stream.ToArray();
    }

    private static CSharpCompilation Consumer(ImmutableArray<MetadataReference> references)
    {
        return CSharpCompilation.Create(
            "Consumer",
            [CSharpSyntaxTree.ParseText("public static class Subject { public static void Own() { } }", path: "Consumer.cs")],
            TestMetadataReferences.WithoutSharpProof.AddRange(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
    }
}
