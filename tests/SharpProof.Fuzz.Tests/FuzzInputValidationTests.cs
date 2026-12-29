using NUnit.Framework;
using SharpProof.Fuzz;
using SharpProof.Ir;

namespace SharpProof.Fuzz.Test;

[TestFixture]
public sealed class FuzzInputValidationTests
{
    [Test]
    public void UsageExceptionPreservesCauseAndSupportsDefaultConstruction()
    {
        var cause = new InvalidOperationException("input conversion failed");
        var exception = new FuzzUsageException("invalid input", cause);

        Assert.That(exception.Message, Is.EqualTo("invalid input"));
        Assert.That(exception.InnerException, Is.SameAs(cause));
        Assert.That(new FuzzUsageException(), Is.InstanceOf<Exception>());
    }

    [Test]
    public async Task RunnerRejectsNullOptions()
    {
        await Assert.ThatAsync(
            async () => await FuzzRunner.RunAsync(null!, cancellationToken: TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<ArgumentNullException>().With.Property("ParamName").EqualTo("options")
        );
    }

    [TestCase(0)]
    [TestCase(1_000_001)]
    public async Task RunnerRejectsOutOfRangeOptions(int cases)
    {
        await Assert.ThatAsync(
            async () => await FuzzRunner.RunAsync(new(cases, 12345), cancellationToken: TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<ArgumentOutOfRangeException>().With.Property("ParamName").EqualTo("options")
        );
    }

    [Test]
    public void PartialTermGeneratorRequiresAFactory()
    {
        Assert.That(
            Assert.Throws<ArgumentNullException>(() => PartialTermSmtCaseGenerator.Create(null!, 12345))!.ParamName,
            Is.EqualTo("factory")
        );
    }

    [Test]
    public async Task PartialTermOracleRejectsInvalidPublicInputs()
    {
        var factory = new IrFactory();
        var generated = PartialTermSmtCaseGenerator.Create(factory, 12345);

        await Assert.ThatAsync(
            async () =>
                await PartialTermSmtDifferentialOracle.CompareAsync(
                    null!,
                    generated,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<ArgumentNullException>().With.Property("ParamName").EqualTo("factory")
        );
        await Assert.ThatAsync(
            async () =>
                await PartialTermSmtDifferentialOracle.CompareAsync(
                    factory,
                    null!,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<ArgumentNullException>().With.Property("ParamName").EqualTo("generated")
        );
        await Assert.ThatAsync(
            async () =>
                await PartialTermSmtDifferentialOracle.CompareAsync(
                    factory,
                    generated with
                    {
                        Formula = factory.Integer(1),
                    },
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<ArgumentException>().With.Property("ParamName").EqualTo("generated")
        );
        await Assert.ThatAsync(
            async () =>
                await PartialTermSmtDifferentialOracle.CompareAsync(
                    factory,
                    generated with
                    {
                        Scenarios = [],
                    },
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<ArgumentException>().With.Property("ParamName").EqualTo("generated")
        );
        await Assert.ThatAsync(
            async () =>
                await PartialTermSmtDifferentialOracle.CompareAsync(
                    factory,
                    generated with
                    {
                        ExpectedOutcomes = [],
                    },
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<ArgumentException>().With.Property("ParamName").EqualTo("generated")
        );
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public async Task PartialTermOracleRejectsIncompleteOrMistypedPublicAssignments(int invalidKind)
    {
        var factory = new IrFactory();
        var generated = PartialTermSmtCaseGenerator.Create(factory, 12345);
        var scenario = generated.Scenarios[0];
        var variable = scenario
            .Keys.OrderBy(item => item.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(item)) : (item.Value))
            .First();
        var wrongValue =
            factory.GetVariableInfo(variable).Type == factory.BooleanType
                ? factory.CreateIntegerValue(factory.IntegerType, 1)
                : factory.CreateBooleanValue(true);
        var invalid = invalidKind switch
        {
            0 => scenario.Remove(variable),
            1 => scenario.SetItem(variable, null!),
            _ => scenario.SetItem(variable, wrongValue),
        };

        await Assert.ThatAsync(
            async () =>
                await PartialTermSmtDifferentialOracle.CompareAsync(
                    factory,
                    generated with
                    {
                        Scenarios = generated.Scenarios.SetItem(0, invalid),
                    },
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            Throws
                .TypeOf<ArgumentException>()
                .With.Property("ParamName")
                .EqualTo("scenario")
                .And.Message.Contains(invalidKind == 0 ? "does not assign every variable" : "wrong type")
        );
    }

    [Test]
    public async Task StructuralShrinkerRejectsMissingInputs()
    {
        var factory = new IrFactory();
        var term = factory.Boolean(true);
        Func<IrTerm, CancellationToken, Task<bool>> preserve = static (_, _) => Task.FromResult(false);

        await Assert.ThatAsync(
            async () =>
                await IrStructuralShrinker.MinimizeAsync(
                    null!,
                    term,
                    preserve,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<ArgumentNullException>().With.Property("ParamName").EqualTo("factory")
        );
        await Assert.ThatAsync(
            async () =>
                await IrStructuralShrinker.MinimizeAsync(
                    factory,
                    null!,
                    preserve,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<ArgumentNullException>().With.Property("ParamName").EqualTo("term")
        );
        await Assert.ThatAsync(
            async () =>
                await IrStructuralShrinker.MinimizeAsync(
                    factory,
                    term,
                    null!,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<ArgumentNullException>().With.Property("ParamName").EqualTo("preservesMismatch")
        );
        Assert.That(
            Assert.Throws<ArgumentNullException>(() => IrStructuralShrinker.GetCandidates(null!, term))!.ParamName,
            Is.EqualTo("factory")
        );
        Assert.That(
            Assert.Throws<ArgumentNullException>(() => IrStructuralShrinker.GetCandidates(factory, null!))!.ParamName,
            Is.EqualTo("term")
        );
        Assert.That(Assert.Throws<ArgumentNullException>(() => IrStructuralShrinker.StructuralSize(null!))!.ParamName, Is.EqualTo("term"));
    }
}
