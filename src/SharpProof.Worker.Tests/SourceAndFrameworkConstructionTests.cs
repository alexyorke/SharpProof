using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class SourceAndFrameworkConstructionTests
{
    [TestCase("null", "default", true)]
    [TestCase("\"user\"", "user", true)]
    [TestCase("null", "user", false)]
    [TestCase("\"user\"", "default", false)]
    public async Task AConstructedFieldUsesItsSelectedValue(string primary, string expected, bool proven)
    {
        var source = $$"""
            using SharpProof.Attributes;
            public sealed class Box
            {
                static string Primary() => {{primary}};
                public string Name = Primary() ?? "default";
                public Box() { }
            }
            public static class Subject
            {
                public static string Target()
                {
                    Contract.Ensures(Contract.Result<string>() == "{{expected}}");
                    return new Box().Name;
                }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: false);
        Assert.That(project.Snapshot.Callables.Single().Total?.IsBodyAbstraction, Is.False);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.ClaimResults.Single();
        Assert.That(claim.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), claim.Reason.ToString());
    }

    [TestCase("null", false)]
    [TestCase("\"user\"", true)]
    public async Task AConstructedFieldUsesItsSelectedValueForEffects(string primary, bool proven)
    {
        var source = $$"""
            using SharpProof.Attributes;
            public sealed class Box
            {
                static int calls;
                static string Primary() => {{primary}};
                static string Fallback() { calls++; return "default"; }
                public string Name = Primary() ?? Fallback();
                public Box() { }
            }
            public static class Subject
            {
                [EnforcePure] public static string Target() => new Box().Name;
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: false);
        Assert.That(project.Snapshot.Callables.Single().Total?.IsBodyAbstraction, Is.False);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.ClaimResults.Single();
        Assert.That(claim.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), claim.Reason.ToString());
    }

    private const string Types = """
        using SharpProof.Attributes;

        public struct ExactMean { public double Sum; public int Count; }
        public readonly record struct TypePair(System.Type First, System.Type Second);
        public readonly record struct GuardedRecord([Positive] int Value);
        public struct PrimaryMutable(int x, double y) { public int X => x; public double Y => y; }
        public readonly struct GenericBox<T> { public T Item { get; } public GenericBox(T item) { Item = item; } }
        public readonly struct StructWithIn { public double V { get; } public StructWithIn(in double v) { V = v; } }
        public struct Batch
        {
            public readonly int Count;
            public Batch(params string[] values) { Count = values.Length; }
        }
        public readonly struct StructWithRequires { public double V { get; } public StructWithRequires(int n, double v) { Contract.Requires(n > 0); V = v; } }
        public ref struct SafeEnumerator { private int _n; public SafeEnumerator(int[] data) { _n = data.Length; } }
        public sealed class LoudBase { public static readonly System.DateTime Stamp = System.DateTime.Now; public LoudBase() { } }
        public sealed class OuterWithStatic
        {
            public static readonly System.DateTime Started = System.DateTime.Now;
            public sealed record Envelope(int Code, string Name);
            public readonly record struct Snapshot(int Count);
            public sealed class GuardedInner { public GuardedInner(int n) { Contract.Requires(n > 0); } }
            public int Build(int x)
            {
                Contract.Requires(x < 1000 && x > -1000);
                Contract.Ensures(Contract.Result<int>() == x + 1);
                var e = new Envelope(x, "ok");
                var s = new Snapshot(x);
                return x + 1;
            }
            public int UnprovenField(int x)
            {
                Contract.Ensures(Contract.Result<int>() == x);
                return new Envelope(x, "ok").Code;
            }
            public int ViolatesInnerPrecondition(int x)
            {
                Contract.Ensures(Contract.Result<int>() == 1);
                var g = new GuardedInner(x);
                return 1;
            }
        }
        """;

    [TestCase("++checks", true)]
    [TestCase("--checks", false)]
    public async Task SynthesizedRecordEqualityEvaluatesTheOperandOnce(string counter, bool proven)
    {
        var result = await ResultAsync($$"""
            public sealed record Quote(int Amount);
            static Quote Read(Quote quote, int checks) => quote;
            public static int M(Quote first, Quote other)
            {
                Contract.Requires(!object.ReferenceEquals(first, null));
                Contract.Ensures(Contract.Result<int>() == 1);
                int checks = 0;
                first.Equals(Read(other, {{counter}}));
                return checks;
            }
            """);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase("++calls", true)]
    [TestCase("--calls", false)]
    public async Task SynthesizedRecordDeconstructionEvaluatesTheReceiverOnce(string counter, bool proven)
    {
        var result = await ResultAsync($$"""
            public readonly record struct Pair(int X, int Y);
            static Pair Read(Pair pair, int calls) => pair;
            public static int M(Pair pair)
            {
                Contract.Ensures(Contract.Result<int>() == 1);
                int calls = 0;
                Read(pair, {{counter}}).Deconstruct(out var x, out var y);
                return calls;
            }
            """);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase(
        "public readonly record struct Pair(int X, int Y); " +
        "public static int M(Pair pair) { Contract.Ensures(Contract.Result<int>() == 0); int x = 0; pair.Deconstruct(out x, out var y); return x; }"
    )]
    [TestCase(
        "public readonly record struct Quote(int Amount) { public static int Calls; " +
        "public bool Equals(Quote other) { Calls++; return Amount == other.Amount; } } " +
        "[EnforcePure] public static bool M(Quote a, Quote b) => a.Equals(b);"
    )]
    [TestCase(
        "public sealed record Quote(int Amount) { public static int Copies; " +
        "private Quote(Quote previous) { Copies++; Amount = previous.Amount; } } " +
        "[EnforcePure] public static Quote M(Quote quote) => quote with { Amount = 4 };"
    )]
    public async Task RecordMembersCannotHideOutputOrStaticWrites(string member)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static ExactMean M() => new ExactMean();")]
    [TestCase("[ZeroAllocations] public static ExactMean M() => new();")]
    [TestCase("[EnforcePure] public static ExactMean M() => new ExactMean();")]
    [TestCase("[DoesNotThrow] public static System.ReadOnlySpan<int> M() => new();")]
    [TestCase("[ZeroAllocations] public static System.Span<byte> M() => new System.Span<byte>();")]
    public async Task ImplicitDefaultStructCreationProvesEffectClaims(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); return new ExactMean().Count; }")]
    public async Task ImplicitDefaultStructFieldsStayUnknown(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [TestCase(
        "public static int M(char[] chars, int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); var s = new string(chars); return x + 1; }"
    )]
    [TestCase(
        "public static int M(char c, int n, int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); var s = new string(c, n); return x + 1; }"
    )]
    [TestCase(
        "public static int M(int[] a, int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); var s = new System.ReadOnlySpan<int>(a); return x + 1; }"
    )]
    [TestCase(
        "public static int M(int[] a, int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); var s = new System.Span<int>(a, 0, 0); return x + 1; }"
    )]
    [TestCase(
        "public static int M(System.Exception a, System.Exception b) { Contract.Ensures(Contract.Result<int>() == 5); var agg = new System.AggregateException(\"m\", a, b); return 5; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); var p = new TypePair(typeof(int), typeof(string)); return x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); var p = new PrimaryMutable(x, 1.5); return x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); var g = new GenericBox<int>(x); return x + 1; }"
    )]
    [TestCase(
        "public static int M(double d, int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); var s = new StructWithIn(in d); return x + 1; }"
    )]
    [TestCase(
        "public static int M(int[] a, int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); var e = new SafeEnumerator(a); return x + 1; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 2); int i = 0; var s = new string('x', i++ + i++); return i; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 2); int i = 0; var s = new Batch(i++ == 0 ? \"first\" : \"second\", i++ == 1 ? \"last\" : \"other\"); return i; }"
    )]
    public async Task OpaqueConstructionsPreserveUnrelatedLocalsAndArgumentOrder(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static Batch M(string x) => new Batch(x);", "Proven")]
    [TestCase("public static int M(string x) { Contract.Ensures(Contract.Result<int>() == 1); return new Batch(x).Count; }", "Proven")]
    [TestCase("public static int M(string x) { Contract.Ensures(Contract.Result<int>() == 0); return new Batch(x).Count; }", "Refuted")]
    public async Task ExpandedReferenceArgumentsDetermineTheConstructedCount(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(outcome);
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), result.Reason.ToString());
    }

    [TestCase("[ZeroAllocations] public static string M() => new string(System.Array.Empty<char>());", "Unknown")]
    [TestCase("[ZeroAllocations] public static string M(char[] a) => new string(a);", "Unknown")]
    [TestCase("[DoesNotThrow] public static string M(char[] a) => new string(a);", "Unknown")]
    [TestCase("[EnforcePure] public static string M(char c, int n) => new string(c, n);", "Unknown")]
    [TestCase("[ZeroAllocations] public static System.ReadOnlySpan<int> M(int[] a) => new System.ReadOnlySpan<int>(a);", "Unknown")]
    [TestCase("[DoesNotThrow] public static System.ReadOnlySpan<int> M(int[] a) => new System.ReadOnlySpan<int>(a);", "Unknown")]
    [TestCase("[EnforcePure] public static System.Span<int> M(int[] a) => new System.Span<int>(a);", "Unknown")]
    [TestCase("[DoesNotThrow] public static PrimaryMutable M(int x) => new PrimaryMutable(x, 1.0);", "Unknown")]
    [TestCase("[EnforcePure] public static PrimaryMutable M(int x) => new PrimaryMutable(x, 1.0);", "Unknown")]
    [TestCase("[ZeroAllocations] public static PrimaryMutable M(int x) => new PrimaryMutable(x, 1.0);", "Unknown")]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); return new PrimaryMutable(x, 1.0).X; }",
        "Unknown"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); return new GenericBox<int>(x).Item; }",
        "Unknown"
    )]
    [TestCase(
        "public static bool M(double d) { Contract.Ensures(Contract.Result<bool>()); double before = d; var s = new StructWithIn(in d); return d == before; }",
        "Unknown"
    )]
    public async Task OpaqueConstructionsRemainConservativeAndNeverContradictRuntime(string member, string expectedOutcome)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(expectedOutcome);

        var expected = Enum.Parse<WorkerClaimOutcome>(expectedOutcome);
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }

    [TestCase("", "Refuted")]
    [TestCase("Contract.Requires(x == 0); ", "Refuted")]
    [TestCase("Contract.Requires(x > 0); ", "Proven")]
    public async Task GuardedRecordChecksItsArgumentSeparatelyFromTheCallerPostcondition(string requires, string outcome)
    {
        var response = await VerifyAsync(
            "public static int M(int x) { " + requires
                + "Contract.Ensures(Contract.Result<int>() == 1); var r = new GuardedRecord(x); return 1; }"
        );
        var claims = response.Manifest.Claims.Where(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal));
        var precondition = claims.Single(static claim => claim.Kind == WorkerClaimKind.CallPrecondition);
        var postcondition = claims.Single(static claim => claim.Kind == WorkerClaimKind.Postcondition);
        var call = response.ClaimResults.Single(item => item.ClaimId == precondition.ClaimId);
        Assert.That(call.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), call.Reason.ToString());
        Assert.That(call.Reason, Is.EqualTo(WorkerClaimReason.None));
        if (call.Outcome == WorkerClaimOutcome.Refuted)
        {
            var input = call.Model.Single(value => value.Variable == "parameter:0");
            var x = int.Parse(input.Value, System.Globalization.CultureInfo.InvariantCulture);
            Assert.That(x, Is.LessThanOrEqualTo(0));
            if (requires.Length != 0)
            {
                Assert.That(x, Is.Zero);
            }
        }
        Assert.That(response.ClaimResults.Single(item => item.ClaimId == postcondition.ClaimId).Outcome,
            Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public async Task StructConstructorRequiresClauseIsCheckedAndRefutedWhenViolated()
    {
        const string member =
            "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 1); var r = new StructWithRequires(x, 1.0); return 1; }";
        var response = await VerifyAsync(member);

        var precondition = response.Manifest.Claims.Single(static claim =>
            claim.Kind == WorkerClaimKind.CallPrecondition && claim.CallableId.Contains("C.M", StringComparison.Ordinal)
        );
        var result = response.ClaimResults.Single(item => item.ClaimId == precondition.ClaimId);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task NestedSourceTypeInsideEffectfulEnclosingClassPreservesSoundness()
    {
        using var project = await ShadowTestProject.CreateAsync(Types);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        WorkerClaimResult ClaimFor(string methodName)
        {
            var claim = response.Manifest.Claims.Single(c =>
                c.Kind == WorkerClaimKind.Postcondition && c.CallableId.Contains("OuterWithStatic." + methodName, StringComparison.Ordinal)
            );
            return response.ClaimResults.Single(r => r.ClaimId == claim.ClaimId);
        }

        Assert.That(ClaimFor("Build").Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(ClaimFor("UnprovenField").Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(ClaimFor("ViolatesInnerPrecondition").Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public async Task ReferencedMetadataInAndParamsConstructorsForgetInStorageAndKeepSoundEffects()
    {
        const string externalSource = """
            public static class Library { public static void Target() { } }
            public readonly struct ExtTarget { public readonly int Id; public ExtTarget(int id) { Id = id; } }
            public sealed class ExtOrder { public ExtOrder(string name, in ExtTarget target, bool queued) { } }
            public readonly struct ExtParamsStruct { public ExtParamsStruct(string head, params string[] rest) { } }
            """;
        const string consumerSource = """
            using SharpProof.Attributes;
            public static class Subject
            {
                public static void Target() { }
                public static int PreservesUnrelated(in ExtTarget t, int x)
                {
                    Contract.Requires(x < 1000 && x > -1000);
                    Contract.Ensures(Contract.Result<int>() == x + 1);
                    var o = new ExtOrder("move", in t, false);
                    var s = new ExtParamsStruct("h");
                    return x + 1;
                }
                public static bool ForgetsInLocal(ExtTarget t)
                {
                    Contract.Ensures(Contract.Result<bool>());
                    var copy = t;
                    var o = new ExtOrder("move", in t, false);
                    return t.Id == copy.Id;
                }
                [ZeroAllocations]
                public static ExtParamsStruct EmptyParamsStruct() => new ExtParamsStruct("h");
            }
            """;
        using var subject = await MetadataTestSubject.CreateAsync(externalSource, consumerSource);
        using var project = await ShadowTestProject.CreateAsync(subject.CreateArtifact());
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        WorkerClaimResult ClaimFor(string methodName)
        {
            var claim = response.Manifest.Claims.Single(c =>
                c.CallableId.Contains("Subject." + methodName, StringComparison.Ordinal)
                && c.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
            );
            return response.ClaimResults.Single(r => r.ClaimId == claim.ClaimId);
        }

        Assert.That(ClaimFor("PreservesUnrelated").Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(ClaimFor("ForgetsInLocal").Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
        Assert.That(ClaimFor("EmptyParamsStruct").Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
    }

    private static async Task<WorkerVerifyResponse> VerifyAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "\npublic static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        return response;
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        var response = await VerifyAsync(member);
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
