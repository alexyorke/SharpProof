using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Fuzz;
using SharpProof.Ir;

namespace SharpProof.Fuzz.Test;

[TestFixture]
public sealed class FuzzUnsupportedScenarioTests
{
    [Test]
    public async Task PartialOracleRejectsAStringScenarioOutsideItsBooleanIntegerContract()
    {
        var factory = new IrFactory();
        var variable = factory.CreateVariable("text", factory.StringType);
        const string text = "proof";
        var formula = factory.Binary(IrBinaryOperator.Equal, factory.Variable(variable), factory.String(text));
        var scenario = ImmutableDictionary<ScopedIrId<IrVariableTag>, IrValue>.Empty.Add(variable, factory.CreateStringValue(text));
        var generated = new PartialTermSmtCase(
            formula,
            factory.Boolean(true),
            [scenario],
            [
                string.Equals(text, "proof", StringComparison.Ordinal)
                    ? PartialTermSemanticOutcome.DefinedTrue
                    : PartialTermSemanticOutcome.DefinedFalse,
            ]
        );
        Func<Task> compare = async () =>
            await PartialTermSmtDifferentialOracle.CompareAsync(
                factory,
                generated,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            );

        await Assert.ThatAsync(
            compare,
            Throws
                .TypeOf<ArgumentException>()
                .With.Property("ParamName")
                .EqualTo("value")
                .And.Message.Contains("only Boolean and integer values")
        );
    }
}
