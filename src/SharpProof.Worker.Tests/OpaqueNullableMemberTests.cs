using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class OpaqueNullableMemberTests
{
    private const string Types = """
        using SharpProof.Attributes;
        public struct Cell
        {
            public double Tag;
            public int Count;
        }
        public struct Box
        {
            public double Tag;
            public int[] Data;
        }
        """;

    [TestCase("[DoesNotThrow] public static bool M(double? value) => value.HasValue;", true)]
    [TestCase("[EnforcePure] public static bool M(double? value) => value.HasValue;", true)]
    [TestCase("[DoesNotThrow] public static double M(double? value) => value.GetValueOrDefault();", true)]
    [TestCase("[DoesNotThrow] public static double M(double? value, double fallback) => value.GetValueOrDefault(fallback);", true)]
    [TestCase("[DoesNotThrow] public static Cell M(Cell? value) => value.GetValueOrDefault();", true)]
    [TestCase("[DoesNotThrow] public static Cell M(Cell? value, Cell fallback) => value.GetValueOrDefault(fallback);", true)]
    [TestCase("[DoesNotThrow] public static bool M<T>(T? value) where T : struct => value.HasValue;", true)]
    [TestCase("[DoesNotThrow] public static double M(double? value) => value.Value;", false)]
    [TestCase("[DoesNotThrow] public static double M() { double? value = null; return value.Value; }", false)]
    [TestCase("[DoesNotThrow] public static Cell M(Cell? value) => value.Value;", false)]
    [TestCase("[DoesNotThrow] public static double M(double? value) => value.HasValue ? value.Value : 0.0;", false)]
    [TestCase("[DoesNotThrow] public static double M(double? value) => value.GetValueOrDefault(Throw()); static double Throw() => throw new System.InvalidOperationException();", false)]
    [TestCase("[DoesNotThrow] public static int M(Box? box) => box.GetValueOrDefault().Data[0];", false)]
    [TestCase(
        "public static int M(int[] a, Box? box) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 42); a[0] = 42; box.GetValueOrDefault().Data[0] = 99; return a[0]; }",
        false
    )]
    public async Task OpaqueNullableMembersPreserveSoundness(string member, bool proven)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "\npublic static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(
            response.RunStatus,
            Is.EqualTo(WorkerRunStatus.Complete),
            response.FailureReason + ": " + string.Join("; ", response.Errors.Select(static error => error.ToString()))
        );
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
