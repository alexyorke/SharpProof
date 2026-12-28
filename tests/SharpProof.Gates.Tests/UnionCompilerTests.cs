using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using SharpProof.Testing;
using NUnit.Framework;
using SharpProof.Analyzer;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class UnionCompilerTests
{
    // The audit gate pins a C# 15 compiler. Its .NET 10 reference set
    // predates the runtime markers required by shorthand declarations.
    private const string Source = """
        #nullable enable
        namespace System.Runtime.CompilerServices
        {
            public sealed class UnionAttribute : System.Attribute { }
            public interface IUnion { object? Value { get; } }
        }
        public union Choice(int, string);
        """;

    [TestCase("default(Choice)", "int n => n, string s => 1", "EmptyUnion")]
    [TestCase("(new Choice[1])[0]", "int n => n, string s => 1", "EmptyUnion")]
    [TestCase("value", "int n => n, string s => 1", "UnionInitializationUnproved")]
    [TestCase("value", "int n => n, string s => 1, null => 0", null)]
    [TestCase("new Choice(1)", "int n => n, string s => 1", null)]
    public async Task RealUnionSwitchChecksTheEmptyCase(string value, string arms, string? reason)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(arms);
        var compilation = AnalyzerGateHost.CreateCompilation(Source + "\n" +
            $"class Test {{ static int Read(Choice value) => {value} switch {{ {arms} }}; }}");
        var findings = await CheckAsync(compilation);
        Assert.That(findings.Select(static d => d.Properties["Reason"]),
            Is.EqualTo(reason == null ? Array.Empty<string>() : new[] { reason }), string.Join("\n", findings.AsEnumerable()));
    }

    [TestCase("new Choice(x)", true)]
    [TestCase("x", true)]
    [TestCase("text", false)]
    public async Task ShorthandCreationChargesBoxing(string value, bool boxes)
    {
        ArgumentNullException.ThrowIfNull(value);
        var compilation = AnalyzerGateHost.CreateCompilation(Source + "\n" +
            $"class Test {{ [SharpProof.Attributes.ZeroAllocations] static Choice Make(int x, string text) => {value}; }}");
        var findings = await CheckAsync(compilation);
        Assert.That(findings.SingleOrDefault()?.Properties["Reason"],
            Is.EqualTo(boxes ? "UnionCaseBoxing" : null), string.Join("\n", findings.AsEnumerable()));
    }

    [TestCase("sealed", "Fresh => 1, Old => 2", null)]
    [TestCase("sealed", "Fresh => 1", "MissingDomainCases")]
    [TestCase("sealed", "Fresh => 1, _ => 2", "WildcardDomainCase")]
    [TestCase("sealed", "Fresh when flag => 1, Old => 2", "MissingDomainCases")]
    [TestCase("", "Fresh => 1, Old => 2", "ReopenedHierarchy")]
    public async Task ClosedHierarchyEnforcesExplicitCases(string modifier, string arms, string? reason)
    {
        ArgumentNullException.ThrowIfNull(modifier);
        ArgumentNullException.ThrowIfNull(arms);
        var compilation = AnalyzerGateHost.CreateCompilation($$"""
            namespace System.Runtime.CompilerServices
            {
                public sealed class IsClosedTypeAttribute : System.Attribute { }
            }
            public closed class State { }
            public {{modifier}} class Fresh : State { }
            public sealed class Old : State { }
            class Test
            {
                static int Read(State value, bool flag) => value switch { {{arms}} };
            }
            """);
        var findings = await CheckAsync(compilation);
        Assert.That(findings.SingleOrDefault()?.Properties["Reason"], Is.EqualTo(reason), string.Join("\n", findings.AsEnumerable()));
    }

    [TestCase("int or string => 1, null => 0", null)]
    [TestCase("int => 1, null => 0", "MissingDomainCases")]
    [TestCase("int => 1, null => 0, _ => 2", "WildcardDomainCase")]
    public async Task UnionCoverageRequiresEachType(string arms, string? reason)
    {
        ArgumentNullException.ThrowIfNull(arms);
        var compilation = AnalyzerGateHost.CreateCompilation(Source + "\n" +
            $"class Test {{ static int Read(Choice value) => value switch {{ {arms} }}; }}");
        var findings = await CheckAsync(compilation);
        Assert.That(findings.SingleOrDefault()?.Properties["Reason"], Is.EqualTo(reason), string.Join("\n", findings.AsEnumerable()));
    }

    [Test]
    public async Task ConsumersCheckUnionCasesFromEmittedMetadata()
    {
        var producer = AnalyzerGateHost.CreateCompilation(Source, assemblyName: "Choices");
        using var image = new MemoryStream();
        var emitted = producer.Emit(image, cancellationToken: TestContext.CurrentContext.CancellationToken);
        Assert.That(emitted.Success, Is.True, string.Join("\n", emitted.Diagnostics));
        var consumer = AnalyzerGateHost.CreateCompilation(
            "class Client { static int Read(Choice item) => item switch { int x => x, _ => 1 }; }")
            .AddReferences(MetadataReference.CreateFromImage(image.ToArray()));
        var findings = await CheckAsync(consumer);
        Assert.That(findings.Select(static diagnostic => diagnostic.Properties["Reason"]),
            Is.EquivalentTo(new List<string> { "WildcardDomainCase", "UnionInitializationUnproved" }));
    }

    [Test]
    public async Task ConsumersCheckClosedCasesFromEmittedMetadata()
    {
        var producer = AnalyzerGateHost.CreateCompilation("""
            namespace System.Runtime.CompilerServices
            {
                public sealed class IsClosedTypeAttribute : System.Attribute { }
            }
            public closed class State { }
            public sealed class Fresh : State { }
            public sealed class Old : State { }
            """, assemblyName: "Domain");
        using var image = new MemoryStream();
        var emitted = producer.Emit(image, cancellationToken: TestContext.CurrentContext.CancellationToken);
        Assert.That(emitted.Success, Is.True, string.Join("\n", emitted.Diagnostics));
        var consumer = AnalyzerGateHost.CreateCompilation(
            "class Client { static int Read(State item) => item switch { Fresh => 0, _ => 1 }; }")
            .AddReferences(MetadataReference.CreateFromImage(image.ToArray()));
        var findings = await CheckAsync(consumer);
        Assert.That(findings.Single().Properties["MissingMembers"], Is.EqualTo("Old"));
    }

    [TestCase("case int n: return n; case string: return 1;", null)]
    [TestCase("case int n: return n; default: return 1;", "WildcardDomainCase")]
    [TestCase("case int n when n > 0: return n; case string: return 1;", "MissingDomainCases")]
    public async Task SwitchStatementsRequireUnguardedCases(string arms, string? reason)
    {
        ArgumentNullException.ThrowIfNull(arms);
        var compilation = AnalyzerGateHost.CreateCompilation(Source + "\n" + $$"""
            class Test
            {
                static int Read(Choice value)
                {
                    switch (value)
                    {
                        case null: return 0;
                        {{arms}}
                    }
                    return -1;
                }
            }
            """);
        var findings = await CheckAsync(compilation);
        Assert.That(findings.SingleOrDefault()?.Properties["Reason"], Is.EqualTo(reason), string.Join("\n", findings.AsEnumerable()));
    }

    private static async Task<ImmutableArray<Diagnostic>> CheckAsync(Compilation compilation)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        var ct = TestContext.CurrentContext.CancellationToken;
        using var pe = new MemoryStream();
        var result = compilation.Emit(pe, cancellationToken: ct);
        Assert.That(result.Success, Is.True, string.Join("\n", result.Diagnostics));
        var config = new DictionaryAnalyzerConfigOptionsProvider(
            ImmutableDictionary<string, string>.Empty.Add("build_property.SharpProofProfile", "strict"));
        var diagnostics = await compilation.WithAnalyzers([new SharpProofAnalyzer()], new AnalyzerOptions([], config))
            .GetAnalyzerDiagnosticsAsync(ct);
        Assert.That(diagnostics.Any(static d => d.Id == "AD0001"), Is.False, string.Join("\n", diagnostics));
        return [.. diagnostics.Where(static d => d.Id is "SP0076" or "SP0080")];
    }
}
