using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class CombinedTypePatternTests
{
    private const string Types =
        "using SharpProof.Attributes;\n"
        + "public class Animal { }\n"
        + "public sealed class Dog : Animal { }\n"
        + "public sealed class Cat : Animal { }\n";

    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); object o = new Dog(); return o is Dog or Cat ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); object o = new Cat(); return o is Dog or Cat ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); object o = new Animal(); return o is Dog or Cat ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); object o = new Animal(); return o is not (Dog or Cat) ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); object o = new Dog(); return o is Animal and not Cat ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); object o = new Cat(); return o is Animal and not Cat ? 1 : 0; }"
    )]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); object o = 5; return o is int or long ? 1 : 0; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 5); object o = 5; return o is int n and > 0 ? n : 0; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); object o = 5L; return o is int n and > 0 ? n : 0; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); object o = null; return o is int n and > 0 ? n : 0; }")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); object o = new Dog(); return o is Animal a and not Cat && a == o ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); object o = 5; return o is long or System.DayOfWeek ? 1 : 0; }"
    )]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); object o = null; return o is null or Dog ? 1 : 0; }")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); object o = null; return o is not null and Dog ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); object o = null; return o is not (Dog or Cat) ? 1 : 0; }"
    )]
    public async Task AnAllocatedObjectDecidesTheClaim(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); object o = new Animal(); return o is Dog or Cat ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); object o = new Dog(); return o is not (Dog or Cat) ? 1 : 0; }"
    )]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); object o = null; return o is Dog or Cat ? 1 : 0; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 5); object o = 5L; return o is int n and > 0 ? n : 0; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); object o = null; return o is int n and > 0 ? n : 0; }")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); object o = new Cat(); return o is Animal a and not Cat && a == o ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); object o = 5; return o is long or System.DayOfWeek ? 1 : 0; }"
    )]
    public async Task AnAllocatedObjectRefutesTheOtherClaim(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase("public static int M(object o) { Contract.Ensures(Contract.Result<int>() == 1); return o is Dog or Cat ? 1 : 0; }")]
    [TestCase("public static int M(object o) { Contract.Ensures(Contract.Result<int>() == 1); return o is null or Dog ? 1 : 0; }")]
    [TestCase("public static int M(object o) { Contract.Ensures(Contract.Result<int>() == 1); return o is not (int or long) ? 1 : 0; }")]
    public async Task AParameterHasNoKnownTypeSoTheClaimIsNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "public sealed class C { " + member + " }\n");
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
