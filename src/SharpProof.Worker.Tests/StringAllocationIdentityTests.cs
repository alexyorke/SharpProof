using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class StringAllocationIdentityTests
{
    private const string Types =
        "using SharpProof.Attributes;\npublic sealed class Box { public object F; public string S; }\n"
        + "public static class Names { public static object Make(string a, string b) => a + b; }\n";
    private const string Inputs =
        "public static bool M(string a, string b, int n, object o, Box box) { Contract.Requires(a != null && b != null && box != null); ";
    private const string Claim = "Contract.Ensures(Contract.Result<bool>()); ";
    private const string Pair = "object first = a + b; object second = a + b; ";
    private const string Abstracted = "var t = o is System.Exception; ";

    [TestCase(Claim + Pair + "for (var i = 0; i < n; i++) { } return first == second;")]
    [TestCase("Contract.Ensures(!Contract.Result<bool>()); " + Pair + "for (var i = 0; i < n; i++) { } return first == second;")]
    [TestCase(Claim + Pair + Abstracted + "return first == second;")]
    [TestCase("Contract.Ensures(!Contract.Result<bool>()); " + Pair + Abstracted + "return first == second;")]
    [TestCase(Claim + Pair + Abstracted + "return object.ReferenceEquals(first, second);")]
    [TestCase(Claim + "var s = a + b; var u = a + b; " + Abstracted + "return (object)s == (object)u;")]
    [TestCase(Claim + "object first = Names.Make(a, b); object second = Names.Make(a, b); " + Abstracted + "return first == second;")]
    [TestCase(Claim + "box.F = a + b; var first = box.F; box.F = a + b; " + Abstracted + "return first == box.F;")]
    [TestCase(Claim + "box.S = a + b; var first = (object)box.S; box.S = a + b; " + Abstracted + "return first == (object)box.S;")]
    [TestCase(Claim + "var s = new string[2]; s[0] = a + b; s[1] = a + b; " + Abstracted + "return (object)s[0] == (object)s[1];")]
    [TestCase(Claim + "var s = n > 0 ? a + b : a + a; var u = n > 0 ? a + b : a + a; " + Abstracted + "return (object)s == (object)u;")]
    [TestCase(
        Claim
            + "var last = (object)a; var same = true; for (var i = 0; i < 2; i++) { object next = a + b; same = i == 0 || next == last; last = next; } return same;"
    )]
    [TestCase(Claim + "object boxed = a + b; " + Abstracted + "return a != \"x\" || b != \"y\" || boxed != (object)\"xy\";")]
    public async Task SeparateEvaluationsProveNothingAboutIdentity(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        Assert.That(await OutcomeAsync(Inputs + body + " }"), Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase(Claim + "object first = a + b; object second = first; " + Abstracted + "return first == second;")]
    [TestCase(Claim + "var s = a + b; object first = s; object second = s; " + Abstracted + "return first == second;")]
    [TestCase(Claim + "var s = n > 0 ? a + b : a + a; object first = s; object second = s; " + Abstracted + "return first == second;")]
    [TestCase(Claim + "var s = a + b; var u = a + b; " + Abstracted + "return s == u;")]
    [TestCase(Claim + "var s = a + b; object boxed = s; var u = a + b; " + Abstracted + "return s == u && s.Length == u.Length;")]
    [TestCase(Claim + "var s = a + b; object boxed = s; " + Abstracted + "return s == a + b;")]
    [TestCase(Claim + "object boxed = a + b; " + Abstracted + "return a != \"x\" || b != \"y\" || boxed != (object)\"xz\";")]
    [TestCase(Claim + "object boxed = a + b; " + Abstracted + "return a != \"x\" || b != \"y\" || (object)\"xz\" != boxed;")]
    public async Task ACopyIsTheSameObjectAndEqualTextStaysProven(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        Assert.That(await OutcomeAsync(Inputs + body + " }"), Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("public static void M(string a) { Contract.Ensures((object)(a + a) == (object)(a + a)); }", false)]
    [TestCase("public static void M(string a) { Contract.Ensures((object)(a + a) != (object)(a + a)); }", false)]
    [TestCase("public static void M(string a) { Contract.Ensures(object.ReferenceEquals(a + a, a + a)); }", false)]
    [TestCase(
        "public static bool M(string a) { Contract.Requires((object)(a + a) != (object)(a + a)); Contract.Ensures(Contract.Result<bool>()); return false; }",
        false
    )]
    [TestCase("public static void M(string a) { Contract.Ensures((object)(a + a) != null); }", true)]
    [TestCase("public static void M(string a) { Contract.Ensures(a + a == a + a); }", true)]
    [TestCase(
        "public static void M(string a, object x, object y) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(object.ReferenceEquals((a + a).Length == 2 ? x : y, x)); }",
        true
    )]
    [TestCase("public static void M(string a) { Contract.Ensures((a + a.Trim()).Length >= 0); }", false)]
    public async Task ClauseConcatenationsHaveNoComparableIdentity(string member, bool proven)
    {
        ArgumentNullException.ThrowIfNull(member);

        Assert.That(await OutcomeAsync(member), proven ? Is.EqualTo(WorkerClaimOutcome.Proven) : Is.EqualTo(WorkerClaimOutcome.Unknown));
    }

    [TestCase("a + \"\"", "a", "Proven")]
    [TestCase("\"\" + a", "a", "Proven")]
    [TestCase("a + \"\"", "\"\"", "Refuted")]
    [TestCase("\"\" + a", "\"\"", "Refuted")]
    public async Task SingleOperandClauseConcatenationKeepsTheOriginalString(string concat, string other, string expected)
    {
        ArgumentNullException.ThrowIfNull(concat);
        ArgumentNullException.ThrowIfNull(other);

        var member =
            "public static void M(string a) { Contract.Requires(a != null && a.Length == 0); "
            + "Contract.Ensures(object.ReferenceEquals("
            + concat
            + ", "
            + other
            + ")); }";

        Assert.That(await OutcomeAsync(member), Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(expected)));
    }

    [Test]
    public async Task BufferedClauseConcatenationCannotProveOperandIdentity()
    {
        const string member = """
            public static void M(string a, string b) {
                Contract.Requires(a != null && a.Length == 1 && b != null && b.Length == 0);
                Contract.Ensures(object.ReferenceEquals(a + b + b + b + b, a));
            }
            """;

        Assert.That(await OutcomeAsync(member), Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    private static async Task<WorkerClaimOutcome> OutcomeAsync(string member)
    {
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), response.FailureReason.ToString());
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.Kind == WorkerClaimKind.Postcondition && claim.CallableId.Contains("C.M", StringComparison.Ordinal)
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId).Outcome;
    }
}
