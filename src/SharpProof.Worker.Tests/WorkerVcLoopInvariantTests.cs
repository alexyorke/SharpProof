using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class WorkerVcLoopInvariantTests
{
    private const string Source = """
        using SharpProof.Attributes;
        public static class Subject {
            public static int CountUp(int n) {
                Contract.Requires(n >= 0);
                Contract.Ensures(Contract.Result<int>() == n);
                var i = 0;
                while (i < n) { i++; }
                return i;
            }
            public static int CountDown(int n) {
                Contract.Requires(n >= 0);
                Contract.Ensures(Contract.Result<int>() == 0);
                var i = n;
                while (i > 0) { i--; }
                return i;
            }
            public static int Nested(int n) {
                Contract.Requires(n >= 0);
                Contract.Ensures(Contract.Result<int>() == n);
                var i = 0;
                while (i < n) {
                    var j = 0;
                    while (j < 3) { j++; }
                    i++;
                }
                return i;
            }
            public static int StepTwo(int n) {
                Contract.Requires(n >= 0);
                Contract.Ensures(Contract.Result<int>() <= n);
                var i = 0;
                while (i < n) { i += 2; }
                return i;
            }
            [DoesNotThrow]
            public static int Sum([NonNull] int[] values) {
                var total = 0;
                for (var i = 0; i < values.Length; i++) { total += values[i]; }
                return total;
            }
            [DoesNotThrow]
            public static int SumFromOne([NonNull] int[] values) {
                var total = 0;
                for (var i = 1; i <= values.Length; i++) { total += values[i]; }
                return total;
            }
            private static int s_counter;
            [ZeroAllocations]
            public static int GuardedAllocation(int n) {
                var total = 0;
                for (var i = 0; i < n; i++) {
                    if (i < 0) { total += new int[1].Length; }
                    total++;
                }
                return total;
            }
            [EnforcePure]
            public static int GuardedWrite(int n) {
                var total = 0;
                for (var i = 0; i < n; i++) {
                    if (i < 0) { s_counter = i; }
                    total++;
                }
                return total;
            }
            [ZeroAllocations]
            public static int ReachedAllocation(int n) {
                var total = 0;
                for (var i = 0; i < n; i++) {
                    if (i > 2) { total += new int[1].Length; }
                    total++;
                }
                return total;
            }
            public static int DoubleCount(int n) {
                Contract.Requires(n >= 0 && n <= 1000);
                Contract.Ensures(Contract.Result<int>() == 2 * n);
                var i = 0;
                var s = 0;
                while (i < n) { i++; s += 2; }
                return s;
            }
            public static int WrongDoubleCount(int n) {
                Contract.Requires(n >= 1 && n <= 1000);
                Contract.Ensures(Contract.Result<int>() == 2 * n + 1);
                var i = 0;
                var s = 0;
                while (i < n) { i++; s += 2; }
                return s;
            }
            public static int NeedsNoNegative(int n) {
                Contract.Ensures(Contract.Result<int>() == n);
                var i = 0;
                while (i < n) { i++; }
                return i;
            }
            [DoesNotThrow]
            public static int ReverseSum([NonNull] int[] values) {
                var total = 0;
                for (var i = values.Length - 1; i >= 0; i--) { total += values[i]; }
                return total;
            }
            [DoesNotThrow]
            public static int ReverseSumOutOfBounds([NonNull] int[] values) {
                var total = 0;
                for (var i = values.Length; i >= 0; i--) { total += values[i]; }
                return total;
            }
            [EnforcePure]
            public static int ReverseGuardedWrite(int n) {
                Contract.Requires(n >= 0);
                var total = 0;
                for (var i = n - 1; i >= 0; i--) {
                    if (i >= n) { s_counter = i; }
                    total++;
                }
                return total;
            }
            [EnforcePure]
            public static int ReverseGuardedWriteUnchecked(int n) {
                var total = 0;
                for (var i = n - 1; i >= 0; i--) {
                    if (i >= n) { s_counter = i; }
                    total++;
                }
                return total;
            }
            [EnforcePure]
            public static int ReverseReachedWrite(int n) {
                Contract.Requires(n >= 0);
                var total = 0;
                for (var i = n - 1; i >= 0; i--) {
                    if (i == n - 1) { s_counter = i; }
                    total++;
                }
                return total;
            }
            [EnforcePure]
            public static int StrictlyPositiveGuardedWrite(string name, int n) {
                Contract.Requires(name == "x" && n >= 1);
                var i = 1;
                while (i < n) {
                    if (i <= 0) { s_counter = i; }
                    i++;
                }
                return i;
            }
            [EnforcePure]
            public static int ZeroStartGuardedWrite(string name, int n) {
                Contract.Requires(name == "x" && n >= 1);
                var i = 0;
                while (i < n) {
                    if (i <= 0) { s_counter = i; }
                    i++;
                }
                return i;
            }
        }
        """;

    private static WorkerVerifyResponse? s_response;

    [OneTimeSetUp]
    public async Task Verify()
    {
        using var project = await WorkerTests.TestProject.CreateAsync(Source);
        var request = await project.CreateRequestAsync(cacheEnabled: false);
        using var worker = SharpProofWorker.Create(request.Budgets);
        s_response = await worker.VerifyAsync(request, cancellationToken: TestContext.CurrentContext.CancellationToken);
        Assert.That(s_response.Errors, Is.Empty);
    }

    [TestCase("CountUp")]
    [TestCase("CountDown")]
    [TestCase("Nested")]
    public void InductiveInvariantProvesThePostcondition(string method)
    {
        ArgumentNullException.ThrowIfNull(method);

        var claim = Claim(method);

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public void SpacerProposalProvesThePostcondition()
    {
        var claim = Claim("DoubleCount");

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public void FalseLoopPostconditionIsNotProven()
    {
        Assert.That(Claim("WrongDoubleCount").Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public void NonInductiveGuessIsNotAssumed()
    {
        Assert.That(Claim("StepTwo").Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
    }

    [Test]
    public void InductiveInvariantProvesAnEffectClaim()
    {
        var claim = Claim("Sum");

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public void OutOfBoundsLoopReadIsRefuted()
    {
        Assert.That(Claim("SumFromOne").Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
    }

    [TestCase("GuardedAllocation")]
    [TestCase("GuardedWrite")]
    public void InductiveInvariantProvesEffectSiteClaims(string method)
    {
        ArgumentNullException.ThrowIfNull(method);

        var claim = Claim(method);

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public void ReachableLoopAllocationIsRefuted()
    {
        Assert.That(Claim("ReachedAllocation").Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
    }

    [Test]
    public void FalsePostconditionAfterALoopIsRefuted()
    {
        Assert.That(Claim("NeedsNoNegative").Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
    }

    [TestCase("ReverseSum")]
    [TestCase("ReverseGuardedWrite")]
    public void ReverseLoopStrictUpperBoundInvariantProvesClaim(string method)
    {
        ArgumentNullException.ThrowIfNull(method);

        var claim = Claim(method);

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [TestCase("ReverseSumOutOfBounds")]
    [TestCase("ReverseGuardedWriteUnchecked")]
    [TestCase("ReverseReachedWrite")]
    public void ReverseLoopViolatingClaimIsRefuted(string method)
    {
        ArgumentNullException.ThrowIfNull(method);

        Assert.That(Claim(method).Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
    }

    [Test]
    public void StrictLowerBoundInvariantProvesGuardedWrite()
    {
        var claim = Claim("StrictlyPositiveGuardedWrite");

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public void ZeroStartGuardedWriteIsNotProven()
    {
        Assert.That(Claim("ZeroStartGuardedWrite").Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public void InvariantPremisesAreUsedAssumptions()
    {
        var response = s_response!;
        var callable = response.Manifest.Callables.Single(callable => callable.CallableId.Contains(".CountUp(", StringComparison.Ordinal));
        var claim = response.ClaimResults.Single(result => callable.ClaimIds.Contains(result.ClaimId));

        Assert.That(claim.Assumptions.Single().Used, Is.True);
    }

    private static WorkerClaimResult Claim(string method)
    {
        ArgumentNullException.ThrowIfNull(method);
        var response = s_response!;
        var callable = response.Manifest.Callables.Single(callable =>
            callable.CallableId.Contains("." + method + "(", StringComparison.Ordinal)
        );
        return response.ClaimResults.Single(result => callable.ClaimIds.Contains(result.ClaimId));
    }
}
