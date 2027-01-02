using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class AutoPropertyEffectRegressionTests
{
    [Test]
    public async Task AutoPropertyReadsRemainProvableForEffectContracts()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            """
            #nullable enable
            using SharpProof.Attributes;

            public sealed class Dto
            {
                public int Age { get; set; }
                public static int Count { get; set; }
            }

            public static class Sample
            {
                [EnforcePure]
                public static int Read(Dto value) => value.Age;

                [DoesNotThrow]
                public static int NoThrow() => Dto.Count;

                [ZeroAllocations]
                public static int NoAllocation() => Dto.Count;
            }
            """,
            "effects",
            []
        );

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task AFieldGetterWithABodyKeepsItsEffects()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            """
            using SharpProof.Attributes;

            public sealed class Dto
            {
                private static int s_reads;
                public int Age { get { s_reads++; return field; } set; }
                public string Name => field ??= string.Concat(System.Linq.Enumerable.Select(new[] { 1 }, item => (s_reads++).ToString()));
            }

            public static class Sample
            {
                [EnforcePure]
                public static int Read(Dto value) => value.Age;

                [EnforcePure]
                public static string Unexpanded(Dto value) => value.Name;
            }
            """,
            "effects",
            []
        );

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Id), Is.EqualTo(["SP0002", "SP0002"]));
    }

    [Test]
    public async Task FieldBackedSemiAutoPropertyAccessorsAreAnalyzedDirectly()
    {
        var factory = new RecordingSessionFactory();
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            """
            using SharpProof.Attributes;

            public sealed class Dto
            {
                public int Age { [EnforcePure, ZeroAllocations, DoesNotThrow] get; set { field = value; } }
                public int Limit { [EnforcePure] get; init { field = value; } }
                public static int Count { [ZeroAllocations, DoesNotThrow] get; set { field = value; } }
            }
            """,
            "effects",
            ["SP0002", "SP0045", "SP0046", "SP0047"],
            new SharpProofAnalyzer(factory)
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(factory.Outcomes["get_Age"], Is.EqualTo(AnalyzerSemanticOutcome.Unknown));
            Assert.That(factory.Outcomes["get_Limit"], Is.EqualTo(AnalyzerSemanticOutcome.Unknown));
            Assert.That(factory.Outcomes["get_Count"], Is.EqualTo(AnalyzerSemanticOutcome.Unknown));
        }
    }

    [TestCase("public int Age { get { return field; } [EnforcePure] set; }", "set_Age")]
    [TestCase("public int Id { get => field; [EnforcePure] init; }", "set_Id")]
    [TestCase("public static int Count { get { return field; } [EnforcePure] set; }", "set_Count")]
    public async Task FieldBackedSemiAutoPropertyMutatingAccessorsReportPurityViolation(string property, string accessorName)
    {
        var factory = new RecordingSessionFactory();
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public sealed class Dto { " + property + " }",
            "effects",
            ["SP0002", "SP0047"],
            new SharpProofAnalyzer(factory)
        );

        using (Assert.EnterMultipleScope())
        {
            AnalyzerTestHost.AssertIds(diagnostics, ["SP0002"]);
            Assert.That(factory.Outcomes[accessorName], Is.EqualTo(AnalyzerSemanticOutcome.Unknown));
        }
    }

    [Test]
    public async Task FieldBackedSemiAutoPropertyGetterRetainsEntryInitializationGuard()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            """
            using SharpProof.Attributes;

            public sealed class Dto
            {
                static Dto() { System.Console.WriteLine(); }
                public int Age { [ZeroAllocations] get; set { field = value; } }
            }
            """,
            "effects",
            ["SP0045", "SP0047"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, ["SP0047"]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "Advisory:EntryInitialization:TypeInitializer");
    }

    [Test]
    public async Task UnsupportedSemicolonPropertyAccessorStillAbstains()
    {
        var factory = new RecordingSessionFactory();
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            """
            using SharpProof.Attributes;

            public sealed class InvalidDto
            {
                public ref int Value { [EnforcePure] get; }
            }
            """,
            "effects",
            ["SP0002", "SP0047"],
            new SharpProofAnalyzer(factory),
            allowCompilationErrors: true
        );

        using (Assert.EnterMultipleScope())
        {
            AnalyzerTestHost.AssertIds(diagnostics, ["SP0047"]);
            AnalyzerTestHost.AssertMessageContains(diagnostics[0], "Advisory:UnsupportedCallable");
            Assert.That(factory.Outcomes["get_Value"], Is.EqualTo(AnalyzerSemanticOutcome.Abstained));
        }
    }
}
