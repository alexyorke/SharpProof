using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

// An effect claim on a lambda that captures nothing is checked against the
// lambda's own body, as a claim on such a local function is. A capturing
// lambda shares state with its owner, so its analysis stays incomplete.
[TestFixture]
public sealed class LambdaEffectTests
{
    private const string Usings = "using SharpProof.Attributes; ";
    private static readonly string[] Ids = ["SP0002", "SP0045", "SP0047"];

    [TestCase("public static class Subject { public static void Configure() { var f = [EnforcePure] static (int x) => x + 1; } }", new string[0])]
    [TestCase("public static class Subject { public static void Configure() { var f = [EnforcePure] (int x) => { var y = x; return y * 2; }; } }", new string[0])]
    [TestCase("public static class Subject { private static readonly System.Func<int, int> F = [EnforcePure] (int x) => x + 1; }", new string[0])]
    [TestCase("public static class Subject { public static void Configure() { void Owner() { var f = [EnforcePure] (int x) => x + 1; } Owner(); } }", new string[0])]
    [TestCase("public static class Subject { public static int State; public static void Configure() { var f = [EnforcePure] static (int x) => { State = x; return x; }; } }", new[] { "SP0002" })]
    [TestCase("public static class Subject { public static void Configure() { var f = [ZeroAllocations] static () => new object(); } }", new[] { "SP0045" })]
    [TestCase("public static class Subject { public static void Configure() { var f = [EnforcePure] static (string x) => (x!); } }", new string[0])]
    [TestCase("public sealed class Box { public int Value; } public static class Subject { public static void Configure() { var f = [ZeroAllocations] static () => new Box { Value = 1 }; } }", new[] { "SP0045" })]
    public async Task ASelfContainedLambdaIsAnalyzed(string source, string[] expected)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(expected);
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(Usings + source, "effects", Ids);
        AnalyzerTestHost.AssertIds(diagnostics, [.. expected]);
    }

    // A precondition on a lambda is not enforced where the delegate is called,
    // so the write it would rule out is not assumed away.
    [TestCase("public static class Subject { public static int State; public static void Configure() { " +
        "var f = [EnforcePure] static (int x) => { Contract.Requires(x > 0); if (x <= 0) { State = x; } return x; }; } }")]
    [TestCase("public static class Subject { public static int State; public static void Configure() { " +
        "var f = [EnforcePure] static ([Positive] int x) => { if (x <= 0) { State = x; } return x; }; } }")]
    public async Task ALambdaPreconditionIsNotAssumed(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(Usings + source, "effects", Ids);
        AnalyzerTestHost.AssertIds(diagnostics, ["SP0047"]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "Advisory:UnsupportedCallable");
    }

    // The captured variable, `this`, and a nested function each make the body
    // depend on state outside its parameters.
    [TestCase("public static class Subject { public static void Configure(int k) { var f = [EnforcePure] (int x) => x + k; } }")]
    [TestCase("public sealed class Subject { private int n; public void Configure() { var f = [EnforcePure] (int x) => x + n; } }")]
    [TestCase("public static class Subject { public static void Configure() { int k = 0; var f = [EnforcePure] () => { k++; return k; }; } }")]
    [TestCase("public static class Subject { public static void Configure() { var f = [EnforcePure] (int x) => { System.Func<int> g = () => x; return g(); }; } }")]
    public async Task ACapturingLambdaStaysIncomplete(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(Usings + source, "effects", Ids);
        AnalyzerTestHost.AssertIds(diagnostics, ["SP0047"]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "Advisory:UnsupportedCallable");
    }
}
