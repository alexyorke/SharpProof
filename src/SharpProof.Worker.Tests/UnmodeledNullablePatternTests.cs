using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// `x is null`, `x is { }` and `x is T v` over a nullable struct the model does not know run the operand and test parts
// that are unknown, so the body is pure when nothing else in it is not; over an `int?` the answer is known, so a
// claim about the value is decided.
[TestFixture]
public sealed class UnmodeledNullablePatternTests
{
    private const string Result = "Contract.Result<int>()";
    private const string Prefix = "using System; using SharpProof.Attributes; public static class C { private static int s_mark; ";

    [TestCase("[EnforcePure] public static int Target(DateTime? d) => d is null ? 1 : 0;")]
    [TestCase("[EnforcePure] public static int Target(DateTime? d) => d is not null ? 1 : 0;")]
    [TestCase("[EnforcePure] public static int Target(Guid? d) => d is { } ? 1 : 0;")]
    [TestCase("[EnforcePure] public static int Target(Guid? d) => d is not { } ? 1 : 0;")]
    [TestCase("[EnforcePure] public static int Target(DateTime? d) => d is null or { } ? 1 : 0;")]
    [TestCase("[EnforcePure] public static int Target(DateTime? d) => d is DateTime v ? v.Year : 0;")]
    [TestCase("[EnforcePure] public static int Target(DateTime? d) => d is { Year: 2020 } ? 1 : 0;")]
    [TestCase("[EnforcePure] public static int Target(DateTime? d) => d is not { Year: 2020 } ? 1 : 0;")]
    [TestCase("[EnforcePure] public static int Target(DateTime? d) => d is { Year: 2020 } v ? v.Day : 0;")]
    [TestCase("[EnforcePure] public static int Target(DateTime? d) => d is { } v ? v.Year + v.Month : 0;")]
    [TestCase("[EnforcePure] public static int Target(DateTime? d) { if (d is { } v) { return v.Hour; } return 0; }")]
    [TestCase("[EnforcePure] public static int Target(DateTime? a, DateTime? b) => a is { } && b is null ? 1 : 0;")]
    public async Task APatternOverAnOpaqueNullableStructIsPure(string member)
    {
        var result = await VerifyPurityAsync(member);

        Assert.That(result.Outcome, Is.TypeOf<ProvenOutcome>(), result.Reason.ToString());
    }

    // The operand runs before the test, so an impure one is a violation whichever way the test goes.
    [TestCase(
        "[EnforcePure] public static int Target() => Read() is null ? 1 : 0; private static DateTime? Read() { s_mark = 1; return null; }"
    )]
    [TestCase(
        "[EnforcePure] public static int Target() => Read() is { } v ? v.Year : 0; private static DateTime? Read() { s_mark = 1; return null; }"
    )]
    [TestCase("[EnforcePure] public static int Target(DateTime? d) { s_mark = 1; return d is null ? 1 : 0; }")]
    public async Task AnImpureOperandOrStatementBesideThePatternIsAViolation(string member)
    {
        var result = await VerifyPurityAsync(member);

        Assert.That(result.Outcome, Is.TypeOf<RefutedOutcome>(), result.Reason.ToString());
    }

    // A variable below `and` still blocks a recursive property pattern.
    [TestCase("[EnforcePure] public static int Target(DateTime? d) => d is { } v and { Year: 2020 } ? 1 : 0;")]
    public async Task APatternThatReadsAMemberOfTheValueStaysUnknown(string member)
    {
        var result = await VerifyPurityAsync(member);

        Assert.That(result.Outcome, Is.Not.TypeOf<ProvenOutcome>().And.Not.TypeOf<RefutedOutcome>(), result.Reason.ToString());
    }

