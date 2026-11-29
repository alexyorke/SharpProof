using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using NUnit.Framework;
using SharpProof.Tool;

namespace SharpProof.Tool.Test;

// The black-box conformance probe against a fake service, so each case states what the service accepts
// and what the document declares. No network is used.
[TestFixture]
public sealed class ConformanceTests
{
    private const string BodyDocument = """
        {"openapi":"3.0.1","paths":{"/items":{"post":{"requestBody":{"content":{"application/json":{"schema":{"$ref":"#/components/schemas/CreateItem"}}}},"responses":{"200":{"description":"OK"}}}}},
        "components":{"schemas":{"CreateItem":{"type":"object","required":["quantity"],"properties":{"quantity":{"type":"integer","minimum":1,"maximum":50}}}}}}
        """;

    private const string PathDocument = """
        {"openapi":"3.0.1","paths":{"/items/{id}":{"get":{"parameters":[{"name":"id","in":"path","required":true,"schema":{"type":"integer","minimum":1,"maximum":100}}],"responses":{"200":{"description":"OK"}}}}}}
        """;

    private static readonly string[] WriteSkipped = ["POST /items: a write needs --allow-writes"];

    [Test]
    public async Task AServerStricterThanItsDocumentedBoundsIsReportedAtThoseBounds()
    {
        using var service = new FakeService((uri, body) => Quantity(body) is >= 2 and <= 40 ? 200 : 400);
        var result = await Run(BodyDocument, service, "--allow-writes");
        Assert.That(result.Probes, Is.EqualTo(4));
        Assert.That(result.Findings.Select(static finding => (finding.Kind, finding.Value)), Is.EqualTo(new[]
        {
            (ConformanceProbe.ServerRejectsDocumentedValue, "1"),
            (ConformanceProbe.ServerRejectsDocumentedValue, "50"),
        }));
        Assert.That(result.Findings[0].Message, Is.EqualTo(
            "OpenAPI declares 1 through 50 for 'quantity' in the request body of POST /items, but the server rejects 1 (HTTP 400), which the document admits."));
    }

    [Test]
    public async Task AServerLooserThanItsDocumentedUpperBoundIsReported()
    {
        using var service = new FakeService((uri, body) => Quantity(body) is >= 1 and <= 100 ? 200 : 400);
        var result = await Run(BodyDocument, service, "--allow-writes");
        Assert.That(result.Findings.Select(static finding => (finding.Kind, finding.Value)), Is.EqualTo(new[]
        {
            (ConformanceProbe.ServerAcceptsUndocumentedValue, "51"),
        }));
        Assert.That(result.Matched, Is.EqualTo(3));
        Assert.That(result.Inconclusive, Is.Zero);
    }

    [Test]
    public async Task APathParameterIsProbedAndLocated()
    {
        using var service = new FakeService((uri, body) => PathId(uri) is >= 1 and <= 90 ? 200 : 400);
        var result = await Run(PathDocument, service);
        Assert.That(result.Findings, Has.Length.EqualTo(1));
        Assert.That(result.Findings[0].Location, Is.EqualTo("path"));
        Assert.That(result.Findings[0].Value, Is.EqualTo("100"));
    }

    [Test]
    public async Task AServiceThatRejectsTheMidpointStillSamplesAndProbesItsBounds()
    {
        // The service accepts only 95 through 100, so the midpoint 50 and the value next to each bound are rejected.
        using var service = new FakeService((uri, body) => PathId(uri) is >= 95 and <= 100 ? 200 : 400);
        var result = await Run(PathDocument, service);
        Assert.That(result.Skipped, Is.Empty);
        Assert.That(result.Findings.Select(static finding => (finding.Kind, finding.Value)), Is.EqualTo(new[]
        {
            (ConformanceProbe.ServerRejectsDocumentedValue, "1"),
        }));
    }

    [Test]
    public void AnExclusiveBoundSetToFalseIsReadWithoutFailing()
    {
        const string document = """
            {"openapi":"3.0.1","paths":{"/a":{"get":{"parameters":[{"name":"x","in":"query","schema":{"type":"integer","minimum":5,"exclusiveMinimum":false,"maximum":9,"exclusiveMaximum":false}}]}}}}
            """;
        var parameter = OpenApiProbeModel.Read(document)[0].Parameters[0];
        Assert.That(parameter.Minimum, Is.EqualTo(5L));
        Assert.That(parameter.Maximum, Is.EqualTo(9L));
    }

    [Test]
    public void AFractionalBoundAdmitsTheIntegersInsideIt()
    {
        const string document = """
            {"openapi":"3.1.0","paths":{"/a":{"get":{"parameters":[{"name":"x","in":"query","schema":{"type":"integer","minimum":1.5,"exclusiveMaximum":9.5}}]}}}}
            """;
        var parameter = OpenApiProbeModel.Read(document)[0].Parameters[0];
        Assert.That(parameter.Minimum, Is.EqualTo(2L));
        Assert.That(parameter.Maximum, Is.EqualTo(9L));
    }

