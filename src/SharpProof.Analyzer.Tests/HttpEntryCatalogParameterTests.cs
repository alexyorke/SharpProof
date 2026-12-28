using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

// How the HTTP entry catalog reads a handler's parameters and a request property's annotations.
[TestFixture]
public sealed class HttpEntryCatalogParameterTests
{
    private const string Source = """
        #nullable enable
        using System;
        using System.Collections.Generic;
        namespace System.ComponentModel.DataAnnotations
        {
            [AttributeUsage(AttributeTargets.Property)]
            public sealed class RangeAttribute : Attribute
            {
                public RangeAttribute(int minimum, int maximum) { }
                public RangeAttribute(double minimum, double maximum) { }
                public RangeAttribute(Type type, string minimum, string maximum) { }
            }
            [AttributeUsage(AttributeTargets.Property)]
            public sealed class RequiredAttribute : Attribute { }
        }
        public sealed class FromServicesAttribute : Attribute { }
        public sealed class FromKeyedServicesAttribute : Attribute { }
        public sealed class AsParametersAttribute : Attribute { }
        public sealed class FromRouteAttribute : Attribute { }
        public sealed class FromQueryAttribute : Attribute { }
        public sealed class FromHeaderAttribute : Attribute { }
        public sealed class FromFormAttribute : Attribute { }
        public sealed class Item { }
        public static class H
        {
            public static void Required(string name) { }
            public static void Optional(string? name) { }
            public static void Value(int number) { }
            public static void Services([FromServices] Item item) { }
            public static void Keyed([FromKeyedServices] Item item) { }
            public static void AsParams([AsParameters] Item item) { }
            public static void Body(Item item) { }
            public static void Array(Item[] items) { }
            public static void Matrix(Item[,] items) { }
            public static void Ints(int[] numbers) { }
            public static void ListOf(List<Item> items) { }
            public static void EnumerableOf(IEnumerable<Item> items) { }
            public static void Pairs(Dictionary<string, Item> pairs) { }
            public static void Reference(ref Item item) { }
            public static void Framework(Version version) { }
            public static void Route([FromRoute] Item item) { }
            public static void Query([FromQuery] Item item) { }
            public static void Header([FromHeader] Item item) { }
            public static void Form([FromForm] Item item) { }
        }
        public sealed class Request
        {
            [System.ComponentModel.DataAnnotations.Range(1, 5)] public int Bounded { get; set; }
            [System.ComponentModel.DataAnnotations.Range(1.5, 5.5)] public int Fractional { get; set; }
            [System.ComponentModel.DataAnnotations.Range(typeof(int), "1", "5")] public int Parsed { get; set; }
            [System.ComponentModel.DataAnnotations.Required] public string Needed { get; set; } = "";
            [System.ComponentModel.DataAnnotations.Required, System.ComponentModel.DataAnnotations.Range(2, 9)] public string Both { get; set; } = "";
            public int Plain { get; set; }
        }
        """;

    [TestCase("Required", true, false)]
    [TestCase("Optional", false, false)]
    [TestCase("Value", false, false)]
    [TestCase("Services", false, false)]
    [TestCase("Keyed", false, false)]
    [TestCase("AsParams", false, false)]
    [TestCase("Body", true, true)]
    [TestCase("Array", true, true)]
    [TestCase("Matrix", true, false)]
    [TestCase("Ints", true, false)]
    [TestCase("ListOf", true, true)]
    [TestCase("EnumerableOf", true, true)]
    [TestCase("Pairs", true, false)]
    [TestCase("Reference", true, false)]
    [TestCase("Framework", true, false)]
    [TestCase("Route", true, false)]
    [TestCase("Query", true, false)]
    [TestCase("Header", true, false)]
    [TestCase("Form", true, false)]
    public void AParameterIsBoundFromTheRequestOrTheBody(string method, bool requestBound, bool body)
    {
        var parameter = ((INamedTypeSymbol)Compile().GetTypeByMetadataName("H")!)
            .GetMembers(method)
            .OfType<IMethodSymbol>()
            .Single()
            .Parameters.Single();

        Assert.That(HttpEntryCatalog.IsRequestBound(parameter), Is.EqualTo(requestBound), "request bound");
        Assert.That(HttpEntryCatalog.IsBodyParameter(parameter), Is.EqualTo(body), "body");
    }

