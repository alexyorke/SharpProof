using System.Collections.Immutable;
using System.Threading;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

// The JSON reader and the OpenAPI schema reader behind the OpenAPI comparison. A damaged
// or unsupported document must read as nothing, and a schema the reader cannot state
// exactly must read as Unknown, never as a bound.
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
          {"name":5,"in":"query","schema":{"type":"integer"}},
          "not-an-object"
        ]}},"/q":{"put":{"parameters":{}}},"/r":5,"/s":{"get":3}}}
        """;

    [Test]
    public void WellFormedJsonIsRead()
    {
        var documents = new[]
        {
            "{}", "[]", "true", "false", "null", "0", "-12", "3.5e-2", "1E+3",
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
            "", "{", "[1,", "tru", "nul", "fals", "{\"a\" 1}", "{\"a\":1,}", "[1 2]",
            "\"abc", "\"a\\x\"", "\"\\u12\"", "\"\\u12G4\"", "\"a\tb\"", "\"\\",
            "-", "1.", "1e", "1e+", "{} x", "]", "{\"a\":}", "{1:2}",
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
                "{\"openapi\":\"3.0.1\",\"paths\":{\"/p\":{\"get\":{\"parameters\":[{\"name\":\"a\",\"in\":\"query\",\"schema\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":10}}]}}}}"));
        var document = OpenApiDocumentReader.Find(files, TestContext.CurrentContext.CancellationToken);
        Assert.That(document, Is.Not.Null);
        Assert.That(document!.TryGetParameter("GET", "/p", "a", out var schema), Is.True);
        Assert.That(schema.Minimum, Is.EqualTo(1));
        Assert.That(schema.Maximum, Is.EqualTo(10));
    }

    [Test]
    public void NoOpenApi3JsonFileMeansNoDocument()
    {
        var files = ImmutableArray.Create<AdditionalText>(
            DocumentedValidationSidecar.Named("swagger.json", "{\"swagger\":\"2.0\"}"));
        Assert.That(OpenApiDocumentReader.Find(files, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [Test]
    public void SchemaBoundsAndUnknownsAreReadExactly()
    {
        var document = OpenApiDocumentReader.Find(
            ImmutableArray.Create<AdditionalText>(DocumentedValidationSidecar.Named("openapi.json", Schemas)),
            TestContext.CurrentContext.CancellationToken);
        Assert.That(document, Is.Not.Null);

        Known(document!, "a", 1, 10);
        Known(document!, "b", 1, 100);
        Known(document!, "i", null, 7);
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
            TestContext.CurrentContext.CancellationToken);
        Assert.That(document, Is.Not.Null);

        var count = document!.RequestBodySchemas("POST", "/items", "count");
        Assert.That(count, Has.Length.EqualTo(1));
        Assert.That(count[0].Schema.Maximum, Is.EqualTo(5));
        Assert.That(count[0].RequestBody, Is.True);
        Assert.That(document.RequestBodySchemas("POST", "/items", "nested")[0].Schema.Unknown, Is.True);
        Assert.That(document.RequestBodySchemas("POST", "/other", "anything"), Is.Empty);
        Assert.That(document.RequestBodySchemas("PUT", "/inline", "size")[0].Schema.Maximum, Is.EqualTo(9));
        Assert.That(document.ParameterSchemas("POST", "/items", "count"), Is.Empty);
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
