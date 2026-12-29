using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Smt.Test;

[TestFixture]
public sealed class CertifiedSequenceAliasTests
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task SequenceToNominalViewAliasRequiresCertifiedRuntimeConversion(bool certified)
    {
        var factory = new IrFactory();
        var sequenceType = factory.GetOrCreateSequenceType(factory.CreateIdentity(), factory.ObjectType, "T[]");
        var viewType = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "IEnumerable<T>");
        factory.RegisterInterfaceReferenceType(viewType);
        if (certified)
        {
            factory.RegisterRuntimeType(sequenceType);
            factory.RegisterRuntimeConversion(sequenceType, viewType, converts: true);
        }

        var arrayVar = factory.CreateVariable("array", sequenceType);
        var viewVar = factory.CreateVariable("view", viewType);
        var arrayTerm = factory.Variable(arrayVar);
        var viewTerm = factory.Variable(viewVar);
        var nonNull = factory.Binary(IrBinaryOperator.NotEqual, arrayTerm, factory.Null(sequenceType));
        var widened = factory.Cast(viewType, factory.Cast(factory.ObjectType, arrayTerm));
        var alias = factory.Binary(IrBinaryOperator.Equal, viewTerm, widened);
        var query = new VerificationQuery(
            factory,
            [
                new Assumption(factory, nonNull, new LoweredJustification(factory.CreateOperation())),
                new Assumption(factory, alias, new LoweredJustification(factory.CreateOperation())),
            ],
            new Goal(factory, factory.Boolean(false), ProofDiagnosticKind.Postcondition, new SourceLocationId(0)),
            [arrayVar, viewVar]
        );

        using var backend = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var outcome = await new ProofKernel(backend).VerifyAsync(query, TestContext.CurrentContext.CancellationToken);

        Assert.That(outcome, certified ? Is.TypeOf<RefutedOutcome>() : Is.TypeOf<UnknownOutcome>(), outcome.ToString());
    }
}
