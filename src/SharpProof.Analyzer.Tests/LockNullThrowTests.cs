using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class LockNullThrowTests
{
    private const string Header =
        """
        #nullable enable
        using System;
        using System.Threading;
        using SharpProof.Attributes;
        """;

    [TestCase("[DoesNotThrow] public static int M(object o) { lock (o) { return 1; } }", "SP0046")]
    [TestCase("[DoesNotThrow] public static void M() { object? o = null; lock (o!) { } }", "SP0046")]
    [TestCase("[DoesNotThrow] public static void M() { Monitor.Enter(null!); }", "SP0046")]
    [TestCase("[DoesNotThrow] public static void M() { Monitor.Exit(null!); }", "SP0046")]
    [TestCase("[AllowedExceptions(typeof(InvalidOperationException))] public static int M(object o) { lock (o) { return 1; } }", "SP0046")]
    [TestCase("[EffectContract(SharpProofEffect.Synchronizes)] public static int M(object o) { lock (o) { return 1; } }", "SP0052")]
    [TestCase("[DoesNotThrow] public static void M(object o) { Monitor.TryEnter(o); }", "SP0046")]
    public async Task UncheckedLockReportsExceptionContractDiagnostic(string member, string expectedId)
    {
        var source = Header + "\npublic static class Repro { " + member + " }\n";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, [expectedId], features: "all");
        Assert.That(
            diagnostics.Select(static d => d.Id),
            Contains.Item(expectedId),
            string.Join(Environment.NewLine, diagnostics.Select(static d => $"{d.Id}: {d.GetMessage()}"))
        );
    }

    [TestCase("[AllowedExceptions(typeof(ArgumentException))] public static int M(object o) { lock (o) { return 1; } }", "SP0046")]
    [TestCase("[DoesNotThrow] public static int M() { return 1; }", "SP0046")]
    public async Task AllowedExceptionOrPureControlDoesNotReportExceptionContractDiagnostic(string member, string unexpectedId)
    {
        var source = Header + "\npublic static class Repro { " + member + " }\n";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, [unexpectedId], features: "all");
        Assert.That(
            diagnostics.Select(static d => d.Id),
            Has.None.EqualTo(unexpectedId),
            string.Join(Environment.NewLine, diagnostics.Select(static d => $"{d.Id}: {d.GetMessage()}"))
        );
    }
}
