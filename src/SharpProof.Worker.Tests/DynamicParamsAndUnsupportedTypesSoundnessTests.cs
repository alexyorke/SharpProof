using System.Linq;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class DynamicParamsAndUnsupportedTypesSoundnessTests
{
    [TestCase("[EnforcePure] public static (long, object) Target(int a, string s) => (a, s);", "proven")]
    [TestCase("[DoesNotThrow] public static (long, object) Target(int a, string s) => (a, s);", "proven")]
    [TestCase("[ZeroAllocations] public static (long, object) Target(int a, string s) => (a, s);", "proven")]
    [TestCase("[ZeroAllocations] public static (object, int) Target(int a, int b) => (a, b);", "refuted")]
    [TestCase("[ZeroAllocations] public static (dynamic, int) Target(int a, int b) => (a, b);", "refuted")]
    [TestCase("[ZeroAllocations] public static dynamic Target(double x) => x;", "unknown")]
    [TestCase("[DoesNotThrow] public static (byte, int) Target((int, int) pair) => checked(((byte, int))pair);", "unknown")]
    [TestCase("[DoesNotThrow] public static (int, int) Target((int, object) pair) => ((int, int))pair;", "unknown")]
    [TestCase("[EnforcePure] public static bool Target(dynamic d) => d is null;", "proven")]
    [TestCase("[DoesNotThrow] public static bool Target(dynamic d) => d is not null;", "proven")]
    [TestCase("[ZeroAllocations] public static bool Target(dynamic d) => d is null;", "proven")]
    [TestCase("[EnforcePure] public static void Target(string[] items) { Contract.Requires(items != null && items.Length > 0); object[] view = items; view[0] = \"x\"; }", "unknown")]
    [TestCase("[DoesNotThrow] public static int Target(int[][] rows) { Contract.Requires(rows != null); return rows.Length; }", "proven")]
    public async Task StaticTargetVerifiesSoundly(string member, string expected)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(expected);

        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public static class Subject { " + member + " }"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        var result = response.ClaimResults.Single();
        var actual = result.Outcome switch
        {
            WorkerClaimOutcome.Proven => "proven",
            WorkerClaimOutcome.Refuted => "refuted",
            _ => "unknown",
        };
        Assert.That(actual, Is.EqualTo(expected), result.Reason.ToString());
    }

    [Test]
    public async Task CovariantArrayStoreDoesNotFalselyProveDoesNotThrow()
    {
        using var project = await ShadowTestProject.CreateAsync(
            """
            using SharpProof.Attributes;
            public static class Subject
            {
                [DoesNotThrow]
                public static void Target(string[] items, object value)
                {
                    Contract.Requires(items != null && items.Length > 0);
                    object[] view = items;
                    view[0] = value;
                }
            }
            """
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        Assert.That(response.ClaimResults.Single().Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public async Task InstanceJaggedFieldWriteIsRefutedUnderEnforcePure()
    {
        using var project = await ShadowTestProject.CreateAsync(
            """
            using SharpProof.Attributes;
            public sealed class Subject
            {
                private int[][]? _rows;

                [EnforcePure]
                public void Target(int[][]? rows)
                {
                    _rows = rows;
                }
            }
            """
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        var result = response.ClaimResults.Single();
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }
}
