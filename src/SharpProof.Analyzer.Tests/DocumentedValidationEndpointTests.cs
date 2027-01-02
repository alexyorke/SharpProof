using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class DocumentedValidationEndpointTests
{
    private const string OpenApiRule = "SP0062";

    private const string Stubs = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using FastEndpoints;
        namespace FastEndpoints
        {
            public enum Http { GET, POST, PUT, DELETE, PATCH, OPTIONS, HEAD }
            public abstract class BaseEndpoint
            {
                public virtual void Configure() { }
                protected void Get(params string[] routePatterns) { }
                protected void Post(params string[] routePatterns) { }
                protected void Put(params string[] routePatterns) { }
                protected void Delete(params string[] routePatterns) { }
                protected void Patch(params string[] routePatterns) { }
                protected void Options(params string[] routePatterns) { }
                protected void Head(params string[] routePatterns) { }
                public virtual void Verbs(params Http[] methods) { }
                public virtual void Routes(params string[] patterns) { }
                public void AddError(string message) { }
                public void ThrowError(string message, int? statusCode = null) { }
                public void ThrowIfAnyErrors() { }
                protected void RoutePrefixOverride(string routePrefix) { }
                protected void Version(int version, int deprecateAt = 0) { }
                protected void DontVersion() { }
            }
            public abstract class Endpoint<TRequest, TResponse> : BaseEndpoint
            {
                public virtual Task HandleAsync(TRequest req, CancellationToken ct) => Task.CompletedTask;
            }
            public abstract class Endpoint<TRequest> : Endpoint<TRequest, object>
            {
            }
            public abstract class EndpointWithoutRequest<TResponse> : BaseEndpoint
            {
                public virtual Task HandleAsync(CancellationToken ct) => Task.CompletedTask;
            }
        }
        namespace FastEndpoints
        {
            public sealed class EndpointOptions { public string RoutePrefix { get; set; } }
            public sealed class VersioningStub
            {
                public string Prefix { get; set; }
                public string RouteTemplate { get; set; }
                public bool? PrependToRoute { get; set; }
                public int DefaultVersion { get; set; }
            }
            public sealed class FastEndpointsConfig
            {
                public EndpointOptions Endpoints { get; } = new EndpointOptions();
                public VersioningStub Versioning { get; } = new VersioningStub();
                public ValidationStub Validation { get; } = new ValidationStub();
            }
            public sealed class ValidationStub
            {
                public bool EnableDataAnnotationsSupport { get; set; }
            }
            public static class FastEndpointsStartup
            {
                public static void UseFastEndpoints(this object app, Action<FastEndpointsConfig> configure) { }
            }
        }
        namespace System.ComponentModel.DataAnnotations
        {
            [System.AttributeUsage(System.AttributeTargets.Property)]
            public sealed class RangeAttribute : System.Attribute
            {
                public RangeAttribute(int minimum, int maximum) { }
            }
        }
        """;

    private static string Startup(string statement)
    {
        return """
            public static class Startup
            {
                private static readonly string Prefix = "api";

                public static void Configure(object app)
                {
                    app.UseFastEndpoints(c => { STATEMENT });
                }
            }
            """.Replace("STATEMENT", statement, StringComparison.Ordinal);
    }

    private static string Endpoint(string configureBody, string members = "")
    {
        return """
            public sealed class VersionedRequest
            {
                [System.ComponentModel.DataAnnotations.Range(1, 1000)]
                public int Id { get; set; }
            }
            public sealed class VersionedEndpoint : Endpoint<VersionedRequest>
            {
                MEMBERS
                public override void Configure() { BODY }
                public override Task HandleAsync(VersionedRequest req, CancellationToken ct) => Task.CompletedTask;
            }
            """.Replace("MEMBERS", members, StringComparison.Ordinal).Replace("BODY", configureBody, StringComparison.Ordinal);
    }

    [Test]
    public async Task NamedVersionBindsByParameter()
    {
        var diagnostics = await AnalyzeAsync(
            Endpoint("Version(deprecateAt: 5, version: 2); Get(\"/items/{Id}\");"),
            "Id",
            "get",
            "/items/{Id}/v2",
            500
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
    }

    [Test]
    public async Task ASuffixVersionFollowsTheRoute()
    {
        var diagnostics = await AnalyzeAsync(
            Startup("c.Endpoints.RoutePrefix = \"api\";") + Endpoint("Version(1); Get(\"/items/{Id}\");"),
            "Id",
            "get",
            "/api/items/{Id}/v1",
            500
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "of GET /api/items/{Id}/v1,");
    }

    [Test]
    public async Task APrependedVersionPrecedesTheRoute()
    {
        var diagnostics = await AnalyzeAsync(
            Startup("c.Endpoints.RoutePrefix = \"api\"; c.Versioning.PrependToRoute = true;")
                + Endpoint("Version(1); Get(\"/items/{Id}\");"),
            "Id",
            "get",
            "/api/v1/items/{Id}",
            500
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "of GET /api/v1/items/{Id},");
    }

    [Test]
    public async Task ARouteTemplateIsReplacedByTheVersion()
    {
        var diagnostics = await AnalyzeAsync(
            Startup("c.Endpoints.RoutePrefix = \"api\"; c.Versioning.RouteTemplate = \"{version}\";")
                + Endpoint("Version(2); Get(\"/items/{version}/{Id}\");"),
            "Id",
            "get",
            "/api/items/v2/{Id}",
            500
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "of GET /api/items/v2/{Id},");
    }

    [Test]
    public async Task TheDefaultVersionAppliesToAnEndpointWithoutAVersionCall()
    {
        var diagnostics = await AnalyzeAsync(
            Startup("c.Endpoints.RoutePrefix = \"api\"; c.Versioning.DefaultVersion = 3;") + Endpoint("Get(\"/items/{Id}\");"),
            "Id",
            "get",
            "/api/items/{Id}/v3",
            500
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "of GET /api/items/{Id}/v3,");
    }

    [Test]
    public async Task DontVersionOmitsTheVersionSegment()
    {
        var diagnostics = await AnalyzeAsync(
            Startup("c.Endpoints.RoutePrefix = \"api\"; c.Versioning.DefaultVersion = 3;")
                + Endpoint("DontVersion(); Get(\"/items/{Id}\");"),
            "Id",
            "get",
            "/api/items/{Id}",
            500
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "of GET /api/items/{Id},");
    }

    [Test]
    public async Task AVersionThatIsNotAConstantLeavesTheRouteUnread()
    {
        var diagnostics = await AnalyzeAsync(
            Startup("c.Endpoints.RoutePrefix = \"api\";")
                + Endpoint("Version(Number); Get(\"/items/{Id}\");", "private static readonly int Number = 1;"),
            "Id",
            "get",
            "/api/items/{Id}/v1",
            500
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task AVersioningOptionThatIsNotAConstantLeavesEveryRouteUnread()
    {
        var diagnostics = await AnalyzeAsync(
            Startup("c.Endpoints.RoutePrefix = \"api\"; c.Versioning.Prefix = Prefix;") + Endpoint("Version(1); Get(\"/items/{Id}\");"),
            "Id",
            "get",
            "/api/items/{Id}/api1",
            500
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task TheGlobalRoutePrefixIsPartOfEveryRoute()
    {
        var diagnostics = await AnalyzeAsync(Startup("c.Endpoints.RoutePrefix = \"api\";") + GetItem, "Id", "get", "/api/items/{Id}", 1000);

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "of GET /api/items/{Id},");
    }

    [Test]
    public async Task AnEndpointsOverrideReplacesTheGlobalPrefix()
    {
        var endpoint = GetItem.Replace(
            "Get(\"/items/{Id}\"); }",
            "Get(\"/items/{Id}\"); RoutePrefixOverride(\"v2\"); }",
            StringComparison.Ordinal
        );
        var diagnostics = await AnalyzeAsync(Startup("c.Endpoints.RoutePrefix = \"api\";") + endpoint, "Id", "get", "/v2/items/{Id}", 1000);

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "of GET /v2/items/{Id},");
    }

    [Test]
    public async Task AnEmptyOverrideRemovesTheGlobalPrefix()
    {
        var endpoint = GetItem.Replace(
            "Get(\"/items/{Id}\"); }",
            "Get(\"/items/{Id}\"); RoutePrefixOverride(\"\"); }",
            StringComparison.Ordinal
        );
        var diagnostics = await AnalyzeAsync(Startup("c.Endpoints.RoutePrefix = \"api\";") + endpoint, "Id", "get", "/items/{Id}", 1000);

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "of GET /items/{Id},");
    }

    [Test]
    public async Task AGlobalPrefixThatIsNotAConstantLeavesTheRoutesUnread()
    {
        var diagnostics = await AnalyzeAsync(Startup("c.Endpoints.RoutePrefix = Prefix;") + GetItem, "Id", "get", "/api/items/{Id}", 1000);

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    private const string GetItem = """
        public sealed class GetItemRequest
        {
            [System.ComponentModel.DataAnnotations.Range(1, 1000)]
            public int Id { get; set; }
        }
        public sealed class GetItemEndpoint : Endpoint<GetItemRequest>
        {
            public override void Configure() { Get("/items/{Id}"); }
            public override Task HandleAsync(GetItemRequest req, CancellationToken ct)
            {
                if (req.Id < 1 || req.Id > 90)
                {
                    ThrowError("Id is out of range.", 400);
                }
                return Task.CompletedTask;
            }
        }
        """;

    [Test]
    public async Task RouteParameterIsComparedWithTheGuardedRangeOfItsRequestProperty()
    {
        var diagnostics = await AnalyzeAsync(GetItem, "Id", "get", "/items/{Id}", 1000);

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 1000 for 'Id' of GET /items/{Id}, but the HTTP entry admits 1 through 90"
        );
    }

    [Test]
    public async Task VerbsAndRoutesTogetherServeEveryCombination()
    {
        const string put = """
            public sealed class PutItemRequest
            {
                [System.ComponentModel.DataAnnotations.Range(1, 1000)]
                public int Id { get; set; }
            }
            public sealed class PutItemEndpoint : Endpoint<PutItemRequest>
            {
                public override void Configure() { Verbs(Http.PUT); Routes("/items/{Id}"); }
                public override Task HandleAsync(PutItemRequest req, CancellationToken ct) => Task.CompletedTask;
            }
            """;
        var diagnostics = await AnalyzeAsync(
            Startup("c.Validation.EnableDataAnnotationsSupport = true;") + put,
            "Id",
            "put",
            "/items/{Id}",
            500
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 500 for 'Id' of PUT /items/{Id}, but the HTTP entry admits 1 through 1000"
        );
    }

    [Test]
    public async Task ADataAnnotationIsNotEvidenceUntilFastEndpointsRunsIt()
    {
        const string put = """
            public sealed class PutItemRequest
            {
                [System.ComponentModel.DataAnnotations.Range(1, 1000)]
                public int Id { get; set; }
            }
            public sealed class PutItemEndpoint : Endpoint<PutItemRequest>
            {
                public override void Configure() { Verbs(Http.PUT); Routes("/items/{Id}"); }
                public override Task HandleAsync(PutItemRequest req, CancellationToken ct) => Task.CompletedTask;
            }
            """;
        var diagnostics = await AnalyzeAsync(put, "Id", "put", "/items/{Id}", 500);

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 500 for 'Id' of PUT /items/{Id}, but the HTTP entry admits no bound"
        );
    }

    [Test]
    public async Task AValidationErrorRecordedWithoutAnExitLeavesTheRangeUnknown()
    {
        const string source = """
            public sealed class AddErrorRequest
            {
                [System.ComponentModel.DataAnnotations.Range(1, 1000)]
                public int Id { get; set; }
            }
            public sealed class AddErrorEndpoint : Endpoint<AddErrorRequest>
            {
                public override void Configure() { Get("/items/{Id}"); }
                public override Task HandleAsync(AddErrorRequest req, CancellationToken ct)
                {
                    if (req.Id < 1)
                    {
                        AddError("Id is out of range.");
                    }
                    ThrowIfAnyErrors();
                    return Task.CompletedTask;
                }
            }
            """;
        var diagnostics = await AnalyzeAsync(source, "Id", "get", "/items/{Id}", 500);

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task ANestedExitThatIsNotAnErrorLeavesTheRangeUnknown()
    {
        const string source = """
            public sealed class EarlyExitRequest
            {
                [System.ComponentModel.DataAnnotations.Range(1, 1000)]
                public int Id { get; set; }
            }
            public sealed class EarlyExitEndpoint : Endpoint<EarlyExitRequest>
            {
                public override void Configure() { Get("/items/{Id}"); }
                public override Task HandleAsync(EarlyExitRequest req, CancellationToken ct)
                {
                    if (req.Id > 90)
                    {
                        return Task.CompletedTask;
                    }
                    return Task.CompletedTask;
                }
            }
            """;
        var diagnostics = await AnalyzeAsync(source, "Id", "get", "/items/{Id}", 500);

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task APostEndpointsBodyPropertyIsComparedWithItsRequestBody()
    {
        const string post = """
            public sealed class CreateItemRequest
            {
                [System.ComponentModel.DataAnnotations.Range(1, 50)]
                public int Quantity { get; set; }
            }
            public sealed class CreateItemEndpoint : Endpoint<CreateItemRequest>
            {
                public override void Configure() { Post("/items"); }
                public override Task HandleAsync(CreateItemRequest req, CancellationToken ct)
                {
                    if (req.Quantity < 1 || req.Quantity > 40)
                    {
                        ThrowError("Quantity is out of range.", 400);
                    }
                    return Task.CompletedTask;
                }
            }
            """;
        const string openApi = """
            {"openapi":"3.0.1","paths":{"/items":{"post":{"requestBody":{"content":{"application/json":{"schema":{"$ref":"#/components/schemas/CreateItem"}}}}}}},"components":{"schemas":{"CreateItem":{"type":"object","properties":{"quantity":{"type":"integer","minimum":1,"maximum":100}}}}}}
            """;
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            Stubs + post,
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", openApi)
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 100 for 'Quantity' in the request body of POST /items, but the HTTP entry admits 1 through 40"
        );
    }

    [Test]
    public async Task RequestBodyPropertyWithLocalSchemaRefIsCompared()
    {
        const string openApi = """
            {"openapi":"3.0.1","paths":{"/items":{"post":{"requestBody":{"content":{"application/json":{"schema":{"$ref":"#/components/schemas/CreateItem"}}}}}}},"components":{"schemas":{"Quantity":{"type":"integer","minimum":1,"maximum":100},"QuantityAlias":{"$ref":"#/components/schemas/Quantity"},"CreateItem":{"type":"object","properties":{"quantity":{"$ref":"#/components/schemas/QuantityAlias"}}}}}}
            """;
        const string unguarded = """
            public sealed class CreateItemRequest
            {
                public int Quantity { get; set; }
            }
            public sealed class CreateItemEndpoint : Endpoint<CreateItemRequest>
            {
                public override void Configure() { Post("/items"); }
                public override Task HandleAsync(CreateItemRequest req, CancellationToken ct) => Task.CompletedTask;
            }
            """;
        var unguardedDiagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            Stubs + unguarded,
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", openApi)
        );
        AnalyzerTestHost.AssertIds(unguardedDiagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            unguardedDiagnostics[0],
            "OpenAPI declares 1 through 100 for 'Quantity' in the request body of POST /items"
        );

        const string guarded = """
            public sealed class CreateItemRequest
            {
                [System.ComponentModel.DataAnnotations.Range(1, 100)]
                public int Quantity { get; set; }
            }
            public sealed class CreateItemEndpoint : Endpoint<CreateItemRequest>
            {
                public override void Configure() { Post("/items"); }
                public override Task HandleAsync(CreateItemRequest req, CancellationToken ct) => Task.CompletedTask;
            }
            """;
        var guardedDiagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            Stubs + Startup("c.Validation.EnableDataAnnotationsSupport = true;") + guarded,
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", openApi)
        );
        AnalyzerTestHost.AssertIds(guardedDiagnostics, []);
    }

    [Test]
    public async Task AnEndpointWithoutARequestHasNoPropertiesToCompare()
    {
        const string source = """
            public sealed class PingEndpoint : EndpointWithoutRequest<object>
            {
                public override void Configure() { Get("/items/{Id}"); }
                public override Task HandleAsync(CancellationToken ct) => Task.CompletedTask;
            }
            """;
        var diagnostics = await AnalyzeAsync(source, "Id", "get", "/items/{Id}", 500);

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task APropertyTheDocumentDoesNotDeclareIsNotCompared()
    {
        var diagnostics = await AnalyzeAsync(GetItem, "Other", "get", "/items/{Id}", 1000);

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task AnEndpointWithoutAnOpenApiDocumentIsNotCompared()
    {
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(Stubs + GetItem, [OpenApiRule], "strict");

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task AVersioningPrefixNamesTheVersionSegment()
    {
        var diagnostics = await AnalyzeAsync(
            Startup("c.Endpoints.RoutePrefix = \"api\"; c.Versioning.Prefix = \"ver\";") + Endpoint("Version(1); Get(\"/items/{Id}\");"),
            "Id",
            "get",
            "/api/items/{Id}/ver1",
            500
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "of GET /api/items/{Id}/ver1,");
    }

    [Test]
    public async Task ARouteWithoutTheVersionTemplateContributesNoRoute()
    {
        var diagnostics = await AnalyzeAsync(
            Startup("c.Endpoints.RoutePrefix = \"api\"; c.Versioning.RouteTemplate = \"{version}\";")
                + Endpoint("Version(2); Get(\"/items/{Id}\");"),
            "Id",
            "get",
            "/api/items/{Id}/v2",
            500
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task AnOverrideThatIsNotAConstantLeavesTheRoutesUnread()
    {
        var diagnostics = await AnalyzeAsync(
            Startup("c.Endpoints.RoutePrefix = \"api\";")
                + Endpoint("Get(\"/items/{Id}\"); RoutePrefixOverride(Override);", "private static readonly string Override = \"x\";"),
            "Id",
            "get",
            "/x/items/{Id}",
            500
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task ADataAnnotationsOptionSetInAnObjectInitializerEnablesTheAnnotations()
    {
        const string put = """
            public sealed class PutItemRequest
            {
                [System.ComponentModel.DataAnnotations.Range(1, 1000)]
                public int Id { get; set; }
            }
            public sealed class PutItemEndpoint : Endpoint<PutItemRequest>
            {
                public override void Configure() { Verbs(Http.PUT); Routes("/items/{Id}"); }
                public override Task HandleAsync(PutItemRequest req, CancellationToken ct) => Task.CompletedTask;
            }
            """;
        var diagnostics = await AnalyzeAsync(
            Startup(
                "int[] values = new int[1]; values[0] = 1; var validation = new ValidationStub { EnableDataAnnotationsSupport = true };"
            ) + put,
            "Id",
            "put",
            "/items/{Id}",
            500
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 500 for 'Id' of PUT /items/{Id}, but the HTTP entry admits 1 through 1000"
        );
    }

    [Test]
    public async Task AVerbGivenAsAStringServesItsRoute()
    {
        const string put = """
            namespace FastEndpoints
            {
                public abstract class StringVerbEndpoint<TRequest> : Endpoint<TRequest>
                {
                    protected void Verbs(params string[] methods) { }
                }
            }
            public sealed class PutItemRequest
            {
                [System.ComponentModel.DataAnnotations.Range(1, 1000)]
                public int Id { get; set; }
            }
            public sealed class PutItemEndpoint : StringVerbEndpoint<PutItemRequest>
            {
                public override void Configure() { Verbs("put"); Routes("/items/{Id}"); }
                public override Task HandleAsync(PutItemRequest req, CancellationToken ct) => Task.CompletedTask;
            }
            """;
        var diagnostics = await AnalyzeAsync(
            Startup("c.Validation.EnableDataAnnotationsSupport = true;") + put,
            "Id",
            "put",
            "/items/{Id}",
            500
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 500 for 'Id' of PUT /items/{Id}, but the HTTP entry admits 1 through 1000"
        );
    }

    private static Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string endpoint, string parameter, string verb, string route, int maximum)
    {
        return DocumentedValidationSidecar.AnalyzeAsync(
            Stubs + endpoint,
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", OpenApi(verb, route, parameter, maximum))
        );
    }

    private static string OpenApi(string verb, string route, string parameter, int maximum)
    {
        return "{\"openapi\":\"3.0.1\",\"paths\":{\""
            + route
            + "\":{\""
            + verb
            + "\":{\"parameters\":["
            + "{\"name\":\""
            + parameter
            + "\",\"in\":\"path\",\"required\":true,\"schema\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":"
            + maximum.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "}}]}}}}";
    }
}
