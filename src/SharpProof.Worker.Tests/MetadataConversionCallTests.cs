using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A user-defined conversion declared in another assembly, such as the string to XName conversion, is an unknown call made once
// its operand has been evaluated. It may throw (an invalid name), allocate, write, return null for a null operand and return an
// object that already exists (XName instances are shared). A claim is therefore proved only by what the body does without it,
// such as a path that never reaches it, and is never proved or refuted by what the conversion would return.
[TestFixture]
public sealed class MetadataConversionCallTests
{
    private const string Header = """
        using SharpProof.Attributes;
        using System.Xml.Linq;
        """;

    // The conversion is on a path no input takes.
    [TestCase(
        "[EnforcePure] public static int M(int x, string s) { if (x > 0) { return x; } if (x <= 0) { return 0; } XName n = s; return x; }",
        "Proven"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(int x, string s) { if (x > 0) { return x; } if (x <= 0) { return 0; } XName n = s; return x; }",
        "Proven"
    )]
    [TestCase(
        "[ZeroAllocations] public static int M(int x, XElement e) { if (x > 0) { return x; } if (x <= 0) { return 0; } return (int)e; }",
        "Proven"
    )]
    // The conversion is reached: it may do, throw and allocate anything.
    [TestCase("[DoesNotThrow] public static int M(string s) { XName n = s; return 1; }", "Unknown")]
    [TestCase("[EnforcePure] public static int M(string s) { XName n = s; return 1; }", "Unknown")]
    [TestCase("[ZeroAllocations] public static int M(string s) { XName n = s; return 1; }", "Unknown")]
    [TestCase("[DoesNotThrow] public static int M(string s) { XName n = (XName)s; return 1; }", "Unknown")]
    [TestCase("[DoesNotThrow] public static int M(XElement e) { return (int)e; }", "Unknown")]
    [TestCase("[EnforcePure] public static bool M(XElement e) { return (bool)e; }", "Unknown")]
    [TestCase("[DoesNotThrow] public static object M(XElement e) { return e.Attribute(\"name\"); }", "Unknown")]
    [TestCase("[DoesNotThrow] public static object M(XElement e, string a) { return e.Element(a); }", "Unknown")]
    // The operand is evaluated first, so the call of the operand throws before the conversion runs and nothing is claimed of it.
    [TestCase("[DoesNotThrow] public static int M(string s) { XName n = s.Trim(); return 1; }", "Unknown")]
    // What the conversion returns is unknown: null for a null operand, and an object that may already exist.
    [TestCase(
        "public static object M(string s) { XName n = s; Contract.Ensures(Contract.Result<object>() != null); return n; }",
        "Unknown"
    )]
    [TestCase(
        "public static object M(string s) { XName n = s; Contract.Ensures(Contract.Result<object>() == null); return n; }",
        "Unknown"
    )]
    [TestCase("public static bool M(XElement e) { Contract.Ensures(Contract.Result<bool>()); return (bool)e; }", "Unknown")]
    [TestCase("public static bool M(XElement e) { Contract.Ensures(!Contract.Result<bool>()); return (bool)e; }", "Unknown")]
    [TestCase("public static int M(XElement e) { Contract.Ensures(Contract.Result<int>() == 0); return (int)e; }", "Unknown")]
    [TestCase("public static int M(XElement e) { Contract.Ensures(Contract.Result<int>() > 0); return (int)e; }", "Unknown")]
    [TestCase(
        "public static bool M(XName a, string s) { Contract.Ensures(!Contract.Result<bool>()); XName b = s; return object.ReferenceEquals(a, b); }",
        "Unknown"
    )]
    [TestCase(
        "public static bool M(XName a, string s) { Contract.Ensures(Contract.Result<bool>()); XName b = s; return object.ReferenceEquals(a, b); }",
        "Unknown"
    )]
    // A branch that returns the conversion's result under a condition the claim refutes is not proved either.
    [TestCase(
        "public static object M(string s) { Contract.Ensures(Contract.Result<object>() == null); if (s == null) { return null; } XName n = s; return n; }",
        "Unknown"
    )]
    [TestCase(
        "public static object M(string s) { Contract.Ensures(Contract.Result<object>() != null); if (s == null) { return null; } XName n = s; return n; }",
        "Unknown"
    )]
    public async Task AMetadataConversionIsAnUnknownCall(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(outcome);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        using var project = await ShadowTestProject.CreateAsync(Header + "\npublic sealed class C { " + member + " }\n");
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

    // A source callee returns the conversion's result under a branch. The branch that returns null is refuted by what the callee
    // does without the conversion; the branch that converts proves and refutes nothing about the result. The tests use `is not null`: XName overloads `!=`, which would be an unknown call of its own.
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(Contract.Result<bool>()); return Names.Pick(true, s) is not null; }",
        "Refuted"
    )]
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(!Contract.Result<bool>()); return Names.Pick(true, s) is not null; }",
        "Proven"
    )]
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(Contract.Result<bool>()); return Names.Pick(false, s) is not null; }",
        "Unknown"
    )]
    [TestCase(
        "public static bool M(string s) { Contract.Ensures(!Contract.Result<bool>()); return Names.Pick(false, s) is not null; }",
        "Unknown"
    )]
    [TestCase(
        "public static bool M(string s, bool b) { Contract.Ensures(!Contract.Result<bool>()); return Names.Pick(b, s) is not null; }",
        "Unknown"
    )]
    [TestCase("[DoesNotThrow] public static bool M(string s) { return Names.Pick(true, s) is not null; }", "Proven")]
    [TestCase("[DoesNotThrow] public static bool M(string s) { return Names.Pick(false, s) is not null; }", "Unknown")]
    public async Task ACalleeReturningAConversionUnderABranchIsNotAssumedNonNull(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(outcome);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        const string callee =
            "public static class Names { public static XName Pick(bool b, string s) { if (b) { return null; } XName n = s; return n; } }\n";
        using var project = await ShadowTestProject.CreateAsync(Header + "\n" + callee + "public sealed class C { " + member + " }\n");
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
