using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A delegate over a local function can run it at any later call and change
// what it captures. A conversion lowers, explicit or implicit, only when the
// function writes nothing outside itself, calls no other local function that
// could, and captures at most `this` and scalar variables.
[TestFixture]
public sealed class LocalFunctionDelegateTests
{
    private const string Types = """
        using SharpProof.Attributes;
        public static class Runner
        {
            public static System.Action? Saved;
            public static void Run(System.Action? action) { action?.Invoke(); }
        }
        public sealed class Source { public event System.Action? Raised; public void Raise() { Raised?.Invoke(); } }
        """;

    // `items.Length == 1` is false once the delegate has run.
    private const string Prefix =
        "public static bool M(bool f) { Contract.Ensures(Contract.Result<bool>()); "
        + "var items = new int[1]; void Grow() { items = new int[2]; } ";

    [TestCase("Runner.Run(new System.Action(Grow));")]
    [TestCase("Runner.Run(Grow);")]
    [TestCase("System.Action later = Grow; later();")]
    [TestCase("System.Action later = new System.Action(Grow); later();")]
    [TestCase("var later = Grow; later();")]
    [TestCase("object boxed = (System.Action)Grow; Runner.Run((System.Action)boxed);")]
    [TestCase("System.Action? later = null; later += Grow; Runner.Run(later);")]
    [TestCase("Runner.Run(f ? Grow : null); Runner.Run(Grow);")]
    [TestCase("var source = new Source(); source.Raised += Grow; source.Raise();")]
    [TestCase("var list = new System.Action[] { Grow }; list[0]();")]
    [TestCase("Runner.Saved = Grow; Runner.Run(Runner.Saved);")]
    [TestCase("Runner.Run(() => Grow());")]
    [TestCase("void Expose() { Runner.Run(Grow); } Expose();")]
    [TestCase("Grow();")]
    public async Task ADelegateThatReplacesACapturedArrayIsNotProven(string statements)
    {
        System.ArgumentNullException.ThrowIfNull(statements);

        var result = await ResultAsync(Prefix + statements + " return items.Length == 1; }");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    // The conversion alone puts the captured variables in a frame that the
    // delegate's Target exposes, even when the function only reads them.
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var items = new int[1]; int Read() => items.Length; "
            + "var later = new System.Func<int>(Read); return items.Length; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var items = new int[1]; int Read() => items.Length; "
            + "System.Func<int> later = Read; return items.Length; }"
    )]
    public async Task AConversionOfACapturingLocalFunctionIsNotLowered(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    // The body lowers: nothing runs at the conversion.
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); int Twice(int y) => y + y; System.Func<int, int> f = Twice; return 1; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); int Twice(int y) => y + y; var f = new System.Func<int, int>(Twice); return 1; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var x = 1; int Read() => x; System.Func<int> f = Read; return x; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); int Loop(int y) => y == 0 ? 0 : Loop(y - 1); System.Func<int, int> f = Loop; return 1; }"
    )]
    public async Task AConversionThatCapturesOnlyScalarsLowers(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // Once a delegate exists, unknown code can run it or write its frame.
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var x = 1; int Read() => x; System.Func<int> f = Read; x = 2; return f(); }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var x = 1; void Grow() { x = 2; } System.Action f = Grow; f(); return x; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var x = 1; void Grow() { x = 2; } void Outer() { Grow(); } System.Action f = Outer; f(); return x; }"
    )]
    [TestCase(
        "public static int M(int y) { Contract.Ensures(Contract.Result<int>() == y + y); int Twice(int z) => z + z; System.Func<int, int> f = Twice; return f(y); }"
    )]
    public async Task AClaimThatDependsOnTheDelegateIsNotProven(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public int F; public int M() { Contract.Ensures(Contract.Result<int>() == 1); F = 1; int Get() => F; System.Func<int> f = Get; return 1; }",
        true
    )]
    [TestCase(
        "public int F; public int M() { Contract.Ensures(Contract.Result<int>() == 1); F = 1; void Bump() { F = 2; } System.Action a = Bump; a(); return F; }",
        false
    )]
    [TestCase(
        "public int F; public int M() { Contract.Ensures(Contract.Result<int>() == 1); F = 1; void Bump() { F = 2; } Runner.Run(Bump); return F; }",
        false
    )]
    public async Task AConversionThatCapturesThisKeepsItsReceiverReachable(string member, bool proven)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member, "public sealed class C");

        Assert.That(
            result.Outcome,
            proven ? Is.EqualTo(WorkerClaimOutcome.Proven) : Is.Not.EqualTo(WorkerClaimOutcome.Proven),
            result.Reason.ToString()
        );
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member, string type = "public static class C")
    {
        System.ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "\n" + type + " { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(
            response.RunStatus,
            Is.EqualTo(WorkerRunStatus.Complete),
            response.FailureReason + ": " + string.Join("; ", response.Errors.Select(static error => error.ToString()))
        );
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal) && claim.Kind == WorkerClaimKind.Postcondition
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
