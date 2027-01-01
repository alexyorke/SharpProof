using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class TypeInitializerReferenceAssemblyTests
{
    private static readonly Lazy<ImmutableArray<MetadataReference>> ReferencePack = new(static () => ReferencesFor(8));

    private static ImmutableArray<MetadataReference> ReferencesFor(int major)
    {
        var packs = DotnetRoot.Path + "/packs/Microsoft.NETCore.App.Ref";
        var directory = Directory.GetDirectories(packs, $"{major}.*").Order(StringComparer.Ordinal).Last();
        return
        [
            .. Directory
                .GetFiles(Path.Combine(directory, "ref", $"net{major}.0"), "*.dll")
                .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path)),
        ];
    }

    [TestCase("private static readonly System.TimeSpan Timeout = System.TimeSpan.FromSeconds(30);")]
    [TestCase("private static readonly System.Threading.AsyncLocal<int> Current = new();")]
    [TestCase("private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, string> Names = new();")]
    [TestCase("private static readonly System.Threading.SemaphoreSlim Gate = new(1, 4);")]
    [TestCase("private static readonly System.Text.UTF8Encoding Utf8 = new(false);")]
    [TestCase(
        "private static readonly System.Lazy<int> Size = new(() => 4, System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);"
    )]
    [TestCase("private static readonly System.Globalization.CultureInfo Culture = System.Globalization.CultureInfo.InvariantCulture;")]
    [TestCase("private static readonly System.TimeSpan Zero = System.TimeSpan.Zero;")]
    [TestCase("private static readonly System.Guid Empty = System.Guid.Empty;")]
    [TestCase("private static readonly System.Threading.CancellationToken None = System.Threading.CancellationToken.None;")]
    [TestCase("private static readonly System.Collections.BitArray Bits = new(8);")]
    [TestCase("private static readonly System.Threading.ThreadLocal<int> Local = new(() => 1);")]
    [TestCase("private static readonly byte[] Buffer = System.GC.AllocateUninitializedArray<byte>(16);")]
    [TestCase("private static readonly System.Collections.Generic.List<int> Items = [];")]
    [TestCase(
        "private static readonly System.Collections.ObjectModel.ReadOnlyCollection<int> Items = new(new System.Collections.Generic.List<int>());"
    )]
    [TestCase("private static readonly System.Collections.Generic.Dictionary<string, int> Map = [];")]
    [TestCase(
        "private static readonly System.Collections.ObjectModel.ReadOnlyDictionary<int, int> Map = new(new System.Collections.Generic.Dictionary<int, int> { { 1, 2 } });"
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableArray<int> Empty = System.Collections.Immutable.ImmutableArray<int>.Empty;"
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableHashSet<string> Single = System.Collections.Immutable.ImmutableHashSet.Create(System.StringComparer.Ordinal, \"a\");"
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableHashSet<string> Names = System.Collections.Immutable.ImmutableHashSet.Create(System.StringComparer.Ordinal, \"a\", \"b\");"
    )]
    public void FrameworkValuesAreAdmittedAgainstReferenceAssemblies(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        Assert.That(Classify("public static class C { " + members + " }"), Is.EqualTo(InitializationEffect.FreshValues));
    }

    [TestCase("private static readonly System.TimeSpan Timeout = System.TimeSpan.FromSeconds(double.NaN);")]
    [TestCase("private static readonly System.Threading.SemaphoreSlim Gate = new(5, 4);")]
    [TestCase("private static readonly System.Lazy<int> Size = new(() => 4, (System.Threading.LazyThreadSafetyMode)3);")]
    public void NearMissesStayEffectfulAgainstReferenceAssemblies(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        Assert.That(Classify("public static class C { " + members + " }"), Is.EqualTo(InitializationEffect.Effectful));
    }

    [Test]
    public void AConstantRegexIsAdmittedAgainstEitherReferenceAssembly()
    {
        const string source =
            "public static class C { private static readonly System.Text.RegularExpressions.Regex Name = "
            + "new(\"^[a-z]+$\", System.Text.RegularExpressions.RegexOptions.Compiled); }";
        var netstandard = DotnetRoot.Path + "/packs/NETStandard.Library.Ref/2.1.0/ref/netstandard2.1/netstandard.dll";

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Classify(source), Is.EqualTo(InitializationEffect.FreshValues));
            Assert.That(Classify(source, [MetadataReference.CreateFromFile(netstandard)]), Is.EqualTo(InitializationEffect.FreshValues));
        }
    }

    [TestCase("System.Collections.Immutable.ImmutableHashSet.Create(System.StringComparer.Ordinal, \"a\", \"b\")")]
    [TestCase("System.Collections.Immutable.ImmutableHashSet.Create(System.StringComparer.Ordinal, new[] { \"a\" })")]
    public void ImmutableStringSetSpanOverloadIsAdmittedAgainstNet9ReferenceAssemblies(string initializer)
    {
        var source =
            "public static class C { private static readonly System.Collections.Immutable.ImmutableHashSet<string> Names = "
            + initializer
            + "; }";

        Assert.That(Classify(source, ReferencesFor(9)), Is.EqualTo(InitializationEffect.FreshValues));
    }

    [TestCase(8)]
    [TestCase(9)]
    [TestCase(10)]
    public void StaticStorageReflectsTheFieldsOfTheValue(int major)
    {
        var references = ReferencesFor(major);
        const string types = "public readonly struct Point { public readonly int X; public Point(int x) { X = x; } } ";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Classify(types + "public static class C { static readonly Point Origin = new Point(1); }", references), Is.EqualTo(InitializationEffect.None));
            Assert.That(Classify(types + "public static class C { static readonly object Box = new Point(1); }", references), Is.EqualTo(InitializationEffect.FreshValues));
            Assert.That(Classify("public static class C { static (string, int) Entry { get; set; } }", references), Is.EqualTo(InitializationEffect.FreshValues));
            Assert.That(Classify("public static class C { static System.Threading.Tasks.ValueTask Pending; }", references), Is.EqualTo(InitializationEffect.FreshValues));
        }
    }

    private static InitializationEffect Classify(string source)
    {
        return Classify(source, ReferencePack.Value);
    }

    private static InitializationEffect Classify(string source, ImmutableArray<MetadataReference> references)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "TypeInitializerReference",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: token)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var type = compilation.GetTypeByMetadataName("C");
        Assert.That(type, Is.Not.Null);
        return TypeInitialization.Classify(compilation, type!, token);
    }
}
