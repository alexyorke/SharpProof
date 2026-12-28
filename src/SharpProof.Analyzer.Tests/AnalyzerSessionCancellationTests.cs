using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Analyzer;
using SharpProof.Compiler.Semantics;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class AnalyzerSessionCancellationTests
{
    private static readonly Compilation SharedCompilation =
        AnalyzerTestHost.CreateCompilation(
            """
            public static class Fixture
            {
                public static int Read() => 1;
            }
            """,
            ["SP0047"]);

    [TestCase(false)]
    [TestCase(true)]
    public async Task CancellationStopsLazyContractInitialization(
        bool resolveContractSource)
    {
        var compilation = SharedCompilation;
        var method = compilation.GetTypeByMetadataName("Fixture")!
            .GetMembers("Read")
            .OfType<IMethodSymbol>()
            .Single();
        using var cancellation = new CancellationTokenSource();
        var session = new AnalyzerSession(
            compilation,
            CompilerConfiguration.AdvisoryAll,
            cancellation.Token);

        await cancellation.CancelAsync();

        Assert.That(
            (Action)(() =>
            {
                if (resolveContractSource)
                {
                    _ = session.IsContractCompanion(method);
                }
                else
                {
                    _ = session.GetContractClauses(method);
                }
            }),
            Throws.InstanceOf<OperationCanceledException>());
    }
}
