using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class InitializedStaticWriteTests
{
    private const string Types = """
        using SharpProof.Attributes;
        public static class Cache
        {
            public static readonly System.Collections.Generic.List<int> Items = new System.Collections.Generic.List<int>();
            public static int Hits = 5;
            public static long Total;
            public static object Last;
            public static int Count { get; set; } = 3;
        }
        public static class Loud
        {
            public static int Count;
            static Loud() { System.Console.WriteLine(); }
        }
        public static class Tally
        {
            public static readonly long Edge = 40L * 3;
            public static long Hits;
        }
        public static class Seeded
        {
            public static readonly long Late = Make();
            public static long Hits;
            public static long Make() { Hits = 7; return 1; }
        }
        public static class Plain
        {
            public static int Count;
        }
        public sealed class Box { public int Value; }
        public sealed class InitializedBox
        {
            public int Value;
            static InitializedBox() { System.Console.WriteLine(); }
        }
        """;

    private const string Bounded = "Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); ";

    [TestCase("public static int M(int x) { " + Bounded + "Cache.Hits = x; return x + 1; }")]
    [TestCase("public static int M(int x) { " + Bounded + "Cache.Hits++; return x + 1; }")]
    [TestCase("public static int M(int x) { " + Bounded + "--Cache.Hits; return x + 1; }")]
    [TestCase("public static int M(int x) { " + Bounded + "Cache.Total += x; return x + 1; }")]
    [TestCase("public static int M(int x) { " + Bounded + "Cache.Last = Cache.Items; return x + 1; }")]
    [TestCase("public static int M(int x) { " + Bounded + "Cache.Count = x; Cache.Count++; return x + 1; }")]
    [TestCase("public static int M(int x) { " + Bounded + "var old = Cache.Hits++; return x + 1; }")]
    [TestCase("public static int M(int x) { " + Bounded + "Plain.Count += x; return x + 1; }")]
    [TestCase("public static int M(int x) { " + Bounded + "Loud.Count = x; return x + 1; }")]
    [TestCase("public static int M(int x) { " + Bounded + "Loud.Count++; return x + 1; }")]
    [TestCase("public static int M(int x) { " + Bounded + "Loud.Count += x; return x + 1; }")]
    public async Task AdmittedInitializerStaticsAreWritten(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public static void M(int x) { Cache.Hits = x; }", true)]
    [TestCase("[EnforcePure] public static void M(int x) { Cache.Count = x; }", true)]
    [TestCase("[EnforcePure] public static void M() { Cache.Last = null; }", true)]
    [TestCase("[EnforcePure] public static void M() { Cache.Hits++; }", true)]
    [TestCase("[EnforcePure] public static int M() { return Cache.Hits++; }", false)]
    [TestCase("[EnforcePure] public static void M(long x) { Cache.Total += x; }", false)]
    [TestCase("[EnforcePure] public static void M() { Plain.Count += 1; }", false)]
    public async Task TheWriteIsAnEffect(string member, bool refuted)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(
            result.Outcome,
            Is.EqualTo(refuted ? WorkerClaimOutcome.Refuted : WorkerClaimOutcome.Unknown),
            result.Reason.ToString()
        );
    }

    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 5); Cache.Total = x; return Cache.Hits; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); Cache.Hits = x; return Cache.Hits; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 6); Cache.Hits++; return Cache.Hits; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 3); Cache.Hits = x; return Cache.Count; }")]
    [TestCase("public static long M() { Contract.Ensures(Contract.Result<long>() == 0); return Tally.Hits; }")]
    [TestCase("public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x); Tally.Hits = x; return Tally.Hits; }")]
    [TestCase("[DoesNotThrow] public static void M(int x) { Loud.Count = x; }")]
    [TestCase("[EnforcePure] public static void M(int x) { Loud.Count = x; }")]
    [TestCase("[ZeroAllocations] public static void M(int x) { Loud.Count = x; }")]
    [TestCase("[DoesNotThrow] public static void M() { Loud.Count++; }")]
    [TestCase("[EnforcePure] public static void M(int x) { Loud.Count += x; }")]
    [TestCase(
        "public static int M(Box b, int x) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); int before = b.Value; Loud.Count = x; return before == b.Value ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); int before = b.Value; Loud.Count++; return before == b.Value ? 1 : 0; }"
    )]
    public async Task TheWriteStaysConservative(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static int M(int x) { " + Bounded + "Seeded.Hits = x; return x + 1; }")]
    public async Task OwnStaticWriteInitializerProvesIndependentValueContract(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static void M() { Guarded.Count++; }")]
    [TestCase("[DoesNotThrow] public static void M(int x) { Guarded.Count += x; }")]
    [TestCase("[DoesNotThrow] public static void M(Box b) { if (b != null) { b.Count++; } }")]
    [TestCase("[DoesNotThrow] public static void M(Box b, int x) { if (b != null) { b.Count += x; } }")]
    public async Task ACustomGetterIsNotSkipped(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        const string guarded = """
            using SharpProof.Attributes;
            public static class Guarded
            {
                public static int Count { get => throw new System.InvalidOperationException(); set; } = 0;
            }
            public sealed class Box
            {
                public int Count { get => throw new System.InvalidOperationException(); set; }
            }
            """;
        var compilation = TestCompilation.Create(
            "FieldBacked",
            [("Subject.cs", guarded + " public static class C { " + member + " }")],
            Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview
        );
        CompilationAssert.NoErrors(compilation);
        var artifact = SharpProof.CompilerCollector.CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net9.0",
            WorkerFeatureSet.All,
            new SharpProof.CompilerCollector.ClaimManifestBuilder(compilation).Build(),
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );
        using var project = await ShadowTestProject.CreateAsync(artifact);
        var result = await ResultAsync(project);

        Assert.That(result.Outcome, Is.AnyOf(WorkerClaimOutcome.Unknown, WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); return Tally.Edge == 120; }")]
    [TestCase("public static bool M(long x) { Contract.Ensures(Contract.Result<bool>()); Tally.Hits = x; return Tally.Edge == 120; }")]
    [TestCase("public static bool M(long x) { Contract.Ensures(Contract.Result<bool>()); Tally.Hits += x; return Tally.Edge == 120; }")]
    public async Task AReadonlyStaticKeepsItsValue(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static int M(InitializedBox b, int x) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == x); b.Value = x; return b.Value; }"
    )]
    [TestCase(
        "public static int M(InitializedBox b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 5); b.Value = 4; return ++b.Value; }"
    )]
    [TestCase("[DoesNotThrow] public static void M(InitializedBox b) { Contract.Requires(b != null); b.Value = 1; }")]
    public async Task AnInstanceWriteDoesNotRunTheOwnersStaticConstructor(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static void M(InitializedBox b) { b.Value = 1; }")]
    [TestCase("[EnforcePure] public static void M(InitializedBox b) { b.Value = 1; }")]
    public async Task AnInstanceWriteCanFaultOrChangeCallerState(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "\npublic static class C { " + member + " }\n");
        return await ResultAsync(project);
    }

    private static async Task<WorkerClaimResult> ResultAsync(ShadowTestProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