    [Test]
    public async Task AParameterWithAnEnumerationIsSkippedWithItsReason()
    {
        const string document = """
            {"openapi":"3.0.1","paths":{"/a":{"get":{"parameters":[{"name":"x","in":"query","required":true,"schema":{"type":"integer","enum":[2,5,9],"minimum":1,"maximum":10}}],"responses":{"200":{"description":"OK"}}}}}}
            """;
        using var service = new FakeService((uri, body) => 200);
        var result = await Run(document, service);
        Assert.That(result.Probes, Is.Zero);
        Assert.That(result.Skipped, Has.Length.EqualTo(1));
        Assert.That(result.Skipped[0], Does.Contain("enum"));
        Assert.That(service.Requests, Is.Empty);
    }

    [Test]
    public async Task AParameterReferenceIsFollowedToItsComponent()
    {
        const string document = """
            {"openapi":"3.0.1","paths":{"/items":{"get":{"parameters":[{"$ref":"#/components/parameters/Limit"}],"responses":{"200":{"description":"OK"}}}}},
            "components":{"parameters":{"Limit":{"name":"limit","in":"query","schema":{"type":"integer","minimum":1,"maximum":100}}}}}
            """;
        using var service = new FakeService((uri, body) => QueryInt(uri, "limit") is >= 1 and <= 90 ? 200 : 400);
        var result = await Run(document, service);
        Assert.That(result.Findings, Has.Length.EqualTo(1));
        Assert.That(result.Findings[0].Parameter, Is.EqualTo("limit"));
        Assert.That(result.Findings[0].Value, Is.EqualTo("100"));
    }

    [Test]
    public void AnUnreadableParameterReferenceSkipsTheOperation()
    {
        const string document = """
            {"openapi":"3.0.1","paths":{"/items":{"get":{"parameters":[{"$ref":"#/components/parameters/Missing"}],"responses":{"200":{"description":"OK"}}}}}}
            """;
        var operation = OpenApiProbeModel.Read(document)[0];
        Assert.That(operation.SkipReason, Does.Contain("parameter reference"));
    }

    [Test]
    public async Task ACombinationOfSampleValuesIsFoundWhenParametersDependOnEachOther()
    {
        const string document = """
            {"openapi":"3.0.1","paths":{"/pair":{"get":{"parameters":[{"name":"a","in":"query","required":true,"schema":{"type":"integer","minimum":1,"maximum":100}},{"name":"b","in":"query","required":true,"schema":{"type":"integer","minimum":1,"maximum":100}}],"responses":{"200":{"description":"OK"}}}}}}
            """;

        // The service accepts a only from 90 through 100 and b only from 1 through 10, so no single candidate
        // position for either parameter is valid on its own: the sample must pair them.
        using var service = new FakeService((uri, body) =>
            QueryInt(uri, "a") is >= 90 and <= 100 && QueryInt(uri, "b") is >= 1 and <= 10 ? 200 : 400);
        var result = await Run(document, service);
        Assert.That(result.Skipped, Is.Empty);
        Assert.That(result.Probes, Is.EqualTo(8));
    }

    [Test]
    public async Task AWriteIsNotSentWithoutAllowWrites()
    {
        using var service = new FakeService((uri, body) => 200);
        var result = await Run(BodyDocument, service);
        Assert.That(result.Probes, Is.Zero);
        Assert.That(result.Skipped, Is.EqualTo(WriteSkipped));
        Assert.That(service.Requests, Is.Empty);
    }

    [Test]
    public async Task AComposedBodyIsSkippedWithItsReason()
    {
        const string composed = """
            {"openapi":"3.0.1","paths":{"/items":{"post":{"requestBody":{"content":{"application/json":{"schema":{"allOf":[{"type":"object"}]}}}},"responses":{"200":{"description":"OK"}}}}}}
            """;
        using var service = new FakeService((uri, body) => 200);
        var result = await Run(composed, service, "--allow-writes");
        Assert.That(result.Probes, Is.Zero);
        Assert.That(result.Skipped, Has.Length.EqualTo(1));
        Assert.That(result.Skipped[0], Does.Contain("composed"));
        Assert.That(service.Requests, Is.Empty);
    }

    [Test]
    public async Task AFailedSampleRequestSkipsTheOperationInsteadOfJudgingItsBounds()
    {
        using var service = new FakeService((uri, body) => 404);
        var result = await Run(PathDocument, service);
        Assert.That(result.Probes, Is.Zero);
        Assert.That(result.Skipped, Has.Length.EqualTo(1));
        Assert.That(result.Skipped[0], Does.Contain("returned 404"));
    }

    [Test]
    public void ANonLocalBaseUrlIsRefusedUnlessRemoteIsAllowed()
    {
        var refused = Rejects<ArgumentException>(static () =>
        {
            ConformanceOptions.Parse(["conformance", "--document", "openapi.json", "--base-url", "https://api.example.com"]);
        });
        Assert.That(refused!.Message, Does.Contain("local host"));
        Assert.That(ConformanceOptions.Parse(
            ["conformance", "--document", "openapi.json", "--base-url", "https://api.example.com", "--allow-remote"]).BaseUrl.Host,
            Is.EqualTo("api.example.com"));
    }

