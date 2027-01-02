using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using NUnit.Framework;
using SharpProof.Tool;

namespace SharpProof.Tool.Test;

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
        var result = await RunAsync(BodyDocument, service, "--allow-writes");

        Assert.That(result.Probes, Is.EqualTo(4));
        Assert.That(
            result.Findings.Select(static finding => (finding.Kind, finding.Value)),
            Is.EqualTo(
                new[] { (ConformanceProbe.ServerRejectsDocumentedValue, "1"), (ConformanceProbe.ServerRejectsDocumentedValue, "50") }
            )
        );
        Assert.That(
            result.Findings[0].Message,
            Is.EqualTo(
                "OpenAPI declares 1 through 50 for 'quantity' in the request body of POST /items, but the server rejects 1 (HTTP 400), which the document admits."
            )
        );
    }

    [Test]
    public async Task AServerLooserThanItsDocumentedUpperBoundIsReported()
    {
        using var service = new FakeService((uri, body) => Quantity(body) is >= 1 and <= 100 ? 200 : 400);
        var result = await RunAsync(BodyDocument, service, "--allow-writes");

        Assert.That(
            result.Findings.Select(static finding => (finding.Kind, finding.Value)),
            Is.EqualTo(new[] { (ConformanceProbe.ServerAcceptsUndocumentedValue, "51") })
        );
        Assert.That(result.Matched, Is.EqualTo(3));
        Assert.That(result.Inconclusive, Is.Zero);
    }

    [Test]
    public async Task APathParameterIsProbedAndLocated()
    {
        using var service = new FakeService((uri, body) => PathId(uri) is >= 1 and <= 90 ? 200 : 400);
        var result = await RunAsync(PathDocument, service);

        Assert.That(result.Findings, Has.Length.EqualTo(1));
        Assert.That(result.Findings[0].Location, Is.EqualTo("path"));
        Assert.That(result.Findings[0].Value, Is.EqualTo("100"));
    }

    [Test]
    public async Task AServiceThatRejectsTheMidpointStillSamplesAndProbesItsBounds()
    {
        using var service = new FakeService((uri, body) => PathId(uri) is >= 95 and <= 100 ? 200 : 400);
        var result = await RunAsync(PathDocument, service);

        Assert.That(result.Skipped, Is.Empty);
        Assert.That(
            result.Findings.Select(static finding => (finding.Kind, finding.Value)),
            Is.EqualTo(new[] { (ConformanceProbe.ServerRejectsDocumentedValue, "1") })
        );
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

    [TestCase("""{"type":"integer","minimum":10,"maximum":5}""")]
    [TestCase("""{"type":"integer","minimum":1.2,"maximum":1.8}""")]
    [TestCase("""{"type":"integer","exclusiveMinimum":1,"exclusiveMaximum":2}""")]
    [TestCase("""{"type":"integer","minimum":5,"exclusiveMinimum":true,"maximum":5}""")]
    public async Task AnUnsatisfiableIntegerRangeSkipsOperationInsteadOfThrowing(string schema)
    {
        var document =
            """{"openapi":"3.1.0","paths":{"/empty":{"get":{"parameters":[{"name":"x","in":"query","required":true,"schema":"""
            + schema
            + """}],"responses":{"200":{"description":"OK"}}}}}}""";
        using var service = new FakeService((uri, body) => 200);
        var result = await RunAsync(document, service);

        Assert.That(result.Probes, Is.Zero);
        Assert.That(result.Skipped, Has.Length.EqualTo(1));
        Assert.That(result.Skipped[0], Does.Contain("unsatisfiable integer range"));
        Assert.That(service.Requests, Is.Empty);
    }

    [Test]
    public async Task AValidSingleIntegerOperationIsStillProbedAlongsideAnUnsatisfiableOne()
    {
        const string document = """
            {"openapi":"3.1.0","paths":{
              "/empty":{"get":{"parameters":[{"name":"x","in":"query","required":true,"schema":{"type":"integer","exclusiveMinimum":1,"exclusiveMaximum":2}}],"responses":{"200":{"description":"OK"}}}},
              "/valid":{"get":{"parameters":[{"name":"x","in":"query","required":true,"schema":{"type":"integer","minimum":1.5,"exclusiveMaximum":2.5}}],"responses":{"200":{"description":"OK"}}}}
            }}
            """;
        using var service = new FakeService((uri, body) => QueryInt(uri, "x") == 2 ? 200 : 400);
        var result = await RunAsync(document, service);

        Assert.That(result.Skipped, Has.Length.EqualTo(1));
        Assert.That(result.Skipped[0], Does.StartWith("GET /empty:").And.Contain("unsatisfiable integer range"));
        Assert.That(result.Findings, Is.Empty);
        Assert.That(result.Matched, Is.EqualTo(4));
        Assert.That(result.Inconclusive, Is.Zero);
    }

    [Test]
    public async Task AParameterWithAnEnumerationIsSkippedWithItsReason()
    {
        const string document = """
            {"openapi":"3.0.1","paths":{"/a":{"get":{"parameters":[{"name":"x","in":"query","required":true,"schema":{"type":"integer","enum":[2,5,9],"minimum":1,"maximum":10}}],"responses":{"200":{"description":"OK"}}}}}}
            """;
        using var service = new FakeService((uri, body) => 200);
        var result = await RunAsync(document, service);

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
        var result = await RunAsync(document, service);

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
    public async Task ChainedComponentReferencesAndRequestBodyReferencesAreFollowed()
    {
        const string document = """
            {"openapi":"3.0.1","paths":{
              "/items":{"get":{"parameters":[{"$ref":"#/components/parameters/AliasLimit"}],"responses":{"200":{"description":"OK"}}}},
              "/orders":{"post":{"requestBody":{"$ref":"#/components/requestBodies/AliasOrder"},"responses":{"200":{"description":"OK"}}}}
            },
            "components":{
              "parameters":{
                "AliasLimit":{"$ref":"#/components/parameters/Limit"},
                "Limit":{"name":"limit","in":"query","schema":{"$ref":"#/components/schemas/AliasBound"}}
              },
              "requestBodies":{
                "AliasOrder":{"$ref":"#/components/requestBodies/Order"},
                "Order":{"content":{"application/json":{"schema":{"type":"object","properties":{"quantity":{"$ref":"#/components/schemas/AliasBound"}}}}}}
              },
              "schemas":{
                "AliasBound":{"$ref":"#/components/schemas/Bound"},
                "Bound":{"type":"integer","minimum":1,"maximum":10}
              }
            }}
            """;
        using var service = new FakeService((uri, body) =>
            (uri.AbsolutePath == "/items" ? QueryInt(uri, "limit") : Quantity(body)) is >= 1 and <= 8 ? 200 : 400
        );
        var result = await RunAsync(document, service, "--allow-writes");

        Assert.That(result.Skipped, Is.Empty);
        Assert.That(result.Probes, Is.EqualTo(8));
        Assert.That(
            result.Findings.Select(static finding => (finding.Operation, finding.Parameter, finding.Value)),
            Is.EqualTo(new[] { ("GET /items", "limit", "10"), ("POST /orders", "quantity", "10") })
        );
    }

    [TestCase(
        """{"openapi":"3.0.1","paths":{"/a":{"post":{"requestBody":{"$ref":"#/components/requestBodies/Missing"},"responses":{"200":{"description":"OK"}}}}}}""",
        "request body reference"
    )]
    [TestCase(
        """{"openapi":"3.0.1","paths":{"/a":{"post":{"requestBody":{"content":{"application/json":{"schema":{"$ref":"#/components/schemas/LoopA"}}}},"responses":{"200":{"description":"OK"}}}}},"components":{"schemas":{"LoopA":{"$ref":"#/components/schemas/LoopB"},"LoopB":{"$ref":"#/components/schemas/LoopA"}}}}""",
        "schema cannot be read"
    )]
    [TestCase(
        """{"openapi":"3.0.1","paths":{"/a":{"get":{"parameters":[{"$ref":"#/components/parameters/Self"}],"responses":{"200":{"description":"OK"}}}}},"components":{"parameters":{"Self":{"$ref":"#/components/parameters/Self"}}}}""",
        "parameter reference"
    )]
    [TestCase(
        """{"openapi":"3.0.1","paths":{"/a":{"get":{"parameters":[{"$ref":"#/components/schemas/WrongSection"}],"responses":{"200":{"description":"OK"}}}}},"components":{"schemas":{"WrongSection":{"name":"x","in":"query","schema":{"type":"integer"}}}}}""",
        "parameter reference"
    )]
    public void CyclicMissingOrCrossSectionReferencesSkipSafely(string document, string reason)
    {
        var operation = OpenApiProbeModel.Read(document)[0];

        Assert.That(operation.SkipReason, Does.Contain(reason));
    }

    [Test]
    public async Task ACombinationOfSampleValuesIsFoundWhenParametersDependOnEachOther()
    {
        const string document = """
            {"openapi":"3.0.1","paths":{"/pair":{"get":{"parameters":[{"name":"a","in":"query","required":true,"schema":{"type":"integer","minimum":1,"maximum":100}},{"name":"b","in":"query","required":true,"schema":{"type":"integer","minimum":1,"maximum":100}}],"responses":{"200":{"description":"OK"}}}}}}
            """;

        using var service = new FakeService(
            (uri, body) => QueryInt(uri, "a") is >= 90 and <= 100 && QueryInt(uri, "b") is >= 1 and <= 10 ? 200 : 400
        );
        var result = await RunAsync(document, service);

        Assert.That(result.Skipped, Is.Empty);
        Assert.That(result.Probes, Is.EqualTo(8));
    }

    [Test]
    public async Task AWriteIsNotSentWithoutAllowWrites()
    {
        using var service = new FakeService((uri, body) => 200);
        var result = await RunAsync(BodyDocument, service);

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
        var result = await RunAsync(composed, service, "--allow-writes");

        Assert.That(result.Probes, Is.Zero);
        Assert.That(result.Skipped, Has.Length.EqualTo(1));
        Assert.That(result.Skipped[0], Does.Contain("composed"));
        Assert.That(service.Requests, Is.Empty);
    }

    [Test]
    public async Task AFailedSampleRequestSkipsTheOperationInsteadOfJudgingItsBounds()
    {
        using var service = new FakeService((uri, body) => 404);
        var result = await RunAsync(PathDocument, service);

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
        Assert.That(
            ConformanceOptions
                .Parse(["conformance", "--document", "openapi.json", "--base-url", "https://api.example.com", "--allow-remote"])
                .BaseUrl.Host,
            Is.EqualTo("api.example.com")
        );
    }

    [TestCase("http://localhost:5000")]
    [TestCase("http://127.0.0.1:5000")]
    [TestCase("http://[::1]:5000")]
    [TestCase("https://app.localhost:5001")]
    [TestCase("https://app.test")]
    public void LocalHostsAreAccepted(string root)
    {
        ArgumentNullException.ThrowIfNull(root);

        Assert.That(
            ConformanceOptions.Parse(["conformance", "--document", "openapi.json", "--base-url", root]).BaseUrl.IsAbsoluteUri,
            Is.True
        );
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
            ConformanceOptions.Parse([
                "conformance",
                "--document",
                "openapi.json",
                "--base-url",
                "http://localhost",
                "--header",
                "NoColon",
            ]);
        });
        Rejects<ArgumentException>(static () =>
        {
            ConformanceOptions.Parse([
                "conformance",
                "--document",
                "openapi.json",
                "--base-url",
                "http://localhost",
                "--base-url",
                "http://localhost",
            ]);
        });
        Rejects<ArgumentException>(static () =>
        {
            ConformanceOptions.Parse(["conformance", "--base-url", "http://localhost"]);
        });
    }

    [Test]
    public void AHeaderIsSplitAtItsFirstColon()
    {
        var options = ConformanceOptions.Parse([
            "conformance",
            "--document",
            "openapi.json",
            "--base-url",
            "http://localhost",
            "--header",
            "Authorization: Bearer a:b",
        ]);

        Assert.That(options.Headers, Is.EqualTo(new[] { new KeyValuePair<string, string>("Authorization", "Bearer a:b") }));
    }

    [Test]
    public void InlineValuesShortOutputAliasAndRepeatableHeadersWorkThroughSharedParser()
    {
        var options = ConformanceOptions.Parse(["conformance", "--document=openapi.json", "--base-url=http://localhost:5000", "--header=Authorization: Basic dXNlcjpwYXNz==", "--header=X-Trace: 1", "--timeout=5", "-o", "report.json", "--allow-writes"]);
        Assert.That(options.Document, Is.EqualTo("openapi.json"));
        Assert.That(options.BaseUrl, Is.EqualTo(new Uri("http://localhost:5000")));
        Assert.That(options.Headers, Is.EqualTo(new[] { new KeyValuePair<string, string>("Authorization", "Basic dXNlcjpwYXNz=="), new KeyValuePair<string, string>("X-Trace", "1") }));
        Assert.That(options.Timeout, Is.EqualTo(TimeSpan.FromSeconds(5)));
        Assert.That(options.OutputPath, Is.EqualTo("report.json"));
        Assert.That(options.AllowWrites, Is.True);
        var typo = Rejects<ArgumentException>(static () => ConformanceOptions.Parse(["conformance", "--documnt", "openapi.json", "--base-url", "http://localhost"]));
        Assert.That(typo.Message, Does.Contain("Unknown option --documnt").And.Contain("Did you mean --document?"));
    }

    [TestCase("--document=openapi.json|--base-url=http://localhost|--output|a.json|-o|b.json", "Duplicate option --output")]
    [TestCase("--document=openapi.json|--base-url=http://localhost|--allow-writes=true", "does not take a value")]
    [TestCase("--document=openapi.json|--base-url=http://localhost|--allow-remote=false", "does not take a value")]
    [TestCase("--document=|--base-url=http://localhost", "Missing value for --document")]
    public void SharedParserRejectsAmbiguousConformanceFlags(string command, string diagnostic)
    {
        ArgumentNullException.ThrowIfNull(command);
        Assert.That(Rejects<ArgumentException>(() => ConformanceOptions.Parse(["conformance", .. command.Split('|')])).Message, Does.Contain(diagnostic));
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

    [Test]
    public async Task TheCommandReportsFindingsWritesTheReportAndExitsWithOne()
    {
        var document = await TempFileAsync(BodyDocument);
        var report = Path.GetTempFileName();
        try
        {
            using var service = new FakeService((uri, body) => Quantity(body) is >= 2 and <= 40 ? 200 : 400);
            using var output = new StringWriter(CultureInfo.InvariantCulture);
            var exit = await ConformanceCommand.RunAsync(
                [
                    "conformance",
                    "--document",
                    document,
                    "--base-url",
                    "http://localhost:5000",
                    "--allow-writes",
                    "--header",
                    "X-Test: 1",
                    "--output",
                    report,
                ],
                output,
                TestContext.CurrentContext.CancellationToken,
                service
            );
            Assert.That(exit, Is.EqualTo(1));
            Assert.That(output.ToString(), Does.Contain("FINDING OpenAPI declares 1 through 50 for 'quantity'"));
            Assert.That(service.Headers, Does.Contain("X-Test: 1"));
            var json = await File.ReadAllTextAsync(report, TestContext.CurrentContext.CancellationToken);
            Assert.That(json, Does.Contain("\"Schema\": \"SharpProof.Conformance\""));
            Assert.That(json, Does.Contain("\"Probes\": 4"));
            Assert.That(json, Does.Contain("\"Kind\": \"server-rejects-documented-value\""));
        }
        finally
        {
            File.Delete(document);
            File.Delete(report);
        }
    }

    [Test]
    public async Task ACleanRunExitsWithZeroAndNamesEachSkippedOperation()
    {
        const string document = """
            {"openapi":"3.0.1","paths":{"/items/{id}":{"get":{"parameters":[{"name":"id","in":"path","required":true,"schema":{"type":"integer","minimum":1,"maximum":100}}],"responses":{"200":{"description":"OK"}}}},
            "/compose":{"post":{"requestBody":{"content":{"application/json":{"schema":{"allOf":[{"type":"object"}]}}}},"responses":{"200":{"description":"OK"}}}}}}
            """;
        var path = await TempFileAsync(document);
        try
        {
            using var service = new FakeService((uri, body) => PathId(uri) is >= 1 and <= 100 ? 200 : 400);
            using var output = new StringWriter(CultureInfo.InvariantCulture);
            var exit = await ConformanceCommand.RunAsync(
                ["conformance", "--document", path, "--base-url", "http://localhost:5000"],
                output,
                TestContext.CurrentContext.CancellationToken,
                service
            );
            Assert.That(exit, Is.Zero);
            Assert.That(output.ToString(), Does.Contain("skipped POST /compose"));
            Assert.That(output.ToString(), Does.Contain("Probes sent: 4; matched: 4; inconclusive: 0; findings: 0."));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task AServiceThatAnswersProbesInconclusivelyIsNotJudged()
    {
        using var service = new FakeService((uri, body) => PathId(uri) == 50 ? 200 : 500);
        var result = await RunAsync(PathDocument, service);

        Assert.That(result.Findings, Is.Empty);
        Assert.That(result.Inconclusive, Is.EqualTo(4));
    }

    [Test]
    public async Task ASampleSearchStopsAtItsBudget()
    {
        const string document = """
            {"openapi":"3.0.1","paths":{"/three":{"get":{"parameters":[{"name":"a","in":"query","required":true,"schema":{"type":"integer","minimum":1,"maximum":100}},{"name":"b","in":"query","required":true,"schema":{"type":"integer","minimum":1,"maximum":100}},{"name":"c","in":"query","required":true,"schema":{"type":"integer","minimum":1,"maximum":100}}],"responses":{"200":{"description":"OK"}}}}}}
            """;
        using var service = new FakeService((uri, body) => 400);
        var result = await RunAsync(document, service);

        Assert.That(result.Skipped, Has.Length.EqualTo(1));
        Assert.That(result.Skipped[0], Does.Contain("returned 400"));
        Assert.That(service.Requests, Has.Count.EqualTo(32));
    }

    [Test]
    public async Task ATransportFailureLeavesTheOperationUnjudged()
    {
        using var service = new BrokenService();
        var result = await RunAsync(PathDocument, service);

        Assert.That(result.Probes, Is.Zero);
        Assert.That(result.Skipped[0], Does.Contain("no response"));
    }

    [Test]
    public async Task AProbeThatTimesOutIsInconclusive()
    {
        var options = new ConformanceOptions(
            "openapi.json",
            new Uri("http://localhost:5000"),
            ImmutableArray<KeyValuePair<string, string>>.Empty,
            TimeSpan.FromMilliseconds(50),
            false,
            null
        );
        using var service = new TimingOutService();
        var result = await ConformanceProbe.RunAsync(
            OpenApiProbeModel.Read(PathDocument),
            options,
            service,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Probes, Is.EqualTo(4));
        Assert.That(result.Inconclusive, Is.EqualTo(4));
        Assert.That(result.Findings, Is.Empty);
    }

    [Test]
    public async Task AMinimumOnlyBoundIsReportedAsAtLeast()
    {
        const string document = """
            {"openapi":"3.0.1","paths":{"/a":{"get":{"parameters":[{"name":"n","in":"query","required":true,"schema":{"type":"integer","minimum":1}}],"responses":{"200":{"description":"OK"}}}}}}
            """;
        using var service = new FakeService((uri, body) => QueryInt(uri, "n") >= 2 ? 200 : 400);
        var result = await RunAsync(document, service);

        Assert.That(result.Findings, Has.Length.EqualTo(1));
        Assert.That(result.Findings[0].Message, Does.Contain("at least 1"));
        Assert.That(result.Findings[0].Operation, Is.EqualTo("GET /a"));
        Assert.That(result.Findings[0].Status, Is.EqualTo(400));
    }

    [Test]
    public async Task AMaximumOnlyBoundIsReportedAsAtMost()
    {
        const string document = """
            {"openapi":"3.0.1","paths":{"/a":{"get":{"parameters":[{"name":"n","in":"query","required":true,"schema":{"type":"integer","maximum":100}}],"responses":{"200":{"description":"OK"}}}}}}
            """;
        using var service = new FakeService((uri, body) => 200);
        var result = await RunAsync(document, service);

        Assert.That(result.Findings, Has.Length.EqualTo(1));
        Assert.That(result.Findings[0].Message, Does.Contain("at most 100"));
    }

    [Test]
    public void HeaderCookieAndUnnamedParametersAreNotProbedAndDoNotSkipTheOperation()
    {
        const string document = """
            {"openapi":"3.0.1","paths":{"/a":{"get":{"parameters":[{"name":"X-Trace","in":"header","schema":{"type":"string"}},{"name":"session","in":"cookie","schema":{"type":"string"}},{"in":"query","schema":{"type":"integer"}},{"name":"n","in":"query","required":true,"schema":{"type":"integer","minimum":1,"maximum":10}}],"responses":{"200":{"description":"OK"}}}}}}
            """;
        var operation = OpenApiProbeModel.Read(document)[0];

        Assert.That(operation.SkipReason, Is.Null);
        Assert.That(operation.Parameters, Has.Length.EqualTo(1));
        Assert.That(operation.Parameters[0].Name, Is.EqualTo("n"));
        Assert.That(operation.Parameters[0].Required, Is.True);
        Assert.That(operation.Parameters[0].Sample.ToJsonString(), Is.EqualTo("5"));
    }

    [TestCase(
        """{"openapi":"3.0.1","paths":{"/a":{"post":{"requestBody":{"content":{"text/plain":{"schema":{"type":"string"}}}},"responses":{"200":{"description":"OK"}}}}}}""",
        "not declared as JSON"
    )]
    [TestCase(
        """{"openapi":"3.0.1","paths":{"/a":{"post":{"requestBody":{"content":{"application/json":{"schema":{"$ref":"#/components/schemas/Missing"}}}},"responses":{"200":{"description":"OK"}}}}}}""",
        "cannot be read"
    )]
    [TestCase(
        """{"openapi":"3.0.1","paths":{"/a":{"post":{"requestBody":{"content":{"application/json":{"schema":{"type":"object"}}}},"responses":{"200":{"description":"OK"}}}}}}""",
        "no object properties"
    )]
    [TestCase(
        """{"openapi":"3.0.1","paths":{"/a":{"post":{"requestBody":{"content":{"application/json":{"schema":{"type":"object","properties":{"kind":{"type":"integer","enum":[1,2]}}}}}},"responses":{"200":{"description":"OK"}}}}}}""",
        "enum"
    )]
    public void AnUnreadableRequestBodyIsSkippedWithItsReason(string document, string reason)
    {
        var operation = OpenApiProbeModel.Read(document)[0];

        Assert.That(operation.SkipReason, Does.Contain(reason));
    }

    [Test]
    public void APropertyReferenceThatCannotBeFollowedIsReadWithoutBounds()
    {
        const string document = """
            {"openapi":"3.0.1","paths":{"/a":{"post":{"requestBody":{"content":{"application/json":{"schema":{"type":"object","properties":{"nested":{"$ref":"#/components/schemas/Missing"}}}}}},"responses":{"200":{"description":"OK"}}}}}}
            """;
        var operation = OpenApiProbeModel.Read(document)[0];

        Assert.That(operation.SkipReason, Is.Null);
        Assert.That(operation.Parameters[0].Minimum, Is.Null);
        Assert.That(operation.Parameters[0].Maximum, Is.Null);
    }

    [Test]
    public void ADocumentWithoutPathsHasNoOperations()
    {
        Assert.That(OpenApiProbeModel.Read("{\"openapi\":\"3.0.1\"}"), Is.Empty);
    }

    [Test]
    public void AMaximumWithItsExclusiveFlagIsOneBelowIt()
    {
        const string document = """
            {"openapi":"3.0.1","paths":{"/a":{"get":{"parameters":[{"name":"x","in":"query","schema":{"type":"integer","maximum":9,"exclusiveMaximum":true}}]}}}}
            """;

        Assert.That(OpenApiProbeModel.Read(document)[0].Parameters[0].Maximum, Is.EqualTo(8L));
    }

    [Test]
    public void SamplesFollowTheDeclaredTypeAndAnUnboundedIntegerSamplesOne()
    {
        const string document = """
            {"openapi":"3.0.1","paths":{"/a":{"get":{"parameters":[{"name":"flag","in":"query","required":true,"schema":{"type":"boolean"}},{"name":"ratio","in":"query","required":true,"schema":{"type":"number"}},{"name":"count","in":"query","required":true,"schema":{"type":"integer"}}]}}}}
            """;
        var parameters = OpenApiProbeModel.Read(document)[0].Parameters;

        Assert.That(parameters[0].Sample.ToJsonString(), Is.EqualTo("true"));
        Assert.That(parameters[1].Sample.ToJsonString(), Is.EqualTo("1"));
        Assert.That(parameters[2].Sample.ToJsonString(), Is.EqualTo("1"));
        Assert.That(parameters[2].Minimum, Is.Null);
        Assert.That(parameters[2].Maximum, Is.Null);
    }

    [Test]
    public void AParameterNeedsAtLeastOneCandidate()
    {
        Rejects<ArgumentException>(static () =>
        {
            _ = new ProbeParameter("x", ProbeLocation.Query, true, ImmutableArray<JsonNode>.Empty, null, null, null);
        });
    }

    [TestCase("positional|--document|openapi.json|--base-url|http://localhost", "Expected a named --option.")]
    [TestCase("--document|openapi.json|--base-url|http://localhost|--allow-writes|--allow-writes", "Duplicate option --allow-writes")]
    [TestCase("--document|openapi.json|--base-url|http://localhost|--frob|x", "Unknown option --frob")]
    [TestCase("--document|openapi.json|--base-url|http://localhost|--output", "Missing value for --output")]
    [TestCase("--document|openapi.json|--base-url|http://localhost|--header| :value", "--header must be written as Name: value.")]
    public void MalformedOptionsAreNamed(string command, string diagnostic)
    {
        ArgumentNullException.ThrowIfNull(command);

        var args = command.Split('|').Prepend("conformance").ToArray();
        var error = Rejects<ArgumentException>(() => ConformanceOptions.Parse(args));

        Assert.That(error.Message, Does.Contain(diagnostic));
    }

    [Test]
    public async Task TheRouterDispatchesConformanceBeforeTheSharedOptionParser()
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);

        var exit = await DeveloperCommands.RunAsync(
            [
                "conformance",
                "--document",
                "missing-openapi.json",
                "--base-url",
                "http://localhost:5000",
                "--header",
                "A: 1",
                "--header",
                "B: 2",
            ],
            output,
            error,
            static _ => Task.FromResult("unused"),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(exit, Is.EqualTo(2));
        Assert.That(error.ToString(), Does.Contain("SharpProof:"));
    }

    private static async Task<string> TempFileAsync(string content)
    {
        var path = Path.GetTempFileName();
        await File.WriteAllTextAsync(path, content, TestContext.CurrentContext.CancellationToken);
        return path;
    }

    private static T Rejects<T>(Action code)
        where T : Exception
    {
        return Assert.Throws<T>(code)!;
    }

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

    private static async Task<ConformanceResult> RunAsync(string document, HttpMessageHandler service, params string[] extra)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(service);
        var args = new List<string> { "conformance", "--document", "openapi.json", "--base-url", "http://localhost:5000" };
        args.AddRange(extra);
        var options = ConformanceOptions.Parse([.. args]);
        return await ConformanceProbe.RunAsync(
            OpenApiProbeModel.Read(document),
            options,
            service,
            TestContext.CurrentContext.CancellationToken
        );
    }

    private sealed class FakeService(Func<Uri, string?, int> respond) : HttpMessageHandler
    {
        internal List<string> Requests { get; } = [];

        internal List<string> Headers { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(request.Method + " " + request.RequestUri!.PathAndQuery);
            foreach (var header in request.Headers)
            {
                Headers.AddRange(header.Value.Select(value => header.Key + ": " + value));
            }

            return new HttpResponseMessage((HttpStatusCode)respond(request.RequestUri!, body));
        }
    }

    private sealed class BrokenService : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            throw new HttpRequestException("The service is unreachable.");
        }
    }

    private sealed class TimingOutService : HttpMessageHandler
    {
        private int _calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (_calls++ == 0)
            {
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
