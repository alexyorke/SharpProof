using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A member of a struct with a primary constructor reads the parameter from the struct's own storage, which a copy of the
// struct carries. The read is an unconstrained value, as in a class, and two reads are not related, whether they are of
// one struct or of its copies. A proof holds for every value; a claim that is true only for some is Unknown, never
// Refuted, because a counterexample that consumes the value cannot be replayed.
[TestFixture]
public sealed class StructPrimaryParameterTests
{
    private const string Dep = "public sealed class Dep { public int Value; } ";

    // The member is the verified method.
    [TestCase(
        "public readonly struct Box(int? value) { public int Flag() { Contract.Ensures(Contract.Result<int>() >= 0 && Contract.Result<int>() <= 1); return value.HasValue ? 1 : 0; } }",
        "Proven"
    )]
    [TestCase(
        "public struct Box(int? value) { public int Read() { Contract.Ensures(Contract.Result<int>() == 5); return value ?? 5; } }",
        "Unknown"
    )]
    [TestCase(
        "public sealed class Box(int? value) { public int Read() { Contract.Ensures(Contract.Result<int>() == 0); return value ?? 0; } }",
        "Unknown"
    )]
    [TestCase(
        "public sealed class Box(byte[] data) { public int Read() { Contract.Ensures(Contract.Result<int>() >= 0); return data.Length; } }",
        "Proven"
    )]
    [TestCase(
        "public sealed class Box(double factor) { public bool Read() { Contract.Ensures(Contract.Result<bool>()); return factor == 0; } }",
        "Unknown"
    )]
    [TestCase(
        "public sealed class Box(double factor) { public bool Read() { Contract.Ensures(Contract.Result<bool>()); return factor == factor; } }",
        "Unknown"
    )]
    [TestCase(
        "public sealed class Box(int[] data) { public int Read(int[] other) { Contract.Requires(other != null && other.Length == 1 && other[0] == 0); Contract.Ensures(Contract.Result<int>() == 0); data[0] = 1; return other[0]; } }",
        "Unknown"
    )]
    [TestCase(
        "public sealed class Box(int[] data) { public uint Read(uint[] other) { Contract.Requires(other != null && other.Length == 1 && other[0] == 0U); Contract.Ensures(Contract.Result<uint>() == 0U); data[0] = 1; return other[0]; } }",
        "Unknown"
    )]
    [TestCase(
        "public sealed class Box<T>(T value) { public int Flag() { Contract.Ensures(Contract.Result<int>() >= 0 && Contract.Result<int>() <= 1); return value is null ? 0 : 1; } }",
        "Proven"
    )]
    [TestCase(
        "public sealed class Box<T>(T value) { public int Flag() { Contract.Ensures(Contract.Result<int>() == 1); return value is null ? 0 : 1; } }",
        "Unknown"
    )]
    [TestCase(
        "public readonly struct Box<T>(T value) where T : class { public int Flag() { Contract.Ensures(Contract.Result<int>() == 1); return value != null ? 1 : 0; } }",
        "Unknown"
    )]
    [TestCase(
        "public struct Box(Dep dep, int limit) { public int Seven() { Contract.Ensures(Contract.Result<int>() == 7); return limit > 0 ? 7 : 7; } }",
        "Proven"
    )]
    [TestCase(
        "public readonly struct Box(Dep dep, int limit) { public int Seven() { Contract.Ensures(Contract.Result<int>() == 7); return limit > 0 ? 7 : 7; } }",
        "Proven"
    )]
    [TestCase(
        "public struct Box(Dep dep, int limit) { public int Flag() { Contract.Ensures(Contract.Result<int>() >= 0 && Contract.Result<int>() <= 1); return dep == null ? 1 : 0; } }",
        "Proven"
    )]
    [TestCase(
        "public struct Box(Dep dep, int limit) { public int Flag() { Contract.Ensures(Contract.Result<int>() == 0); return dep == null ? 1 : 0; } }",
        "Unknown"
    )]
    [TestCase(
        "public struct Box(Dep dep, int limit) { public int Read() { Contract.Ensures(Contract.Result<int>() == 5); return limit; } }",
        "Unknown"
    )]
    [TestCase(
        "public struct Box(Dep dep, int limit) { public int Reduce(int x) { Contract.Ensures(Contract.Result<int>() == x); return limit - limit + x; } }",
        "Unknown"
    )]
    [TestCase(
        "public struct Box(Dep dep, int limit) { public int Value() { Contract.Ensures(Contract.Result<int>() >= 0 || Contract.Result<int>() < 0); return dep.Value; } }",
        "Proven"
    )]
    [TestCase(
        "public struct Box(string name) { public int Len() { Contract.Ensures(Contract.Result<int>() >= 0); return name.Length; } }",
        "Proven"
    )]
    [TestCase(
        "public struct Box(string name) { public int Len() { Contract.Ensures(Contract.Result<int>() == 3); return name.Length; } }",
        "Unknown"
    )]
    [TestCase(
        "public struct Box<T>(Dep dep, T value) { public int Value() { Contract.Ensures(Contract.Result<int>() >= 0 || Contract.Result<int>() < 0); return dep.Value; } }",
        "Proven"
    )]
    // A struct and its copy carry one value, which the model does not know: the claim is true at run time and is not refuted.
    [TestCase(
        "public struct Box(int limit) { public int Limit() { return limit; } public bool Same() { Contract.Ensures(Contract.Result<bool>()); var copy = this; return copy.Limit() == Limit(); } }",
        "Unknown"
    )]
    public async Task AMemberReadsAStructPrimaryParameterAsAnUnconstrainedValue(string box, string outcome)
    {
        var claim = await VerifyAsync(box);

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    // A caller of a readonly struct's member. The callee's read is an unconstrained value in the caller as well, including a
    // reference that the member returns under a branch, which the worker cannot replay: the run still completes.
    [TestCase("int Target(Box box) { Contract.Ensures(Contract.Result<int>() == 7); return box.Seven(); }", "Proven")]
    [TestCase("int Target(Box box, int x) { Contract.Ensures(Contract.Result<int>() == x); return box.Clamp(x); }", "Unknown")]
    [TestCase(
        "int Target(Box box, int x) { Contract.Ensures(Contract.Result<int>() == x); return box.Clamp(x) - box.Clamp(x) + x; }",
        "Unknown"
    )]
    [TestCase(
        "int Target(Box box, bool f) { Contract.Ensures(Contract.Result<int>() != 12345); var d = f ? box.Get() : null; return d == null ? 0 : d.Value; }",
        "Unknown"
    )]
    [TestCase(
        "int Target(Box box, bool f) { Contract.Ensures(Contract.Result<int>() >= 0); var d = f ? box.Get() : null; return d == null ? 0 : 1; }",
        "Proven"
    )]
    public async Task ACallerOfAReadonlyStructMemberDoesNotKnowTheCapturedValue(string target, string outcome)
    {
        var claim = await VerifyAsync(
            "public readonly struct Box(Dep dep, int limit) { public int Seven() { return limit > 0 ? 7 : 7; } "
                + "public int Clamp(int x) { return x < limit ? x : limit; } public Dep Get() { return dep; } } "
                + "public static class Subject { public static "
                + target
                + " }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var project = await ShadowTestProject.CreateAsync("using SharpProof.Attributes; " + Dep + source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.Postcondition);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
