using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
internal sealed class LocalFunctionWorkflowTests
{
    private const string Fold = "static int Fold(int x) { int Next() => ++x; int first = Next(); return first + Next(); } return Fold(input);";

    [TestCase("return Add(0, 1); static int Add(int a, int b) => a + b;", "return Add(0, 1);", 1, WorkerClaimOutcome.Proven)]
    [TestCase("int Add(int a, int b) { return a + b; } return Add(0, 1);", "return Add(0, 1);", 1, WorkerClaimOutcome.Proven)]
    [TestCase(
        "return Twice(Add(0, 1)) - 1; static int Twice(int a) => Add(a, a); static int Add(int a, int b) => a + b;",
        "return Add(Add(0, 1), Add(0, 1)) - 1;",
        1,
        WorkerClaimOutcome.Proven
    )]
    [TestCase("return Add(0, 1); static int Add(int a, int b) => a + b;", "return Add(0, 1);", 2, WorkerClaimOutcome.Refuted)]
    [TestCase("int Add(int a, int b) { return a + b; } return Add(0, 1);", "return Add(0, 1);", 2, WorkerClaimOutcome.Refuted)]
    [TestCase(
        "return Twice(Add(0, 1)) - 1; static int Twice(int a) => Add(a, a); static int Add(int a, int b) => a + b;",
        "return Add(Add(0, 1), Add(0, 1)) - 1;",
        2,
        WorkerClaimOutcome.Refuted
    )]
    public async Task LocalFunctionMatchesStaticMethod(string local, string method, int result, WorkerClaimOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(method);

        var actual = await VerifyAsync(local, result);
        var expected = await VerifyAsync(method, result);

        Assert.That(expected.Outcome, Is.EqualTo(outcome), expected.Reason);
        Assert.That(actual, Is.EqualTo(expected));
    }

    [TestCase("return Fall(1); static int Fall(int n) => n <= 0 ? 0 : Fall(n - 1) + 1;", "return Fall(1);", 1)]
    [TestCase("return Fall(1); static int Fall(int n) => n <= 0 ? 0 : Fall(n - 1) + 1;", "return Fall(1);", 2)]
    [TestCase(
        "return Check(input - 4); static int Check(int a) { if (a < 0) { throw new System.ArgumentException(); } return a; }",
        "return Check(input - 4);",
        1
    )]
    [TestCase(
        "return Check(input - 6); static int Check(int a) { if (a < 0) { throw new System.ArgumentException(); } return a; }",
        "return Check(input - 6);",
        1
    )]
    [TestCase("return Seed() + 1; static int Seed() => s_seed;", "return Seed() + 1;", 1)]
    [TestCase("return Need(input - 4); static int Need(int a) { Contract.Requires(a > 0); return a; }", "return Need(input - 4);", 1)]
    [TestCase("return Need(input - 5); static int Need(int a) { Contract.Requires(a > 0); return a; }", "return Need(input - 5);", 0)]
    public async Task LocalFunctionAgreesWithStaticMethod(string local, string method, int result)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(method);

