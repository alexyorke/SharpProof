using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

// FluentValidation rules a FastEndpoints endpoint enforces on its request. The rules of the request
// type's validator are evidence of the values the request admits. A rule this reader does not read
// leaves its property unknown, and a validator it cannot read at all leaves every property unknown,
// so no comparison is made with it.
[TestFixture]
public sealed class DocumentedValidationFluentTests
{
    private const string OpenApiRule = "SP0062";

    private const string Stubs = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using FastEndpoints;
        using FluentValidation;
        namespace FastEndpoints
        {
            public abstract class BaseEndpoint
            {
                public virtual void Configure() { }
                protected void Post(params string[] routePatterns) { }
            }
            public abstract class Endpoint<TRequest> : BaseEndpoint
            {
                public virtual Task HandleAsync(TRequest req, CancellationToken ct) => Task.CompletedTask;
            }
            public abstract class Validator<TRequest> : AbstractValidator<TRequest>
            {
            }
            public sealed class FastEndpointsConfig
            {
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
        namespace FluentValidation
        {
            public enum CascadeMode { Continue, Stop }
            public interface IRuleBuilder<T, TProperty>
            {
                IRuleBuilder<T, TProperty> NotNull();
                IRuleBuilder<T, TProperty> NotEmpty();
                IRuleBuilder<T, TProperty> InclusiveBetween(TProperty from, TProperty to);
                IRuleBuilder<T, TProperty> GreaterThan(TProperty value);
                IRuleBuilder<T, TProperty> GreaterThanOrEqualTo(TProperty value);
                IRuleBuilder<T, TProperty> LessThan(TProperty value);
                IRuleBuilder<T, TProperty> LessThanOrEqualTo(TProperty value);
                IRuleBuilder<T, TProperty> Equal(TProperty value);
                IRuleBuilder<T, TProperty> When(Func<T, bool> condition);
                IRuleBuilder<T, TProperty> WithMessage(string message);
            }
            public abstract class AbstractValidator<T>
            {
                public CascadeMode CascadeMode { get; set; }
                protected IRuleBuilder<T, TProperty> RuleFor<TProperty>(System.Linq.Expressions.Expression<Func<T, TProperty>> expression) => throw new NotImplementedException();
                protected void ApplyRules() { }
            }
        }
        """;

    private const string RequestEndpoint = """
        public sealed class CreateItemRequest
        {
            [System.ComponentModel.DataAnnotations.Range(1, 50)]
            public int Quantity { get; set; }
            public int Page { get; set; }
            public string Name { get; set; }
        }
        public sealed class CreateItemEndpoint : Endpoint<CreateItemRequest>
        {
            public override void Configure() { Post("/items"); }
            public override Task HandleAsync(CreateItemRequest req, CancellationToken ct) => Task.CompletedTask;
        }
        """;

    [TestCase("1, 40")]
    [TestCase("to: 40, from: 1")]
    public async Task AValidatorsRuleIsEvidenceForTheRequestProperty(string bounds)
    {
        ArgumentNullException.ThrowIfNull(bounds);

        var diagnostics = await AnalyzeAsync(
            Validator("RuleFor(x => x.Quantity).InclusiveBetween(" + bounds + ");"),
            OpenApi("\"quantity\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":100}")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 100 for 'Quantity' in the request body of POST /items, but the HTTP entry admits 1 through 40"
        );
    }

    [Test]
    public async Task AChainedRulesCascadeModeAndMessagesAreRead()
    {
        var diagnostics = await AnalyzeAsync(
            Validator(
                "CascadeMode = CascadeMode.Stop;"
                    + "RuleFor(x => x.Quantity).NotNull().GreaterThan(0).LessThanOrEqualTo(40).WithMessage(\"Quantity is out of range.\");"
            ),
            OpenApi("\"quantity\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":100}")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 100 for 'Quantity' in the request body of POST /items, but the HTTP entry admits 1 through 40"
        );
    }

    [Test]
    public async Task EachRulesBoundsAreTheValuesItAdmitsForItsOwnProperty()
    {
        var diagnostics = await AnalyzeAsync(
            Validator("RuleFor(x => x.Page).GreaterThanOrEqualTo(1).LessThan(10);"),
            OpenApi("\"page\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":10}")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 10 for 'Page' in the request body of POST /items, but the HTTP entry admits 1 through 9"
        );
    }

    [Test]
    public async Task AWhenOrANumericRuleOnAStringLeavesItsPropertyUnknown()
    {
        var diagnostics = await AnalyzeAsync(
            Validator(
                "RuleFor(x => x.Quantity).InclusiveBetween(1, 40).When(x => x.Page > 0);" + "RuleFor(x => x.Name).GreaterThan(\"a\");"
            ),
            OpenApi("\"quantity\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":100}")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task AConstructorStatementThatIsNotARuleLeavesTheValidatorUnread()
    {
        var diagnostics = await AnalyzeAsync(
            Validator("ApplyRules(); RuleFor(x => x.Quantity).InclusiveBetween(1, 40);"),
            OpenApi("\"quantity\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":100}")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task AnExpressionBodiedConstructorLeavesTheValidatorUnread()
    {
        const string arrow = """
            public sealed class ArrowValidator : Validator<CreateItemRequest>
            {
                public ArrowValidator() => RuleFor(x => x.Quantity).InclusiveBetween(1, 40);
            }
            """;
        var diagnostics = await AnalyzeAsync(arrow, OpenApi("\"quantity\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":100}"));

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task ACallThatIsNotNamedRuleForLeavesTheValidatorUnread()
    {
        const string generic = """
            public sealed class NoteValidator : Validator<CreateItemRequest>
            {
                public NoteValidator() { Note<int>(); RuleFor(x => x.Quantity).InclusiveBetween(1, 40); }
                private void Note<T>() { }
            }
            """;
        var diagnostics = await AnalyzeAsync(generic, OpenApi("\"quantity\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":100}"));

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task AnEqualRuleAdmitsOnlyItsValue()
    {
        var diagnostics = await AnalyzeAsync(
            Validator("RuleFor(x => x.Page).Equal(5);"),
            OpenApi("\"page\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":10}")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 10 for 'Page' in the request body of POST /items, but the HTTP entry admits 5 through 5"
        );
    }

    [Test]
    public async Task PartialValidatorCountsOnceAcrossBothFrameworkBases()
    {
        const string validators = """
            public sealed partial class CreateItemValidator : Validator<CreateItemRequest>
            {
                public CreateItemValidator() { RuleFor(x => x.Quantity).InclusiveBetween(1, 40); }
            }
            public sealed partial class CreateItemValidator : Validator<CreateItemRequest> { }
            public sealed class OtherRequest { }
            public sealed class OtherValidator : Validator<OtherRequest> { }
            """;
        var diagnostics = await AnalyzeAsync(validators, OpenApi("\"quantity\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":100}"));

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "the HTTP entry admits 1 through 40");
    }

    [Test]
    public async Task TwoValidatorsForOneRequestAreNotCompared()
    {
        const string second = """
            public sealed class OtherValidator : AbstractValidator<CreateItemRequest>
            {
                public OtherValidator() { RuleFor(x => x.Quantity).InclusiveBetween(1, 40); }
            }
            """;
        var diagnostics = await AnalyzeAsync(
            Validator("RuleFor(x => x.Quantity).InclusiveBetween(1, 40);") + second,
            OpenApi("\"quantity\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":100}")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task AValidatorThatInheritsItsRulesIsNotCompared()
    {
        const string inherited = """
            public abstract class BaseValidator : AbstractValidator<CreateItemRequest>
            {
            }
            public sealed class InheritingValidator : BaseValidator
            {
                public InheritingValidator() { RuleFor(x => x.Quantity).InclusiveBetween(1, 40); }
            }
            """;
        var diagnostics = await AnalyzeAsync(inherited, OpenApi("\"quantity\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":100}"));

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    // A startup that turns on FastEndpoints' DataAnnotations support.
    private const string EnableDataAnnotations = """
        public static class Startup
        {
            public static void Configure(object app)
            {
                app.UseFastEndpoints(c => { c.Validation.EnableDataAnnotationsSupport = true; });
            }
        }
        """;

    // A validator replaces the request's DataAnnotations: FastEndpoints runs the validator alone, so the
    // validator's bounds are what the endpoint admits even when the annotation is enabled.
    [Test]
    public async Task AValidatorReplacesTheRequestsDataAnnotations()
    {
        var diagnostics = await AnalyzeAsync(
            Validator("RuleFor(x => x.Quantity).InclusiveBetween(1, 60);") + EnableDataAnnotations,
            OpenApi("\"quantity\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":100}")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 100 for 'Quantity' in the request body of POST /items, but the HTTP entry admits 1 through 60"
        );
    }

    // Without a validator, FastEndpoints runs the annotation once DataAnnotations support is enabled.
    [Test]
    public async Task AnAnnotationIsEvidenceWhenFastEndpointsRunsDataAnnotations()
    {
        var diagnostics = await AnalyzeAsync(
            EnableDataAnnotations,
            OpenApi("\"quantity\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":100}")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 100 for 'Quantity' in the request body of POST /items, but the HTTP entry admits 1 through 50"
        );
    }

    // Without a validator or the option, FastEndpoints does not run the annotation.
    [Test]
    public async Task AnAnnotationIsNotEvidenceWhenFastEndpointsDoesNotRunDataAnnotations()
    {
        var diagnostics = await AnalyzeAsync(string.Empty, OpenApi("\"quantity\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":100}"));

        AnalyzerTestHost.AssertIds(diagnostics, [OpenApiRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "OpenAPI declares 1 through 100 for 'Quantity' in the request body of POST /items, but the HTTP entry admits no bound"
        );
    }

    private static string Validator(string rules)
    {
        return """
            public sealed class CreateItemValidator : Validator<CreateItemRequest>
            {
                public CreateItemValidator()
                {
                    RULES
                }
            }
            """.Replace("RULES", rules, StringComparison.Ordinal);
    }

    // The OpenAPI document of the endpoint's request body, with the given property schemas.
    private static string OpenApi(string properties)
    {
        return "{\"openapi\":\"3.0.1\",\"paths\":{\"/items\":{\"post\":{\"requestBody\":{\"content\":{\"application/json\":{"
            + "\"schema\":{\"$ref\":\"#/components/schemas/CreateItem\"}}}}}}},"
            + "\"components\":{\"schemas\":{\"CreateItem\":{\"type\":\"object\",\"properties\":{"
            + properties
            + "}}}}}";
    }

    private static Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string validators, string openApi)
    {
        return DocumentedValidationSidecar.AnalyzeAsync(
            Stubs + RequestEndpoint + validators,
            [OpenApiRule],
            "strict",
            DocumentedValidationSidecar.Named("openapi.json", openApi)
        );
    }
}
