using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Smt;

namespace SharpProof.Worker.Test;

// A handler's named exception variable is an unconstrained reference.
// A proof about the rest of the method stands. Nothing the program does with
// the variable that depends on which object it is, its type or its identity, may
// be proven or refuted from the lowering.
[TestFixture]
public sealed class WorkerVcCaughtExceptionTests
{
    private static string Source(string body, params string[] ensures)
    {
        return "using SharpProof.Attributes; public static class Subject { public static int Target(int x) { "
            + "Contract.Requires(x == 0); "
            + string.Concat(ensures.Select(clause => "Contract.Ensures(" + clause + "); "))
            + body
            + " } }";
    }

    private static async Task<ImmutableArray<ProofOutcome>> OutcomesAsync(string source, int claims)
    {
        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: false);
        var preparation = project.Snapshot.Callables.Single();
        Assert.That(preparation.Total, Is.Not.Null, source);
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

    [Test]
    public async Task ProofAboutTheRestOfTheMethodSurvivesANamedCatchVariable()
    {
        var outcomes = await OutcomesAsync(
            Source("try { return 10 / x; } catch (System.DivideByZeroException e) { return 1; }", "Contract.Result<int>() == 1"),
            1
        );

        Assert.That(outcomes[0], Is.TypeOf<ProvenOutcome>());
    }

    [Test]
    public async Task ProofHoldsWhenTheVariableIsOnlyHandedToAnException()
    {
        var outcomes = await OutcomesAsync(
            Source(
                "try { return 10 / x; } catch (System.DivideByZeroException e) { try { throw new System.InvalidOperationException(\"x\", e); } catch (System.InvalidOperationException) { return 2; } }",
                "Contract.Result<int>() == 2"
            ),
            1
        );

        Assert.That(outcomes[0], Is.TypeOf<ProvenOutcome>());
    }

    // The thrown object is the one `ex` names, so ReferenceEquals is true. The
    // lowering does not connect the two, so it can prove neither answer, and it
    // must not prove the false one.
    [Test]
    public async Task IdentityOfTheVariableWithAThrownObjectIsNotClaimed()
    {
        var outcomes = await OutcomesAsync(
            Source(
                "var ex = new System.ArgumentException(); try { throw ex; } catch (System.ArgumentException e) { return object.ReferenceEquals(e, ex) ? 1 : 2; }",
                "Contract.Result<int>() == 1",
                "Contract.Result<int>() == 2"
            ),
            2
        );

        Assert.That(outcomes[1], Is.Not.TypeOf<ProvenOutcome>());
        Assert.That(outcomes[0], Is.Not.TypeOf<RefutedOutcome>());
        Assert.That(outcomes[1], Is.Not.TypeOf<RefutedOutcome>());
    }

    // 10 / 0 raises a DivideByZeroException, so the test is true. The lowering
    // does not know the object's type, so it proves neither answer, and it
    // must not prove the false one.
    [Test]
    public async Task TypeOfTheVariableIsNotClaimed()
    {
        var outcomes = await OutcomesAsync(
            Source(
                "try { return 10 / x; } catch (System.Exception e) { return e is System.DivideByZeroException ? 1 : 2; }",
                "Contract.Result<int>() == 1",
                "Contract.Result<int>() == 2"
            ),
            2
        );

        Assert.That(outcomes[1], Is.Not.TypeOf<ProvenOutcome>());
        Assert.That(outcomes[0], Is.Not.TypeOf<RefutedOutcome>());
        Assert.That(outcomes[1], Is.Not.TypeOf<RefutedOutcome>());
    }

    // A counterexample that runs the handler passes through the unconstrained
    // variable, so it cannot be replayed and is not reported as a refutation.
    [Test]
    public async Task CounterexampleThroughTheHandlerIsNotRefuted()
    {
        var outcomes = await OutcomesAsync(
            Source("try { return 10 / x; } catch (System.DivideByZeroException e) { return 1; }", "Contract.Result<int>() == 7"),
            1
        );

        Assert.That(outcomes[0], Is.Not.TypeOf<ProvenOutcome>());
    }

    // A thrown exception is never null, but the lowering does not record that,
    // so a null test of the variable is unknown: neither answer is proven, and
    // the answer the model cannot reach is not refuted. What holds of both
    // answers is still proven.
    [Test]
    public async Task NullTestOfTheVariableIsNotClaimed()
    {
        var outcomes = await OutcomesAsync(
            Source(
                "try { return 10 / x; } catch (System.DivideByZeroException e) { return e == null ? 1 : 0; }",
                "Contract.Result<int>() == 0",
                "Contract.Result<int>() == 1",
                "Contract.Result<int>() >= 0 && Contract.Result<int>() <= 1"
            ),
            3
        );

        Assert.That(outcomes[0], Is.Not.TypeOf<ProvenOutcome>());
        Assert.That(outcomes[1], Is.Not.TypeOf<ProvenOutcome>());
        Assert.That(outcomes[0], Is.Not.TypeOf<RefutedOutcome>());
        Assert.That(outcomes[1], Is.Not.TypeOf<RefutedOutcome>());
        Assert.That(outcomes[2], Is.TypeOf<ProvenOutcome>());
    }
}
