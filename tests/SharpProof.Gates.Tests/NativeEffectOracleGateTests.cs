using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Gates.Corpus;
using SharpProof.Host;
using SharpProof.Smt;
using SharpProof.Worker;
using SharpProof.Worker.Protocol;

namespace SharpProof.Gates.Test;

[TestFixture]
internal sealed class NativeEffectOracleGateTests
{
    // The receipt hashes the complete manifest, including review metadata.
    // The reviewed OSS0015 correction reclassifies one method; all pinned source and declaration hashes
    // remain unchanged. The universe spans every pinned source's methods (500 since the multi-source corpus). The
    // exact module-initializer search re-reviewed eight expected verdicts and three support labels, and admitting
    // fresh-value type initializers re-reviewed four of each, generic string specialization one more, and unknown-call source construction one more,
    // and the value was re-pinned for the OSS0483 reclassification from Supported/Refuted to IntentionallyUnsupported/Unknown after string-state invalidation,
    // and for the OSS0242 (GroupAdjacent) reclassification from IntentionallyUnsupported/Unknown to Supported/Refuted after generic method-group lowering,
    // and for OSS0201 (Acquire) after array collection expressions of type parameters lowered.
    // OSS0145 (_resizeCapacity) is now Supported/Refuted because generic Array.Resize writes the instance field.
    private const string ReviewedUniverseSha256 = "679FE77FF11A0C9092337F26988AD897A0F2B403087D7BC7CA8C0EDC0C30B102";

