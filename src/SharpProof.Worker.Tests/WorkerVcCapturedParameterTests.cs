using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Smt;

namespace SharpProof.Worker.Test;

// A member's read of a primary constructor's captured parameter is an unconstrained value. A proof about what the
// method does with it holds for every value, and an answer that depends on which value it is is neither proven nor refuted.
[TestFixture]
public sealed class WorkerVcCapturedParameterTests
{
    private const string Box =
        "public sealed class Dep { public int Value; } "
        + "public sealed class Box(Dep dep, int limit) { "
        + "public int Flag() { return dep == null ? 1 : 0; } "
        + "public int Clamp(int x) { return x < limit ? x : limit; } "
        + "public int Seven() { return limit > 0 ? 7 : 7; } "
        + "public int Reduce(int x) { return limit - limit + x; } }";

    private static string Source(string target)
    {
        return "using SharpProof.Attributes; " + Box + " public static class Subject { public static " + target + " }";
    }

    private static async Task<ImmutableArray<ProofOutcome>> OutcomesAsync(string source, int claims)
    {
        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: false);
        var preparation = project.Snapshot.Callables.Single(callable => callable.Total != null);
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                PassiveCallableArtifactAdapter.Enroll(preparation)!,
                out var plan,
                out var failure,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            failure.ToString()
        );
        using var solver = new PassiveCallableSolver(plan!);
        var outcomes = ImmutableArray.CreateBuilder<ProofOutcome>();
        for (var ordinal = 0; ordinal < claims; ordinal++)
        {
            outcomes.Add(
                (await solver.VerifyEnsuresAsync(ordinal, cancellationToken: TestContext.CurrentContext.CancellationToken)).Outcome!
            );
        }
        return outcomes.ToImmutable();
    }

    private static string Target(string call, params string[] ensures)
    {
        return "int Target(Box box, int x) { Contract.Requires(box != null); "
            + string.Concat(ensures.Select(clause => "Contract.Ensures(" + clause + "); "))
            + "return "
            + call
            + "; }";
    }

    // Both branches return 7, whatever the limit is.
    [Test]
    public async Task ProofThatHoldsForEveryValueOfTheParameterIsProven()
    {
        var outcomes = await OutcomesAsync(Source(Target("box.Seven()", "Contract.Result<int>() == 7")), 1);

        Assert.That(outcomes[0], Is.TypeOf<ProvenOutcome>());
    }

    [Test]
    public async Task ProofThatHoldsForBothAnswersOfANullTestIsProven()
    {
        var outcomes = await OutcomesAsync(Source(Target("box.Flag()", "Contract.Result<int>() >= 0 && Contract.Result<int>() <= 1")), 1);

        Assert.That(outcomes[0], Is.TypeOf<ProvenOutcome>());
    }

    // Either answer of the null test is possible, so neither is proven, and the one that holds for
    // the storage this run has is not refuted either: the lowering does not know which it is.
    [Test]
    public async Task AnswerThatDependsOnTheNullTestIsNeitherProvenNorRefuted()
    {
        var outcomes = await OutcomesAsync(Source(Target("box.Flag()", "Contract.Result<int>() == 0", "Contract.Result<int>() == 1")), 2);

        Assert.That(outcomes[0], Is.Not.TypeOf<ProvenOutcome>());
        Assert.That(outcomes[1], Is.Not.TypeOf<ProvenOutcome>());
        Assert.That(outcomes[0], Is.Not.TypeOf<RefutedOutcome>());
        Assert.That(outcomes[1], Is.Not.TypeOf<RefutedOutcome>());
    }

    // The clamp equals x only when the limit is above it, which the lowering cannot decide. It reads the limit
    // twice and relates the two reads in no way, so it does not even prove the clamp is at most x.
    [Test]
    public async Task ClaimThatNeedsTheLimitIsNotProvenOrRefuted()
    {
        var outcomes = await OutcomesAsync(Source(Target("box.Clamp(x)", "Contract.Result<int>() == x")), 1);

        Assert.That(outcomes[0], Is.Not.TypeOf<ProvenOutcome>());
        Assert.That(outcomes[0], Is.Not.TypeOf<RefutedOutcome>());
    }

    // Two reads of one parameter are not related by the lowering: limit - limit is not known to be zero.
    [Test]
    public async Task TwoReadsOfOneParameterAreNotClaimedEqual()
    {
        var outcomes = await OutcomesAsync(Source(Target("box.Reduce(x)", "Contract.Result<int>() == x")), 1);

        Assert.That(outcomes[0], Is.Not.TypeOf<ProvenOutcome>());
        Assert.That(outcomes[0], Is.Not.TypeOf<RefutedOutcome>());
    }
}
