using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

// The runtime and HTTP-entry checks: a documented validation is compared with the
// guards the body runs, with the DataAnnotations and required-ness an ASP.NET Core
// handler declares, and with an OpenAPI 3 document. The documented claim is an accepted
// entry in a review sidecar, since the analyzer reads no documentation prose itself.
// ASP.NET Core types are declared in each test source, so the analyzer sees the same
// full names the framework uses.
[TestFixture]
public sealed class DocumentedValidationRuntimeTests
{
    private const string MismatchRule = "SP0061";
    private const string OpenApiRule = "SP0062";
    private const string UndocumentedRule = "SP0063";

    private const string AspNetStubs = """
        using Microsoft.AspNetCore.Builder;
        namespace Microsoft.AspNetCore.Builder
        {
            public static class EndpointRouteBuilderExtensions
            {
                public static void MapGet(this object app, string pattern, System.Func<int, object> handler) { }
                public static void MapGet(this object app, string pattern, System.Func<string, object> handler) { }
                public static object MapGroup(this object app, string prefix) => app;
            }
        }
        namespace Microsoft.AspNetCore.Http
        {
            public static class Results
            {
                public static object BadRequest() => new object();
            }
        }
        namespace System.ComponentModel.DataAnnotations
        {
            [System.AttributeUsage(System.AttributeTargets.Parameter | System.AttributeTargets.Property)]
            public sealed class RequiredAttribute : System.Attribute { }
            [System.AttributeUsage(System.AttributeTargets.Parameter | System.AttributeTargets.Property)]
            public sealed class RangeAttribute : System.Attribute
            {
                public RangeAttribute(int minimum, int maximum) { }
            }
        }
        """;

    [Test]
    public async Task LambdaGuardsIgnoreCapturedParametersEvenWhenTheirOrdinalsMatch()
    {
        var compilation = AnalyzerTestHost.CreateCompilation(
            """
            public static class Fixture {
                public static System.Func<int, int> Create(int outer, int other) => value => {
                    if (outer < 1 || other < 2 || value < 3) throw new System.ArgumentException();
                    return value;
                };
            }
            """,
            []
        );
        var tree = compilation.SyntaxTrees.Single();
        var root = await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken);
        var lambda = root.DescendantNodes().OfType<SimpleLambdaExpressionSyntax>().Single();
        var handler = (IMethodSymbol)compilation.GetSemanticModel(tree).GetSymbolInfo(lambda).Symbol!;
        var facts = RuntimeGuardReader.Read(compilation, handler, TestContext.CurrentContext.CancellationToken);

