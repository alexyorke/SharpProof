using NUnit.Framework;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class AliasedStorageSoundnessTests
{
    private const string Types =
        "public sealed class P { public int V; public P Next; }\n" + "public sealed class E : System.Exception { public int V; }\n";

    [TestCase("if (o is P q) q.V = 1;")]
    [TestCase("if (p is { } q) q.V = 1;")]
    [TestCase("if (!(o is P q)) return; q.V = 1;")]
    [TestCase("if (o is P q && q.V == 0) q.V = 1;")]
    [TestCase("switch (o) { case P q: q.V = 1; break; }")]
    [TestCase("var x = o is P q ? (q.V = 1) : 0;")]
    [TestCase("if (p.Next is { } q) q.V = 1;")]
    [TestCase("if (o is P q) q.V++;")]
    [TestCase("if (o is P q) q.V += 2;")]
    [TestCase("var x = o switch { P q => (q.V = 1), _ => 0 };")]
    [TestCase("try { throw e; } catch (E x) { x.V = 1; }")]
    [TestCase("if (o is int[] a) a[0] = 1;")]
    [TestCase("foreach (var q in all) q.V = 1;")]
    public async Task AWriteThroughABoundVariableIsNotPure(string body)
    {
        var claim = await SingleAsync(
            Types + "public static class C { [EnforcePure] public static void M(object o, P p, E e, P[] all) { " + body + " } }"
        );

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("var q = new P(); q.V = 1;")]
    [TestCase("P q; q = new P(); q.V = 1;")]
    [TestCase("for (var q = new P(); q.V == 0; ) q.V = 1;")]
    public async Task AWriteToANewObjectStaysPure(string body)
    {
        var claim = await SingleAsync(Types + "public static class C { [EnforcePure] public static void M() { " + body + " } }");

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("var a = new int[1]; ref int r = ref a[0]; r = 5; return a[0] == 5;")]
    [TestCase("var a = new int[1]; ref var r = ref a[0]; a[0] = 2; return r == 2;")]
    [TestCase("var a = new int[2]; var i = 0; ref int r = ref a[i]; i = 1; r++; return a[0] == 1 && a[1] == 0;")]
    [TestCase("var b = new int[1]; var a = b; ref int r = ref a[0]; a = new int[1]; r += 7; return b[0] == 7 && a[0] == 0;")]
    [TestCase("var a = new bool[1]; ref readonly bool r = ref a[0]; a[0] = true; return r;")]
    [TestCase("var a = new int[1]; try { ref int r = ref a[1]; return false; } catch { return true; }")]
    public async Task ARefLocalIsTheElementItWasBoundTo(string body)
    {
        var claim = await SingleAsync(
            "public static class C { public static bool M() { Contract.Ensures(Contract.Result<bool>()); " + body + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [TestCase("x[0] = 1; ref int r = ref y[0]; r = 2; return x[0] == 1;")]
    [TestCase("x[0] = 1; ref int r = ref x[0]; r = 2; return x[0] == 1;")]
    [TestCase("ref int r = ref x[0]; var before = r; y[0] = before + 1; return r == before;")]
    public async Task AnAliasedElementIsNotACopy(string body)
    {
        var claim = await SingleAsync(
            "public static class C { public static bool M(int[] x, int[] y) { "
                + "Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("ref int r = ref a[0]; r = 1;")]
    [TestCase("ref int r = ref a[0]; r++;")]
    [TestCase("ref int r = ref a[0]; r += 2;")]
    public async Task AWriteThroughARefLocalIsNotPure(string body)
    {
        var claim = await SingleAsync("public static class C { [EnforcePure] public static void M(int[] a) { " + body + " } }");

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("static void G(ref int v, Action a) { a(); }", "var x = 0; G(ref x, () => x = 5); return x;", 0)]
    [TestCase("static int G(ref int v, Action a) { a(); return v; }", "var x = 0; Action a = () => x = 5; return G(ref x, a);", 0)]
    [TestCase("static int G(out int v, Action a) { v = 1; a(); return v; }", "int x; return G(out x, () => x = 5);", 1)]
    [TestCase("static int G(out int v, Action a) { v = 1; a(); return v; }", "return G(out int x, () => x = 5);", 1)]
    [TestCase("static int G(ref int v, Action a) { v = 1; a(); return v; }", "var x = 0; return G(ref x, () => x++);", 1)]
    [TestCase("static void G(ref int v, Action a) { a(); }", "var x = 0; void W() { x = 5; } G(ref x, W); return x;", 0)]
    [TestCase("static int G(ref int v, Func<int> f) { v = 5; return f(); }", "var x = 0; return G(ref x, () => x);", 0)]
    [TestCase(
        "static void G(ref int v, Action a) { a(); }",
        "Func<int> f = () => { var x = 0; G(ref x, () => x = 5); return x; }; return f();",
        0
    )]
    [TestCase("static void G(ref int v, Action a) { a(); }", "int F() { var x = 0; G(ref x, () => x = 5); return x; } return F();", 0)]
    [TestCase(
        "static void G(ref int v, Action a) { if (a != null) a(); }",
        "var x = 0; Action a = null; for (var i = 0; i < 2; i++) { G(ref x, a); a = () => x = 5; } return x;",
        0
    )]
    [TestCase(
        "static void G(ref int v, Action a) { if (a != null) a(); }",
        "var x = 0; var i = 0; Action a = null; again: G(ref x, a); a = () => x = 5; if (i++ == 0) goto again; return x;",
        0
    )]
    public async Task ACapturedVariablePassedByReferenceIsNotACopy(string callee, string body, int copied)
    {
        var claim = await SingleAsync(
            "public static class C { "
                + callee
                + " public static int M() { Contract.Ensures(Contract.Result<int>() == "
                + copied
                + "); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("static void G(out int v) { v = 1; }", "G(out var x); var r = x; Func<int> f = () => x; return r;")]
    [TestCase("static void G(ref int v) { v++; }", "var x = 0; G(ref x); var r = x; Func<int> f = () => { x = 9; return x; }; return r;")]
    public async Task AVariableCapturedOnlyAfterTheCallIsPassedByReference(string callee, string body)
    {
        var claim = await SingleAsync(
            "public static class C { " + callee + " public static int M() { Contract.Ensures(Contract.Result<int>() == 1); " + body + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase(
        "public struct S { public int V; public void Run(Action a) { a(); } }",
        "var s = new S(); s.Run(() => s.V = 5); return s.V;",
        0
    )]
    [TestCase(
        "public struct S { public int V; public void Run(Action a) { V = 1; a(); } }",
        "var s = new S(); s.Run(() => s.V = 5); return s.V;",
        1
    )]
    [TestCase(
        "public readonly struct S { public readonly int V; public S(int v) { V = v; } public int Run(Action a) { a(); return V; } }",
        "var s = new S(0); return s.Run(() => s = new S(5));",
        0
    )]
    [TestCase(
        "public struct S { public int V; public void Run(Action a) { a(); } }",
        "var s = new S(); var c = true; s.Run(c ? () => s.V = 5 : null); return s.V;",
        0
    )]
    public async Task ACapturedStructReceiverIsNotACopy(string type, string body, int copied)
    {
        var claim = await SingleAsync(
            type
                + "\npublic static class C { public static int M() { Contract.Ensures(Contract.Result<int>() == "
                + copied
                + "); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public async Task AnUncapturedVariablePassedByReferenceIsStillFollowed()
    {
        var claim = await SingleAsync(
            "public static class C { static void G(ref int v) { v = 5; } "
                + "public static int M() { Contract.Ensures(Contract.Result<int>() == 5); var y = 1; Func<int> f = () => y; var x = 0; G(ref x); return x; } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("var a = \"x\"; var s = a + a; return s.Length;", 2)]
    [TestCase("var a = \"x\"; string b = null; var s = a + b + a; return s.Length;", 2)]
    [TestCase("var a = \"x\"; var s = $\"{a}{a}\"; return s.Length;", 2)]
    [TestCase("var s = string.Concat(\"ab\", \"c\"); return s.Length;", 3)]
    [TestCase("var t = \"a\"; t += \"b\"; return t.Length;", 2)]
    public async Task TheLengthOfAConcatenationIsTheSumOfItsOperands(string body, int length)
    {
        var claim = await SingleAsync(
            "public static class C { public static int M() { Contract.Ensures(Contract.Result<int>() == " + length + "); " + body + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("[EnforcePure] public static void M(dynamic[] a, dynamic v) { a[^1] = v; }")]
    [TestCase("[EnforcePure] public static void M(int[][][] a, int[][] row) { a[^1] = row; }")]
    [TestCase("public static bool M(object[][] a, object[] row) { Contract.Requires(a != null && a.Length > 0 && row != null); Contract.Ensures(Contract.Result<bool>()); try { a[^1] = row; return true; } catch { return false; } }")]
    public async Task FromEndDynamicAndJaggedArrayMutationsAreNotUnsoundlyProven(string member)
    {
        var claim = await SingleAsync("public static class C { " + member + " }");

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("static int Last(int[] a) => a[^1]; public static int M() { Contract.Ensures(Contract.Result<int>() == 7); return Last(new[] { 7 }); }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); int seen = 0; int[] a = null; try { var x = a[^(++seen)]; return -1; } catch (NullReferenceException) { return seen; } }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); int seen = 0; dynamic[] a = null; try { var x = a[^(++seen)]; return -1; } catch (NullReferenceException) { return seen; } }")]
    public async Task UnifiedFromEndArrayHelpersAndNullChecksVerifyProven(string member)
    {
        var claim = await SingleAsync("public static class C { " + member + " }");

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> SingleAsync(string source)
    {
        var compilation = TestCompilation.CreateExact(
            "Aliased",
            [("Subject.cs", "using System;\nusing SharpProof.Attributes;\n" + source + "\n")]
        );
        CompilationAssert.NoErrors(compilation);
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net9.0",
            WorkerFeatureSet.All,
            new ClaimManifestBuilder(compilation).Build(),
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );
        using var project = await ShadowTestProject.CreateAsync(artifact);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), () =>
            string.Join("; ", response.Errors.Select(static error => error.Code + ": " + error.Message))
        );
        Assert.That(response.ClaimResults, Has.Length.EqualTo(1));
        return response.ClaimResults[0];
    }
}
