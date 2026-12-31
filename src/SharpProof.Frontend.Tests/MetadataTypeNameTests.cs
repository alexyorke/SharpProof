using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Tests;

[TestFixture]
public sealed class MetadataTypeNameTests
{
    private const string Source = """
        class Marker { }
        namespace System { class Marker { } }
        namespace System.Threading { class Marker { public class Nested { } } class Marker<T> { } }
        namespace Outer.System.Threading { class Marker { } }
        namespace MySystem.Threading { class Marker { } }
        """;

    [TestCase("System.Threading.Marker", "System.Threading.Marker", true)]
    [TestCase("System.Threading.Marker`1", "System.Threading.Marker`1", true)]
    [TestCase("Marker", "Marker", true)]
    [TestCase("System.Threading.Marker`1", "System.Threading.Marker", false)]
    [TestCase("System.Threading.Marker", "System.Threading.Marker`1", false)]
    [TestCase("System.Threading.Marker", "System.Threading.Mark", false)]
    [TestCase("System.Threading.Marker+Nested", "System.Threading.Nested", false)]
    [TestCase("System.Marker", "System.Threading.Marker", false)]
    [TestCase("System.Threading.Marker", "System.Marker", false)]
    [TestCase("Outer.System.Threading.Marker", "System.Threading.Marker", false)]
    [TestCase("MySystem.Threading.Marker", "System.Threading.Marker", false)]
    [TestCase("System.Threading.Marker", "MySystem.Threading.Marker", false)]
    [TestCase("Marker", "System.Marker", false)]
    [TestCase("System.Marker", "Marker", false)]
    public void OnlyTheExactTopLevelNameMatches(string declared, string expected, bool matches)
    {
        var type = CSharpCompilation.Create("MetadataTypeName", [CSharpSyntaxTree.ParseText(Source)])
            .Assembly.GetTypeByMetadataName(declared)!;
        Assert.That(MetadataTypeName.Matches(type, expected), Is.EqualTo(matches));
    }
}
