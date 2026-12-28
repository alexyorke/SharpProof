using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using SharpProof.Fuzz;
using SharpProof.Ir;
using SharpProof.Testing;

namespace SharpProof.Fuzz.Test;

[TestFixture]
public sealed class FuzzNumericCampaignRegressionTests
{
    [Test]
    public async Task NumericCampaignRetainsItsFixedSeedResults()
    {
        var summary = await FuzzRunner.RunAsync(
            new FuzzOptions(24, 12345),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var replay = await FuzzRunner.RunAsync(
            new FuzzOptions(24, 12345),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(summary.Passed, Is.True, string.Join(Environment.NewLine, summary.Failures));
        Assert.That(replay.Passed, Is.True, string.Join(Environment.NewLine, replay.Failures));

        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(summary))));
        var replayDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(replay))));

        Assert.That(digest, Has.Length.EqualTo(64));
        Assert.That(replayDigest, Is.EqualTo(digest));
    }

    [Test]
    public void GeneratedNumericFormulasAreDefinedOnTheirEntireFiniteDomain()
    {
        var seeds = Enumerable.Range(0, 256).Concat([int.MinValue, int.MaxValue]).ToArray();
        var sources = new StringBuilder();
        var replaySources = new StringBuilder();
        foreach (var seed in seeds)
        {
            var factory = new IrFactory();
            var generated = new WellSortedIrGenerator(factory, seed).NextArithmeticOrBoolean(3);
            var formula =
                generated.Term.Type == factory.BooleanType
                    ? generated.Term
                    : factory.Binary(IrBinaryOperator.Equal, generated.Term, factory.Integer(0));
            Assert.That(
                FiniteDomainSmtDifferentialOracle.TryPrepareForCampaign(
                    factory,
                    formula,
                    TestContext.CurrentContext.CancellationToken,
                    out var prepared
                ),
                Is.True,
                "seed=" + seed
            );
            Assert.That(prepared, Is.Not.Null);
            sources.Append(new IrPrinter(factory).Print(generated.Term)).Append('\n');

            var replayFactory = new IrFactory();
            var replayGenerated = new WellSortedIrGenerator(replayFactory, seed).NextArithmeticOrBoolean(3);
            replaySources.Append(new IrPrinter(replayFactory).Print(replayGenerated.Term)).Append('\n');
        }
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sources.ToString())));
        var replayDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(replaySources.ToString())));

        Assert.That(digest, Has.Length.EqualTo(64));
        Assert.That(replayDigest, Is.EqualTo(digest));
    }
}
