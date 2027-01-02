using System.Globalization;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class AdvisoryRequiresDiagnosticsTests
{
    [TestCase(false, 1)]
    [TestCase(true, 0)]
    public async Task InlinedOrdinaryCallSiteIsReportedOnce(bool suppressed, int expected)
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "static int Need(int x) { Contract.Requires(x > 0); return x; } "
                + (suppressed ? "[SharpProofSuppress(\"reviewed\")]" : "")
                + "static int Via(int x) { Contract.Requires(x > 0); return Need(0); } "
                + "public static int A() => Via(1); public static int B() => Via(2); }",
            "contracts",
            ["SP0027"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, "SP0027", expected);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task LocalFunctionSuppressionAppliesToDirectAndInlinedCallSites(bool invoked)
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "private static int Need(int value) { Contract.Requires(value > 0); return value; } "
                + "public static int Caller() { "
                + "[SharpProofSuppress(\"Reviewed local call site.\")] static int Local() => Need(0); "
                + (invoked ? "return Local();" : "return 1;")
                + " } }",
            "contracts",
            ["SP0027", "SP0024"]
        );

        Assert.That(diagnostics, Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task LocalFunctionViolationRemainsVisibleWithoutAValidSuppression(bool emptyReason)
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "private static int Need(int value) { Contract.Requires(value > 0); return value; } "
                + "public static int Caller() { "
                + (emptyReason ? "[SharpProofSuppress(\"\")] " : "")
                + "static int Local() => Need(0); return Local(); } }",
            "contracts",
            ["SP0027", "SP0024"]
        );

        Assert.That(diagnostics.Count(static diagnostic => diagnostic.Id == "SP0027"), Is.EqualTo(1));
        Assert.That(diagnostics.Count(static diagnostic => diagnostic.Id == "SP0024"), Is.EqualTo(emptyReason ? 1 : 0));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task LocalFunctionSuppressionPreservesExecutionAndCallerPreconditions(bool localPrecondition)
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "private static int Need(int value) { Contract.Requires(value > 0); return value; } "
                + "public static int Caller() { [SharpProofSuppress(\"Reviewed local implementation.\")] "
                + (
                    localPrecondition
                        ? "static int Local(int value) { Contract.Requires(value > 0); return value; } return Local(0);"
                        : "static int Local() => 0; return Need(Local());"
                )
                + " } }",
            "contracts",
            ["SP0027", "SP0024"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, ["SP0027"]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "Call to '" + (localPrecondition ? "Local" : "Need") + "'");
    }

    [TestCase("return Need(0);", "Call to 'Need' violates precondition 'value > 0'")]
    [TestCase("System.ArgumentException.ThrowIfNullOrWhiteSpace(\" \\t\"); return Need(0);", null)]
    [TestCase(
        "System.ArgumentException.ThrowIfNullOrWhiteSpace(\"x\"); return Need(0);",
        "Call to 'Need' violates precondition 'value > 0'"
    )]
    [TestCase("var x = -3; return Need(x + 1);", "Call to 'Need' violates precondition 'value > 0'")]
    [TestCase("return Need(1);", null)]
    [TestCase("return Need(input);", null)]
    [TestCase("return Need(Unknown());", "Call to 'Need' violates precondition 'value > 0'")]
    [TestCase("return input > 0 ? Need(input) : 0;", null)]
    [TestCase("return Twice(0); static int Twice(int y) => Need(y) * 2;", "Call to 'Need' violates precondition 'value > 0'")]
    [TestCase("return Twice(1); static int Twice(int y) => Need(y) * 2;", null)]
    [TestCase("return Local(); static int Local() => Need(0);", "Call to 'Need' violates precondition 'value > 0'")]
    [TestCase("return Bounded(11);", "Call to 'Bounded' violates precondition '[InRange(0, 10)] value'")]
    [TestCase("return new Box(-1).Value;", "Call to '.ctor' violates precondition 'value > 0'")]
    [TestCase("return new Box(2).Value;", null)]
    [TestCase("return new Bag { -1 }.Count;", "Call to 'Add' violates precondition 'value > 0'")]
    [TestCase("return new Bag { 1 }.Count;", null)]
    [TestCase("return new Grid()[-1];", "Call to 'get_Item' violates precondition 'index >= 0'")]
    [TestCase("return new Grid()[1];", null)]
    [TestCase("return new Gate { Level = -1 }.Level;", "Call to 'set_Level' violates precondition 'value > 0'")]
    [TestCase("return new Gate { Level = 1 }.Level;", null)]
    [TestCase("return Generic<string>(0);", "Call to 'Generic' violates precondition 'value > 0'")]
    public async Task ReportsCallsThatAlwaysViolateAPrecondition(string body, string? message)
    {
        ArgumentNullException.ThrowIfNull(body);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "private static int Need(int value) { Contract.Requires(value > 0); return value; } "
                + "private static int Bounded([InRange(0, 10)] int value) => value; "
                + "private static int Unknown() => -1; "
                + "private static int Generic<T>(int value) { Contract.Requires(value > 0); return value; } "
                + "public sealed class Box { public int Value; public Box(int value) { Contract.Requires(value > 0); Value = value; } } "
                + "public sealed class Bag : System.Collections.IEnumerable { public int Count; "
                + "public void Add(int value) { Contract.Requires(value > 0); Count = value; } "
                + "public System.Collections.IEnumerator GetEnumerator() => throw new System.NotSupportedException(); } "
                + "public sealed class Grid { public int this[int index] { get { Contract.Requires(index >= 0); return index; } } } "
                + "public sealed class Gate { private int _level; public int Level { get => _level; set { Contract.Requires(value > 0); _level = value; } } } "
                + "public static int Caller(int input) { "
                + body
                + " } }",
            "contracts",
            ["SP0027"]
        );

        Assert.That(
            diagnostics.Select(static diagnostic => diagnostic.GetMessage(CultureInfo.InvariantCulture)),
            message == null ? Is.Empty : Is.EqualTo([message])
        );
    }

    // The body fails to lower (cell.Value on a ref struct parameter), so the
    // outcome falls back to precondition reachability. Reachability is the
    // session's transitive check, the same predicate that gates entry above:
    // a call reached only through an intermediate method still counts.
    [TestCase("cell.Value = 1; return Via(1);", true)]
    [TestCase("cell.Value = 1; return Need(1);", true)]
    [TestCase("cell.Value = 1; return 0;", false)]
    public async Task UnlowerableBodiesKeepTransitivePreconditionReachability(string body, bool expectedUnknown)
    {
        ArgumentNullException.ThrowIfNull(body);
        var factory = new RecordingSessionFactory();
        _ = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public struct Cell { public int Value; } "
                + "public static class C { "
                + "static int Need(int v) { Contract.Requires(v > 0); return v; } "
                + "static int Via(int v) => Need(v); "
                + "public static int Target(ref Cell cell) { " + body + " } }",
            "contracts",
            ["SP0027"],
            new SharpProofAnalyzer(factory));

        Assert.That(
            factory.Outcomes["Target"],
            Is.EqualTo(expectedUnknown ? AnalyzerSemanticOutcome.Unknown : AnalyzerSemanticOutcome.NotApplicable));
    }

    [Test]
    public async Task RemainderAndDivideViolationsAreReportedFromTightBounds()
    {
        var remainder = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "static int Need(int value) { Contract.Requires(value < 0); return value; } "
                + "public static int M(int n) { if (n < 0) return 0; return Need(n % 10); } }",
            "contracts",
            ["SP0027"]
        );
        AnalyzerTestHost.AssertIds(remainder, ["SP0027"]);
        AnalyzerTestHost.AssertMessageContains(remainder[0], "Call to 'Need' violates precondition 'value < 0'");

        var divide = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "static int Need(int value) { Contract.Requires(value > 0); return value; } "
                + "public static int M(int n) { if (n > 1) return 0; return Need(n / 2); } }",
            "contracts",
            ["SP0027"]
        );
        AnalyzerTestHost.AssertIds(divide, ["SP0027"]);
        AnalyzerTestHost.AssertMessageContains(divide[0], "Call to 'Need' violates precondition 'value > 0'");
    }

    [Test]
    public async Task CompliantRemainderAndDivideShapesStaySilent()
    {
        var remainder = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "static int Need(int value) { Contract.Requires(value >= 0); return value; } "
                + "public static int M(int n) { if (n < 0) return 0; return Need(n % 10); } }",
            "contracts",
            ["SP0027"]
        );
        var divide = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "static int Need(int value) { Contract.Requires(value >= 0); return value; } "
                + "public static int M(int n) { if (n < 0) return 0; return Need(n / 2); } }",
            "contracts",
            ["SP0027"]
        );

        Assert.That(remainder.Concat(divide), Is.Empty);
    }
}
