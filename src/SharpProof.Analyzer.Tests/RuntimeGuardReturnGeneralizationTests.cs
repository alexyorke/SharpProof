using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class RuntimeGuardReturnGeneralizationTests
{
    [TestCase("IsNullOrEmpty")]
    [TestCase("IsNullOrWhiteSpace")]
    public void StringNullCheckGuardReadsNonNull(string method)
    {
        var facts = Read($$"""
            public static class Fixture {
                public static object Check(string name) {
                    if (string.{{method}}(name)) throw new System.ArgumentException();
                    return name;
                }
            }
            """, "Check");

        Assert.That(facts["name"].NonNull, Is.True);
        Assert.That(facts["name"].Unknown, Is.False);
    }

    [Test]
    public void GuardAfterOtherWorkStaysOpaqueForReturnShape()
    {
        var compilation = AnalyzerTestHost.CreateCompilation(
            """
            public static class Fixture {
                public static int Check(int page) {
                    var doubled = page * 2;
                    if (page < 1) return 0;
                    return doubled;
                }
            }
            """,
            []
        );
        var method = (IMethodSymbol)compilation.GetTypeByMetadataName("Fixture")!.GetMembers("Check").Single();
        var facts = RuntimeGuardReader.Read(compilation, method, TestContext.CurrentContext.CancellationToken);
        var page = method.Parameters[0];

        Assert.That(facts[page].Unknown, Is.True);
        Assert.That(facts[page].Lower, Is.Null);
    }

    private static System.Collections.Generic.Dictionary<string, DeclaredValidation> Read(string source, string methodName)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(methodName);
        var compilation = AnalyzerTestHost.CreateCompilation(source, []);
        var method = (IMethodSymbol)compilation.GetTypeByMetadataName("Fixture")!.GetMembers(methodName).Single();
        var facts = RuntimeGuardReader.Read(compilation, method, TestContext.CurrentContext.CancellationToken);
        var byName = new System.Collections.Generic.Dictionary<string, DeclaredValidation>(StringComparer.Ordinal);
        foreach (var pair in facts)
        {
            byName[((IParameterSymbol)pair.Key).Name] = pair.Value;
        }
        return byName;
    }
}
