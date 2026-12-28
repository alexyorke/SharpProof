using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

// An array built from non-constant elements allocates, and its elements run
// with their own effects.
[TestFixture]
public sealed class ArrayInitializerEffectTests
{
    private const string Usings = "using SharpProof.Attributes; ";
    private static readonly string[] Ids = ["SP0002", "SP0045", "SP0047"];

    [TestCase(
        "public static class Subject { [EnforcePure] public static int M(int a, int b) { var x = new[] { a, b }; return x[0]; } }",
        new string[0]
    )]
    [TestCase(
        "public static class Subject { [ZeroAllocations] public static int M(int a, int b) { var x = new[] { a, b }; return x[0]; } }",
        new[] { "SP0045" }
    )]
    [TestCase(
        "public static class Subject { [ZeroAllocations] public static int M(int a, int b) { int[] x = [a, b]; return x[0]; } }",
        new[] { "SP0045" }
    )]
    [TestCase(
        "public static class Subject { public static int State; [EnforcePure] public static int M(int a) { var x = new[] { a, State++ }; return x[0]; } }",
        new[] { "SP0002" }
    )]
    [TestCase(
        "public static class Subject { public static int State; [EnforcePure] public static int M(int a) { int[] x = [State = a]; return x[0]; } }",
        new[] { "SP0002" }
    )]
    public async Task ElementwiseArraysKeepTheirEffects(string source, string[] expected)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(expected);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(Usings + source, "effects", Ids);

        AnalyzerTestHost.AssertIds(diagnostics, [.. expected]);
    }
}
