using NUnit.Framework;

namespace SharpProof.Worker.Test.LongFuzz;

[TestFixture]
public sealed class LongFuzzObservationRegressionTests
{
    [TestCase(ContractClaimProgramGenerator.EnforcePure, "true", "if (x > 0) throw new InvalidOperationException(); return y;")]
    [TestCase(
        ContractClaimProgramGenerator.EnforcePure,
        "true",
        "try { if (x > 0) throw new System.IO.IOException(); } catch (Exception) { } return y;"
    )]
    [TestCase(ContractClaimProgramGenerator.ZeroAllocations, "true", "return new int[3].Length;")]
    [TestCase(ContractClaimProgramGenerator.DoesNotThrow, "s != null && s.Length == 9", "return checked(x + 1);")]
    [TestCase(ContractClaimProgramGenerator.DoesNotThrow, "true", "return checked((8 ^ y) + 1);")]
    public async Task RefutationIsObservedAtRuntime(string mode, string requires, string body)
    {
        var source = $$"""
            using System;
            using SharpProof.Attributes;
            public static class C
            {
                public static int State;
                public static int Other;
                [{{mode}}]
                public static int Target(int x, int y, int[]? a, string? s)
                {
                    Contract.Requires({{requires}});
                    {{body}}
                }
                public static bool Pre(int x, int y, int[]? a, string? s) => {{requires}};
                public static bool Post(int r, int x0, int y0, int s0, int st) => true;
            }
            """;

        var result = await AnalyzerPipelineLongFuzzTests.RunCase(source, mode, static _ => { });

        Assert.That(result.Outcome, Is.EqualTo("Refuted"), result.Reason);
        Assert.That(
            result.Problems,
            Is.Empty,
            string.Join("\n", result.Problems.Select(static problem => problem.Kind + ": " + problem.Details))
        );
    }
}
