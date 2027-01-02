using System.Collections.Immutable;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class AdvisoryEffectClaimsReadMaskTests
{
    private static readonly ImmutableArray<string> EffectIds = ["SP0052", "SP0002", "SP0047", "SP0024"];

    [Test]
    public async Task DeclaredStaticReadIsNotReported()
    {
        var diagnostics = await AnalyzeAsync("""
            using SharpProof.Attributes;
            public static class Fixture {
                public static int State;
                [EffectContract(SharpProofEffect.ReadsStaticState, Complete = true)]
                public static int Get() => State;
            }
            """);

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task UndeclaredStaticReadIsStillReported()
    {
        var diagnostics = await AnalyzeAsync("""
            using SharpProof.Attributes;
            public static class Fixture {
                public static int State;
                [EffectContract(SharpProofEffect.ReadsArgumentState, Complete = true)]
                public static int Get() => State;
            }
            """);

        AnalyzerTestHost.AssertIds(diagnostics, ["SP0024", "SP0052"]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[1], "ReadsStaticState");
    }

    [Test]
    public async Task UndeclaredArgumentReadIsStillReported()
    {
        var diagnostics = await AnalyzeAsync("""
            using SharpProof.Attributes;
            public sealed class Box { public int X; }
            public static class Fixture {
                [EffectContract(SharpProofEffect.None, Complete = true)]
                public static int Get(Box b) => b.X;
            }
            """);

        AnalyzerTestHost.AssertIds(diagnostics, ["SP0052"]);
    }

    [Test]
    public async Task EnforcePureStaticReadIsStillReported()
    {
        var diagnostics = await AnalyzeAsync("""
            using SharpProof.Attributes;
            public static class Fixture {
                public static int State;
                [EnforcePure]
                public static int Get() => State;
            }
            """);

        AnalyzerTestHost.AssertIds(diagnostics, ["SP0002"]);
    }

    private static Task<ImmutableArray<Microsoft.CodeAnalysis.Diagnostic>> AnalyzeAsync(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return AnalyzerTestHost.AnalyzeAsync(source, "effects", EffectIds);
    }
}