    [TestCase("http://localhost:5000")]
    [TestCase("http://127.0.0.1:5000")]
    [TestCase("http://[::1]:5000")]
    [TestCase("https://app.localhost:5001")]
    [TestCase("https://app.test")]
    public void LocalHostsAreAccepted(string root)
    {
        ArgumentNullException.ThrowIfNull(root);
        Assert.That(ConformanceOptions.Parse(["conformance", "--document", "openapi.json", "--base-url", root]).BaseUrl.IsAbsoluteUri, Is.True);
    }

    [Test]
    public void OptionsAreValidatedBeforeAnyRequestIsSent()
    {
        Rejects<ArgumentException>(static () =>
        {
            ConformanceOptions.Parse(["conformance", "--document", "openapi.json", "--base-url", "ftp://localhost"]);
        });
        Rejects<ArgumentException>(static () =>
        {
            ConformanceOptions.Parse(["conformance", "--document", "openapi.json", "--base-url", "http://localhost", "--timeout", "0"]);
        });
        Rejects<ArgumentException>(static () =>
        {
            ConformanceOptions.Parse(["conformance", "--document", "openapi.json", "--base-url", "http://localhost", "--header", "NoColon"]);
        });
        Rejects<ArgumentException>(static () =>
        {
            ConformanceOptions.Parse(["conformance", "--document", "openapi.json", "--base-url", "http://localhost", "--base-url", "http://localhost"]);
        });
        Rejects<ArgumentException>(static () =>
        {
            ConformanceOptions.Parse(["conformance", "--base-url", "http://localhost"]);
        });
    }

    [Test]
    public void AHeaderIsSplitAtItsFirstColon()
    {
        var options = ConformanceOptions.Parse(
            ["conformance", "--document", "openapi.json", "--base-url", "http://localhost", "--header", "Authorization: Bearer a:b"]);
        Assert.That(options.Headers, Is.EqualTo(new[] { new KeyValuePair<string, string>("Authorization", "Bearer a:b") }));
    }

    [Test]
    public void ANonOpenApi3DocumentIsRejected()
    {
        Rejects<InvalidDataException>(static () => OpenApiProbeModel.Read("{\"swagger\":\"2.0\"}"));
        Rejects<InvalidDataException>(static () => OpenApiProbeModel.Read("{\"openapi\": "));
    }

    [Test]
    public void ExclusiveBoundsAreReadForBothOpenApiVersions()
    {
        const string exclusive = """
            {"openapi":"3.0.1","paths":{"/a":{"get":{"parameters":[{"name":"x","in":"query","schema":{"type":"integer","minimum":5,"exclusiveMinimum":true,"maximum":9}}]}}},
            "components":{}}
            """;
        const string exclusive31 = """
            {"openapi":"3.1.0","paths":{"/a":{"get":{"parameters":[{"name":"x","in":"query","schema":{"type":"integer","exclusiveMinimum":4,"exclusiveMaximum":10}}]}}}}
            """;
        var parameter = OpenApiProbeModel.Read(exclusive)[0].Parameters[0];
        Assert.That(parameter.Minimum, Is.EqualTo(6L));
        Assert.That(parameter.Maximum, Is.EqualTo(9L));
        parameter = OpenApiProbeModel.Read(exclusive31)[0].Parameters[0];
        Assert.That(parameter.Minimum, Is.EqualTo(5L));
        Assert.That(parameter.Maximum, Is.EqualTo(9L));
    }

    // One delegate overload, so a lambda passed here has no ambiguous conversion.
    private static T Rejects<T>(Action code) where T : Exception
    {
        return Assert.Throws<T>(code)!;
    }

    // The integer value of a query parameter; an absent one is outside every range the tests declare.
    private static long QueryInt(Uri uri, string name)
    {
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (parts[0] == name)
            {
                return long.Parse(parts[1], CultureInfo.InvariantCulture);
            }
        }

        return long.MinValue;
    }

    private static long Quantity(string? body)
    {
        return JsonNode.Parse(body ?? "{}")!["quantity"]!.GetValue<long>();
    }

    private static long PathId(Uri uri)
    {
        return long.Parse(uri.AbsolutePath.Split('/')[^1], CultureInfo.InvariantCulture);
    }

    private static async Task<ConformanceResult> Run(string document, FakeService service, params string[] extra)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(service);
        var args = new List<string> { "conformance", "--document", "openapi.json", "--base-url", "http://localhost:5000" };
        args.AddRange(extra);
        var options = ConformanceOptions.Parse([.. args]);
        return await ConformanceProbe.RunAsync(OpenApiProbeModel.Read(document), options, service, TestContext.CurrentContext.CancellationToken);
    }

    // A service that answers each request with the status its rule chooses from the URI and the body.
    private sealed class FakeService(Func<Uri, string?, int> respond) : HttpMessageHandler
    {
        internal List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(request.Method + " " + request.RequestUri!.PathAndQuery);
            return new HttpResponseMessage((HttpStatusCode)respond(request.RequestUri!, body));
        }
    }
}