        Assert.That(await VerifyAsync(local, result), Is.EqualTo(await VerifyAsync(method, result)));
    }

    [TestCase("void Bump() { input++; } Bump(); return input;", 6, WorkerClaimOutcome.Proven)]
    [TestCase("void Bump() { input++; } Bump(); return input;", 5, WorkerClaimOutcome.Refuted)]
    [TestCase("var y = input; void Set() { y = 8; } Set(); return y;", 8, WorkerClaimOutcome.Proven)]
    [TestCase("var y = input; void Set() { y = 8; } Set(); return y;", 5, WorkerClaimOutcome.Refuted)]
    [TestCase("var y = input; void Bump() { y++; } int Read() => y; Bump(); Bump(); return Read();", 7, WorkerClaimOutcome.Proven)]
    [TestCase(Fold, 13, WorkerClaimOutcome.Proven)]
    [TestCase(Fold, 12, WorkerClaimOutcome.Refuted)]
    public async Task DirectLocalCallsShareMutableScalarStorage(string body, int result, WorkerClaimOutcome expected)
    {
        ArgumentNullException.ThrowIfNull(body);

        var (outcome, reason) = await VerifyAsync(body, result);

        Assert.That(outcome, Is.EqualTo(expected), reason);
    }

    [TestCase(3749, WorkerClaimOutcome.Proven)]
    [TestCase(3748, WorkerClaimOutcome.Refuted)]
    [TestCase(3826, WorkerClaimOutcome.Refuted)]
    public async Task SiblingLocalCallsShareTheReceiverAndUpdatedCell(int expected, WorkerClaimOutcome outcome)
    {
        using var project = await ShadowTestProject.CreateAsync($$"""
            using SharpProof.Attributes;
            public sealed class Counter
            {
                int current;
                public int Run(int step)
                {
                    int Add() => current += step;
                    int Next() { step++; return Add(); }
                    return Next() * 10 + Next();
                }
            }
            public static class Subject
            {
                public static int Target()
                {
                    Contract.Ensures(Contract.Result<int>() == {{expected}});
                    var first = new Counter();
                    var second = new Counter();
                    return first.Run(2) * 100 + second.Run(3);
                }
            }
            """, cacheEnabled: false);
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.DeclaredClaims().Single();

        Assert.That(claim.Outcome, Is.EqualTo(outcome), claim.Reason.ToString());
    }

    [TestCase("int Shift(int a) => a + input; return Shift(0);", 5)]
    [TestCase("var offset = 2; int Shift(int a) => a + offset; return Shift(0);", 2)]
    [TestCase("var count = 0; void Bump() { count++; } void Run() { Bump(); } Run(); return count + 1;", 2)]
    [TestCase("var count = 0; void Bump() { count++; } void Run() { System.Action bump = Bump; bump(); } Run(); return count + 1;", 2)]
    [TestCase("var count = 0; void Bump() { count++; } void Pass() { Bump(); } void Run() { Pass(); } Run(); return count + 1;", 2)]
    [TestCase(
        "var count = 0; void Bump() { count++; } void A(int n) { if (n > 0) B(n - 1); } void B(int n) { if (n > 0) A(n - 1); else Bump(); } A(1); return count + 1;",
        2
    )]
    public async Task CapturingLocalFunctionIsNotProvenFalse(string body, int runtimeResult)
    {
        ArgumentNullException.ThrowIfNull(body);

        var runtimeSource = "public static class Subject { public static int Target(int input) { " + body + " } }";
        using var image = new MemoryStream();

        Assert.That(TestCompilation.Create("LocalCaptureRuntime", runtimeSource).Emit(image).Success, Is.True);
        image.Position = 0;
        var context = new System.Runtime.Loader.AssemblyLoadContext("LocalCaptureRuntime", isCollectible: true);
        try
        {
            var method = context.LoadFromStream(image).GetType("Subject")!.GetMethod("Target")!;
            Assert.That(method.Invoke(null, [5]), Is.EqualTo(runtimeResult));
        }
        finally
        {
            context.Unload();
        }

        var (outcome, reason) = await VerifyAsync(body, 1);

        Assert.That(outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), reason);
    }

    [TestCase("saved", true)]
    [TestCase("n", false)]
    public async Task ALocalCallbackCannotChangeAnEarlierCopy(string returned, bool proven)
    {
        var body = "static int Read(int n) { System.Action next = () => n++; int saved = n; next(); return "
            + returned + "; } return Read(input);";
        var (outcome, reason) = await VerifyAsync(body, 5);

        Assert.That(reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody.ToString()));
        Assert.That(outcome, Is.EqualTo(proven ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Unknown), reason);
    }

    private static async Task<(WorkerClaimOutcome Outcome, string Reason)> VerifyAsync(string body, int result)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "private static int Add(int a, int b) => a + b; "
                + "private static int s_seed; private static int Seed() => s_seed; "
                + "private static int Fall(int n) => n <= 0 ? 0 : Fall(n - 1) + 1; "
                + "private static int Check(int a) { if (a < 0) { throw new System.ArgumentException(); } return a; } "
                + "private static int Need(int a) { Contract.Requires(a > 0); return a; } "
                + "public static int Target(int input) { Contract.Requires(input == 5); Contract.Ensures(Contract.Result<int>() == "
                + result
                + "); "
                + body
                + " } }",
            cacheEnabled: false
        );
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.DeclaredClaims().Single();
        return (claim.Outcome, claim.Reason.ToString());
    }
}
