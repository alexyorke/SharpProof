using NUnit.Framework;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A callee called several times is translated once and copied, each copy with
// its own variables. A claim must come out as if every call were translated.
[TestFixture]
public sealed class RepeatedCalleeTests
{
    private const string Callees =
        "static int Twice(int v) { var t = v; t += v; return t; }\n"
        + "static int Pick(int v) { var r = 0; if (v > 0) r = v; else r = -v; return r; }\n"
        + "static int Sum(int n) { var s = 0; for (var i = 0; i < n; i++) s += i; return s; }\n"
        + "static int Both(int a, int b) { var x = Twice(a); var y = Twice(b); return x * 100 + y; }\n"
        + "static int Fail(int v) { if (v == 3) throw new InvalidOperationException(\"three\"); return v; }\n"
        + "static void Bump(ref int v) { v++; }\n"
        + "static int Down(int n) { return n <= 0 ? 0 : Down(n - 1); }\n"
        + "static int[] Make() { return new int[1]; }\n"
        + "static int Store(int[] a, int v) { var old = a[0]; a[0] = v; return old; }\n"
        + "static string Join(string a) { var b = a + \"x\"; return b; }\n"
        + "static object Box(int n) { object o = new int[n]; return o; }\n"
        + "static int IsInts(int n) { var o = Box(n); return o is int[] ? 1 : 0; }\n"
        + "static Func<int> Later(int v) { return () => v; }\n";

    [TestCase("return Twice(1) * 10000 + Twice(2) * 100 + Twice(3);", 20406)]
    [TestCase("var a = Twice(1); var b = Twice(a); var c = Twice(b); var d = Twice(c); return d;", 16)]
    [TestCase("return Pick(5) * 1000 + Pick(-7) * 100 + Pick(2) * 10 + Pick(-4);", 5724)]
    [TestCase("return Both(1, 2) + Both(3, 4) + Both(5, 6);", 1824)]
    [TestCase("return Both(1, 2) * 1000000 + Both(3, 4) * 1000 + Both(5, 6);", 204609012)]
    [TestCase("return Fail(1) + Fail(2) * 10 + Fail(4) * 100;", 421)]
    [TestCase("var x = 1; Bump(ref x); Bump(ref x); Bump(ref x); var y = 7; Bump(ref y); return x * 10 + y;", 48)]
    [TestCase("var p = Make(); var q = Make(); var r = Make(); p[0] = 1; q[0] = 2; r[0] = 3; return p[0] * 100 + q[0] * 10 + r[0];", 123)]
    [TestCase("var a = new int[1]; var x = Store(a, 1); var y = Store(a, 2); var z = Store(a, 3); return x * 100 + y * 10 + z;", 12)]
    [TestCase("return IsInts(1) * 100 + IsInts(2) * 10 + IsInts(3);", 111)]
    [TestCase("var a = Join(\"a\"); var b = Join(\"bb\"); var c = Join(\"ccc\"); return a.Length * 100 + b.Length * 10 + c.Length;", 234)]
    public async Task EachCallKeepsItsOwnVariables(string body, int expected)
    {
        var proven = await ClaimAsync("Contract.Ensures(Contract.Result<int>() == " + expected + "); " + body);
        var wrong = await ClaimAsync("Contract.Ensures(Contract.Result<int>() == " + (expected + 1) + "); " + body);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(proven.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(wrong.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
        }
    }

    // Loops and recursion are not proven, and a right claim is never refuted.
    [TestCase("var s = 0; for (var i = 1; i < 4; i++) s = s * 100 + Twice(i); return s;", 20406)]
    [TestCase("return Down(2) + Down(2) + Down(2) + 5;", 5)]
    [TestCase("return Fail(1) + Fail(2) + Fail(4) + Fail(3);", 0)]
    [TestCase("var s = 0; try { s += Fail(1); s += Fail(2); s += Fail(3); } catch (InvalidOperationException) { throw; } return s;", 0)]
    public async Task NoRightClaimIsRefuted(string body, int expected)
    {
        var claim = await ClaimAsync("Contract.Ensures(Contract.Result<int>() == " + expected + "); " + body);

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Refuted));
    }

    // Every call makes its own string and delegate.
    [TestCase("var a = Join(\"a\"); var b = Join(\"a\"); var c = Join(\"a\"); return ReferenceEquals(b, c) ? 1 : 0;")]
    [TestCase("var a = Later(1); var b = Later(1); var c = Later(1); return ReferenceEquals(b, c) ? 1 : 0;")]
    public async Task TwoCopiesDoNotShareAnObject(string body)
    {
        var claim = await ClaimAsync("Contract.Ensures(Contract.Result<int>() == 1); " + body);

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase(
        "var s = 0; try { s += Fail(1); s += Fail(3); } catch (InvalidOperationException) { s += 100; } "
            + "try { s += Fail(2); s += Fail(3); } catch (InvalidOperationException) { s += 1000; } return s;",
        1103
    )]
    public async Task ACopiedThrowReachesTheHandlerOfItsOwnCall(string body, int expected)
    {
        var claim = await ClaimAsync("Contract.Ensures(Contract.Result<int>() == " + expected + "); " + body);

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    private static async Task<WorkerClaimResult> ClaimAsync(string body)
    {
        var compilation = TestCompilation.CreateExact(
            "Repeated",
            [
                (
                    "Subject.cs",
                    "using System;\nusing SharpProof.Attributes;\npublic static class C {\n"
                        + Callees
                        + "public static int M() { "
                        + body
                        + " } }\n"
                ),
            ]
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