        Assert.That(facts, Has.Count.EqualTo(1));
        Assert.That(facts[handler.Parameters[0]].Lower, Is.EqualTo(3));
    }

    [TestCase("if (first < 0 || second < 0 || value < 1) throw new System.ArgumentException(); third = value;", false)]
    [TestCase("throw new System.ArgumentException();", true)]
    public void RuntimeGuardsTrackOnlyValueParameters(string body, bool unknown)
    {
        var compilation = AnalyzerTestHost.CreateCompilation(
            $$"""
            public static class Fixture {
                public static void Check(ref int first, in int second, out int third, int value) { {{body}} }
            }
            """,
            []
        );
        var method = (IMethodSymbol)compilation.GetTypeByMetadataName("Fixture")!.GetMembers("Check").Single();
        var facts = RuntimeGuardReader.Read(compilation, method, TestContext.CurrentContext.CancellationToken);

        Assert.That(facts, Has.Count.EqualTo(1));
        Assert.That(facts[method.Parameters[3]].Unknown, Is.EqualTo(unknown));
    }

    [Test]
    public async Task RuntimeGuardMatchingTheDocumentedRangeIsConsistent()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using System;
            public static class Fixture {
                /// <param name="page">Must be between 1 and 100.</param>
                public static int Get(int page) {
                    if (page < 1 || page > 100) throw new ArgumentOutOfRangeException(nameof(page));
                    return page;
                }
            }
            """,
            [MismatchRule, UndocumentedRule],
            DocumentedValidationSidecar.Interval("page", "Must be between 1 and 100.", 1, 100, "Must be between 1 and 100")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task RuntimeGuardNarrowerThanTheDocumentationIsReported()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using System;
            public static class Fixture {
                /// <param name="page">Must be between 1 and 100.</param>
                public static int Get(int page) {
                    if (page < 1 || page > 50) throw new ArgumentOutOfRangeException(nameof(page));
                    return page;
                }
            }
            """,
            [MismatchRule],
            DocumentedValidationSidecar.Interval("page", "Must be between 1 and 100.", 1, 100, "Must be between 1 and 100")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [MismatchRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "its declarations and runtime guards admit 1 through 50");
    }

    [Test]
    public async Task ArgumentThrowIfGuardsAreReadAsRuntimeValidation()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using System;
            public static class Fixture {
                /// <param name="page">Must be between 1 and 100.</param>
                public static int Get(int page) {
                    if (page < 1) throw new ArgumentOutOfRangeException(nameof(page));
                    ArgumentOutOfRangeException.ThrowIfGreaterThan(page, 100);
                    return page;
                }
            }
            """,
            [MismatchRule, UndocumentedRule],
            DocumentedValidationSidecar.Interval("page", "Must be between 1 and 100.", 1, 100, "Must be between 1 and 100")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task UndocumentedRuntimeGuardIsReportedAsInfo()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using System;
            public static class Fixture {
                /// <summary>Gets a page.</summary>
                public static int Get(int page) {
                    if (page < 1) throw new ArgumentOutOfRangeException(nameof(page));
                    return page;
                }
            }
            """,
            [UndocumentedRule]
        );

        AnalyzerTestHost.AssertIds(diagnostics, [UndocumentedRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "Parameter 'page' is checked at runtime and admits at least 1, but its XML documentation does not state it"
        );
    }

    // The leading run of guards ends at the first statement that is not a rejection, so
    // a later guard is not read. The mention makes page Unknown, which keeps the analyzer
    // silent instead of reporting "no runtime check".
    [Test]
    public async Task GuardAfterOtherWorkIsNotReadAndStaysSilent()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using System;
            public static class Fixture {
                /// <param name="page">Must be at least 1.</param>
                public static int Get(int page) {
                    var doubled = page * 2;
                    if (page < 1) throw new ArgumentOutOfRangeException(nameof(page));
                    return doubled;
                }
            }
            """,
            [MismatchRule, UndocumentedRule],
            DocumentedValidationSidecar.Interval("page", "Must be at least 1.", 1, null, "Must be at least 1")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task HttpEntryWithoutRuntimeValidationIsReported()
    {
        var diagnostics = await AnalyzeAsync(
            AspNetStubs
                + """

                public static class Handlers {
                    /// <param name="id">Must be between 1 and 100.</param>
                    public static object GetItem(int id) => id;
                }
                public static class Program {
                    public static void Main() {
                        object app = new object();
                        app.MapGet("/items/{id}", Handlers.GetItem);
                    }
                }
                """,
            [MismatchRule],
            DocumentedValidationSidecar.Interval("id", "Must be between 1 and 100.", 1, 100, "Must be between 1 and 100")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [MismatchRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "no runtime guard or DataAnnotation bounds it on this HTTP entry");
    }

    [Test]
    public async Task HttpEntryRejectingOutOfRangeInputIsConsistent()
    {
        var diagnostics = await AnalyzeAsync(
            AspNetStubs
                + """

                public static class Handlers {
                    /// <param name="id">Must be between 1 and 100.</param>
                    public static object GetItem(int id) {
                        if (id < 1 || id > 100) return Microsoft.AspNetCore.Http.Results.BadRequest();
                        return id;
                    }
                }
                public static class Program {
                    public static void Main() {
                        object app = new object();
                        app.MapGet("/items/{id}", Handlers.GetItem);
                    }
                }
                """,
            [MismatchRule, OpenApiRule],
            DocumentedValidationSidecar.Interval("id", "Must be between 1 and 100.", 1, 100, "Must be between 1 and 100")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task HttpEntryDataAnnotationRangeCountsAsDeclaredValidation()
    {
        var diagnostics = await AnalyzeAsync(
            AspNetStubs
                + DocumentedValidationSidecar.ValidationStubs
                + """

                public static class Handlers {
                    /// <param name="id">Must be between 1 and 100.</param>
                    public static object GetItem([System.ComponentModel.DataAnnotations.Range(1, 100)] int id) => id;
                }
                public static class Program {
                    public static void Main() {
                        object app = new object();
                        Microsoft.Extensions.DependencyInjection.ValidationServiceExtensions.AddValidation(app);
                        app.MapGet("/items/{id}", Handlers.GetItem);
                    }
                }
                """,
            [MismatchRule, UndocumentedRule],
            DocumentedValidationSidecar.Interval("id", "Must be between 1 and 100.", 1, 100, "Must be between 1 and 100")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task UndocumentedDataAnnotationOnAnHttpEntryIsReportedAsInfo()
    {
        var diagnostics = await AnalyzeAsync(
            AspNetStubs
                + DocumentedValidationSidecar.ValidationStubs
                + """

                public static class Handlers {
                    public static object GetItem([System.ComponentModel.DataAnnotations.Range(1, 100)] int id) => id;
                }
                public static class Program {
                    public static void Main() {
                        object app = new object();
                        Microsoft.Extensions.DependencyInjection.ValidationServiceExtensions.AddValidation(app);
                        app.MapGet("/items/{id}", Handlers.GetItem);
                    }
                }
                """,
            [UndocumentedRule]
        );

        AnalyzerTestHost.AssertIds(diagnostics, [UndocumentedRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "Parameter 'id' is checked at runtime and admits 1 through 100");
    }

    // Without validation registered the annotation is not checked at runtime, so there is nothing to report.
    [Test]
    public async Task AnAnnotationThatTheHostDoesNotCheckIsNotReported()
    {
        var diagnostics = await AnalyzeAsync(
            AspNetStubs
                + """

                public static class Handlers {
                    public static object GetItem([System.ComponentModel.DataAnnotations.Range(1, 100)] int id) => id;
                }
                public static class Program {
                    public static void Main() {
                        object app = new object();
                        app.MapGet("/items/{id}", Handlers.GetItem);
                    }
                }
                """,
            [UndocumentedRule]
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task ControllerActionWithoutRuntimeValidationIsReported()
    {
        var diagnostics = await AnalyzeAsync(
            """
            namespace Microsoft.AspNetCore.Mvc
            {
                public abstract class ControllerBase { }
                [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Method)]
                public sealed class RouteAttribute : System.Attribute { public RouteAttribute(string template) { } }
                [System.AttributeUsage(System.AttributeTargets.Method)]
                public sealed class HttpGetAttribute : System.Attribute { public HttpGetAttribute(string template) { } }
            }
            [Microsoft.AspNetCore.Mvc.Route("items")]
            public sealed class ItemsController : Microsoft.AspNetCore.Mvc.ControllerBase {
                /// <param name="id">Must be between 1 and 100.</param>
                [Microsoft.AspNetCore.Mvc.HttpGet("{id}")]
                public object Get(int id) => id;
            }
            """,
            [MismatchRule],
            DocumentedValidationSidecar.Interval("id", "Must be between 1 and 100.", 1, 100, "Must be between 1 and 100")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [MismatchRule]);
    }

    [Test]
    public async Task OpenApiBoundsDisagreeingWithTheHandlerAndDocumentationAreReported()
    {
        const string openApi = """
            {"openapi":"3.0.1","paths":{"/items/{id}":{"get":{"parameters":[
              {"name":"id","in":"path","required":true,"schema":{"type":"integer","minimum":1,"maximum":1000}}]}}}}
            """;
        var diagnostics = await AnalyzeWithOpenApiAsync(
            AspNetStubs
                + """

                public static class Handlers {
                    /// <param name="id">Must be between 1 and 100.</param>
                    public static object GetItem(int id) {
                        if (id < 1 || id > 100) return Microsoft.AspNetCore.Http.Results.BadRequest();
                        return id;
                    }
                }
                public static class Program {
                    public static void Main() {
                        object app = new object();
                        app.MapGet("/items/{id}", Handlers.GetItem);
                    }
                }
                """,
            openApi,
            DocumentedValidationSidecar.Interval("id", "Must be between 1 and 100.", 1, 100, "Must be between 1 and 100")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule, OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 1000 for 'id' of GET /items/{id}, but the HTTP entry admits 1 through 100"
        );
    }

    [Test]
    public async Task OpenApiFiniteIntegerSchemasDoNotImplyAnUnboundedRoute()
    {
        const string program =
            AspNetStubs
            + """
                public static class Handlers {
                    /// <param name="id">Must be between 1 and 3.</param>
                    public static object GetItem(int id) {
                        if (id < 1 || id > 3) return Microsoft.AspNetCore.Http.Results.BadRequest();
                        return id;
                    }
                }
                public static class Program {
                    public static void Main() {
                        object app = new object();
                        app.MapGet("/items/{id}", Handlers.GetItem);
                    }
                }
                """;
        foreach (
            var (constraint, expected) in new[]
            {
                ("\"enum\":[3,1,2]", 0),
                ("\"enum\":[1,2,3,4]", 2),
                ("\"enum\":[1,3]", 0),
                ("\"enum\":[1,2],\"minimum\":3", 0),
                ("\"enum\":[\"x\",3]", 0),
                ("\"const\":5", 2),
            }
        )
        {
            var api =
                "{\"openapi\":\"3.1.0\",\"paths\":{\"/items/{id}\":{\"get\":{\"parameters\":["
                + "{\"name\":\"id\",\"in\":\"path\",\"required\":true,\"schema\":{\"type\":\"integer\","
                + constraint
                + "}}]}}}}";
            var diagnostics = await AnalyzeWithOpenApiAsync(
                program,
                api,
                DocumentedValidationSidecar.Interval("id", "Must be between 1 and 3.", 1, 3, "Must be between 1 and 3")
            );
            AnalyzerTestHost.AssertIds(diagnostics, OpenApiRule, expected);
            if (constraint == "\"const\":5")
            {
                Assert.That(diagnostics[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture), Does.Not.Contain("no bound"));
            }
        }
    }

    [Test]
    public async Task OpenApiBoundsMatchingTheHandlerAreConsistent()
    {
        const string openApi = """
            {"openapi":"3.0.1","paths":{"/items/{id}":{"get":{"parameters":[
              {"name":"id","in":"path","required":true,"schema":{"type":"integer","minimum":1,"maximum":100}}]}}}}
            """;
        var diagnostics = await AnalyzeWithOpenApiAsync(
            AspNetStubs
                + """

                public static class Handlers {
                    /// <param name="id">Must be between 1 and 100.</param>
                    public static object GetItem(int id) {
                        if (id < 1 || id > 100) return Microsoft.AspNetCore.Http.Results.BadRequest();
                        return id;
                    }
                }
                public static class Program {
                    public static void Main() {
                        object app = new object();
                        app.MapGet("/items/{id}", Handlers.GetItem);
                    }
                }
                """,
            openApi,
            DocumentedValidationSidecar.Interval("id", "Must be between 1 and 100.", 1, 100, "Must be between 1 and 100")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [TestCase("3.0.1", """{"type":"string","nullable":true}""", true)]
    [TestCase("3.1.0", """{"type":["string","null"],"enum":["red",null]}""", true)]
    [TestCase("3.1.0", """{"type":["string","null"],"enum":["red"]}""", false)]
    public async Task OpenApiNullableDisagreeingWithARejectedNullIsReported(string version, string schema, bool allowsNull)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(schema);

        var openApi = """
            {"openapi":"VERSION","paths":{"/items":{"get":{"parameters":[
              {"name":"name","in":"query","schema":SCHEMA}]}}}}
            """.Replace("VERSION", version, StringComparison.Ordinal).Replace("SCHEMA", schema, StringComparison.Ordinal);
        var diagnostics = await AnalyzeWithOpenApiAsync(
            AspNetStubs
                + """

                public static class Handlers {
                    public static object Find(string name) {
                        if (name is null) return Microsoft.AspNetCore.Http.Results.BadRequest();
                        return name;
                    }
                }
                public static class Program {
                    public static void Main() {
                        object app = new object();
                        app.MapGet("/items", Handlers.Find);
                    }
                }
                """,
            openApi
        );
        if (!allowsNull)
        {
            AnalyzerTestHost.AssertIds(diagnostics, [UndocumentedRule]);
            return;
        }

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule, UndocumentedRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 'name' of GET /items nullable, but the HTTP entry rejects null"
        );
    }

    [Test]
    public async Task OpenApiNullableDisagreeingWithANonNullClaimIsReported()
    {
        const string openApi = """
            {"openapi":"3.0.1","paths":{"/items":{"get":{"parameters":[
              {"name":"name","in":"query","schema":{"type":"string","nullable":true}}]}}}}
            """;
        var diagnostics = await AnalyzeWithOpenApiAsync(
            AspNetStubs
                + """

                public static class Handlers {
                    /// <param name="name">The name, never null.</param>
                    public static object Find(string name) {
                        return name;
                    }
                }
                public static class Program {
                    public static void Main() {
                        object app = new object();
                        app.MapGet("/items", Handlers.Find);
                    }
                }
                """,
            openApi,
            DocumentedValidationSidecar.NonNull("name", "The name, never null.", "never null")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [MismatchRule, OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[1],
            "OpenAPI declares 'name' of GET /items nullable, but its XML documentation says it is non-null"
        );
    }

    [Test]
    public async Task AHandlerWithoutAnOpenApiDocumentIsNotCompared()
    {
        var diagnostics = await DocumentedValidationSidecar.AnalyzeAsync(
            AspNetStubs
                + """

                public static class Program {
                    public static void Main() {
                        object app = new object();
                        app.MapGet("/items/{id}", (int id) => id);
                    }
                }
                """,
            [OpenApiRule],
            "strict"
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task AMalformedOpenApiDocumentIsNotCompared()
    {
        var diagnostics = await AnalyzeWithOpenApiAsync(
            AspNetStubs
                + """

                public static class Handlers {
                    /// <param name="id">Must be between 1 and 100.</param>
                    public static object GetItem(int id) {
                        if (id < 1 || id > 100) return Microsoft.AspNetCore.Http.Results.BadRequest();
                        return id;
                    }
                }
                public static class Program {
                    public static void Main() {
                        object app = new object();
                        app.MapGet("/items/{id}", Handlers.GetItem);
                    }
                }
                """,
            "{\"openapi\":\"3.0.1\",\"paths\":{",
            DocumentedValidationSidecar.Interval("id", "Must be between 1 and 100.", 1, 100, "Must be between 1 and 100")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    // The accepted clause is the reviewed source text, here "from 0-100" after the
    // description, and it is compared with the guards like any other accepted range.
    [Test]
    public async Task AcceptedClauseIsComparedWithTheGuards()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using System;
            public static class Fixture {
                /// <param name="quality">Quality setting, from 0-100.</param>
                public static int Encode(int quality) {
                    if (quality < 0 || quality > 90) throw new ArgumentOutOfRangeException(nameof(quality));
                    return quality;
                }
            }
            """,
            [MismatchRule],
            DocumentedValidationSidecar.Interval("quality", "Quality setting, from 0-100.", 0, 100, "from 0-100")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [MismatchRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "Parameter 'quality' is documented as 'from 0-100', but its declarations and runtime guards admit 0 through 90"
        );
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task PropertyDocumentedBoundsAreComparedWithItsRangeAttribute(bool inherited)
    {
        const string range = "[System.ComponentModel.DataAnnotations.Range(10, 500)]";
        var diagnostics = await AnalyzeAsync(
            AspNetStubs
                + $$"""

                public class Base<T> { {{(inherited ? range : "")}} public virtual T Limit { get; set; } }
                public sealed class Request : Base<int> {
                    /// <summary>Items per page.</summary>
                    /// <remarks>Minimum 10, maximum 1000.</remarks>
                    {{(inherited ? "" : range)}}
                    public override int Limit { get; set; }
                }
                """,
            [MismatchRule],
            DocumentedValidationSidecar.Interval("Limit", "Items per page. Minimum 10, maximum 1000.", 10, 1000, "Minimum 10, maximum 1000")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [MismatchRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "Property 'Limit' is documented as 'Minimum 10, maximum 1000', but its DataAnnotations admit 10 through 500"
        );
    }

    [Test]
    public async Task AnOverrideWithoutAttributesStillReportsInheritedRangeWithoutASidecar()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            AspNetStubs
                + """

                public class Base<T> {
                    [System.ComponentModel.DataAnnotations.Range(10, 500)]
                    public virtual T Limit { get; set; }
                }
                public sealed class Request : Base<int> {
                    public override int Limit { get; set; }
                    public int Unannotated { get; set; }
                }
                """,
            mode: null,
            [UndocumentedRule]
        );

        AnalyzerTestHost.AssertIds(diagnostics, [UndocumentedRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "Property 'Limit'");
    }

    [Test]
    public async Task WithoutReviewEntriesOnlyTheRuntimeRangeIsReported()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            AspNetStubs
                + """

                public sealed class Request {
                    /// <summary>Must be between 10 and 500.</summary>
                    [System.ComponentModel.DataAnnotations.Range(10, 500)]
                    public int Limit { get; set; }

                    /// <returns>Must be positive.</returns>
                    public int ReadLimit() => Limit;
                }
                """,
            mode: null,
            [MismatchRule, UndocumentedRule]
        );

        AnalyzerTestHost.AssertIds(diagnostics, [UndocumentedRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "Property 'Limit'");
    }

    [Test]
    public async Task UndocumentedPropertyRangeIsReportedAsInfo()
    {
        var diagnostics = await AnalyzeAsync(
            AspNetStubs
                + """

                public sealed class Request {
                    [System.ComponentModel.DataAnnotations.Range(10, 1000)]
                    public int Limit { get; set; }
                }
                """,
            [UndocumentedRule]
        );

        AnalyzerTestHost.AssertIds(diagnostics, [UndocumentedRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "Property 'Limit' is checked at runtime and admits 10 through 1000, but its XML documentation does not state it"
        );
    }

    // Required restates non-nullability on a request-bound parameter, so on its own it
    // is not reported as runtime validation the documentation omits.
    [Test]
    public async Task RequiredAloneOnAnHttpEntryIsNotReportedAsUndocumentedValidation()
    {
        var diagnostics = await AnalyzeAsync(
            AspNetStubs
                + """

                public static class Handlers {
                    public static object Find([System.ComponentModel.DataAnnotations.Required] string name) => name;
                }
                public static class Program {
                    public static void Main() {
                        object app = new object();
                        app.MapGet("/items", Handlers.Find);
                    }
                }
                """,
            [UndocumentedRule]
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task RoutesBehindAMapGroupPrefixAreComparedWithOpenApi()
    {
        const string openApi = """
            {"openapi":"3.0.1","paths":{"/api/items/{id}":{"get":{"parameters":[
              {"name":"id","in":"path","required":true,"schema":{"type":"integer","minimum":1,"maximum":1000}}]}}}}
            """;
        var diagnostics = await AnalyzeWithOpenApiAsync(
            AspNetStubs
                + """

                public static class Handlers {
                    /// <param name="id">Must be between 1 and 100.</param>
                    public static object GetItem(int id) {
                        if (id < 1 || id > 100) return Microsoft.AspNetCore.Http.Results.BadRequest();
                        return id;
                    }
                }
                public static class Program {
                    public static void Main() {
                        object app = new object();
                        object group = app.MapGroup("api/items");
                        group.MapGet("/{id}", Handlers.GetItem);
                    }
                }
                """,
            openApi,
            DocumentedValidationSidecar.Interval("id", "Must be between 1 and 100.", 1, 100, "Must be between 1 and 100")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule, OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "of GET /api/items/{id}");
    }

    // The real MapGet takes a System.Delegate handler, not a Func. A method group passed
    // to it is still an HTTP entry, so its documented range is compared with its guards.
    [Test]
    public async Task MethodGroupPassedAsADelegateIsAnHttpEntry()
    {
        var diagnostics = await AnalyzeAsync(
            """
            using System;
            using Microsoft.AspNetCore.Builder;
            namespace Microsoft.AspNetCore.Builder
            {
                public static class DelegateRouteBuilderExtensions
                {
                    public static void MapGet(this object app, string pattern, Delegate handler) { }
                }
            }
            public static class Handlers {
                /// <param name="id">Must be between 1 and 100.</param>
                public static object GetItem(int id) => id;
            }
            public static class Program {
                public static void Main() {
                    object app = new object();
                    app.MapGet("/items/{id}", Handlers.GetItem);
                }
            }
            """,
            [MismatchRule],
            DocumentedValidationSidecar.Interval("id", "Must be between 1 and 100.", 1, 100, "Must be between 1 and 100")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [MismatchRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "no runtime guard or DataAnnotation bounds it on this HTTP entry");
    }

    private static Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, string[] enabledIds, params string[] entries)
    {
        return DocumentedValidationSidecar.AnalyzeAsync(source, enabledIds, "strict", DocumentedValidationSidecar.File(entries));
    }

    private static Task<ImmutableArray<Diagnostic>> AnalyzeWithOpenApiAsync(string source, string openApi, params string[] entries)
    {
        return DocumentedValidationSidecar.AnalyzeAsync(
            source,
            [MismatchRule, OpenApiRule, UndocumentedRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", openApi),
            DocumentedValidationSidecar.File(entries)
        );
    }
}
