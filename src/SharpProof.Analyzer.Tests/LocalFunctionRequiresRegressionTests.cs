using System.Globalization;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class LocalFunctionRequiresRegressionTests
{
    [TestCase(
        "return Need(-1); static int Need(int value) { Contract.Requires(value > 0); return value; }",
        "Call to 'Need' violates precondition 'value > 0'"
    )]
    [TestCase(
        "int Need(int value) { Contract.Requires(value > 0); return value; } return Need(0);",
        "Call to 'Need' violates precondition 'value > 0'"
    )]
    [TestCase("return Need(Zero()); static int Zero() => 0;", "Call to 'Need' violates precondition 'value > 0'")]
    [TestCase("return Pass(0); static int Pass(int value) => Need(value);", "Call to 'Need' violates precondition 'value > 0'")]
    [TestCase("return Local() + Local(); static int Local() => Need(0);", "Call to 'Need' violates precondition 'value > 0'")]
    [TestCase("return Need(1); static int Need(int value) { Contract.Requires(value > 0); return value; }", null)]
    [TestCase("return Need(input); static int Need(int value) { Contract.Requires(value > 0); return value; }", null)]
    [TestCase("return Need(Zero() + 1); static int Zero() => 0;", null)]
    [TestCase("return Pass(1); static int Pass(int value) => Need(value);", null)]
    [TestCase("int Shift(int value) => value + input; return Need(Shift(0));", null)]
    [TestCase("var count = 0; void Bump() { count++; } void Run() { Bump(); } Run(); return Need(count);", null)]
    public async Task ReportsViolationsThroughLocalFunctions(string body, string? message)
    {
        ArgumentNullException.ThrowIfNull(body);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "private static int Need(int value) { Contract.Requires(value > 0); return value; } "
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
}