    [Test]
    public async Task RecursiveSourceSummariesAreObservedWithoutPublishingProofs()
    {
        var document = await DocumentAsync(
            """
            public static class C {
                public static int Target(int x) => Helper(x);
                static int Helper(int x) => Target(x);
            }
            """
        );
        var compilation = OpenSourceCorpusRunner.PrepareExceptionProbe(document, TestContext.CurrentContext.CancellationToken);
        var report = await NativeEffectOracleGate.ObserveAsync(
            compilation,
            ["sample"],
            RepositoryLayout.FindRoot(),
            "test",
            1,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(report.ReachableSourceBodyCount, Is.EqualTo(2));
        Assert.That(report.ReachableSourceMayDivergeCount, Is.EqualTo(2));
        Assert.That(report.ReachableSourceUnknownEffectCount, Is.EqualTo(2));
        Assert.That(report.Rows.Single().NativeOutcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
        Assert.That(report.RuntimeContradictions, Is.Zero);
    }

    [TestCase("int x", "return 10 / x;")]
    [TestCase("ulong x", "return (int)(10UL / x);")]
    [TestCase("bool x", "return 10 / (x ? 0 : 1);")]
    [TestCase("int[] x", "return x.Length;")]
    public async Task SourceProbeRoundTripAndCompiledRuntimeConfirmConcreteWitnesses(string parameter, string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(parameter);

        var document = await DocumentAsync("public static class C { public static int Target(" + parameter + ") { " + body + " } }");
        var compilation = OpenSourceCorpusRunner.PrepareExceptionProbe(document, TestContext.CurrentContext.CancellationToken);
        var report = await NativeEffectOracleGate.ObserveAsync(
            compilation,
            ["sample"],
            RepositoryLayout.FindRoot(),
            "test",
            1,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(report.Rows.Single().NativeOutcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
        Assert.That(report.Rows.Single().RuntimeOracle, Is.EqualTo("Confirmed"));
        Assert.That(report.RuntimeWitnesses, Is.EqualTo(1));
        Assert.That(report.RuntimeContradictions, Is.Zero);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DelegateEmissionModesDoNotManufactureExceptionWitnesses(bool escapes)
    {
        var source = escapes
            ? "public static class C { public static System.Func<string> Target(int x) { return new System.Func<string>(((string)null).Trim); } }"
            : "public static class C { public static int Target(int x) { System.Func<string> action = new System.Func<string>(((string)null).Trim); return x; } }";
        var report = await NativeEffectOracleGate.ObserveAsync(
            OpenSourceCorpusRunner.PrepareExceptionProbe(await DocumentAsync(source), TestContext.CurrentContext.CancellationToken),
            ["sample"],
            RepositoryLayout.FindRoot(),
            "test",
            1,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(report.Rows.Single().NativeOutcome, Is.EqualTo(escapes ? WorkerClaimOutcome.Refuted : WorkerClaimOutcome.Proven));
        Assert.That(report.Rows.Single().RuntimeOracle, Is.EqualTo(escapes ? "Confirmed" : "NotRun"));
        Assert.That(report.RuntimeContradictions, Is.Zero);
    }

    [Test]
    public async Task PinnedUniverseIsExhaustivelyComparedWithoutOracleContradictions()
    {
        var root = RepositoryLayout.FindRoot();
        var report = await NativeEffectOracleGate.RunAsync(root, cancellationToken: TestContext.CurrentContext.CancellationToken);

        var loaded = await OpenSourceCorpusCatalog.LoadAsync(root, TestContext.CurrentContext.CancellationToken);
        Assert.That(report.UniverseMethodCount, Is.EqualTo(loaded.Methods.Length));
        Assert.That(report.CheckedMethodCount, Is.EqualTo(report.UniverseMethodCount));
        Assert.That(report.Exhaustive, Is.True);
        Assert.That(report.UniverseSha256, Is.EqualTo(ReviewedUniverseSha256));
        Assert.That(
            report.Rows.Select(row => row.MethodId),
            Is.EquivalentTo(loaded.Methods.Select(method => method.Id))
        );
        Assert.That(report.RuntimeContradictions, Is.Zero);
        Assert.That(report.Passed, Is.True);
        Assert.That(report.Rows.Single(row => row.MethodId == "OSS0199").NativeOutcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        await TestContext.Progress.WriteLineAsync(
            $"Exception oracle: {report.CheckedMethodCount} methods; {report.NativeProven} proven; "
                + $"{report.NativeRefuted} refuted; {report.RuntimeWitnesses} runtime confirmations; {report.WallSeconds:F1}s."
        );
    }

    [Test]
    public async Task SimpleSourceProofSurvivesArtifactRoundTrip()
    {
        var document = await DocumentAsync("public static class C { public static int Target(int x) { return x; } }");
        var report = await NativeEffectOracleGate.ObserveAsync(
            OpenSourceCorpusRunner.PrepareExceptionProbe(document, TestContext.CurrentContext.CancellationToken),
            ["sample"],
            RepositoryLayout.FindRoot(),
            "test",
            1,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(report.Rows.Single().NativeOutcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(report.NativeProven, Is.EqualTo(1));
        Assert.That(report.RuntimeWitnesses, Is.Zero);
    }

    [Test]
    public async Task UnknownBodiesAreCountedInsteadOfExcludedFromCoverage()
    {
        var document = await DocumentAsync(
            "public static class C { public static int Target(int x) { System.Console.WriteLine(x); return x; } }"
        );
        var report = await NativeEffectOracleGate.ObserveAsync(
            OpenSourceCorpusRunner.PrepareExceptionProbe(document, TestContext.CurrentContext.CancellationToken),
            ["sample"],
            RepositoryLayout.FindRoot(),
            "test",
            1,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(report.CheckedMethodCount, Is.EqualTo(1));
        Assert.That(report.Rows.Single().NativeOutcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
        Assert.That(report.NativeUnknownReasons.Values.Sum(), Is.EqualTo(1));
        Assert.That(report.RuntimeWitnesses, Is.Zero);
    }

    [Test]
    public void DuplicateCoverageAndOracleContradictionsCannotPass()
    {
        var row = Row("one", WorkerClaimOutcome.Proven);

        Assert.Throws<ArgumentException>(new Action(() => NativeEffectOracleGate.Summarize("test", 2, [row, row], 0)));

        var report = NativeEffectOracleGate.Summarize(
            "test",
            1,
            [row with { NativeOutcome = WorkerClaimOutcome.Refuted, RuntimeOracle = "Contradiction" }],
            0
        );

        Assert.That(report.Passed, Is.False);
        Assert.That(report.NativeRefuted, Is.EqualTo(1));
        Assert.That(report.RuntimeContradictions, Is.EqualTo(1));
    }

    private static NativeEffectOracleRow Row(string id, WorkerClaimOutcome native)
    {
        ArgumentNullException.ThrowIfNull(id);
        return new(
            id,
            id,
            native,
            native == WorkerClaimOutcome.Unknown ? WorkerClaimReason.UnsupportedBody : WorkerClaimReason.None,
            native != WorkerClaimOutcome.Unknown,
            false,
            null,
            "NotRun"
        );
    }

    private static async Task<OpenSourceCorpusDocument> DocumentAsync(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var tree = CSharpSyntaxTree.ParseText(source);
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Target");
        var span = method.GetLocation().GetLineSpan();
        return new(
            2,
            [],
            [new("test", "sample.cs", "test", source)],
            [
                new(
                    "sample",
                    "test",
                    "sample.cs",
                    span.StartLinePosition.Line + 1,
                    span.EndLinePosition.Line + 1,
                    "test",
                    "Target",
                    "effects",
                    CorpusVerdict.Unknown,
                    CorpusSupport.Supported
                ),
            ]
        );
    }

    [TestCase("return x;", WorkerClaimOutcome.Proven)]
    [TestCase("new object(); return x;", WorkerClaimOutcome.Refuted)]
    [TestCase("int[] values = new int[2]; return values.Length;", WorkerClaimOutcome.Refuted)]
    [TestCase("int[] values = new int[] { 1, -2 }; return values[0] + values[1];", WorkerClaimOutcome.Refuted)]
    [TestCase("short[] values = [1, -2]; return values[0] + values[1];", WorkerClaimOutcome.Refuted)]
    [TestCase("System.Console.WriteLine(x); return x;", WorkerClaimOutcome.Unknown)]
    [TestCase("System.Threading.Monitor.Enter(null); return x;", WorkerClaimOutcome.Unknown)]
    [TestCase("object value = x; return x;", WorkerClaimOutcome.Unknown)]
    [TestCase("object value = new object(); return x;", WorkerClaimOutcome.Refuted)]
    [TestCase("System.Func<int, int> action = new System.Func<int, int>(Target); return x;", WorkerClaimOutcome.Proven)]
    [TestCase("System.Func<string> action = new System.Func<string>(((string)null).Trim); return x;", WorkerClaimOutcome.Proven)]
    [TestCase("return string.Concat(x == 0 ? \"a\" : \"b\", \"c\").Length;", WorkerClaimOutcome.Refuted)]
    [TestCase("return string.Concat(\"\", x == 0 ? \"a\" : \"b\").Length;", WorkerClaimOutcome.Proven, "PotentialAllocationOpcode")]
    [TestCase("return ((x == 0 ? \"a\" : \"b\") + \"c\").Length;", WorkerClaimOutcome.Refuted)]
    [TestCase("return (\"\" + (x == 0 ? \"a\" : \"b\")).Length;", WorkerClaimOutcome.Proven, "PotentialAllocationOpcode")]
    public async Task AllocationOracleMeasuresDecodedArtifactsAndKeepsOracleGapsVisible(
        string body,
        WorkerClaimOutcome outcome,
        string allocationIlOracle = "NoReachableAllocationOpcode"
    )
    {
        ArgumentNullException.ThrowIfNull(allocationIlOracle);
        ArgumentNullException.ThrowIfNull(body);

        var document = await DocumentAsync("public static class C { public static int Target(int x) { " + body + " } }");
        var compilation = OpenSourceCorpusRunner.PrepareExceptionProbe(
            document,
            TestContext.CurrentContext.CancellationToken,
            allocations: true
        );
        var report = await NativeEffectOracleGate.ObserveAsync(
            compilation,
            ["sample"],
            RepositoryLayout.FindRoot(),
            "test",
            1,
            allocations: true,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(report.ContractKind, Is.EqualTo("ZeroAllocations"));
        Assert.That(report.Rows.Single().NativeOutcome, Is.EqualTo(outcome));

        var row = report.Rows.Single();

        Assert.That(row.RuntimeOracle, Is.EqualTo(outcome == WorkerClaimOutcome.Unknown ? "NotRun" : "Confirmed"));
        Assert.That(report.RuntimeWitnesses, Is.EqualTo(outcome == WorkerClaimOutcome.Unknown ? 0 : 1));
        Assert.That(row.RuntimeChecks, Is.EqualTo(outcome == WorkerClaimOutcome.Unknown ? 0 : 1));
        if (outcome == WorkerClaimOutcome.Proven)
        {
            Assert.That(row.AllocatedBytes, Is.Zero);
            Assert.That(row.AllocationIlOracle, Is.EqualTo(allocationIlOracle));
        }
        else if (outcome == WorkerClaimOutcome.Refuted)
        {
            Assert.That(row.AllocatedBytes, Is.GreaterThan(0));
            Assert.That(row.AllocationIlOracle, Is.EqualTo("PotentialAllocationOpcode"));
        }
    }

    [Test]
    public async Task PinnedAllocationUniverseIsExhaustivelyMeasured()
    {
        var root = RepositoryLayout.FindRoot();
        var report = await NativeEffectOracleGate.RunAsync(
            root,
            allocations: true,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        var loaded = await OpenSourceCorpusCatalog.LoadAsync(root, TestContext.CurrentContext.CancellationToken);
        Assert.That(report.ContractKind, Is.EqualTo("ZeroAllocations"));
        Assert.That(report.CheckedMethodCount, Is.EqualTo(loaded.Methods.Length));
        Assert.That(report.Exhaustive, Is.True);
        Assert.That(report.UniverseSha256, Is.EqualTo(ReviewedUniverseSha256));
        Assert.That(
            report.Rows.Select(row => row.MethodId),
            Is.EquivalentTo(loaded.Methods.Select(method => method.Id))
        );
        Assert.That(report.Passed, Is.True);

        var retained = report.Rows.Single(row => row.MethodId == "OSS0199");

        Assert.That(retained.RuntimeOracle, Is.EqualTo("Confirmed"));
        Assert.That(retained.RuntimeChecks, Is.EqualTo(2));
        Assert.That(retained.AllocatedBytes, Is.Zero);
        Assert.That(report.RuntimeContradictions, Is.Zero);
        await TestContext.Progress.WriteLineAsync(
            $"Allocation oracle: {report.CheckedMethodCount} methods; {report.NativeProven} proven; "
                + $"{report.NativeRefuted} refuted; {report.RuntimeWitnesses} runtime confirmations; {report.WallSeconds:F1}s."
        );
    }

    [TestCase("public static class C", "", "", "Confirmed", 1)]
    [TestCase("public static class C<T>", "", "", "Confirmed", 2)]
    [TestCase("public static class C", "<T>", "", "Confirmed", 2)]
    [TestCase("public static class C", "", "SharpProof.Attributes.Contract.Requires(false);", "NoFeasibleEntryWitness", 0)]
    public async Task AllocationOracleDistinguishesEmptyModelsFromVacuousEntries(
        string owner,
        string generic,
        string requires,
        string expected,
        int checks
    )
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(generic);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(requires);

        var document = await DocumentAsync(owner + " { public static int Target" + generic + "() { " + requires + " return 1; } }");
        var report = await NativeEffectOracleGate.ObserveAsync(
            OpenSourceCorpusRunner.PrepareExceptionProbe(document, TestContext.CurrentContext.CancellationToken, allocations: true),
            ["sample"],
            RepositoryLayout.FindRoot(),
            "test",
            1,
            allocations: true,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(report.Rows.Single().NativeOutcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(report.Rows.Single().RuntimeOracle, Is.EqualTo(expected));
        Assert.That(report.Rows.Single().RuntimeChecks, Is.EqualTo(checks));
    }

    [Test]
    public async Task AllocationOracleDoesNotInventConcreteInterfaceInputs()
    {
        var document = await DocumentAsync(
            "public static class C { public static int Target(System.Collections.Generic.IList<int> values) { "
                + "SharpProof.Attributes.Contract.Requires(values != null); return 17; } }"
        );
        var compilation = OpenSourceCorpusRunner.PrepareExceptionProbe(
            document,
            TestContext.CurrentContext.CancellationToken,
            allocations: true
        );
        var report = await NativeEffectOracleGate.ObserveAsync(
            compilation,
            ["sample"],
            RepositoryLayout.FindRoot(),
            "test",
            1,
            allocations: true,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var row = report.Rows.Single();

        Assert.That(row.NativeOutcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(row.RuntimeOracle, Is.EqualTo("NonConcreteInput"));
        Assert.That(row.RuntimeChecks, Is.Zero);
        Assert.That(row.AllocatedBytes, Is.Null);
        Assert.That(report.RuntimeWitnesses, Is.Zero);
        Assert.That(report.RuntimeContradictions, Is.Zero);
    }

    [TestCase(nameof(NoAllocation), false)]
    [TestCase(nameof(FilteredHandlerAllocation), true)]
    public void IlOracleIncludesExceptionFilterHandlers(string name, bool expected)
    {
        ArgumentNullException.ThrowIfNull(name);

        var method = typeof(NativeEffectOracleGateTests).GetMethod(
            name,
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic
        )!;

        Assert.That(AllocationIlOracle.HasPotentialAllocation(method), Is.EqualTo(expected));
    }

    private static int NoAllocation(int x)
    {
        return x;
    }

    [TestCase("sbyte")]
    [TestCase("byte")]
    [TestCase("short")]
    [TestCase("ushort")]
    [TestCase("char")]
    [TestCase("int")]
    [TestCase("uint")]
    [TestCase("long")]
    [TestCase("ulong")]
    [TestCase("bool")]
    public async Task AllocationOracleInvokesExactScalarArgumentTypesWithoutHarnessAllocations(string type)
    {
        ArgumentNullException.ThrowIfNull(type);

        var document = await DocumentAsync("public static class C { public static " + type + " Target(" + type + " x) { return x; } }");
        var report = await NativeEffectOracleGate.ObserveAsync(
            OpenSourceCorpusRunner.PrepareExceptionProbe(document, TestContext.CurrentContext.CancellationToken, allocations: true),
            ["sample"],
            RepositoryLayout.FindRoot(),
            "test",
            1,
            allocations: true,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(report.Rows.Single().RuntimeOracle, Is.EqualTo("Confirmed"));
        Assert.That(report.Rows.Single().AllocatedBytes, Is.Zero);
    }

    [Test]
    public async Task IndependentSourceOracleRejectsAnIncorrectAllocationProof()
    {
        var compilation = OpenSourceCorpusRunner.PrepareExceptionProbe(
            await DocumentAsync(
                "public static class C { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)] public static object Target(int x) { return new object(); } }"
            ),
            TestContext.CurrentContext.CancellationToken,
            allocations: true
        );
        var discovery = new ClaimManifestBuilder(compilation, WorkerFeatureSet.Effects).Build();
        var target = discovery.Targets.Values.Single();
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            RepositoryLayout.FindRoot(),
            "net9.0",
            WorkerFeatureSet.Effects,
            discovery,
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        await ContainerNativeLibrary.InstallZ3ResolverRequiredAsync(typeof(Microsoft.Z3.Context).Assembly, TestContext.CurrentContext.CancellationToken);
        var preparation = preparations.Single();
        var evidence = await NativeEffectSiteVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            TestContext.CurrentContext.CancellationToken
        );
        using var oracle = new NativeAllocationWitnessOracle(compilation);
        var observation = oracle.Check(
            target.Method,
            preparation.Total!,
            evidence,
            WorkerClaimOutcome.Proven,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(observation.RuntimeOracle, Is.EqualTo("Contradiction"));
        Assert.That(observation.AllocatedBytes, Is.GreaterThan(0));
    }

    private static object? FilteredHandlerAllocation(int x)
    {
        try
        {
            return 1 / x == 0 ? null : null;
        }
        catch (DivideByZeroException) when (x == 0)
        {
            return new object();
        }
    }

    [TestCase("var y = x; y++; return y;", WorkerClaimOutcome.Proven)]
    [TestCase("new object(); return x;", WorkerClaimOutcome.Proven)]
    [TestCase("int[] values = new int[2]; return values.Length;", WorkerClaimOutcome.Proven)]
    [TestCase("int[] values = new int[] { 1, -2 }; return values[0] + values[1];", WorkerClaimOutcome.Proven)]
    [TestCase("short[] values = [1, -2]; return values[0] + values[1];", WorkerClaimOutcome.Proven)]
    [TestCase("System.Console.WriteLine(x); return x;", WorkerClaimOutcome.Unknown)]
    [TestCase("System.Threading.Monitor.Enter(null); return x;", WorkerClaimOutcome.Refuted)]
    [TestCase("lock ((object)null) { x++; } return x;", WorkerClaimOutcome.Refuted)]
    [TestCase("object value = x; return x;", WorkerClaimOutcome.Proven)]
    [TestCase("object value = new object(); return x;", WorkerClaimOutcome.Proven)]
    [TestCase("System.Func<int, int> action = new System.Func<int, int>(Target); return x;", WorkerClaimOutcome.Proven)]
    [TestCase("System.Func<string> action = new System.Func<string>(((string)null).Trim); return x;", WorkerClaimOutcome.Proven)]
    [TestCase("return string.Concat(x == 0 ? \"a\" : \"b\", \"c\").Length;", WorkerClaimOutcome.Proven)]
    [TestCase("return ((x == 0 ? \"a\" : \"b\") + \"c\").Length;", WorkerClaimOutcome.Proven)]
    public async Task PurityOracleUsesProductionArtifactRoundTrip(string body, WorkerClaimOutcome expected)
    {
        ArgumentNullException.ThrowIfNull(body);

        var document = await DocumentAsync("public static class C { public static int Target(int x) { " + body + " } }");
        var report = await NativeEffectOracleGate.ObserveAsync(
            OpenSourceCorpusRunner.PrepareExceptionProbe(document, TestContext.CurrentContext.CancellationToken, purity: true),
            ["sample"],
            RepositoryLayout.FindRoot(),
            "test",
            1,
            purity: true,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(report.ContractKind, Is.EqualTo("EnforcePure"));
        Assert.That(report.Rows.Single().NativeOutcome, Is.EqualTo(expected));
        Assert.That(report.Rows.Single().RuntimeOracle, Is.EqualTo("PurityOracleNotRun"));
    }

    [Test]
    public async Task PinnedPurityUniverseIncludesEveryMethod()
    {
        var root = RepositoryLayout.FindRoot();
        var report = await NativeEffectOracleGate.RunAsync(
            root,
            purity: true,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        var loaded = await OpenSourceCorpusCatalog.LoadAsync(root, TestContext.CurrentContext.CancellationToken);
        Assert.That(report.CheckedMethodCount, Is.EqualTo(loaded.Methods.Length));
        Assert.That(report.Exhaustive, Is.True);
        Assert.That(
            report.Rows.Select(row => row.MethodId),
            Is.EquivalentTo(loaded.Methods.Select(method => method.Id))
        );
        Assert.That(report.UniverseSha256, Is.EqualTo(ReviewedUniverseSha256));
        Assert.That(report.Passed, Is.True);
        await TestContext.Progress.WriteLineAsync(
            $"Purity oracle: {report.CheckedMethodCount} methods; {report.NativeProven} proven; {report.NativeRefuted} refuted."
        );
    }
}
