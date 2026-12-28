using System.Collections.Immutable;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

// Companions that name a target they cannot map onto one for one.
[TestFixture]
public sealed class ContractForMismatchAnalyzerTests
{
    private static readonly ImmutableArray<string> DiagnosticIds = ["SPCF0001", "SPCF0004", "SPCF0005", "SPCF0006", "SPCF0008"];

    // The static member and the instance member take the same companion form.
    [Test]
    public async Task ACompanionMemberThatMapsTwoTargetsIsAmbiguous()
    {
        await AssertReportsAsync(
            "public sealed class Target { public static int Map(Target receiver, int value) => value; public int Map(int value) => value; }",
            "public static int Map(Target receiver, int value) => value;",
            "SPCF0006"
        );
    }

    [Test]
    public async Task AnExtraCompanionMemberDoesNotMatch()
    {
        await AssertReportsAsync(
            "public static class Target { public static int Map(int value) => value; }",
            "public static int Map(int value) => value; public static int Extra(int value) => value;",
            "SPCF0005"
        );
    }

    [Test]
    public async Task AClauseAfterTheBodyStartsIsMisplaced()
    {
        await AssertReportsAsync(
            "public static class Target { public static int Map(int value) => value; }",
            "public static int Map(int value) { var copy = value; Contract.Requires(copy > 0); return copy; }",
            "SPCF0008"
        );
    }

    [TestCase("typeof(int[])")]
    [TestCase("(System.Type)null!")]
    public async Task ATargetThatIsNotANamedTypeIsInvalid(string target)
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; [ContractFor(" + target + ")] public static class Contracts { }",
            mode: "CONTRACTS",
            enabledIds: DiagnosticIds
        );

        AnalyzerTestHost.AssertIds(diagnostics, ["SPCF0001"]);
    }

    private static async Task AssertReportsAsync(string target, string members, string id)
    {
        ArgumentNullException.ThrowIfNull(target);
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; " + target + " [ContractFor(typeof(Target))] public static class Contracts { " + members + " }",
            mode: "CONTRACTS",
            enabledIds: DiagnosticIds
        );

        Assert.That(diagnostics.Select(static diagnostic => diagnostic.Id), Does.Contain(id));
    }
}
