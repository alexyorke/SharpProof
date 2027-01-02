using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class DocumentedValidationRouteTests
{
    private const string OpenApiRule = "SP0062";

    [Test]
    public async Task OutVariableGroupDoesNotImplyAnEmptyPrefix()
    {
        const string registration = """
            var groups = new System.Collections.Generic.Dictionary<string, object> { ["api"] = app.MapGroup("api") };
            if (groups.TryGetValue("api", out var g)) g.MapGet("/items/{id}", Handlers.Act);
            """;
        await AssertSilentAsync(registration, "get", "/items/{id}");
    }

    [Test]
    public async Task GroupAssignmentInAnIfConditionWithOutArgumentIsAmbiguous()
    {
        const string registration = """
            bool TryGet(out object group) { group = app.MapGroup("actual"); return true; }
            object g;
            if (TryGet(out g) || (g = app.MapGroup("fallback")) != null)
                g.MapGet("/items/{id}", Handlers.Act);
            """;
        await AssertSilentAsync(registration, "get", "/fallback/items/{id}");
    }

    [Test]
    public async Task GroupAssignmentInAnIfConditionPrecedesItsBranches()
    {
        await AssertSilentAsync(
            "var g = app.MapGroup(\"old\"); if (app == null || (g = app.MapGroup(\"new\")) != null) g.MapGet(\"/items/{id}\", Handlers.Act);",
            "get",
            "/old/items/{id}"
        );
        const string registration =
            "var g = app.MapGroup(\"old\"); if ((g = app.MapGroup(\"new\")) != null) g.MapGet(\"/items/{id}\", Handlers.Act);";
        await AssertSilentAsync(registration, "get", "/old/items/{id}");
        await AssertRouteAsync(registration, "get", "/new/items/{id}", "GET /new/items/{id}");
    }

    [Test]
    public async Task RouteGroupCanBeAssignedAfterDeclaration()
    {
        const string registration = "object g; g = app.MapGroup(\"api\"); g.MapGet(\"/items/{id}\", Handlers.Act);";
        await AssertSilentAsync(registration, "get", "/items/{id}");
        await AssertRouteAsync(registration, "get", "/api/items/{id}", "GET /api/items/{id}");
    }

    [Test]
    public async Task QueryObjectUsesItsExplicitPrefix()
    {
        const string source =
            ControllerStubs
            + """
                namespace Other {
                    public sealed class FromQueryAttribute : System.Attribute { }
                    public sealed class RouteAttribute : System.Attribute { public RouteAttribute(string route) {} }
                }
                namespace Microsoft.AspNetCore.Mvc {
                    public sealed class FromQueryAttribute : System.Attribute { public string Name { get; set; } = ""; }
                }
                public sealed class Filter { public int Limit { get; set; } }
                [Other.Route("wrong")]
                public sealed class ItemsController : Microsoft.AspNetCore.Mvc.ControllerBase {
                    [Microsoft.AspNetCore.Mvc.HttpGet("items")]
                    public int Get([Other.FromQuery, Microsoft.AspNetCore.Mvc.FromQuery(Name = "opts")] Filter filter) => filter.Limit;
                }
                """;
        const string api = """
            {"openapi":"3.0.1","paths":{"/items":{"get":{"parameters":[
                {"name":"opts.Limit","in":"query","schema":{"type":"integer","minimum":1}}
            ]}}}}
            """;
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            source,
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", api)
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
    }

    [Test]
    public async Task GroupAssignmentInTheOppositeBranchCannotReachARegistration()
    {
        const string registration =
            "var g = app.MapGroup(\"old\"); if (Environment.TickCount < 0) g = app.MapGroup(\"new\"); else g.MapGet(\"/items/{id}\", Handlers.Act);";
        await AssertSilentAsync(registration, "get", "/new/items/{id}");
        await AssertRouteAsync(registration, "get", "/old/items/{id}", "GET /old/items/{id}");
    }

    [Test]
    public async Task NestedGroupReassignmentIsVisibleInsideItsBlock()
    {
        const string registration =
            "object g = app.MapGroup(\"old\"); { g = app.MapGroup(\"new\"); g.MapGet(\"/items/{id}\", Handlers.Act); }";
        await AssertSilentAsync(registration, "get", "/old/items/{id}");
        await AssertRouteAsync(registration, "get", "/new/items/{id}", "GET /new/items/{id}");
    }

    [Test]
    public async Task TopLevelGroupReassignmentReplacesItsPrefix()
    {
        var source = Stubs.Replace(
            "namespace Microsoft.AspNetCore.Builder",
            "object app = new object(); var g = app.MapGroup(\"old\"); g = app.MapGroup(\"new\"); g.MapGet(\"/items/{id}\", Handlers.Act);\nnamespace Microsoft.AspNetCore.Builder",
            StringComparison.Ordinal
        );
        var compilation = AnalyzerTestHost.CreateCompilation(source, [OpenApiRule]);
        compilation = compilation.WithOptions(compilation.Options.WithOutputKind(OutputKind.ConsoleApplication));
        var options = ImmutableDictionary<string, string>
            .Empty.Add("build_property.SharpProofProfile", "strict")
            .Add("build_property.SharpProofFeatures", "contracts");
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            compilation,
            options,
            [
                DocumentedValidationSidecar.Named("old.json", OpenApi("get", "/old/items/{id}", 1000)),
                DocumentedValidationSidecar.Named("new.json", OpenApi("get", "/new/items/{id}", 1000)),
            ]
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "GET /new/items/{id}");
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task PathAndQueryAliasesUseTheirOwnSchemas(bool reverse)
    {
        const string source =
            ControllerStubs
            + """
                namespace Microsoft.AspNetCore.Mvc {
                    public sealed class BindAttribute : System.Attribute { }
                    public sealed class FromRouteAttribute : System.Attribute { public string Name { get; set; } = ""; }
                    public sealed class FromQueryAttribute : System.Attribute { public string Name { get; set; } = ""; }
                }
                public sealed class ItemsController : Microsoft.AspNetCore.Mvc.ControllerBase {
                    [Microsoft.AspNetCore.Mvc.HttpGet("items/{id}")]
                    public int Get([Microsoft.AspNetCore.Mvc.Bind, Microsoft.AspNetCore.Mvc.FromRoute(Name = "id")] int key, [Microsoft.AspNetCore.Mvc.FromQuery(Name = "id")] int count) {
                        if (key < 1) throw new System.ArgumentException();
                        return count;
                    }
                }
                """;
        const string path = """{"name":"id","in":"path","required":true,"schema":{"type":"integer","minimum":1}}""";
        const string query = """{"name":"id","in":"query","schema":{"type":"integer"}}""";
        var api =
            "{\"openapi\":\"3.0.1\",\"paths\":{\"/items/{id}\":{\"get\":{\"parameters\":["
            + (reverse ? query + "," + path : path + "," + query)
            + "]}}}}";
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            source,
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", api)
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task QueryObjectPropertyInheritsQueryBindingWhenHeaderSharesItsName()
    {
        const string source =
            ControllerStubs
            + """
                namespace Microsoft.AspNetCore.Mvc {
                    public sealed class FromQueryAttribute : System.Attribute { }
                    public sealed class FromHeaderAttribute : System.Attribute { public string Name { get; set; } = ""; }
                }
                public sealed class Filter { public int Limit { get; set; } }
                public sealed class ItemsController : Microsoft.AspNetCore.Mvc.ControllerBase {
                    [Microsoft.AspNetCore.Mvc.HttpGet("items")]
                    public int Get([Microsoft.AspNetCore.Mvc.FromQuery] Filter filter,
                        [Microsoft.AspNetCore.Mvc.FromHeader(Name = "limit")] int header) => filter.Limit;
                }
                """;
        const string api = """
            {"openapi":"3.0.1","paths":{"/items":{"get":{"parameters":[
                {"name":"limit","in":"query","schema":{"type":"integer","minimum":1}},
                {"name":"limit","in":"header","schema":{"type":"integer"}}
            ]}}}}
            """;
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            source,
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", api)
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "'Limit'");
    }

    [Test]
    public async Task HeaderAliasUsesOperationOverrideOfInheritedSchema()
    {
        const string source =
            ControllerStubs
            + """
                namespace Microsoft.AspNetCore.Mvc {
                    public sealed class FromHeaderAttribute : System.Attribute { public string Name { get; set; } = ""; }
                }
                public sealed class ItemsController : Microsoft.AspNetCore.Mvc.ControllerBase {
                    [Microsoft.AspNetCore.Mvc.HttpGet("items")]
                    public int Get([Microsoft.AspNetCore.Mvc.FromHeader(Name = "x-id")] int id) => id;
                }
                """;
        const string api = """
            {"openapi":"3.0.1","paths":{"/items":{"parameters":[
                {"name":"x-id","in":"header","schema":{"type":"integer"}}
            ],"get":{"parameters":[{"name":"x-id","in":"header","schema":{"type":"integer","minimum":1}}]}}}}
            """;
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            source,
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", api)
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
    }

    [Test]
    public async Task ScalarBodyIsNotAPathParameter()
    {
        const string source =
            ControllerStubs
            + """
                namespace Microsoft.AspNetCore.Mvc {
                    public sealed class FromBodyAttribute : System.Attribute { }
                }
                public sealed class ItemsController : Microsoft.AspNetCore.Mvc.ControllerBase {
                    [Microsoft.AspNetCore.Mvc.HttpGet("items/{id}")]
                    public int Get([Microsoft.AspNetCore.Mvc.FromBody] int id) => id;
                }
                """;

        AnalyzerTestHost.AssertIds(await AnalyzeAsync(source, "get", "/items/{id}"), []);
    }

    [Test]
    public async Task OperationInheritsPathParametersUnlessOverridden()
    {
        const string source =
            Stubs + "public static class Program { public static void Main() { new object().MapGet(\"/items/{id}\", Handlers.Act); } }";
        const string api = """
            {"openapi":"3.0.1","paths":{"/items/{id}":{"parameters":[
                {"name":"id","in":"path","required":true,"schema":{"type":"integer","minimum":1,"maximum":1000}}
            ],"get":{}}}}
            """;
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            source,
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", api)
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
    }

    [TestCase("[controller]/{id}")]
    [TestCase("~/[controller]/{id}")]
    public async Task ControllerTokenInActionTemplateIsExpanded(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);

        await AssertControllerAsync("", "[Microsoft.AspNetCore.Mvc.HttpGet(\"" + pattern + "\")]", "get", "/items/{id}", "GET /Items/{id}");
    }

    [Test]
    public async Task DelegateFactoryIsNotTheRegisteredHandler()
    {
        var diagnostics = await AnalyzeAsync(
            Stubs
                + "public static class Factory { public static Func<int,object> Make(int id) => x => x; }"
                + Program("app.MapGet(\"/items/{id}\", Factory.Make(42));"),
            "get",
            "/items/{id}"
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [TestCase("(Func<int, object>)Handlers.Act")]
    [TestCase("new Func<int, object>(Handlers.Act)")]
    public async Task ExplicitDelegateBindsItsTarget(string handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        await AssertRouteAsync("app.MapGet(\"/items/{id}\", " + handler + ");", "get", "/items/{id}", "GET /items/{id}");
    }

    [TestCase("(app.MapGroup(\"api\"))")]
    [TestCase("app.MapGroup(\"api\")!")]
    public async Task TransparentExpressionsKeepTheGroupPrefix(string builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        await AssertRouteAsync(builder + ".MapGet(\"/items/{id}\", Handlers.Act);", "get", "/api/items/{id}", "GET /api/items/{id}");
    }

    [Test]
    public async Task ReassignedGroupDoesNotUseThePreviousRoute()
    {
        const string registration = "object g = app.MapGroup(\"old\"); g = app.MapGroup(\"new\"); g.MapGet(\"/items/{id}\", Handlers.Act);";
        await AssertSilentAsync(registration, "get", "/old/items/{id}");
        await AssertRouteAsync(registration, "get", "/new/items/{id}", "GET /new/items/{id}");
        await AssertSilentAsync(
            "object g = app.MapGroup(\"old\"); if (app != null) g = app.MapGroup(\"new\"); g.MapGet(\"/items/{id}\", Handlers.Act);",
            "get",
            "/old/items/{id}"
        );
    }

    [TestCase("{id=1}")]
    [TestCase("{id:regex(^[0-9]{{3}}$)}")]
    [TestCase("{**id}")]
    [TestCase("{*id}")]
    public async Task ParameterModifiersAreNotPartOfTheOpenApiName(string segment)
    {
        ArgumentNullException.ThrowIfNull(segment);

        await AssertRouteAsync("app.MapGet(\"/items/" + segment + "\", Handlers.Act);", "get", "/items/{id}", "GET /items/{id}");
    }

    [Test]
    public async Task RouteBindingUsesTheWireName()
    {
        var diagnostics = await AnalyzeAsync(
            ControllerStubs
                + """
                namespace Microsoft.AspNetCore.Mvc {
                    public sealed class FromRouteAttribute : System.Attribute { public string Name { get; set; } = ""; }
                }
                public sealed class ItemsController : Microsoft.AspNetCore.Mvc.ControllerBase {
                    [Microsoft.AspNetCore.Mvc.HttpGet("items/{id}")]
                    public int Get([Microsoft.AspNetCore.Mvc.FromRoute(Name = "id")] int key) => key;
                }
                """,
            "get",
            "/items/{id}"
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
    }

    private const string Stubs = """
        using System;
        using Microsoft.AspNetCore.Builder;
        namespace Microsoft.AspNetCore.Builder
        {
            public static class EndpointRouteBuilderExtensions
            {
                public static void MapGet(this object app, string pattern, Delegate handler) { }
                public static void MapPost(this object app, string pattern, Delegate handler) { }
                public static void MapPut(this object app, string pattern, Delegate handler) { }
                public static void MapDelete(this object app, string pattern, Delegate handler) { }
                public static void MapPatch(this object app, string pattern, Delegate handler) { }
                public static object MapGroup(this object app, string prefix) => app;
            }
        }
        public static class Handlers
        {
            /// <param name="id">Item number.</param>
            public static object Act(int id)
            {
                if (id < 1 || id > 90) throw new ArgumentOutOfRangeException(nameof(id));
                return id;
            }
        }
        """;

    private const string ControllerStubs = """
        namespace Microsoft.AspNetCore.Mvc
        {
            public abstract class ControllerBase { }
            [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Method, AllowMultiple = true)]
            public sealed class RouteAttribute : System.Attribute { public RouteAttribute(string template) { } }
            public sealed class ActionNameAttribute : System.Attribute { public ActionNameAttribute(string name) { } }
            [System.AttributeUsage(System.AttributeTargets.Method)]
            public sealed class HttpGetAttribute : System.Attribute { public HttpGetAttribute() { } public HttpGetAttribute(string template) { } }
            [System.AttributeUsage(System.AttributeTargets.Method)]
            public sealed class HttpPostAttribute : System.Attribute { public HttpPostAttribute(string template) { } }
            [System.AttributeUsage(System.AttributeTargets.Method)]
            public sealed class HttpPutAttribute : System.Attribute { public HttpPutAttribute(string template) { } }
            [System.AttributeUsage(System.AttributeTargets.Method)]
            public sealed class HttpDeleteAttribute : System.Attribute { public HttpDeleteAttribute(string template) { } }
            [System.AttributeUsage(System.AttributeTargets.Method)]
            public sealed class HttpPatchAttribute : System.Attribute { public HttpPatchAttribute(string template) { } }
            [System.AttributeUsage(System.AttributeTargets.Method)]
            public sealed class HttpHeadAttribute : System.Attribute { public HttpHeadAttribute(string template) { } }
            [System.AttributeUsage(System.AttributeTargets.Method)]
            public sealed class HttpOptionsAttribute : System.Attribute { public HttpOptionsAttribute(string template) { } }
            [System.AttributeUsage(System.AttributeTargets.Method)]
            public sealed class HttpTraceAttribute : System.Attribute { public HttpTraceAttribute(string template) { } }
            [System.AttributeUsage(System.AttributeTargets.Method)]
            public sealed class HttpAttribute : System.Attribute { public HttpAttribute(string template) { } }
            [System.AttributeUsage(System.AttributeTargets.Method)]
            public sealed class HttpMethodAttribute : System.Attribute { public HttpMethodAttribute(string template) { } }
            [System.AttributeUsage(System.AttributeTargets.Class)]
            public sealed class ApiControllerAttribute : System.Attribute { }
        }
        """;

    [Test]
    public async Task MapPostWithAMethodGroupIsAnEntry()
    {
        await AssertRouteAsync("app.MapPost(\"/items/{id}\", Handlers.Act);", "post", "/items/{id}", "POST /items/{id}");
    }

    [Test]
    public async Task MapGetBindsAHandlerBeforeTheNamedPattern()
    {
        await AssertRouteAsync("app.MapGet(handler: Handlers.Act, pattern: \"/items/{id}\");", "get", "/items/{id}", "GET /items/{id}");
    }

    [Test]
    public async Task MapPutWithAMethodGroupIsAnEntry()
    {
        await AssertRouteAsync("app.MapPut(\"/items/{id}\", Handlers.Act);", "put", "/items/{id}", "PUT /items/{id}");
    }

    [Test]
    public async Task MapDeleteWithAMethodGroupIsAnEntry()
    {
        await AssertRouteAsync("app.MapDelete(\"/items/{id}\", Handlers.Act);", "delete", "/items/{id}", "DELETE /items/{id}");
    }

    [Test]
    public async Task MapPatchWithAMethodGroupIsAnEntry()
    {
        await AssertRouteAsync("app.MapPatch(\"/items/{id}\", Handlers.Act);", "patch", "/items/{id}", "PATCH /items/{id}");
    }

    [Test]
    public async Task RouteConstraintsAreNotPartOfTheOpenApiPath()
    {
        await AssertRouteAsync("app.MapGet(\"/items/{id:int}\", Handlers.Act);", "get", "/items/{id}", "GET /items/{id}");
    }

    [Test]
    public async Task MapPostBehindAMapGroupPrefixIsAnEntry()
    {
        await AssertRouteAsync(
            "object group = app.MapGroup(\"api\");\n            group.MapPost(\"/items/{id}\", Handlers.Act);",
            "post",
            "/api/items/{id}",
            "POST /api/items/{id}"
        );
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AGroupFieldInAnotherFileUsesItsOwnSemanticModel(bool sharedTree)
    {
        var groups = AnalyzerTestHost
            .CreateCompilation(
                Stubs
                    + """

                    public static class Routes {
                        public static readonly object Group = new object().MapGroup("api");
                    }
                    """,
                [],
                filePath: "Routes.cs"
            )
            .WithAssemblyName("RouteLibrary");
        var compilation = AnalyzerTestHost
            .CreateCompilation(
                "using Microsoft.AspNetCore.Builder;" + Program("Routes.Group.MapGet(\"/items/{id}\", Handlers.Act);"),
                [OpenApiRule]
            )
            .AddSyntaxTrees(groups.SyntaxTrees.Single());
        if (sharedTree)
        {
            compilation = compilation.AddReferences(groups.ToMetadataReference(aliases: ["other"]));
        }

        var options = ImmutableDictionary<string, string>
            .Empty.Add("build_property.SharpProofProfile", "strict")
            .Add("build_property.SharpProofFeatures", "contracts");
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            compilation,
            options,
            [DocumentedValidationSidecar.Named("openapi.json", OpenApi("get", "/api/items/{id}", 1000))]
        );
        if (sharedTree)
        {
            AnalyzerTestHost.AssertIds(diagnostics, []);
            return;
        }

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "of GET /api/items/{id},");
    }

    [Test]
    public async Task ConditionalAccessRetainsTheGroupPrefix()
    {
        await AssertRouteAsync(
            "object group = app.MapGroup(\"api\"); group?.MapGet(\"/items/{id}\", Handlers.Act);",
            "get",
            "/api/items/{id}",
            "GET /api/items/{id}"
        );
    }

    [Test]
    public async Task StaticExtensionCallsBindTheBuilderAndPattern()
    {
        await AssertRouteAsync(
            "EndpointRouteBuilderExtensions.MapGet(app, \"/items/{id}\", Handlers.Act);",
            "get",
            "/items/{id}",
            "GET /items/{id}"
        );
        await AssertRouteAsync(
            "EndpointRouteBuilderExtensions.MapGet(EndpointRouteBuilderExtensions.MapGroup(app, \"api\"), \"/items/{id}\", Handlers.Act);",
            "get",
            "/api/items/{id}",
            "GET /api/items/{id}"
        );
    }

    [Test]
    public async Task AReferencedRequestPropertyIsReportedInTheEntryCompilation()
    {
        var dto = AnalyzerTestHost
            .CreateCompilation("public sealed class CreateItemRequest { public int Quantity { get; set; } }", [], filePath: "Request.cs")
            .WithAssemblyName("Models");
        var compilation = AnalyzerTestHost.CreateCompilation(
            Stubs + Program("app.MapPost(\"/items\", (CreateItemRequest request) => request);"),
            [OpenApiRule],
            [dto.ToMetadataReference()]
        );
        var options = ImmutableDictionary<string, string>
            .Empty.Add("build_property.SharpProofProfile", "strict")
            .Add("build_property.SharpProofFeatures", "contracts");
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            compilation,
            options,
            [DocumentedValidationSidecar.Named("openapi.json", BodyDocument(100))]
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        Assert.That(diagnostics[0].Location.SourceTree, Is.SameAs(compilation.SyntaxTrees.Single()));
    }

    [Test]
    public async Task AQueryParameterWithTheSameNameAsABodyPropertyUsesItsOwnSchema()
    {
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            Stubs
                + DocumentedValidationSidecar.ValidationStubs
                + BodyTypes
                + ValidatedProgram("app.MapPost(\"/items\", (int quantity, CreateItemRequest request) => request);"),
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", BodyDocument(50))
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task ALambdaHandlerWithoutAGuardIsCheckedAgainstOpenApi()
    {
        await AssertRouteAsync("app.MapGet(\"/items/{id}\", (int id) => id);", "get", "/items/{id}", "GET /items/{id}");
    }

    [Test]
    public async Task ALambdaHandlersGuardIsComparedWithOpenApi()
    {
        var diagnostics = await AnalyzeAsync(
            Stubs
                + Program(
                    "app.MapGet(\"/items/{id}\", (int id) => { if (id < 1 || id > 90) throw new ArgumentOutOfRangeException(nameof(id)); return id; });"
                ),
            "get",
            "/items/{id}"
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 1000 for 'id' of GET /items/{id}, but the HTTP entry admits 1 through 90"
        );
    }

    [Test]
    public async Task ARouteBuiltAtRunTimeIsNotRecognized()
    {
        await AssertSilentAsync("string route = \"/items/{id}\";\n            app.MapGet(route, Handlers.Act);", "get", "/items/{id}");
    }

    [Test]
    public async Task AGroupPrefixBuiltAtRunTimeIsNotRecognized()
    {
        await AssertSilentAsync(
            "string prefix = \"api\";\n            object group = app.MapGroup(prefix);\n            group.MapGet(\"/items/{id}\", Handlers.Act);",
            "get",
            "/api/items/{id}"
        );
    }

    [Test]
    public async Task EveryControllerAndActionTemplateIsCompared()
    {
        await AssertControllerAsync(
            "[Microsoft.AspNetCore.Mvc.Route(\"items/{id:int:min(1)}\"), Microsoft.AspNetCore.Mvc.Route(\"Items/{id:int:max(0)}\")]",
            "[Microsoft.AspNetCore.Mvc.HttpGet]",
            "get",
            "/items/{id}",
            "GET /items/{id}"
        );
        const string controller =
            "[Microsoft.AspNetCore.Mvc.Route(\"api/[controller]\"), Microsoft.AspNetCore.Mvc.Route(\"v2/[Controller]\")]";
        const string action =
            "[Microsoft.AspNetCore.Mvc.HttpGet, Microsoft.AspNetCore.Mvc.Route(\"[action]/{id}\"), Microsoft.AspNetCore.Mvc.Route(\"legacy/{id}\")]";
        await AssertControllerAsync(controller, action, "get", "/api/items/act/{id}", "GET /api/Items/Act/{id}");
        await AssertControllerAsync(controller, action, "get", "/v2/items/legacy/{id}", "GET /v2/Items/legacy/{id}");
        await AssertControllerAsync(
            controller,
            "[Microsoft.AspNetCore.Mvc.HttpGet(\"[action]/{id}\"), Microsoft.AspNetCore.Mvc.ActionName(\"read\")]",
            "get",
            "/v2/items/read/{id}",
            "GET /v2/Items/read/{id}"
        );
    }

    [Test]
    public async Task ControllerPostWithAClassRouteIsAnEntry()
    {
        await AssertControllerAsync(
            "[Microsoft.AspNetCore.Mvc.Route(\"api/[controller]\")]",
            "[Microsoft.AspNetCore.Mvc.HttpPost(\"{id}\")]",
            "post",
            "/api/items/{id}",
            "POST /api/Items/{id}"
        );
    }

    [Test]
    public async Task ControllerPutIsAnEntry()
    {
        await AssertControllerAsync(
            "[Microsoft.AspNetCore.Mvc.Route(\"api/[controller]\")]",
            "[Microsoft.AspNetCore.Mvc.HttpPut(\"{id}\")]",
            "put",
            "/api/items/{id}",
            "PUT /api/Items/{id}"
        );
    }

    [Test]
    public async Task ControllerDeleteWithAnAbsoluteTemplateIsAnEntry()
    {
        await AssertControllerAsync(
            "[Microsoft.AspNetCore.Mvc.Route(\"api/[controller]\")]",
            "[Microsoft.AspNetCore.Mvc.HttpDelete(\"~/legacy/items/{id}\")]",
            "delete",
            "/legacy/items/{id}",
            "DELETE /legacy/items/{id}"
        );
    }

    [Test]
    public async Task ControllerPatchIsAnEntry()
    {
        await AssertControllerAsync(
            "[Microsoft.AspNetCore.Mvc.Route(\"api/[controller]\")]",
            "[Microsoft.AspNetCore.Mvc.HttpPatch(\"{id}\")]",
            "patch",
            "/api/items/{id}",
            "PATCH /api/Items/{id}"
        );
    }

    [TestCase("HttpHead", "head", "HEAD")]
    [TestCase("HttpOptions", "options", "OPTIONS")]
    [TestCase("HttpTrace", "trace", "TRACE")]
    public async Task ControllerOpenApiVerbsAreEntries(string attribute, string openApiVerb, string expectedVerb)
    {
        await AssertControllerAsync(
            "[Microsoft.AspNetCore.Mvc.Route(\"api/[controller]\")]",
            $"[Microsoft.AspNetCore.Mvc.{attribute}(\"{{id}}\")]",
            openApiVerb,
            "/api/items/{id}",
            $"{expectedVerb} /api/Items/{{id}}"
        );
    }

    [Test]
    public async Task ControllerHeadMatchingOpenApiIsClean()
    {
        var source =
            ControllerStubs
            + """

                [Microsoft.AspNetCore.Mvc.Route("api/[controller]")]
                public sealed class ItemsController : Microsoft.AspNetCore.Mvc.ControllerBase {
                    /// <param name="id">Item number.</param>
                    [Microsoft.AspNetCore.Mvc.HttpHead("{id}")]
                    public object Act(int id) {
                        if (id < 1 || id > 90) throw new System.ArgumentOutOfRangeException(nameof(id));
                        return id;
                    }
                }
                """;
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            source,
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", OpenApi("head", "/api/items/{id}", 90))
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [TestCase("MyApp.HttpHead")]
    [TestCase("Microsoft.AspNetCore.Mvc.Http")]
    [TestCase("Microsoft.AspNetCore.Mvc.HttpMethod")]
    public async Task NonMvcOrNonVerbHttpAttributesAreNotCollected(string attribute)
    {
        var source =
            ControllerStubs
            + $$"""

                namespace MyApp {
                    [System.AttributeUsage(System.AttributeTargets.Method)]
                    public sealed class HttpHeadAttribute : System.Attribute { public HttpHeadAttribute(string template) { } }
                }
                [Microsoft.AspNetCore.Mvc.Route("api/[controller]")]
                public sealed class ItemsController : Microsoft.AspNetCore.Mvc.ControllerBase {
                    /// <param name="id">Item number.</param>
                    [{{attribute}}("{id}")]
                    public object Act(int id) {
                        if (id < 1 || id > 90) throw new System.ArgumentOutOfRangeException(nameof(id));
                        return id;
                    }
                }
                """;
        var diagnostics = await AnalyzeAsync(source, "head", "/api/items/{id}");

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    private const string BodyTypes = """
        namespace System.ComponentModel.DataAnnotations
        {
            [System.AttributeUsage(System.AttributeTargets.Property)]
            public sealed class RangeAttribute : System.Attribute
            {
                public RangeAttribute(int minimum, int maximum) { }
            }
        }
        public sealed class CreateItemRequest
        {
            [System.ComponentModel.DataAnnotations.Range(1, 50)]
            public int Quantity { get; set; }
        }
        public static class BodyHandlers
        {
            /// <summary>Creates an item.</summary>
            public static object Create(CreateItemRequest request)
            {
                if (request.Quantity < 1 || request.Quantity > 40) throw new System.ArgumentOutOfRangeException(nameof(request));
                return request;
            }
        }
        """;

    [Test]
    public async Task AMethodGroupsBodyPropertyIsComparedWithTheOpenApiRequestBody()
    {
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            Stubs + BodyTypes + Program("app.MapPost(\"/items\", BodyHandlers.Create);"),
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", BodyDocument(100))
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 100 for 'Quantity' in the request body of POST /items, but the HTTP entry admits 1 through 40"
        );
    }

    [Test]
    public async Task ALambdasBodyPropertyIsComparedWithTheOpenApiRequestBody()
    {
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            Stubs
                + BodyTypes
                + Program(
                    "app.MapPost(\"/items\", (CreateItemRequest request) => { if (request.Quantity < 1 || request.Quantity > 40) throw new System.ArgumentOutOfRangeException(nameof(request)); return request; });"
                ),
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", BodyDocument(100))
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 100 for 'Quantity' in the request body of POST /items, but the HTTP entry admits 1 through 40"
        );
    }

    [Test]
    public async Task ACollectionBodysElementsAreComparedWithTheOpenApiRequestBodyElements()
    {
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            Stubs
                + DocumentedValidationSidecar.ValidationStubs
                + BodyTypes
                + ValidatedProgram("app.MapPost(\"/items\", (System.Collections.Generic.List<CreateItemRequest> requests) => requests);"),
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", CollectionBodyDocument(100))
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 100 for 'Quantity' in the request body elements of POST /items, but the HTTP entry admits 1 through 50"
        );
    }

    [Test]
    public async Task AMinimalApiBodysAnnotationIsNotEvidenceUntilValidationIsRegistered()
    {
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            Stubs + BodyTypes + Program("app.MapPost(\"/items\", (CreateItemRequest request) => request);"),
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", BodyDocument(100))
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 100 for 'Quantity' in the request body of POST /items, but the HTTP entry admits no bound"
        );
    }

    [Test]
    public async Task AMethodGroupDoesNotRegisterValidation()
    {
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            Stubs
                + DocumentedValidationSidecar.ValidationStubs
                + BodyTypes
                + Program(
                    """
                    Func<object, object> unused = Microsoft.Extensions.DependencyInjection.ValidationServiceExtensions.AddValidation;
                    app.MapPost("/items", (CreateItemRequest request) => request);
                    """
                ),
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", BodyDocument(50))
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
    }

    [Test]
    public async Task AMinimalApiBodysAnnotationIsEvidenceOnceValidationIsRegistered()
    {
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            Stubs
                + DocumentedValidationSidecar.ValidationStubs
                + BodyTypes
                + ValidatedProgram("app.MapPost(\"/items\", (CreateItemRequest request) => request);"),
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", BodyDocument(100))
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 100 for 'Quantity' in the request body of POST /items, but the HTTP entry admits 1 through 50"
        );
    }

    [Test]
    public async Task AnApiControllersParameterAnnotationIsEvidence()
    {
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            ControllerStubs + ControllerItems("[Microsoft.AspNetCore.Mvc.ApiController]"),
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", ParameterDocument(100))
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 100 for 'id' of GET /items/{id}, but the HTTP entry admits 1 through 50"
        );
    }

    [Test]
    public async Task WebApiFromUriUsesTheQuerySchema()
    {
        var source =
            WebApiStubs
            + """
                namespace System.Web.Http { public sealed class FromUriAttribute : System.Attribute { } }
                public sealed class Filter { public int Limit { get; set; } }
                public sealed class ItemsController : System.Web.Http.ApiController {
                    [System.Web.Http.HttpPut, System.Web.Http.Route("items")]
                    public int Put([System.Web.Http.FromUri] Filter filter) => filter.Limit;
                }
                """;
        const string document = """
            {"openapi":"3.1.0","paths":{"/items":{"put":{"parameters":[
             {"name":"limit","in":"query","schema":{"type":"integer","minimum":1}}]}}}}
            """;
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            source,
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", document)
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
    }

    [Test]
    public async Task WebApiComplexParametersBindFromTheRequestBody()
    {
        var source =
            WebApiStubs
            + """
                public sealed class Item { public int Quantity { get; set; } }
                public sealed class ItemsController : System.Web.Http.ApiController {
                    [System.Web.Http.HttpPut, System.Web.Http.Route("items")]
                    public int Put(Item item) => item.Quantity;
                }
                """;
        var document = BodyDocument(100).Replace("\"post\"", "\"put\"", StringComparison.Ordinal);
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            source,
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", document)
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
    }

    [Test]
    public async Task AssemblyApiControllerInfersRequestBody()
    {
        var source =
            "[assembly: Microsoft.AspNetCore.Mvc.ApiController]\n"
            + ControllerStubs.Replace(
                "AttributeTargets.Class)]",
                "AttributeTargets.Class | System.AttributeTargets.Assembly)]",
                StringComparison.Ordinal
            )
            + """
                public sealed class Item { public int Quantity { get; set; } }
                public sealed class ItemsController : Microsoft.AspNetCore.Mvc.ControllerBase {
                    [Microsoft.AspNetCore.Mvc.HttpPost("items")]
                    public int Post(Item item) => item.Quantity;
                }
                """;
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            source,
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", BodyDocument(100))
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
    }

    [TestCase(false, "", true)]
    [TestCase(true, "", true)]
    [TestCase(false, "", false)]
    [TestCase(true, "", false)]
    [TestCase(false, "FromBody", true)]
    [TestCase(true, "FromBody", true)]
    [TestCase(true, "FromBody", false)]
    [TestCase(false, "FromQuery", true)]
    [TestCase(true, "FromQuery", false)]
    public async Task ControllerQueryModelPropertiesUseParameterSchemas(bool api, string binding, bool derived)
    {
        ArgumentNullException.ThrowIfNull(binding);

        var source =
            ControllerStubs
            + $$"""
                namespace Microsoft.AspNetCore.Mvc {
                    public sealed class FromQueryAttribute : System.Attribute { }
                    public sealed class FromBodyAttribute : System.Attribute { }
                }
                public sealed class Filter {
                    {{(binding == "FromQuery" ? "" : "[Microsoft.AspNetCore.Mvc.FromQuery]")}} public int Limit { get; set; }
                }
                {{(api ? "[Microsoft.AspNetCore.Mvc.ApiController]" : "")}}
                public sealed class ItemsController {{(derived ? ": Microsoft.AspNetCore.Mvc.ControllerBase" : "")}} {
                    [Microsoft.AspNetCore.Mvc.HttpGet("items")]
                    public int Get({{(
                    binding.Length > 0 ? "[Microsoft.AspNetCore.Mvc." + binding + "]" : ""
                )}} Filter filter) => filter.Limit;
                }
                """;
        const string document = """
            {"openapi":"3.1.0","paths":{"/items":{"get":{"parameters":[
             {"name":"limit","in":"query","schema":{"type":"integer","minimum":1}}]}}}}
            """;
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            source,
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", document)
        );

        AnalyzerTestHost.AssertIds(diagnostics, binding == "FromBody" ? [] : [OpenApiRule]);
    }

    [TestCase("override", false, 50, 0)]
    [TestCase("override", false, 100, 1)]
    [TestCase("", true, 50, 0)]
    [TestCase("", true, 100, 1)]
    [TestCase("override", true, 50, 0)]
    [TestCase("override", true, 100, 1)]
    [TestCase("new", false, 50, 0)]
    [TestCase("new", false, 100, 1)]
    [TestCase("new", true, 50, 1)]
    public async Task QueryPropertyValidationUsesTheVisibleMember(string modifier, bool rangeOnBase, int maximum, int expected)
    {
        ArgumentNullException.ThrowIfNull(modifier);

        const string range = "[System.ComponentModel.DataAnnotations.Range(1, 50)]";
        var baseRange = rangeOnBase ? range : "";
        var derived = modifier.Length == 0 ? "" : (rangeOnBase ? "" : range) + " public " + modifier + " int Limit { get; set; }";
        var source =
            ControllerStubs
            + BodyTypes
            + $$"""
                namespace Microsoft.AspNetCore.Mvc {
                    public sealed class FromQueryAttribute : System.Attribute { }
                }
                public class FilterBase<T> {
                    {{baseRange}} public virtual T Limit { get; set; }
                }
                public sealed class Filter : FilterBase<int> {
                    {{derived}}
                }
                [Microsoft.AspNetCore.Mvc.ApiController]
                public sealed class ItemsController : Microsoft.AspNetCore.Mvc.ControllerBase {
                    [Microsoft.AspNetCore.Mvc.HttpGet("items")]
                    public int Get([Microsoft.AspNetCore.Mvc.FromQuery] Filter filter) => filter.Limit;
                }
                """;
        var document = """
            {"openapi":"3.1.0","paths":{"/items":{"get":{"parameters":[
             {"name":"limit","in":"query","schema":{"type":"integer","minimum":1,"maximum":MAX}}]}}}}
            """.Replace("MAX", maximum.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            source,
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", document)
        );

        AnalyzerTestHost.AssertIds(diagnostics, OpenApiRule, expected);
    }

    [Test]
    public async Task HiddenQueryMetadataDoesNotChangeTheInferredBody()
    {
        var source =
            ControllerStubs
            + BodyTypes
            + """
                namespace Microsoft.AspNetCore.Mvc {
                    public sealed class FromQueryAttribute : System.Attribute { }
                }
                public class RequestBase {
                    [Microsoft.AspNetCore.Mvc.FromQuery] public int Quantity { get; set; }
                }
                public sealed class Request : RequestBase {
                    [System.ComponentModel.DataAnnotations.Range(1, 50)] public new int Quantity { get; set; }
                }
                [Microsoft.AspNetCore.Mvc.ApiController]
                public sealed class ItemsController : Microsoft.AspNetCore.Mvc.ControllerBase {
                    [Microsoft.AspNetCore.Mvc.HttpPost("items")]
                    public int Post(Request request) => request.Quantity;
                }
                """;
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            source,
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", BodyDocument(100))
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "1 through 50");
    }

    [Test]
    public async Task QueryCollectionsDoNotUseTheBodyElementSchema()
    {
        var source =
            ControllerStubs
            + BodyTypes
            + """
                namespace Microsoft.AspNetCore.Mvc {
                    public sealed class FromQueryAttribute : System.Attribute { }
                }
                public sealed class Filter { public int Quantity { get; set; } }
                [Microsoft.AspNetCore.Mvc.ApiController]
                public sealed class ItemsController : Microsoft.AspNetCore.Mvc.ControllerBase {
                    [Microsoft.AspNetCore.Mvc.HttpPost("items")]
                    public int Post([Microsoft.AspNetCore.Mvc.FromQuery] Filter[] filters, CreateItemRequest[] items) => 0;
                }
                """;
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            source,
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", CollectionBodyDocument(50))
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task AControllerWithoutApiControllerDoesNotEnforceTheAnnotation()
    {
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            ControllerStubs + ControllerItems(string.Empty),
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", ParameterDocument(100))
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 100 for 'id' of GET /items/{id}, but the HTTP entry admits no bound"
        );
    }

    private static string ControllerItems(string attribute)
    {
        return """
            namespace System.ComponentModel.DataAnnotations
            {
                [System.AttributeUsage(System.AttributeTargets.Parameter | System.AttributeTargets.Property)]
                public sealed class RangeAttribute : System.Attribute { public RangeAttribute(int minimum, int maximum) { } }
            }
            [Microsoft.AspNetCore.Mvc.Route("items")]
            ATTRIBUTE
            public sealed class ItemsController : Microsoft.AspNetCore.Mvc.ControllerBase
            {
                [Microsoft.AspNetCore.Mvc.HttpGet("{id}")]
                public object Get([System.ComponentModel.DataAnnotations.Range(1, 50)] int id) => id;
            }
            """.Replace("ATTRIBUTE", attribute, StringComparison.Ordinal);
    }

    private static string ParameterDocument(int maximum)
    {
        return "{\"openapi\":\"3.0.1\",\"paths\":{\"/items/{id}\":{\"get\":{\"parameters\":[{\"name\":\"id\",\"in\":\"path\",\"required\":true,"
            + "\"schema\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":"
            + maximum.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "}}]}}}}";
    }

    private static string ValidatedProgram(string registration)
    {
        return Program("Microsoft.Extensions.DependencyInjection.ValidationServiceExtensions.AddValidation(app);\n" + registration);
    }

    private static string CollectionBodyDocument(int maximum)
    {
        return "{\"openapi\":\"3.0.1\",\"paths\":{\"/items\":{\"post\":{\"requestBody\":{\"content\":{\"application/json\":{"
            + "\"schema\":{\"type\":\"array\",\"items\":{\"$ref\":\"#/components/schemas/CreateItem\"}}}}}}}},"
            + "\"components\":{\"schemas\":{\"CreateItem\":{\"type\":\"object\",\"properties\":{\"quantity\":{\"type\":\"integer\","
            + "\"minimum\":1,\"maximum\":"
            + maximum.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "}}}}}}";
    }

    private static string BodyDocument(int maximum)
    {
        return "{\"openapi\":\"3.0.1\",\"paths\":{\"/items\":{\"post\":{\"requestBody\":{\"content\":{\"application/json\":{"
            + "\"schema\":{\"$ref\":\"#/components/schemas/CreateItem\"}}}}}}},"
            + "\"components\":{\"schemas\":{\"CreateItem\":{\"type\":\"object\",\"properties\":{\"quantity\":{\"type\":\"integer\","
            + "\"minimum\":1,\"maximum\":"
            + maximum.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "}}}}}}";
    }

    [Test]
    public async Task EveryVersionDocumentIsComparedAndNamed()
    {
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            Stubs + Program("app.MapGet(\"/items/{id}\", Handlers.Act);"),
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("Catalog.API.json", OpenApi("get", "/items/{id}", 1000)),
            DocumentedValidationSidecar.Named("Catalog.API_v2.json", OpenApi("get", "/items/{id}", 500))
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule, OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 1000 for 'id' of GET /items/{id}, but the HTTP entry admits 1 through 90 in Catalog.API.json"
        );
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[1],
            "OpenAPI declares 1 through 500 for 'id' of GET /items/{id}, but the HTTP entry admits 1 through 90 in Catalog.API_v2.json"
        );
    }

    private static string OpenApi(string verb, string route, int maximum)
    {
        return "{\"openapi\":\"3.0.1\",\"paths\":{\""
            + route
            + "\":{\""
            + verb
            + "\":{\"parameters\":["
            + "{\"name\":\"id\",\"in\":\"path\",\"required\":true,\"schema\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":"
            + maximum.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "}}]}}}}";
    }

    private const string WebApiStubs = """
        namespace System.Web.Http
        {
            public abstract class ApiController { }
            [System.AttributeUsage(System.AttributeTargets.Class)]
            public sealed class RoutePrefixAttribute : System.Attribute { public RoutePrefixAttribute(string prefix) { } }
            [System.AttributeUsage(System.AttributeTargets.Method)]
            public sealed class RouteAttribute : System.Attribute { public RouteAttribute(string template) { } }
            [System.AttributeUsage(System.AttributeTargets.Method)]
            public sealed class HttpPutAttribute : System.Attribute
            {
                public HttpPutAttribute() { }
                public HttpPutAttribute(string template) { }
            }
        }
        """;

    private const string FunctionStubs = """
        using System;
        namespace Microsoft.Azure.Functions.Worker
        {
            public enum AuthorizationLevel { Anonymous, Function }
            [AttributeUsage(AttributeTargets.Parameter)]
            public sealed class HttpTriggerAttribute : Attribute
            {
                public HttpTriggerAttribute(AuthorizationLevel authLevel, params string[] methods) { }
                public string Route { get; set; }
            }
        }
        """;

    [Test]
    public async Task WebApiControllerWithARoutePrefixIsAnEntry()
    {
        var diagnostics = await AnalyzeAsync(
            WebApiStubs
                + """

                [System.Web.Http.RoutePrefix("api/items")]
                public sealed class ItemsController : System.Web.Http.ApiController {
                    /// <param name="id">Item number.</param>
                    [System.Web.Http.HttpPut("{id}")]
                    public object Act(int id) {
                        if (id < 1 || id > 90) throw new System.ArgumentOutOfRangeException(nameof(id));
                        return id;
                    }
                }
                """,
            "put",
            "/api/items/{id}"
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "of PUT /api/items/{id},");
    }

    [Test]
    public async Task WebApiMethodRouteWithoutAVerbTemplateIsAnEntry()
    {
        var diagnostics = await AnalyzeAsync(
            WebApiStubs
                + """

                [System.Web.Http.RoutePrefix("api/items")]
                public sealed class ItemsController : System.Web.Http.ApiController {
                    /// <param name="id">Item number.</param>
                    [System.Web.Http.Route("{id}")]
                    [System.Web.Http.HttpPut]
                    public object Act(int id) {
                        if (id < 1 || id > 90) throw new System.ArgumentOutOfRangeException(nameof(id));
                        return id;
                    }
                }
                """,
            "put",
            "/api/items/{id}"
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "of PUT /api/items/{id},");
    }

    [Test]
    public async Task UnrelatedArrayValuedRouteAttributeDoesNotSuppressValidEntries()
    {
        var source =
            Stubs
            + """
                public sealed class RouteAttribute : Attribute { public RouteAttribute(params string[] names) { } }
                [Route("one", "two")] public class Unrelated { public void F() { } }
                """
            + Program("app.MapGet(\"/items/{id}\", Handlers.Act);");

        AnalyzerTestHost.AssertIds(await AnalyzeAsync(source, "get", "/items/{id}"), [OpenApiRule]);
    }

    [Test]
    public async Task NullHttpTriggerMethodArrayContributesNoRoute()
    {
        var source = FunctionSource().Replace("\"get\", Route", "null, Route", StringComparison.Ordinal);

        AnalyzerTestHost.AssertIds(await AnalyzeAsync(source, "get", "/items/{id}"), []);
    }

    [Test]
    public async Task AzureFunctionHttpTriggerIsAnEntry()
    {
        var diagnostics = await AnalyzeAsync(FunctionSource(), "get", "/items/{id}");

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "of GET /items/{id},");
    }

    [Test]
    public async Task AzureFunctionRouteUnderTheDefaultApiPrefixIsAnEntry()
    {
        var diagnostics = await AnalyzeAsync(FunctionSource(), "get", "/api/items/{id}");

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "of GET /api/items/{id},");
    }

    [Test]
    public async Task AzureFunctionTriggerWithoutNamedMethodsContributesNoRoute()
    {
        var source =
            FunctionStubs
            + """

                public static class Functions {
                    /// <param name="id">Item number.</param>
                    public static object GetItem(
                        [Microsoft.Azure.Functions.Worker.HttpTrigger(Microsoft.Azure.Functions.Worker.AuthorizationLevel.Anonymous, Route = "items/{id}")] object request,
                        int id) {
                        if (id < 1 || id > 90) throw new System.ArgumentOutOfRangeException(nameof(id));
                        return id;
                    }
                }
                """;
        var diagnostics = await AnalyzeAsync(source, "get", "/items/{id}");

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    private static string FunctionSource()
    {
        return FunctionStubs
            + """

                public static class Functions {
                    /// <param name="id">Item number.</param>
                    public static object GetItem(
                        [Microsoft.Azure.Functions.Worker.HttpTrigger(Microsoft.Azure.Functions.Worker.AuthorizationLevel.Anonymous, "get", Route = "items/{id:int}")] object request,
                        int id) {
                        if (id < 1 || id > 90) throw new System.ArgumentOutOfRangeException(nameof(id));
                        return id;
                    }
                }
                """;
    }

    private const string FluentStubs = """

        namespace Microsoft.AspNetCore.Builder
        {
            public static class RouteGroupExtensions
            {
                public static object WithTags(this object group, string tag) => group;
                public static object MapGroup(this object app) => app;
            }
        }
        """;

    private const string WebJobsStubs = """

        namespace Microsoft.Azure.WebJobs.Extensions.Http
        {
            public enum AuthorizationLevel { Anonymous, Function }
            [System.AttributeUsage(System.AttributeTargets.Parameter)]
            public sealed class HttpTriggerAttribute : System.Attribute
            {
                public HttpTriggerAttribute(AuthorizationLevel authLevel, string method) { }
                public string Route { get; set; }
            }
        }
        """;

    [Test]
    public async Task AFluentCallOnAGroupKeepsItsPrefix()
    {
        var diagnostics = await AnalyzeAsync(
            Stubs
                + FluentStubs
                + Program(
                    "object group = app.MapGroup(\"api\").WithTags(\"items\");\n            group.MapGet(\"/items/{id}\", Handlers.Act);"
                ),
            "get",
            "/api/items/{id}"
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "of GET /api/items/{id},");
    }

    [Test]
    public async Task AGroupNestedInAGroupBuiltAtRunTimeIsNotRecognized()
    {
        await AssertSilentAsync(
            "string prefix = \"api\";\n            object group = app.MapGroup(prefix).MapGroup(\"v1\");\n            group.MapGet(\"/items/{id}\", Handlers.Act);",
            "get",
            "/api/v1/items/{id}"
        );
    }

    [Test]
    public async Task AGroupChainBeyondTheDepthLimitIsNotRecognized()
    {
        var chain = string.Concat(Enumerable.Repeat(".WithTags(\"t\")", 20));
        var diagnostics = await AnalyzeAsync(
            Stubs
                + FluentStubs
                + Program("object group = app.MapGroup(\"api\")" + chain + ";\n            group.MapGet(\"/items/{id}\", Handlers.Act);"),
            "get",
            "/api/items/{id}"
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task ARegistrationThroughAConditionalAccessHasNoPrefix()
    {
        await AssertRouteAsync("app?.MapGet(\"/items/{id}\", Handlers.Act);", "get", "/items/{id}", "GET /items/{id}");
    }

    [Test]
    public async Task ARegistrationOnACallResultIsNotRecognized()
    {
        await AssertSilentAsync(
            "object Make() { return app; }\n            Make().MapGet(\"/items/{id}\", Handlers.Act);",
            "get",
            "/items/{id}"
        );
    }

    [Test]
    public async Task ARegistrationOnAParameterHasNoPrefix()
    {
        await AssertRouteAsync(
            "void Register(object builder) { builder.MapGet(\"/items/{id}\", Handlers.Act); }\n            Register(app);",
            "get",
            "/items/{id}",
            "GET /items/{id}"
        );
    }

    [Test]
    public async Task ARegistrationOnAParameterGroupHasTheGroupsPrefix()
    {
        await AssertRouteAsync(
            "object group = app.MapGroup(\"api\");\n            void Register(object builder) { builder.MapGet(\"/items/{id}\", Handlers.Act); }\n            Register(group);",
            "get",
            "/items/{id}",
            "GET /items/{id}"
        );
    }

    [Test]
    public async Task AGroupWithoutAPrefixIsNotRecognized()
    {
        var diagnostics = await AnalyzeAsync(
            Stubs + FluentStubs + Program("object group = app.MapGroup();\n            group.MapGet(\"/items/{id}\", Handlers.Act);"),
            "get",
            "/items/{id}"
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task AHttpTriggerWithOneMethodStringIsAnEntry()
    {
        var source =
            WebJobsStubs
            + """

                public static class Functions {
                    /// <param name="id">Item number.</param>
                    public static object GetItem(
                        [Microsoft.Azure.WebJobs.Extensions.Http.HttpTrigger(Microsoft.Azure.WebJobs.Extensions.Http.AuthorizationLevel.Anonymous, "get", Route = "items/{id}")] object request,
                        int id) {
                        if (id < 1 || id > 90) throw new System.ArgumentOutOfRangeException(nameof(id));
                        return id;
                    }
                }
                """;
        var diagnostics = await AnalyzeAsync(source, "get", "/api/items/{id}");

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "of GET /api/items/{id},");
    }

    private static async Task AssertRouteAsync(string registration, string verb, string route, string expected)
    {
        var diagnostics = await AnalyzeAsync(Stubs + Program(registration), verb, route);
        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "of " + expected + ",");
    }

    private static async Task AssertSilentAsync(string registration, string verb, string route)
    {
        var diagnostics = await AnalyzeAsync(Stubs + Program(registration), verb, route);
        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    private static async Task AssertControllerAsync(string classAttribute, string methodAttribute, string verb, string route, string expected)
    {
        var source =
            ControllerStubs
            + $$"""

                {{classAttribute}}
                public sealed class ItemsController : Microsoft.AspNetCore.Mvc.ControllerBase {
                    /// <param name="id">Item number.</param>
                    {{methodAttribute}}
                    public object Act(int id) {
                        if (id < 1 || id > 90) throw new System.ArgumentOutOfRangeException(nameof(id));
                        return id;
                    }
                }
                """;
        var diagnostics = await AnalyzeAsync(source, verb, route);
        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "of " + expected + ",");
    }

    private static string Program(string registration)
    {
        return """

            public static class Program {
                public static void Main() {
                    object app = new object();
                    REGISTRATION
                }
            }
            """.Replace("REGISTRATION", registration, StringComparison.Ordinal);
    }

    private static Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, string verb, string route)
    {
        var openApi = OpenApi(verb, route, 1000);
        return DocumentedValidationSidecar.AnalyzeAsync(
            source,
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", openApi)
        );
    }
}
