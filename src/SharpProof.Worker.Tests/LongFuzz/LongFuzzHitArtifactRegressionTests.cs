using System.Collections.Immutable;
using System.Text.Json;
using NUnit.Framework;

namespace SharpProof.Worker.Test.LongFuzz;

[TestFixture]
public sealed class LongFuzzHitArtifactRegressionTests
{
    [Test]
    public async Task DistinctFindingsWithTheSameSeedAndKindKeepTheirOwnSources()
    {
        using var output = new TempDirectory("longfuzz-hit-artifacts-");
        var previousOutput = Environment.GetEnvironmentVariable(LongFuzzSession.OutputVariable);
        try
        {
            Environment.SetEnvironmentVariable(LongFuzzSession.OutputVariable, output.FullName);
            var session = new LongFuzzSession("contract-matrix", 0, 1);
            const string firstSource = "public static class First { public static int Target() => 1; }";
            const string secondSource = "public static class Second { public static int Target() => 2; }";
            session.RecordHit(
                new LongFuzzHit("HarnessException", LongFuzzHit.Error, 56, "spec-max", "", "", "", "first failure", firstSource)
            );
            session.RecordHit(
                new LongFuzzHit("HarnessException", LongFuzzHit.Error, 56, "spec-abs", "", "", "", "second failure", secondSource)
            );

            var records = (
                await File.ReadAllLinesAsync(Path.Combine(output.FullName, "hits.jsonl"), TestContext.CurrentContext.CancellationToken)
            )
                .Select(line => JsonSerializer.Deserialize<LongFuzzHitRecord>(line)!)
                .ToImmutableArray();
            Assert.That(records, Has.Length.EqualTo(2));
            Assert.That(records[0].SourceFile, Is.Not.EqualTo(records[1].SourceFile));
            Assert.That(
                await File.ReadAllTextAsync(
                    Path.Combine(output.FullName, records[0].SourceFile),
                    TestContext.CurrentContext.CancellationToken
                ),
                Does.Contain(firstSource)
            );
            Assert.That(
                await File.ReadAllTextAsync(
                    Path.Combine(output.FullName, records[1].SourceFile),
                    TestContext.CurrentContext.CancellationToken
                ),
                Does.Contain(secondSource)
            );
        }
        finally
        {
            Environment.SetEnvironmentVariable(LongFuzzSession.OutputVariable, previousOutput);
        }
    }

    [Test]
    public async Task ReusedOutputPreservesPreviousHitAndDistinctKindsKeepTheirLegacyNames()
    {
        using var output = new TempDirectory("longfuzz-hit-artifacts-");
        var previousOutput = Environment.GetEnvironmentVariable(LongFuzzSession.OutputVariable);
        try
        {
            Environment.SetEnvironmentVariable(LongFuzzSession.OutputVariable, output.FullName);
            var firstRun = new LongFuzzSession("contract-matrix", 0, 1);
            firstRun.RecordHit(
                new LongFuzzHit("HarnessException", LongFuzzHit.Error, 56, "first", "", "", "", "", "public class FirstRun {}")
            );
            var secondRun = new LongFuzzSession("contract-matrix", 0, 1);
            secondRun.RecordHit(
                new LongFuzzHit("HarnessException", LongFuzzHit.Error, 56, "second", "", "", "", "", "public class SecondRun {}")
            );
            secondRun.RecordHit(
                new LongFuzzHit("FalseProven", LongFuzzHit.Error, 56, "third", "", "", "", "", "public class DifferentKind {}")
            );

            var records = (
                await File.ReadAllLinesAsync(Path.Combine(output.FullName, "hits.jsonl"), TestContext.CurrentContext.CancellationToken)
            )
                .Select(line => JsonSerializer.Deserialize<LongFuzzHitRecord>(line)!)
                .ToImmutableArray();
            Assert.That(records, Has.Length.EqualTo(3));
            Assert.That(records[0].SourceFile, Is.EqualTo("hits/contract-matrix-seed56-HarnessException.cs"));
            Assert.That(records[1].SourceFile, Is.EqualTo("hits/contract-matrix-seed56-HarnessException-1.cs"));
            Assert.That(records[2].SourceFile, Is.EqualTo("hits/contract-matrix-seed56-FalseProven.cs"));
            Assert.That(
                await File.ReadAllTextAsync(
                    Path.Combine(output.FullName, records[0].SourceFile),
                    TestContext.CurrentContext.CancellationToken
                ),
                Does.Contain("public class FirstRun {}")
            );
            Assert.That(
                await File.ReadAllTextAsync(
                    Path.Combine(output.FullName, records[1].SourceFile),
                    TestContext.CurrentContext.CancellationToken
                ),
                Does.Contain("public class SecondRun {}")
            );
        }
        finally
        {
            Environment.SetEnvironmentVariable(LongFuzzSession.OutputVariable, previousOutput);
        }
    }

    // The run log must be enough to reproduce a failure, without its files.
    [Test]
    public async Task TheEventLogCarriesTheSourceOfTheFirstFailuresOfEachKind()
    {
        using var output = new TempDirectory("longfuzz-hit-artifacts-");
        var previousOutput = Environment.GetEnvironmentVariable(LongFuzzSession.OutputVariable);
        try
        {
            Environment.SetEnvironmentVariable(LongFuzzSession.OutputVariable, output.FullName);
            var session = new LongFuzzSession("contract-matrix", 0, 1);
            session.RecordHit(
                new LongFuzzHit("RefutedNotObserved", LongFuzzHit.Warning, 1, "claim", "", "", "", "", "public class Warned {}")
            );
            for (var seed = 1; seed <= 4; seed++)
            {
                session.RecordHit(
                    new LongFuzzHit("FalseProven", LongFuzzHit.Error, seed, "claim", "", "", "", "", "public class Failed" + seed + " {}")
                );
            }

            var log = await File.ReadAllTextAsync(
                Path.Combine(output.FullName, "events.log"),
                TestContext.CurrentContext.CancellationToken
            );
            Assert.That(log, Does.Contain("public class Failed1 {}").And.Contain("public class Failed3 {}"));
            Assert.That(log, Does.Not.Contain("public class Failed4 {}").And.Not.Contain("public class Warned {}"));
            Assert.That(log, Does.Contain("::endgroup::"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(LongFuzzSession.OutputVariable, previousOutput);
        }
    }
}
