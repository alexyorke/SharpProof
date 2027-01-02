using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class StringOperandConcatenationTests
{
    private const string Types = "using SharpProof.Attributes;\n";

    [TestCase("public static string M(int x) { Contract.Ensures(Contract.Result<string>() != null); return \"a\" + x; }", "Proven")]
    [TestCase(
        "public static string M(System.DayOfWeek? d, string[] names) { Contract.Ensures(Contract.Result<string>() != null); return \"day \" + d + names[0]; }",
        "Proven"
    )]
    [TestCase(
        "public static bool M(System.DayOfWeek? d) { Contract.Ensures(Contract.Result<bool>()); int i = 0; string text = \"day \" + d + (i++ == 0 ? \"x\" : \"y\"); return i == 1; }",
        "Proven"
    )]
    [TestCase(
        "public static string M(int? id, string[] labels) { Contract.Ensures(Contract.Result<string>() != null); return \"item \" + id + labels[0]; }",
        "Proven"
    )]
    [TestCase(
        "public static string M(System.Guid id, string[] labels) { Contract.Ensures(Contract.Result<string>() != null); return \"id \" + id + labels[0]; }",
        "Proven"
    )]
    [TestCase(
        "public static bool M(System.DateTime when) { Contract.Ensures(Contract.Result<bool>()); int i = 0; string text = \"at \" + when + (i++ == 0 ? \"a\" : \"b\"); return i == 1; }",
        "Proven"
    )]
    [TestCase(
        "[DoesNotThrow] public static string M(System.Guid id, string[] labels) { return \"id \" + id + labels[0]; }",
        "Refuted"
    )]
    [TestCase(
        "public static bool M(System.DateTime when) { Contract.Ensures(Contract.Result<bool>()); int i = 0; string text = \"at \" + when + (i++ == 0 ? \"a\" : \"b\"); return i == 0; }",
        "Unknown"
    )]
    [TestCase(
        "[EnforcePure] public static string M(System.TimeSpan elapsed, string[] labels) { return \"in \" + elapsed + labels[0]; }",
        "Unknown"
    )]
    [TestCase(
        "[DoesNotThrow] public static string M(int? id, string[] labels) { return \"item \" + id + labels[0]; }",
        "Refuted"
    )]
    [TestCase(
        "public static bool M(decimal amount) { Contract.Ensures(Contract.Result<bool>()); int i = 0; string text = \"total \" + amount + (i++ == 0 ? \" tax\" : \" net\"); return i == 1; }",
        "Proven"
    )]
    [TestCase(
        "public static bool M(decimal amount) { Contract.Ensures(Contract.Result<bool>()); int i = 0; string text = \"total \" + amount + (i++ == 0 ? \" tax\" : \" net\"); return i == 0; }",
        "Unknown"
    )]
    [TestCase("public static string M(object o) { Contract.Ensures(Contract.Result<string>() != null); return \"\" + o; }", "Proven")]
    [TestCase("[DoesNotThrow] public static string M(int x) { return \"\" + x; }", "Proven")]
    [TestCase("[DoesNotThrow] public static string M(bool flag) { return \"\" + flag; }", "Proven")]
    [TestCase("[EnforcePure] public static string M(char c) { return \"\" + c; }", "Proven")]
    [TestCase("public static int M(char c) { Contract.Ensures(Contract.Result<int>() == 7); var text = \"a\" + c; return 7; }", "Proven")]
    [TestCase(
        "public static string M() { Contract.Ensures(Contract.Result<string>() == \"ab\"); var s = \"a\"; s += \"b\"; return s; }",
        "Proven"
    )]
    [TestCase(
        "public static string M(string s, string t) { Contract.Requires(s == \"a\"); Contract.Requires(t == \"b\"); Contract.Ensures(Contract.Result<string>() == \"ab\"); s += t; return s; }",
        "Proven"
    )]
    [TestCase(
        "public static string M(string s, string t) { Contract.Requires(s == \"a\"); Contract.Requires(t == \"b\"); Contract.Ensures(Contract.Result<string>() == \"a\"); s += t; return s; }",
        "Refuted"
    )]
    [TestCase(
        "public static string M(bool b) { Contract.Ensures(Contract.Result<string>() == (b ? \"ay\" : \"an\")); var s = \"a\"; s += b ? \"y\" : \"n\"; return s; }",
        "Proven"
    )]
    [TestCase(
        "public static string M(int x) { Contract.Requires(x == 1); Contract.Ensures(Contract.Result<string>() == \"1\"); return \"\" + x; }",
        "Unknown"
    )]
    [TestCase(
        "public static string M(int x) { Contract.Requires(x == 1); Contract.Ensures(Contract.Result<string>() != \"1\"); return \"\" + x; }",
        "Unknown"
    )]
    [TestCase(
        "public static string M(bool b) { Contract.Ensures(Contract.Result<string>() == \"True\" || Contract.Result<string>() == \"False\"); return \"\" + b; }",
        "Unknown"
    )]
    [TestCase(
        "public static int M(char c) { Contract.Ensures(Contract.Result<int>() == 2); var s = \"a\"; s += c; return s.Length; }",
        "Unknown"
    )]
    [TestCase("[EnforcePure] public static string M(int x) { return \"a\" + x; }", "Unknown")]
    [TestCase("[DoesNotThrow] public static string M(object o) { return \"a\" + o; }", "Unknown")]
    [TestCase("[EnforcePure] public static string M(object o) { return \"a\" + o; }", "Unknown")]
    [TestCase("[DoesNotThrow] public static string M(object o) { var s = \"a\"; s += o; return s; }", "Unknown")]
    [TestCase(
        "public static int Count; public struct P { public override string ToString() { Count++; return \"p\"; } } public static int M(P p) { Contract.Ensures(Contract.Result<int>() == 0); var before = Count; var text = \"a\" + p; return Count - before; }",
        "Unknown"
    )]
    [TestCase(
        "public static int Count; public sealed class V { public override string ToString() { Count++; return \"v\"; } } public static int M(V v) { Contract.Ensures(Contract.Result<int>() == 0); var before = Count; var s = \"a\"; s += v; return Count - before; }",
        "Unknown"
    )]
    [TestCase(
        "public static string M(System.Guid id, string[] labels) { Contract.Ensures(Contract.Result<string>() != null); return \"edge \" + id + \"-\" + labels[0]; }",
        "Proven"
    )]
    [TestCase(
        "public sealed class Box { public string F; } [EnforcePure] public static string M(object o, Box b) { return \"a\" + o + b.F; }",
        "Unknown"
    )]
    [TestCase(
        "public sealed class Box { public string F; } [DoesNotThrow] public static string M(object o, Box b) { return \"a\" + o + b.F; }",
        "Unknown"
    )]
    [TestCase(
        "public sealed class Box { public int Value; } public static int Helper(Box b) { b.Value = 1; return 2; } public static bool M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<bool>()); b.Value = 0; var s = \"\" + b.Value + Helper(b); return b.Value == 0; }",
        "Unknown"
    )]
    [TestCase(
        "public sealed class Box { public int Value; } public static int Helper(Box b) { b.Value = 1; return 2; } public static bool M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<bool>()); b.Value = 0; var s = \"\" + b.Value + Helper(b); return b.Value == 1; }",
        "Proven"
    )]
    [TestCase(
        "public static int Count; public sealed class Mut { public override string ToString() { Count++; return \"m\"; } } public static bool M(Mut m) { Contract.Ensures(Contract.Result<bool>()); Count = 0; string s = \"a\" + m + Count; return Count == 0; }",
        "Unknown"
    )]
    [TestCase(
        "public static bool M(object o, bool flag) { Contract.Ensures(Contract.Result<bool>()); string s = \"a\" + o + (flag ? \"x\" : \"y\"); return s != null; }",
        "Unknown"
    )]
    [TestCase("[ZeroAllocations] public static string M(char c) { return \"\" + c; }", "Unknown")]
    [TestCase("[ZeroAllocations] public static string M(int x) { return \"\" + x; }", "Unknown")]
    [TestCase("[ZeroAllocations] public static string M(object o) { return \"\" + o; }", "Unknown")]
    [TestCase(
        "[ZeroAllocations] public static string M(string s, string t) { Contract.Requires(s == \"a\"); Contract.Requires(t == \"b\"); s += t; return s; }",
        "Refuted"
    )]
    public async Task ClaimsOverFormattedOperands(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(outcome);

        await CheckAsync(Types + "public static class C { " + member + " }\n", outcome);
    }

    [TestCase("public static bool M(int x) { Contract.Ensures(Contract.Result<bool>()); return Names.Pick(true, x) != null; }", "Refuted")]
    [TestCase("public static bool M(int x) { Contract.Ensures(Contract.Result<bool>()); return Names.Pick(false, x) != null; }", "Proven")]
    [TestCase("public static bool M(int x) { Contract.Ensures(!Contract.Result<bool>()); return Names.Pick(true, x) != null; }", "Proven")]
    [TestCase(
        "public static bool M(int x) { Contract.Ensures(Contract.Result<bool>()); return Names.Pick(false, x) == \"a1\"; }",
        "Unknown"
    )]
    [TestCase(
        "public static bool M(int x, bool b) { Contract.Ensures(!Contract.Result<bool>()); return Names.Pick(b, x) != null; }",
        "Unknown"
    )]
    public async Task ACalleeReturningAConcatenationUnderABranch(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(outcome);

        const string callee =
            "public static class Names { public static string Pick(bool b, int x) { if (b) { return null; } var s = \"a\"; s += x; return s; } }\n";
        await CheckAsync(Types + callee + "public static class C { " + member + " }\n", outcome);
    }

    [Test]
    public void TheCompiledConcatenationFormatsACopyOfAStruct()
    {
        const string source =
            "public struct P { public int F; public override string ToString() { F++; return \"p\"; } }"
            + " public static class C { public static int Target() { var p = new P(); var s = \"a\" + p; s += p; return p.F; } }";
        var compilation = TestCompilation.Create("StringOperandRuntime", source);
        using var image = new MemoryStream();
        var emission = compilation.WithOptions(compilation.Options.WithOptimizationLevel(OptimizationLevel.Release)).Emit(image);

        Assert.That(emission.Success, Is.True, string.Join("\n", emission.Diagnostics));
        image.Position = 0;
        var context = new System.Runtime.Loader.AssemblyLoadContext("StringOperandRuntime", isCollectible: true);
        try
        {
            var run = context.LoadFromStream(image).GetType("C")!.GetMethod("Target")!.CreateDelegate<Func<int>>();
            Assert.That(run(), Is.Zero);
        }
        finally
        {
            context.Unload();
        }
    }

    [TestCase(
        "public static System.FormattableString M(int x) { Contract.Requires(x == 1); Contract.Ensures(x == 1); return $\"{x}\"; }",
        "Proven"
    )]
    [TestCase(
        "public static object M(int x) { Contract.Ensures(Contract.Result<object>() != null); System.FormattableString f = $\"a{x}\"; return f; }",
        "Unknown"
    )]
    [TestCase("[ZeroAllocations] public static void M(int x) { System.FormattableString f = $\"a{x}\"; }", "Unknown")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var a = new int[1]; System.FormattableString f = $\"{a}\"; var args = f.GetArguments(); ((int[])args[0])[0] = 1; return a[0]; }",
        "Unknown"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var a = new int[1]; System.FormattableString f = $\"{a}\"; return a[0]; }",
        "Unknown"
    )]
    public async Task ClaimsOverFormattableStrings(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(outcome);

        await CheckAsync(Types + "public static class C { " + member + " }\n", outcome);
    }

    [TestCase("public static bool M(int x) { Contract.Ensures(Contract.Result<bool>()); return Names.Make(true, x) != null; }", "Refuted")]
    [TestCase("public static bool M(int x) { Contract.Ensures(Contract.Result<bool>()); return Names.Make(false, x) != null; }", "Unknown")]
    [TestCase(
        "public static bool M(int x) { Contract.Ensures(!Contract.Result<bool>()); return Names.Make(false, x) != null; }",
        "Unknown"
    )]
    public async Task ACalleeReturningAFormattableStringUnderABranch(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(outcome);

        const string callee =
            "public static class Names { public static System.FormattableString Make(bool b, int x) { if (b) { return null; } return $\"a{x}\"; } }\n";
        await CheckAsync(Types + callee + "public static class C { " + member + " }\n", outcome);
    }

    private static async Task CheckAsync(string source, string outcome)
    {
        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }
}
