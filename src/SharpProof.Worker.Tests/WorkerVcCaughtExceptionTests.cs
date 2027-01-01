using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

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

    [Test]
    public async Task CounterexampleThroughTheHandlerIsNotRefuted()
    {
        var outcomes = await OutcomesAsync(
            Source("try { return 10 / x; } catch (System.DivideByZeroException e) { return 1; }", "Contract.Result<int>() == 7"),
            1
        );

        Assert.That(outcomes[0], Is.Not.TypeOf<ProvenOutcome>());
    }

    [TestCase("catch (System.Exception e) when (e != null) { return 1; } catch { return 2; }", 1, true)]
    [TestCase("catch (System.Exception e) when (e != null) { return 1; } catch { return 2; }", 2, false)]
    [TestCase("catch (System.Exception e) { var saved = e; e = null; return saved != null && e == null ? 2 : 1; }", 2, true)]
    [TestCase("catch (System.Exception e) { e = null; return e != null ? 1 : 2; }", 1, false)]
    public async Task NonNullEvidenceFollowsTheCaughtValueThroughFiltersAndCopies(string handler, int claimed, bool valid)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var body = "try { return 10 / x; } " + handler;
        using var project = await ShadowTestProject.CreateAsync(Source(body, $"Contract.Result<int>() == {claimed}"));
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.DeclaredClaims().Single();
        Assert.That(claim.Outcome, valid ? Is.EqualTo(WorkerClaimOutcome.Proven) : Is.Not.EqualTo(WorkerClaimOutcome.Proven),
            claim.Reason.ToString());
        Assert.That(claim.Vacuity, Is.EqualTo(WorkerVacuityKind.None));
    }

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

        Assert.That(outcomes[0], Is.TypeOf<ProvenOutcome>());
        Assert.That(outcomes[1], Is.Not.TypeOf<ProvenOutcome>());
        Assert.That(outcomes[0], Is.Not.TypeOf<RefutedOutcome>());
        Assert.That(outcomes[1], Is.Not.TypeOf<RefutedOutcome>());
        Assert.That(outcomes[2], Is.TypeOf<ProvenOutcome>());
    }
}