    [TestCase("int x", Result + " == (x < 0 ? -1 : x)", "int? n = x < 0 ? null : x; return n is { } v ? v : -1;")]
    [TestCase("int x", Result + " == (x < 0 ? 1 : 0)", "int? n = x < 0 ? null : x; return n is not { } ? 1 : 0;")]
    [TestCase("int x", Result + " == (x > 3 ? 1 : 0)", "int? n = x < 0 ? null : x; return n is { } and > 3 ? 1 : 0;")]
    [TestCase("int x", Result + " == (x < 3 ? 1 : 0)", "int? n = x < 0 ? null : x; return n is not { } or < 3 ? 1 : 0;")]
    [TestCase("int x", Result + " == 1", "int? n = x < 0 ? null : x; return n is { } or null ? 1 : 0;")]
    [TestCase(
        "int x",
        Result + " == (x < 0 ? 0 : x + 1)",
        "int? n = x < 0 ? null : x; int total = 0; if (n is { } v) { total = v + 1; } return total;"
    )]
    public async Task AnIntNullableDecidesTheClaim(string parameter, string ensured, string body)
    {
        var result = await EnsuresAsync(parameter, ensured, body);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("int x", Result + " == 1", "int? n = x < 0 ? null : x; return n is { } ? 1 : 0;")]
    [TestCase("int x", Result + " == 0", "int? n = x < 0 ? null : x; return n is not { } ? 1 : 0;")]
    [TestCase("int x", Result + " == x", "int? n = x < 0 ? null : x; return n is { } v ? v : 0;")]
    public async Task AnIntNullableRefutesTheOtherClaim(string parameter, string ensured, string body)
    {
        var result = await EnsuresAsync(parameter, ensured, body);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase("DateTime? d", Result + " == 0 || " + Result + " == 1", "return d is null ? 1 : 0;")]
    [TestCase("DateTime? d", Result + " == 0 || " + Result + " == 1", "return d is not null ? 1 : 0;")]
    [TestCase("Guid? d", Result + " == 0 || " + Result + " == 1", "return d is { } ? 1 : 0;")]
    [TestCase("Guid? d", Result + " == 0 || " + Result + " == 1", "return d is not { } ? 1 : 0;")]
    [TestCase("DateTime? d", Result + " == 1", "return d is null or { } ? 1 : 0;")]
    [TestCase("DateTime? d", Result + " == 7", "if (d is { } v) { return 7; } return 7;")]
    // The operand runs exactly once, whichever way the test goes.
    [TestCase("DateTime? d", Result + " == 1", "int n = 0; return (n++ > 5 ? d : d) is null ? n : n;")]
    [TestCase("DateTime? d", Result + " == 1", "int n = 0; return (n++ > 5 ? d : d) is { } ? n : n;")]
    [TestCase("DateTime? d", Result + " == 1", "int n = 0; return (n++ > 5 ? d : d) is { Year: 2020 } ? n : n;")]
    public async Task AClaimThatHoldsForEitherAnswerIsProven(string parameter, string ensured, string body)
    {
        var result = await EnsuresAsync(parameter, ensured, body, "using System;\n");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // Two tests of one variable are two unknown answers: no claim ties them together, and none needs a particular one.
    [TestCase("DateTime? d", Result + " == 1", "return d is null ? 1 : 0;")]
    [TestCase("DateTime? d", Result + " == 1", "return d is { Year: 2020 } ? 1 : 0;")]
    [TestCase("DateTime? d", Result + " == 0", "return d is null ? 1 : 0;")]
    [TestCase("Guid? d", Result + " == 1", "return d is { } ? 1 : 0;")]
    [TestCase("DateTime? d", Result + " == 1", "return (d is null) == (d is null) ? 1 : 0;")]
    [TestCase("DateTime? d", Result + " == 1", "return (d is null) != (d is { }) ? 1 : 0;")]
    public async Task AClaimThatNeedsOneAnswerStaysUnknown(string parameter, string ensured, string body)
    {
        var result = await EnsuresAsync(parameter, ensured, body, "using System;\n");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    private static async Task<PassiveCallableCheckResult> VerifyPurityAsync(string member)
    {
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(Prefix + member + " }");
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        return await NativeEffectSiteVerifier.VerifyPurityAsync(
            preparations.Single(),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
    }

    private static async Task<WorkerClaimResult> EnsuresAsync(string parameter, string ensured, string body, string usings = "")
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(ensured);
        ArgumentNullException.ThrowIfNull(body);
        using var project = await ShadowTestProject.CreateAsync(
            usings
                + "using SharpProof.Attributes;\npublic sealed class C { public static int M("
                + parameter
                + ") { Contract.Ensures("
                + ensured
                + "); "
                + body
                + " } }\n"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), string.Join("; ", response.Errors));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
