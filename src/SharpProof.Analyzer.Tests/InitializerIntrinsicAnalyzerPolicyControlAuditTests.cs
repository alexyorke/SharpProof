using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class InitializerIntrinsicAnalyzerPolicyControlAuditTests
{
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task DerivedConstructorPrologueAdmitsSourceBaseCalls(bool thisInitializer, bool hasInitializer)
    {
        var initializer = thisInitializer ? "this(value, true)" : "base(value)";
        var field = hasInitializer ? "private int field = 1;" : "private int field;";
        var source = $$"""
            using SharpProof.Attributes;
            public class Parent { public Parent(int value) { } }
            public sealed class Subject : Parent {
                {{field}}
                public Subject(int value, bool ignored) : base(value) { }
                public Subject(int value) : {{initializer}} {
                    Contract.Requires(value >= 0);
                    Contract.Ensures(Contract.Old(value) == value);
                    field = value;
                }
            }
            """;
        var compilation = AnalyzerTestHost.CreateCompilation(source, []);

        Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(compilation, "contracts");

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task MemberInitializersRunOnTheAdvisoryConstructorReceiver()
    {
        const string source = """
            using SharpProof.Attributes;
            public sealed class Subject {
                int field = 1;
                public int Value { get; } = 2;
                public Subject(int value) {
                    Contract.Requires(value >= 0);
                    Contract.Ensures(Contract.Old(value) == value);
                    field = value;
                }
            }
            """;
        var compilation = AnalyzerTestHost.CreateCompilation(source, []);

        Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(compilation, "contracts");

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [TestCase("base()")]
    [TestCase("this(value, true)")]
    public async Task DirectConstructorPrologueIsAnalyzed(string initializer)
    {
        ArgumentNullException.ThrowIfNull(initializer);

        var source = $$"""
            using SharpProof.Attributes;
            public sealed class Subject {
                private Subject(int value, bool ignored) { }
                public Subject(int value) : {{initializer}} {
                    Contract.Requires(value >= 0);
                    Contract.Ensures(Contract.Old(value) == value);
                }
            }
            """;
        var compilation = AnalyzerTestHost.CreateCompilation(source, []);

        Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(compilation, "contracts");

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }
}
