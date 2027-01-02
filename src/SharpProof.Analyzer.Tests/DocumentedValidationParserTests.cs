using System.Collections.Immutable;
using System.Threading;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class DocumentedValidationParserTests
{
    private const string Schemas = """
        {"openapi":"3.1.0","paths":{"/p":{"get":{"parameters":[
          {"name":"a","in":"query","schema":{"type":"integer","minimum":1,"maximum":10}},
          {"name":"b","in":"query","schema":{"type":"integer","exclusiveMinimum":0,"exclusiveMaximum":101}},
          {"name":"c","in":"query","schema":{"type":"integer","exclusiveMinimum":true,"minimum":5}},
          {"name":"d","in":"query","schema":{"type":"number","minimum":1.5}},
          {"name":"e","in":"query","schema":{"$ref":"#/components/schemas/E"}},
          {"name":"f","in":"query"},
          {"name":"g","in":"query","schema":{"type":["integer","null"]}},
          {"name":"h","in":"query","schema":{"type":"string","nullable":true}},
          {"name":"i","in":"query","schema":{"type":"integer","exclusiveMaximum":false,"maximum":7}},
          {"name":"j","in":"query","schema":{"type":"integer","exclusiveMinimum":9223372036854775807}},
          {"name":"k","in":"query","schema":{"type":"integer","minimum":5,"exclusiveMinimum":0,"maximum":10,"exclusiveMaximum":21}},
          {"name":5,"in":"query","schema":{"type":"integer"}},
          "not-an-object"
        ]}},"/q":{"put":{"parameters":{}}},"/r":5,"/s":{"get":3}}}
        """;

    [Test]
    public void WellFormedJsonIsRead()
    {
        var documents = new[]
        {
            "{}",
            "[]",
            "true",
            "false",
            "null",
            "0",
            "-0",
            "0.00",
            "0e00",
            "1e00",
            "-12",
            "3.5e-2",
            "1E+3",
            "\"a\\u0041\\/\\b\\f\\n\\r\\t\\\"\\\\\"",
            "{\"a\": [1, {\"b\": null}], \"c\": \"d\"}",
            " [ 1 ,\r\n 2 ]  ",
            new string('[', 60) + new string(']', 60),
        };
        foreach (var document in documents)
        {
            Assert.That(JsonDocumentParser.TryParse(document, out _), Is.True, document);
        }
    }

    [Test]
    public void MalformedJsonIsRejectedWhole()
    {
        var documents = new[]
        {
            "",
            "{",
            "[1,",
            "tru",
            "nul",
            "fals",
            "{\"a\" 1}",
            "{\"a\":1,}",
            "[1 2]",
            "\"abc",
            "\"a\\x\"",
            "\"\\u12\"",
            "\"\\u12G4\"",
            "\"a\tb\"",
            "\"\\",
            "-",
            "00",
            "01",
            "-00",
            "-01",
            "01.5",
            "01e2",
            "1.",
            "1e",
            "1e+",
            "{} x",
            "]",
            "{\"a\":}",
            "{1:2}",
            new string('[', 70) + new string(']', 70),
        };
        foreach (var document in documents)
        {
            Assert.That(JsonDocumentParser.TryParse(document, out _), Is.False, document);
        }
    }

    [Test]
    public void EveryOpenApi3JsonFileIsRead()
    {
        var files = ImmutableArray.Create<AdditionalText>(
            DocumentedValidationSidecar.Named("a.yaml", "openapi: 3.0.1"),
            DocumentedValidationSidecar.Named("b-swagger.json", "{\"swagger\":\"2.0\",\"paths\":{}}"),
            DocumentedValidationSidecar.Named("c-broken.json", "{\"openapi\":"),
            DocumentedValidationSidecar.Named("d-array.json", "[1]"),
            DocumentedValidationSidecar.Named("e-version.json", "{\"openapi\":2}"),
            DocumentedValidationSidecar.Named(
                "f-openapi.json",
                "{\"openapi\":\"3.0.1\",\"paths\":{\"/p\":{\"get\":{\"parameters\":[{\"name\":\"a\",\"in\":\"query\",\"schema\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":10}}]}}}}"
            )
        );
        var document = OpenApiDocumentReader.Find(files, TestContext.CurrentContext.CancellationToken);

        Assert.That(document, Is.Not.Null);
        Assert.That(document!.TryGetParameter("GET", "/p", "a", out var schema), Is.True);
        Assert.That(schema.Minimum, Is.EqualTo(1));
        Assert.That(schema.Maximum, Is.EqualTo(10));
    }

    [Test]
    public void LeadingZeroNumberInOpenApiDocumentIsRejected()
    {
        var invalid = ImmutableArray.Create<AdditionalText>(
            DocumentedValidationSidecar.Named(
                "invalid.json",
                "{\"openapi\":\"3.0.1\",\"paths\":{\"/p\":{\"get\":{\"parameters\":[{\"name\":\"a\",\"in\":\"query\",\"schema\":{\"type\":\"integer\",\"minimum\":010}}]}}}}"
            )
        );
        var valid = ImmutableArray.Create<AdditionalText>(
            DocumentedValidationSidecar.Named(
                "valid.json",
                "{\"openapi\":\"3.0.1\",\"paths\":{\"/p\":{\"get\":{\"parameters\":[{\"name\":\"a\",\"in\":\"query\",\"schema\":{\"type\":\"integer\",\"minimum\":0,\"maximum\":10}}]}}}}"
            )
        );

        Assert.That(OpenApiDocumentReader.Find(invalid, TestContext.CurrentContext.CancellationToken), Is.Null);

        var document = OpenApiDocumentReader.Find(valid, TestContext.CurrentContext.CancellationToken);
        Assert.That(document, Is.Not.Null);
        Known(document!, "a", 0, 10);
    }

    [Test]
    public void NoOpenApi3JsonFileMeansNoDocument()
    {
        var files = ImmutableArray.Create<AdditionalText>(DocumentedValidationSidecar.Named("swagger.json", "{\"swagger\":\"2.0\"}"));

        Assert.That(OpenApiDocumentReader.Find(files, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [Test]
    public void SchemaBoundsAndUnknownsAreReadExactly()
    {
        var document = OpenApiDocumentReader.Find(
            ImmutableArray.Create<AdditionalText>(DocumentedValidationSidecar.Named("openapi.json", Schemas)),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(document, Is.Not.Null);

        Known(document!, "a", 1, 10);
        Known(document!, "b", 1, 100);
        Known(document!, "i", null, 7);
        Known(document!, "k", 5, 10);
        Unknown(document!, "c");
        Unknown(document!, "d");
        Unknown(document!, "e");
        Unknown(document!, "f");
        Unknown(document!, "j");
        Nullable(document!, "g");
        Nullable(document!, "h");

        Assert.That(document!.TryGetParameter("PUT", "/q", "a", out _), Is.False);
        Assert.That(document.TryGetParameter("GET", "/p", "missing", out var missing), Is.False);
        Assert.That(missing.Unknown, Is.True);
    }

    [Test]
    public void RequestBodyPropertiesAreReadThroughLocalReferencesOnly()
    {
        const string json = """
            {"openapi":"3.0.1","paths":{
              "/items":{"post":{"requestBody":{"content":{"application/json":{"schema":{"$ref":"#/components/schemas/Item"}}}}}},
              "/other":{"post":{"requestBody":{"content":{"application/json":{"schema":{"$ref":"https://example.com/Other.json"}}}}}},
              "/inline":{"put":{"requestBody":{"content":{"application/json":{"schema":{"type":"object","properties":{"size":{"type":"integer","maximum":9}}}}}}}}},
              "components":{"schemas":{"Item":{"type":"object","properties":{"count":{"type":"integer","minimum":1,"maximum":5},"nested":{"$ref":"#/components/schemas/Other"}}}}}}
            """;
        var document = OpenApiDocumentReader.Find(
            ImmutableArray.Create<AdditionalText>(DocumentedValidationSidecar.Named("openapi.json", json)),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(document, Is.Not.Null);

        var count = document!.Declarations("POST", "/items", "count", DeclarationScope.Members);

        Assert.That(count, Has.Length.EqualTo(1));
        Assert.That(count[0].Schema.Maximum, Is.EqualTo(5));
        Assert.That(count[0].Location, Is.EqualTo(DeclarationLocation.RequestBody));
        Assert.That(document.Declarations("POST", "/items", "nested", DeclarationScope.Members)[0].Schema.Unknown, Is.True);
        Assert.That(document.Declarations("POST", "/other", "anything", DeclarationScope.Members), Is.Empty);
        Assert.That(document.Declarations("PUT", "/inline", "size", DeclarationScope.Members)[0].Schema.Maximum, Is.EqualTo(9));
        Assert.That(document.ParameterSchemas("POST", "/items", "count"), Is.Empty);
    }

    [Test]
    public void CompositionIsBoundedAndOnlyAJsonBodyIsRead()
    {
        const string json = """
            {"openapi":"3.0.1","paths":{
              "/deep":{"post":{"requestBody":{"content":{"application/json":{"schema":{"allOf":[true,{"properties":{"d0":{"type":"integer"}},"allOf":[{"properties":{"d1":{"type":"integer"}},"allOf":[{"properties":{"d2":{"type":"integer"}},"allOf":[{"properties":{"d3":{"type":"integer"}},"allOf":[{"properties":{"d4":{"type":"integer"}}}]}]}]}]}]}}}}}},
              "/xml":{"post":{"requestBody":{"content":{"application/xml":{"schema":{"type":"object","properties":{"x":{"type":"integer"}}}}}}}}
            }}
            """;
        var document = OpenApiDocumentReader.Find(
            ImmutableArray.Create<AdditionalText>(DocumentedValidationSidecar.Named("openapi.json", json)),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(document, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            foreach (var name in new[] { "d0", "d1", "d2" })
            {
                Assert.That(document!.Declarations("POST", "/deep", name, DeclarationScope.Members), Has.Length.EqualTo(1), name);
            }
            foreach (var name in new[] { "d3", "d4" })
            {
                Assert.That(document!.Declarations("POST", "/deep", name, DeclarationScope.Members), Is.Empty, name);
            }
            Assert.That(document!.Declarations("POST", "/xml", "x", DeclarationScope.Members), Is.Empty);
        }
    }

    [Test]
    public void OneMemberPreservesFirstMatchingParameterAndReturnText()
    {
        var member = DocumentationText.Parse(
            """
            <member>
                <param name="b"> Second <c>value</c>. </param>
                <param name="a">   </param>
                <param name="a">Later wording.</param>
                <returns> The   result. </returns>
                <returns>Later wording.</returns>
            </member>
            """
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(DocumentationText.ParameterText(member, "a"), Is.Null);
            Assert.That(DocumentationText.ParameterText(member, "b"), Is.EqualTo("Second value."));
            Assert.That(DocumentationText.ParameterText(member, "B"), Is.Null);
            Assert.That(DocumentationText.ReturnText(member), Is.EqualTo("The result."));
        }
    }

    [TestCase("not xml at all")]
    [TestCase("<member><param name=\"a\">unclosed")]
    [TestCase("   ")]
    public void DocumentationThatIsNotXmlHasNoText(string documentationXml)
    {
        ArgumentNullException.ThrowIfNull(documentationXml);

        var member = DocumentationText.Parse(documentationXml);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(DocumentationText.ParameterText(member, "a"), Is.Null);
            Assert.That(DocumentationText.ReturnText(member), Is.Null);
            Assert.That(DocumentationText.DescriptionText(documentationXml), Is.Null);
        }
    }

    [Test]
    public void RequestBodyAllOfAndElementPropertiesAreRead()
    {
        const string json = """
            {"openapi":"3.0.1","paths":{
              "/composed":{"post":{"requestBody":{"content":{"application/json":{"schema":{"allOf":[{"$ref":"#/components/schemas/Base"},{"type":"object","properties":{"size":{"type":"integer","minimum":2,"maximum":8},"choice":{"anyOf":[{"type":"integer"}]}}}]}}}}}},
              "/clash":{"post":{"requestBody":{"content":{"application/json":{"schema":{"allOf":[{"$ref":"#/components/schemas/Base"},{"$ref":"#/components/schemas/Other"}]}}}}}},
              "/bulk":{"post":{"requestBody":{"content":{"application/json":{"schema":{"type":"array","items":{"$ref":"#/components/schemas/Item"}}}}}}},
              "/bulk-inline":{"post":{"requestBody":{"content":{"application/json":{"schema":{"type":"array","items":{"type":"object","properties":{"rate":{"type":"integer","maximum":3}}}}}}}}}
            },
            "components":{"schemas":{
              "Base":{"type":"object","properties":{"count":{"type":"integer","minimum":1,"maximum":5}}},
              "Other":{"type":"object","properties":{"count":{"type":"integer","minimum":3,"maximum":9}}},
              "Item":{"type":"object","properties":{"quantity":{"type":"integer","minimum":1,"maximum":50}}}
            }}}
            """;
        var document = OpenApiDocumentReader.Find(
            ImmutableArray.Create<AdditionalText>(DocumentedValidationSidecar.Named("openapi.json", json)),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(document, Is.Not.Null);

        var size = document!.Declarations("POST", "/composed", "size", DeclarationScope.Members);

        Assert.That(size, Has.Length.EqualTo(1));
        Assert.That(size[0].Schema.Maximum, Is.EqualTo(8));
        Assert.That(document.Declarations("POST", "/composed", "count", DeclarationScope.Members)[0].Schema.Maximum, Is.EqualTo(5));

        Assert.That(document.Declarations("POST", "/composed", "choice", DeclarationScope.Members)[0].Schema.Unknown, Is.True);

        Assert.That(document.Declarations("POST", "/clash", "count", DeclarationScope.Members)[0].Schema.Unknown, Is.True);

        var quantity = document.Declarations("POST", "/bulk", "quantity", DeclarationScope.Elements);

        Assert.That(quantity, Has.Length.EqualTo(1));
        Assert.That(quantity[0].Location, Is.EqualTo(DeclarationLocation.RequestBodyElement));
        Assert.That(quantity[0].Schema.Maximum, Is.EqualTo(50));
        Assert.That(document.Declarations("POST", "/bulk", "quantity", DeclarationScope.Members), Is.Empty);
        Assert.That(document.Declarations("POST", "/bulk-inline", "rate", DeclarationScope.Elements)[0].Schema.Maximum, Is.EqualTo(3));
    }

    [Test]
    public void LocalSchemaReferencesAreResolvedInParametersPropertiesAndChains()
    {
        const string json = """
            {"openapi":"3.1.0","paths":{
              "/p":{"get":{"parameters":[
                {"name":"size","in":"query","schema":{"$ref":"#/components/schemas/PageSize"}},
                {"name":"limit","in":"query","schema":{"$ref":"#/components/schemas/LimitAlias"}},
                {"name":"note","in":"query","schema":{"$ref":"#/components/schemas/NullableNote"}}
              ]}},
              "/items":{"post":{"requestBody":{"content":{"application/json":{"schema":{"$ref":"#/components/schemas/CreateItemAlias"}}}}}},
              "/bulk":{"post":{"requestBody":{"content":{"application/json":{"schema":{"type":"array","items":{"$ref":"#/components/schemas/ItemAlias"}}}}}}}
            },
            "components":{"schemas":{
              "PageSize":{"type":"integer","minimum":1,"maximum":100},
              "LimitAlias":{"$ref":"#/components/schemas/PageSize"},
              "NullableNote":{"type":"string","nullable":true},
              "Quantity":{"type":"integer","minimum":1,"maximum":50},
              "QuantityAlias":{"$ref":"#/components/schemas/Quantity"},
              "CreateItem":{"type":"object","properties":{"quantity":{"$ref":"#/components/schemas/Quantity"},"aliasQuantity":{"$ref":"#/components/schemas/QuantityAlias"}}},
              "CreateItemAlias":{"$ref":"#/components/schemas/CreateItem"},
              "ItemAlias":{"$ref":"#/components/schemas/CreateItem"}
            }}}
            """;
        var document = OpenApiDocumentReader.Find(
            ImmutableArray.Create<AdditionalText>(DocumentedValidationSidecar.Named("openapi.json", json)),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(document, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Known(document!, "size", 1, 100);
            Known(document!, "limit", 1, 100);
            Nullable(document!, "note");
            Assert.That(document!.TryGetParameter("GET", "/p", "note", out var note), Is.True);
            Assert.That(note.Unknown, Is.False);

            var quantity = document.Declarations("POST", "/items", "quantity", DeclarationScope.Members);
            Assert.That(quantity, Has.Length.EqualTo(1));
            Assert.That(quantity[0].Schema.Unknown, Is.False);
            Assert.That(quantity[0].Schema.Minimum, Is.EqualTo(1));
            Assert.That(quantity[0].Schema.Maximum, Is.EqualTo(50));

            var aliasQuantity = document.Declarations("POST", "/items", "aliasQuantity", DeclarationScope.Members);
            Assert.That(aliasQuantity, Has.Length.EqualTo(1));
            Assert.That(aliasQuantity[0].Schema.Unknown, Is.False);
            Assert.That(aliasQuantity[0].Schema.Minimum, Is.EqualTo(1));
            Assert.That(aliasQuantity[0].Schema.Maximum, Is.EqualTo(50));

            var bulkQuantity = document.Declarations("POST", "/bulk", "quantity", DeclarationScope.Elements);
            Assert.That(bulkQuantity, Has.Length.EqualTo(1));
            Assert.That(bulkQuantity[0].Schema.Unknown, Is.False);
            Assert.That(bulkQuantity[0].Schema.Minimum, Is.EqualTo(1));
            Assert.That(bulkQuantity[0].Schema.Maximum, Is.EqualTo(50));
        }
    }

    [Test]
    public void UnsafeSchemaReferencesStayUnknown()
    {
        const string json = """
            {"openapi":"3.1.0","paths":{
              "/p":{"get":{"parameters":[
                {"name":"selfCycle","in":"query","schema":{"$ref":"#/components/schemas/Self"}},
                {"name":"twoCycle","in":"query","schema":{"$ref":"#/components/schemas/CycleA"}},
                {"name":"missing","in":"query","schema":{"$ref":"#/components/schemas/DoesNotExist"}},
                {"name":"external","in":"query","schema":{"$ref":"https://example.com/External.json"}},
                {"name":"siblingBound","in":"query","schema":{"$ref":"#/components/schemas/PageSize","minimum":10}},
                {"name":"siblingNull","in":"query","schema":{"$ref":"#/components/schemas/PageSize","nullable":true}},
                {"name":"chainToCycle","in":"query","schema":{"$ref":"#/components/schemas/ChainCycle"}},
                {"name":"chainToSibling","in":"query","schema":{"$ref":"#/components/schemas/ChainSibling"}},
                {"name":"composed","in":"query","schema":{"$ref":"#/components/schemas/AnyOfInt"}}
              ]}},
              "/cyclicBody":{"post":{"requestBody":{"content":{"application/json":{"schema":{"$ref":"#/components/schemas/CycleA"}}}}}},
              "/siblingBody":{"post":{"requestBody":{"content":{"application/json":{"schema":{"$ref":"#/components/schemas/Item","description":"extra"}}}}}}
            },
            "components":{"schemas":{
              "PageSize":{"type":"integer","minimum":1,"maximum":100},
              "Self":{"$ref":"#/components/schemas/Self"},
              "CycleA":{"$ref":"#/components/schemas/CycleB"},
              "CycleB":{"$ref":"#/components/schemas/CycleA"},
              "ChainCycle":{"$ref":"#/components/schemas/CycleA"},
              "ChainSibling":{"$ref":"#/components/schemas/PageSize","maximum":5},
              "AnyOfInt":{"anyOf":[{"type":"integer","minimum":1}]},
              "Item":{"type":"object","properties":{"count":{"type":"integer","minimum":1,"maximum":5}}}
            }}}
            """;
        var document = OpenApiDocumentReader.Find(
            ImmutableArray.Create<AdditionalText>(DocumentedValidationSidecar.Named("openapi.json", json)),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(document, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            foreach (var name in new[]
            {
                "selfCycle", "twoCycle", "missing", "external",
                "siblingBound", "siblingNull", "chainToCycle", "chainToSibling", "composed"
            })
            {
                Unknown(document!, name);
            }
            Assert.That(document!.Declarations("POST", "/cyclicBody", "count", DeclarationScope.Members), Is.Empty);
            Assert.That(document.Declarations("POST", "/siblingBody", "count", DeclarationScope.Members), Is.Empty);
        }
    }

    private static void Known(OpenApiDocument document, string name, long? minimum, long? maximum)
    {
        Assert.That(document.TryGetParameter("GET", "/p", name, out var schema), Is.True, name);
        Assert.That(schema.Unknown, Is.False, name);
        Assert.That(schema.Minimum, Is.EqualTo(minimum), name);
        Assert.That(schema.Maximum, Is.EqualTo(maximum), name);
    }

    private static void Unknown(OpenApiDocument document, string name)
    {
        Assert.That(document.TryGetParameter("GET", "/p", name, out var schema), Is.True, name);
        Assert.That(schema.Unknown, Is.True, name);
    }

    private static void Nullable(OpenApiDocument document, string name)
    {
        Assert.That(document.TryGetParameter("GET", "/p", name, out var schema), Is.True, name);
        Assert.That(schema.Nullable, Is.True, name);
    }
}