    [TestCase("Bounded", false, 1, 5, false)]
    [TestCase("Fractional", false, null, null, true)]
    [TestCase("Parsed", false, null, null, true)]
    [TestCase("Plain", false, null, null, false)]
    [TestCase("Needed", true, null, null, false)]
    [TestCase("Both", true, 2, 9, false)]
    public void DataAnnotationsDeclareARangeAndWhenAskedARequirement(string property, bool required, int? lower, int? upper, bool unknown)
    {
        var symbol = ((INamedTypeSymbol)Compile().GetTypeByMetadataName("Request")!)
            .GetMembers(property)
            .OfType<IPropertySymbol>()
            .Single();
        var withRequired = HttpEntryCatalog.DataAnnotationValidation(symbol.GetAttributes(), includeRequired: true);

        Assert.That(withRequired, Is.EqualTo(new DeclaredValidation(required, lower, upper, unknown)));

        var withoutRequired = HttpEntryCatalog.DataAnnotationValidation(symbol.GetAttributes(), includeRequired: false);

        Assert.That(withoutRequired, Is.EqualTo(new DeclaredValidation(false, lower, upper, unknown)));
        Assert.That(
            HttpEntryCatalog.DeclaredFrameworkValidation(
                ((INamedTypeSymbol)Compile().GetTypeByMetadataName("H")!)
                    .GetMembers("Body")
                    .OfType<IMethodSymbol>()
                    .Single()
                    .Parameters.Single()
            ),
            Is.EqualTo(DeclaredValidation.None)
        );
    }

    [Test]
    public void ABodyElementIsTheTypeArgumentOfACollectionOfOne()
    {
        var h = (INamedTypeSymbol)Compile().GetTypeByMetadataName("H")!;
        string? ElementOf(string method)
        {
            return HttpEntryCatalog.BodyElementType(h.GetMembers(method).OfType<IMethodSymbol>().Single().Parameters.Single().Type)?.Name;
        }

        Assert.That(ElementOf("Array"), Is.EqualTo("Item"));
        Assert.That(ElementOf("ListOf"), Is.EqualTo("Item"));
        Assert.That(ElementOf("EnumerableOf"), Is.EqualTo("Item"));
        Assert.That(ElementOf("Matrix"), Is.Null);
        Assert.That(ElementOf("Pairs"), Is.Null);
        Assert.That(ElementOf("Body"), Is.Null);
    }

    [Test]
    public void UnqualifiedMapGetUsesTheApplicationRoot()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(
            """
            using static Microsoft.AspNetCore.Routes;
            namespace Microsoft.AspNetCore {
                public static class Routes {
                    public static void MapGet(string path, System.Action handler) { }
                }
            }
            public static class App {
                public static void Register() => MapGet("/items", Items);
                public static void Items() { }
            }
            """,
            cancellationToken: token
        );
        var compilation = CSharpCompilation.Create(
            "RootMapGet",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var entry = HttpEntryCatalog.Collect(compilation, token).Single();

        Assert.That(entry.Key.Name, Is.EqualTo("Items"));
        Assert.That(entry.Value.Single().Route, Is.EqualTo("/items"));
    }

    [Test]
    public void NonAspNetMapGetInvocationIsNotCollectedAsRoute()
    {
        var tree = CSharpSyntaxTree.ParseText(
            """
            public static class CustomRouter
            {
                public static void MapGet(string path, System.Action handler) { }
                public static void Register() => MapGet("/items", () => { });
            }
            """,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var compilation = CSharpCompilation.Create(
            "NonAspNetMapGet",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        Assert.That(HttpEntryCatalog.Collect(compilation, TestContext.CurrentContext.CancellationToken), Is.Empty);
    }

    private static CSharpCompilation Compile()
    {
        var tree = CSharpSyntaxTree.ParseText(Source, cancellationToken: TestContext.CurrentContext.CancellationToken);
        var compilation = CSharpCompilation.Create(
            "Catalog",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        Assert.That(
            compilation
                .GetDiagnostics(TestContext.CurrentContext.CancellationToken)
                .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
            Is.Empty
        );
        return compilation;
    }
}
