using Goal = SharpProof.Smt.Goal;

namespace SharpProof.Smt.Test;

[TestFixture]
public sealed class EntryRuntimeTypeViewTests
{
    // An entry object seen through a base type keeps the derived runtime type
    // the counterexample names only when that type converts to the view.
    [TestCase(true)]
    [TestCase(false)]
    public async Task ACounterexampleRuntimeTypeMustAdmitTheView(bool converts)
    {
        var factory = new IrFactory();
        var view = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Base");
        var derived = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Derived");
        factory.RegisterRuntimeType(derived);
        factory.RegisterRuntimeConversion(derived, view, converts);
        var entry = factory.CreateVariable("entry", view);
        var query = new VerificationQuery(
            factory,
            [],
            new Goal(
                factory,
                factory.Unary(IrUnaryOperator.Not, factory.TypeTest(factory.Variable(entry), derived, exact: true)),
                ProofDiagnosticKind.Postcondition,
                new SourceLocationId(0)
            ),
            [entry]
        );
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());

        var outcome = await new ProofKernel(session).VerifyAsync(query, TestContext.CurrentContext.CancellationToken);

        if (converts)
        {
            Assert.That(outcome, Is.TypeOf<RefutedOutcome>(), outcome.ToString());
            var state = (IrObjectState)((RefutedOutcome)outcome).Model.Assignments[entry].Reference!;
            Assert.That(state.RuntimeType, Is.EqualTo(derived));
        }
        else
        {
            Assert.That(outcome, Is.Not.TypeOf<RefutedOutcome>(), outcome.ToString());
        }
    }
}
