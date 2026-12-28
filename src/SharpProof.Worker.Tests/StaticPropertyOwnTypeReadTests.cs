using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A body in a static property's own type reads the property without admitting
// the type's initializer. The read is an unknown value, and the initializer
// runs under the entry classification of the body's root, which is the same
// type. An effectful initializer therefore keeps every claim of that root
// unknown; no claim is proved by the read alone.
[TestFixture]
public sealed class StaticPropertyOwnTypeReadTests
{
    private const string EffectfulCounter = """
        using SharpProof.Attributes;
        public static class Counter
        {
            public static int Count { get; } = Bump();
            private static int Bump() { System.Console.WriteLine(); return 1; }
            [EnforcePure] public static int Pure() => Count;
            [DoesNotThrow] public static int NoThrow() => Count;
            [ZeroAllocations] public static int NoAllocation() => Count;
            public static int Ensured(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == 1); return Count; }
        }
        """;

    [TestCase("Counter.Pure")]
    [TestCase("Counter.NoThrow")]
    [TestCase("Counter.NoAllocation")]
    [TestCase("Counter.Ensured")]
    public async Task EntryInitializationKeepsTheRootClaimUnknown(string callable)
    {
        ArgumentNullException.ThrowIfNull(callable);

        var result = await ResultAsync(EffectfulCounter, callable);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // A read from another type of an effectful initializer stays refused.
    [Test]
    public async Task AnotherTypeReadOfTheEffectfulPropertyStaysUnknown()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Counter
            {
                public static int Count { get; } = Bump();
                private static int Bump() { System.Console.WriteLine(); return 1; }
            }
            public static class Reader
            {
                [EnforcePure] public static int Read() => Counter.Count;
            }
            """;
        var result = await ResultAsync(source, "Reader.Read");

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string source, string callable)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(callable);
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(claim =>
            claim.CallableId.Contains(callable, StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
