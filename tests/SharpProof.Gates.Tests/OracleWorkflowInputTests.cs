using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class OracleWorkflowInputTests
{
    [TestCase(-1)]
    [TestCase(501)]
    public async Task PinnedOracleRejectsLimitsOutsideItsMethodUniverse(int limit)
    {
        await Assert.ThatAsync(
            async () =>
                await NativeEffectOracleGate.RunAsync(
                    RepositoryLayout.FindRoot(),
                    maximumMethods: limit,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<ArgumentOutOfRangeException>().With.Property("ParamName").EqualTo("maximumMethods")
        );
    }

    [TestCase("empty", 1)]
    [TestCase("blank", 1)]
    [TestCase("duplicate", 2)]
    [TestCase("larger-than-universe", 0)]
    public async Task OracleRejectsInvalidSelectedMethodIdentities(string selection, int universeCount)
    {
        System.ArgumentNullException.ThrowIfNull(selection);

        ImmutableArray<string> methods = selection switch
        {
            "empty" => [],
            "blank" => [" "],
            "duplicate" => ["sample", "sample"],
            _ => ["sample"],
        };
        var compilation = AnalyzerGateHost.CreateCompilation("public static class C { public static int Value() => 1; }");

        await Assert.ThatAsync(
            async () =>
                await NativeEffectOracleGate.ObserveAsync(
                    compilation,
                    methods,
                    RepositoryLayout.FindRoot(),
                    "fixture",
                    universeCount,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            Throws
                .TypeOf<ArgumentException>()
                .With.Property("ParamName")
                .EqualTo("methodIds")
                .And.Message.StartsWith("An oracle universe must have unique, nonempty method identities.")
        );
    }

    [Test]
    public async Task OracleRejectsSimultaneousContractModes()
    {
        var compilation = AnalyzerGateHost.CreateCompilation("public static class C { public static int Value() => 1; }");

        await Assert.ThatAsync(
            async () =>
                await NativeEffectOracleGate.ObserveAsync(
                    compilation,
                    ["sample"],
                    RepositoryLayout.FindRoot(),
                    "fixture",
                    1,
                    allocations: true,
                    purity: true,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            Throws
                .TypeOf<ArgumentException>()
                .With.Property("ParamName")
                .EqualTo("purity")
                .And.Message.StartsWith("An oracle run must select exactly one effect contract.")
        );
    }

    [Test]
    public async Task OracleRejectsASelectedMethodAbsentFromCompilation()
    {
        var compilation = AnalyzerGateHost.CreateCompilation("public static class C { public static int Value() => 1; }");

        await Assert.ThatAsync(
            async () =>
                await NativeEffectOracleGate.ObserveAsync(
                    compilation,
                    ["sample"],
                    RepositoryLayout.FindRoot(),
                    "fixture",
                    1,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            Throws
                .TypeOf<InvalidDataException>()
                .With.Message.EqualTo("The declared exception probes do not equal the selected corpus universe.")
        );
    }
}
