using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Attributes;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
internal sealed class ForwardingExceptionConstructorTests
{
    private const string Forwarding =
        "public sealed class Failure : System.Exception { public Failure(string message) : base(message) { } "
        + "public Failure(string message, System.Exception inner) : base(message, inner) { } } ";

    [TestCase("[EnforcePure]", "if (x < 0) { throw new Failure(\"negative\"); } return x;", WorkerClaimOutcome.Proven)]
    [TestCase(
        "[DoesNotThrow]",
        "try { if (x < 0) { throw new Failure(\"negative\"); } return x; } catch (Failure) { return 0; }",
        WorkerClaimOutcome.Proven
    )]
    [TestCase(
        "[DoesNotThrow]",
        "try { if (x < 0) { throw new Failure(\"negative\"); } return x; } catch (System.ArgumentException) { return 0; }",
        WorkerClaimOutcome.Refuted
    )]
    public async Task AForwardingConstructorRunsItsBaseConstructor(string attribute, string body, WorkerClaimOutcome expected)
    {
        var claim = await VerifyAsync(Forwarding, attribute, body);

        Assert.That(claim.Outcome, Is.EqualTo(expected), claim.Reason.ToString());
    }

    [Test]
    public async Task AGenericNestedForwarderPreservesTheBaseConstructor()
    {
        const string types =
            "public static class Validation { public sealed class Failure<T> : System.Exception { "
            + "public Failure(string detail = \"invalid\") : base(message: detail) { } } } ";
        const string body = "try { throw new Validation.Failure<int>(); } catch (Validation.Failure<int>) { return x; }";

        var purity = await VerifyAsync(types, "[EnforcePure]", body);
        var noThrow = await VerifyAsync(types, "[DoesNotThrow]", body);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(purity.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), purity.Reason.ToString());
            Assert.That(noThrow.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), noThrow.Reason.ToString());
        }
    }

    [TestCase("\"bad\"", "null!", true)]
    [TestCase("null!", "\"bad\"", false)]
    public async Task NamedArgumentsPreserveTheEvaluatedMessageAcrossProtectedExits(string initial, string replacement, bool pure)
    {
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentNullException.ThrowIfNull(replacement);
        const string types =
            "public sealed class Failure : System.ArgumentNullException { "
            + "public Failure(string key, string detail) : base(message: detail, paramName: key) { } } ";
        var body = "string message = " + initial + "; try { try { throw new Failure(detail: message, key: message = "
            + replacement + "); } finally { message = \"done\"; } } catch (Failure) { return x; }";
        var claim = await VerifyAsync(types, "[EnforcePure]", body);

        Assert.That(claim.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(pure), claim.Reason.ToString());
    }

    [TestCase(
        "public static class Audit { public static int Count; } "
            + "public static class Group { public sealed class Failure : System.Exception { "
            + "static Failure() { Audit.Count++; } public Failure(string text) : base(message: text) { } } } ",
        "Group.Failure",
        "[EnforcePure]"
    )]
    [TestCase(
        "public class Parent<T> : System.Exception { public Parent(string text) : base(text) { throw new System.InvalidOperationException(); } } "
            + "public sealed class Failure<T> : Parent<T> { public Failure(string text) : base(text) { } } ",
        "Failure<int>",
        "[DoesNotThrow]"
    )]
    [TestCase(
        "public static class Audit { public static int Count; } "
            + "public sealed class Failure<T> : System.Exception { public Failure(string text) : base(message: text) { Audit.Count++; } } ",
        "Failure<int>",
        "[EnforcePure]"
    )]
    public async Task ConstructionCannotHideEffectsOfAnInitializerOrPredecessor(string types, string exceptionType, string attribute)
    {
        ArgumentNullException.ThrowIfNull(types);
        ArgumentNullException.ThrowIfNull(exceptionType);
        ArgumentNullException.ThrowIfNull(attribute);
        var body = "try { throw new " + exceptionType + "(\"bad\"); } catch (" + exceptionType + ") { return x; }";
        var claim = await VerifyAsync(types, attribute, body);

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public async Task TheBaseConstructorsResourceLookupCarriesOver()
    {
        var claim = await VerifyAsync(
            "public sealed class Failure : System.ArgumentNullException { public Failure(string paramName) : base(paramName) { } } ",
            "[EnforcePure]",
            "if (x < 0) { throw new Failure(\"x\"); } return x;"
        );

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public async Task ForwardingToAggregateExceptionKeepsTheNullInnerGuard()
    {
        var claim = await VerifyAsync(
            "public sealed class Failure : System.AggregateException { public Failure(string message, System.Exception inner) : base(message, inner) { } } ",
            "[DoesNotThrow]",
            "var e = new Failure(\"outer\", null!); return x;"
        );

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [TestCase(
        "public sealed class Failure : System.Exception { public Failure(string message) : base(message) { } public override string Message => \"m\"; } "
    )]
    [TestCase(
        "public sealed class Failure : System.Exception { private int _code; public Failure(string message) : base(message) { _code = 1; } } "
    )]
    [TestCase("public sealed class Failure : System.Exception { public Failure(string message) : base(message + \"!\") { } } ")]
    [TestCase(
        "public sealed class Failure : System.Exception { public Failure(string message) : base(message) { System.Console.WriteLine(); } } "
    )]
    public async Task OtherSourceExceptionsStayUnknown(string type)
    {
        var claim = await VerifyAsync(type, "[EnforcePure]", "if (x < 0) { throw new Failure(\"negative\"); } return x;");

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string types, string attribute, string body)
    {
        var source =
            "using SharpProof.Attributes; "
            + types
            + "public static class T { "
            + attribute
            + " public static int Target(int x) { "
            + body
            + " } }";
        var tree = CSharpSyntaxTree.ParseText(
            source,
            new CSharpParseOptions(LanguageVersion.CSharp12, preprocessorSymbols: ImmutableArray.Create(Contract.ConditionalSymbol)),
            "/project/Subject.cs"
        );
        var compilation = CSharpCompilation.Create(
            "Forwarding_" + Guid.NewGuid().ToString("N"),
            [tree],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );
        CompilationAssert.NoErrors(compilation);
        var discovery = new ClaimManifestBuilder(compilation).Build();
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net9.0",
            WorkerFeatureSet.All,
            discovery,
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );
        using var project = await ShadowTestProject.CreateAsync(artifact);
        artifact = project.Artifact;
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        Assert.That(WorkerProtocolJson.Validate(response).IsValid, Is.True);
        return response.ClaimResults.Single(result =>
            artifact.Manifest.Claims.Any(item =>
                item is null
                    ? throw new System.ArgumentNullException(nameof(item))
                    : (
                        item.ClaimId == result.ClaimId
                        && item.CallableId.Contains("T.Target", StringComparison.Ordinal)
                        && item.EffectContractKind != WorkerEffectContractKind.Unspecified
                    )
            )
        );
    }
}
