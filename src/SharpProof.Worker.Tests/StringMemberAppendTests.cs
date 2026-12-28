using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A string `+=` on a field, property, indexer or array element reads the old
// value before the right-hand side runs and stores through the receiver and
// index it evaluated first.
[TestFixture]
public sealed class StringMemberAppendTests
{
    private const string Types =
        "using SharpProof.Attributes; using System.Collections.Generic;\n"
        + "public sealed class Box { public static int Writes; public string F; public string P { get => F; set { Writes++; F = value; } } "
        + "public string this[int i] { get => F; set { Writes++; F = value; } } }\n"
        + "public sealed class Thrower { public string P { get => throw new System.InvalidOperationException(); set { } } }\n"
        + "public struct V { public string F; }\n";

    [TestCase(
        "public static string M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<string>() == \"ab\"); b.F = \"a\"; b.F += \"b\"; return b.F; }",
        "Proven"
    )]
    [TestCase(
        "public static string M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<string>() == \"a\"); b.F = \"a\"; b.F += \"b\"; return b.F; }",
        "Refuted"
    )]
    [TestCase(
        "public string F; public string M() { Contract.Ensures(Contract.Result<string>() == \"ab\"); F = \"a\"; F += \"b\"; return F; }",
        "Proven"
    )]
    // The old value is read before the right-hand side writes the target.
    [TestCase(
        "public static string Set(Box b) { b.F = \"x\"; return \"b\"; } public static string M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<string>() == \"xb\"); b.F = \"a\"; b.F += Set(b); return b.F; }",
        "Refuted"
    )]
    [TestCase(
        "public static string Set(Box b) { b.F = \"x\"; return \"b\"; } public static string M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<string>() == \"ab\"); b.F = \"a\"; b.F += Set(b); return b.F; }",
        "Proven"
    )]
    // The receiver, the array and the index are those evaluated before the
    // right-hand side assigns the variables that named them.
    [TestCase(
        "public static string M(Box b, Box c) { Contract.Requires(b != null && c != null && b != c); Contract.Ensures(Contract.Result<string>() == \"ac\"); var first = b; b.F = \"a\"; c.F = \"c\"; b.F += (b = c).F; return first.F; }",
        "Proven"
    )]
    [TestCase(
        "public static string M(Box b, Box c) { Contract.Requires(b != null && c != null && b != c); Contract.Ensures(Contract.Result<string>() == \"ac\"); b.F = \"a\"; c.F = \"c\"; b.F += (b = c).F; return c.F; }",
        "Refuted"
    )]
    [TestCase(
        "[EnforcePure] public static void M(Box c) { Contract.Requires(c != null); var x = c; x.F += (x = new Box()).F; }",
        "Refuted"
    )]
    [TestCase(
        "[DoesNotThrow] public static void M(string[] a) { Contract.Requires(a != null && a.Length == 1); string[] x = null; x[0] += (x = a)[0]; }",
        "Refuted"
    )]
    [TestCase(
        "[DoesNotThrow] public static void M(string[] a) { Contract.Requires(a != null && a.Length == 1); var i = 5; a[i] += (i = 0); }",
        "Refuted"
    )]
    // A null receiver and a bad index fault, the store is a write, and the
    // concatenation allocates.
    [TestCase("[DoesNotThrow] public static void M(Box b) { b.F += \"x\"; }", "Refuted")]
    [TestCase("[DoesNotThrow] public static void M(string[] a) { a[0] += \"x\"; }", "Refuted")]
    [TestCase("[DoesNotThrow] public static void M(string[] a) { a[^1] += \"x\"; }", "Refuted")]
    [TestCase(
        "[EnforcePure] public static void M(List<string> a) { Contract.Requires(a != null && a.Count > 0); a[^1] += \"x\"; }",
        "Refuted"
    )]
    [TestCase("[EnforcePure] public static void M(Box b) { Contract.Requires(b != null); b.F += \"x\"; }", "Refuted")]
    [TestCase("[EnforcePure] public static void M(V v) { v.F += \"x\"; }", "Proven")]
    [TestCase(
        "[ZeroAllocations] public static void M(Box b, string s, string t) { Contract.Requires(b != null && s == \"a\" && t == \"b\"); b.F = s; b.F += t; }",
        "Refuted"
    )]
    // A property or an indexer runs its getter and its setter.
    [TestCase("[EnforcePure] public static void M(Box b) { Contract.Requires(b != null); b.P += \"x\"; }", "Refuted")]
    [TestCase("[EnforcePure] public static void M(Box b) { Contract.Requires(b != null); b[0] += \"x\"; }", "Refuted")]
    [TestCase("[DoesNotThrow] public static void M(Thrower b) { Contract.Requires(b != null); b.P += \"x\"; }", "Refuted")]
    public async Task ClaimsOverMemberAppends(string members, string outcome)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(outcome);

        await CheckAsync(Types + "public sealed class C { " + members + " }\n", outcome);
    }

    // A source callee appends to a field or an element under a branch. The branch that returns null is refuted by what the
    // callee does without the append. Where the normal return needs the identity of the appended
    // text, which replay does not model, the claim stays unknown.
    [TestCase(
        "public static bool M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<bool>()); return Names.Field(true, b) != null; }",
        "Refuted"
    )]
    [TestCase(
        "public static bool M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<bool>()); return Names.Field(false, b) != null; }",
        "Unknown"
    )]
    [TestCase(
        "public static bool M(Box b) { Contract.Requires(b != null); Contract.Ensures(!Contract.Result<bool>()); return Names.Field(false, b) == null; }",
        "Unknown"
    )]
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(Contract.Result<bool>()); return Names.Element(true, s) != null; }",
        "Refuted"
    )]
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(Contract.Result<bool>()); return Names.Element(false, s) != null; }",
        "Proven"
    )]
    public async Task ACalleeAppendingUnderABranch(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(outcome);

        const string callee =
            "public static class Names { "
            + "public static string[] Field(bool n, Box b) { if (n) { return null; } b.F += \"x\"; return new string[1]; } "
            + "public static string[] Element(bool n, string s) { if (n) { return null; } var a = new string[1]; a[0] += s; return a; } }\n";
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
