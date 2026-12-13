using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// A project compiled against reference assemblies finds these framework types in System.Runtime,
// System.Threading and System.Text.Encoding.Extensions, apart from the assembly that defines object.
// Their initializer values must classify there as they do against the runtime's own assemblies.
[TestFixture]
public sealed class TypeInitializerReferenceAssemblyTests
{
    private static readonly Lazy<ImmutableArray<MetadataReference>> ReferencePack = new(static () =>
    {
        var packs = "/usr/share/dotnet/packs/Microsoft.NETCore.App.Ref";
        var directory = Directory.GetDirectories(packs, "8.*").Order(StringComparer.Ordinal).Last();
        return [.. Directory.GetFiles(Path.Combine(directory, "ref", "net8.0"), "*.dll")
            .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path))];
    });

    [TestCase("private static readonly System.TimeSpan Timeout = System.TimeSpan.FromSeconds(30);")]
    [TestCase("private static readonly System.Threading.AsyncLocal<int> Current = new();")]
    [TestCase("private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, string> Names = new();")]
    [TestCase("private static readonly System.Threading.SemaphoreSlim Gate = new(1, 4);")]
    [TestCase("private static readonly System.Text.UTF8Encoding Utf8 = new(false);")]
    [TestCase("private static readonly System.Lazy<int> Size = new(() => 4, System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);")]
    public void FrameworkValuesAreAdmittedAgainstReferenceAssemblies(string members)
    {
        System.ArgumentNullException.ThrowIfNull(members);
        Assert.That(Classify("public static class C { " + members + " }"), Is.EqualTo(InitializationEffect.FreshValues));
    }

    [TestCase("private static readonly System.TimeSpan Timeout = System.TimeSpan.FromSeconds(double.NaN);")]
    [TestCase("private static readonly System.Threading.SemaphoreSlim Gate = new(5, 4);")]
    [TestCase("private static readonly System.Lazy<int> Size = new(() => 4, (System.Threading.LazyThreadSafetyMode)3);")]
    public void NearMissesStayEffectfulAgainstReferenceAssemblies(string members)
    {
        System.ArgumentNullException.ThrowIfNull(members);
        Assert.That(Classify("public static class C { " + members + " }"), Is.EqualTo(InitializationEffect.Effectful));
    }

    private static InitializationEffect Classify(string source)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var compilation = CSharpCompilation.Create("TypeInitializerReference", [CSharpSyntaxTree.ParseText(source, cancellationToken: token)],
            ReferencePack.Value, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var type = compilation.GetTypeByMetadataName("C");
        Assert.That(type, Is.Not.Null);
        return TypeInitialization.Classify(compilation, type!, token);
    }
}
