using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class HttpEntryMinimalApiGeneralizationTests
{
    private const string Stubs = """
        using System;
        using Microsoft.AspNetCore.Builder;
        namespace Microsoft.AspNetCore.Builder
        {
            public static class Ext
            {
                public static void MapGet(this object app, string pattern, Delegate handler) { }
                public static void MapMethods(this object app, string pattern, string[] methods, Delegate handler) { }
                public static object MapGroup(this object app, string prefix) => app;
            }
        }
        public static class Handlers
        {
            public static object Act(int id) => id;
        }
        """;

    [TestCase("GET", "/items/{id}")]
    [TestCase("POST", "/items/{id}")]
    public void MapMethodsRegistersEachAdmittedVerb(string verb, string route)
    {
        var routes = Collect("""
            public static class App
            {
                public static void Register(object app) => app.MapMethods("/items/{id}", new[] { "GET", "POST" }, Handlers.Act);
            }
            """);

        Assert.That(routes, Does.Contain((verb, route)));
    }

    [Test]
    public void MapMethodsWithUnknownVerbsAndVariableVerbsIsNotCollected()
    {
        var unknown = Collect("""
            public static class App
            {
                public static void Register(object app) => app.MapMethods("/items/{id}", new[] { "FETCH" }, Handlers.Act);
            }
            """);
        var variable = Collect("""
            public static class App
            {
                public static void Register(object app)
                {
                    string[] verbs = { "GET" };
                    app.MapMethods("/items/{id}", verbs, Handlers.Act);
                }
            }
            """);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(unknown, Is.Empty);
            Assert.That(variable, Is.Empty);
        }
    }

    [Test]
    public void LocalFunctionHandlerIsCollected()
    {
        var routes = Collect("""
            public static class App
            {
                public static void Register(object app)
                {
                    app.MapGet("/items/{id}", Act);
                    static object Act(int id) => id;
                }
            }
            """);

        Assert.That(routes, Does.Contain(("GET", "/items/{id}")));
    }

    [Test]
    public void MethodGroupAndLambdaHandlersStillCollect()
    {
        var group = Collect("""
            public static class App
            {
                public static void Register(object app) => app.MapGet("/items/{id}", Handlers.Act);
            }
            """);
        var lambda = Collect("""
            public static class App
            {
                public static void Register(object app) => app.MapGet("/items/{id}", (int id) => id);
            }
            """);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(group, Does.Contain(("GET", "/items/{id}")));
            Assert.That(lambda, Does.Contain(("GET", "/items/{id}")));
        }
    }

    private static ImmutableArray<(string Verb, string Route)> Collect(string program)
    {
        ArgumentNullException.ThrowIfNull(program);
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(Stubs + program, cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "HttpMinimalApiGeneralization",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var all = HttpEntryCatalog.Collect(compilation, token);
        return all.Count == 0
            ? []
            : all.First().Value.Select(static route => (route.Verb, route.Route)).ToImmutableArray();
    }
}
