using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class SourceConstructionCoverageTests
{
    private const string Types = """
        using SharpProof.Attributes;
        public sealed class Box<T>
        {
            public int N = 1;
            public Box(int n) { N = n; }
        }
        public sealed class Batch
        {
            public int Count;
            public Batch(int[][] rows = null, int missing = 0)
            {
                Count = rows == null ? missing : rows.Length;
            }
            public static int Replace(ref int[][] rows)
            {
                rows = new int[1][];
                return rows.Length;
            }
        }
        public sealed class Tagged
        {
            public object Value;
            public Tagged(dynamic value) { Value = value; }
        }
        public sealed class GuardedBatch
        {
            public GuardedBatch(int[][] rows = null, int minimum = 0)
            {
                Contract.Requires(rows != null && rows.Length >= minimum);
            }
        }
        public sealed class Notifier
        {
            public event System.Action Changed;
            public int N = 1;
            public Notifier(int n) { N = n; }
        }
        public sealed class Primary(int value)
        {
            public int Value => value;
        }
        public sealed class TagAttribute : System.Attribute { }
        public sealed record TaggedRecord([Tag] int Value);
        public sealed class FloatInitializerImplicit
        {
            public volatile float Rate = 1.5f;
            public int Value = 7;
        }
        public sealed class FloatInitializerDeclared
        {
            public volatile float Rate = 1.5f;
            public int Value;
            public FloatInitializerDeclared(int value) { Value = value; }
        }
        public sealed class PlainInStruct
        {
            public readonly int Value;
            public PlainInStruct(in Mark mark) { Value = mark.Line; }
        }
        public readonly struct Mark
        {
            public readonly int Line;
            public Mark(int line) { Line = line; }
        }
        public class Event : System.EventArgs
        {
            public Event(in Mark start) { }
        }
        public class BaseWithPrecondition
        {
            public BaseWithPrecondition() { Contract.Requires(false); }
        }
        public sealed class DerivedFloatOverPrecondition : BaseWithPrecondition
        {
            public volatile float Rate = 1.5f;
        }
        public sealed class RateImplicit
        {
            public float Rate = 1.5f;
            public int Value = 7;
        }
        public sealed class RateDeclared
        {
            public float Rate = 1.5f;
            public int Value;
            public RateDeclared(int value) { Value = value; }
        }
        public sealed class RateFromImpureCall
        {
            public float Rate = Next();
            private static float Next() { System.Console.WriteLine(); return 1.5f; }
        }
        public sealed class RateThatThrows
        {
            public float Rate = Divide(0);
            private static float Divide(int by) { return 1 / by; }
        }
        public sealed class DerivedRateOverPrecondition : BaseWithPrecondition
        {
            public float Rate = 1.5f;
        }
        public sealed class BeforeFieldInitEntry
        {
            public static int Token = 1;
            public int Count = 41;
        }
        public sealed class BrokenEntry
        {
            public static int State;
            public int First = ++State;
            public volatile float Rate = 1.5f;
            public BrokenEntry() { }
        }
        public sealed class CachedExtension
        {
            private static readonly System.Collections.ObjectModel.ReadOnlyCollection<CachedExtension> Empty =
                new(new System.Collections.Generic.List<CachedExtension>());
            public System.Collections.Generic.IReadOnlyList<CachedExtension> Options { get; }
            public int Id { get; set; }
            public CachedExtension(int id)
            {
                if (id < 0) throw new System.ArgumentOutOfRangeException();
                Options = Empty;
                Id = id;
            }
        }
        public class Loud
        {
            public static int Count;
            static Loud() { System.Console.WriteLine(); }
            public Loud(int v) { }
        }
        public class FieldsOnlyLoud
        {
            public static int Token = Init();
            private static int Init() { System.Console.WriteLine(); return 1; }
            public FieldsOnlyLoud(int v) { }
        }
        public class RowBase { }
        public sealed class Row : RowBase
        {
            static readonly int Signal = System.Environment.ProcessorCount;
            public readonly int Number;
            public Row(int number) { Number = number; }
        }
        public sealed class Packet
        {
            static readonly int Signal = System.Environment.ProcessorCount;
            public readonly int Offset = 4 * 8;
            public readonly int Number;
            public Packet(int number) { Number = number; }
        }
        public sealed class ReadingPacket
        {
            static readonly int Signal = System.Environment.ProcessorCount;
            public readonly int Offset = Signal;
            public ReadingPacket(int number) { }
        }
        """;

    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); var b = new Box<int>(x); return x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); var p = new Primary(x); return x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); var r = new TaggedRecord(x); return x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); var f = new FloatInitializerImplicit(); return x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); var f = new FloatInitializerDeclared(x); return x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); var m = new Mark(x); var p = new PlainInStruct(in m); return x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); var n = new Notifier(x); return x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); var m = new Mark(x); var e = new Event(m); return x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); var l = new Loud(x); return x + 1; }"
    )]
    public async Task ConstructionRunsAsAnUnknownCall(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("x", "Proven")]
    [TestCase("x + 1", "Unknown")]
    public async Task DynamicConstructionKeepsInitializerValuesAndUnknownEffects(string expression, string expected)
    {
        ArgumentNullException.ThrowIfNull(expression);
        var results = await ResultsAsync(
            "[EnforcePure, DoesNotThrow, ZeroAllocations] public static int M(dynamic d, int x) { "
                + "Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x); "
                + "return new Box<int>(d) { N = " + expression + " }.N; }"
        );
        var effects = results.Where(static item => item.Kind == WorkerClaimKind.Effect).ToArray();
        Assert.That(effects, Has.Length.EqualTo(3));
        foreach (var effect in effects)
        {
            Assert.That(effect.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), effect.Result.Reason.ToString());
        }
        var postcondition = results.Single(static item => item.Kind == WorkerClaimKind.Postcondition).Result;
        Assert.That(postcondition.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(expected)), postcondition.Reason.ToString());
        if (postcondition.Outcome == WorkerClaimOutcome.Unknown)
        {
            Assert.That(postcondition.Reason, Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
        }
    }

    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 7); return new Batch(missing: 7).Count; }",
        "Proven"
    )]
    [TestCase(
        "public static int M(int[][] rows) { Contract.Requires(rows != null); Contract.Ensures(Contract.Result<int>() == rows.Length); return new Batch(rows: rows).Count; }",
        "Proven"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); return new Batch(missing: 0, rows: new int[2][]).Count; }",
        "Refuted"
    )]
    [TestCase(
        "public static bool M(object input) { Contract.Ensures(Contract.Result<bool>()); return new Tagged(input).Value == input; }",
        "Proven"
    )]
    [TestCase(
        "public static bool M(object input) { Contract.Ensures(Contract.Result<bool>()); return new Tagged(input).Value != input; }",
        "Refuted"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 2); var rows = new int[2][]; return new Batch(rows: rows, missing: Batch.Replace(ref rows)).Count; }",
        "Proven"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var rows = new int[2][]; return new Batch(rows: rows, missing: Batch.Replace(ref rows)).Count; }",
        "Refuted"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 2); var rows = new int[2][]; return new Batch(rows: rows, missing: (rows = new int[1][]).Length).Count; }",
        "Proven"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var rows = new int[2][]; return new Batch(rows: rows, missing: (rows = new int[1][]).Length).Count; }",
        "Refuted"
    )]
    public async Task ByValueConstructorsPreserveTheSuppliedReferenceAndOmittedDefault(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(outcome);
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), result.Reason.ToString());
    }

    [TestCase("new GuardedBatch(minimum: 1, rows: new int[2][])", "Proven")]
    [TestCase("new GuardedBatch(minimum: 1)", "Refuted")]
    [TestCase("new GuardedBatch(rows: new int[1][], minimum: 2)", "Refuted")]
    public async Task ConstructorPreconditionsUseNamedAndOmittedArguments(string construction, string outcome)
    {
        ArgumentNullException.ThrowIfNull(construction);
        ArgumentNullException.ThrowIfNull(outcome);
        var results = await ResultsAsync("public static GuardedBatch M() => " + construction + ";");
        var call = results.Single(static item => item.Kind == WorkerClaimKind.CallPrecondition).Result;
        Assert.That(call.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), call.Reason.ToString());
    }

    [TestCase("m.Line")]
    [TestCase("p.Value")]
    public async Task DirectConstructionPreservesTheReadonlyArgumentAndInitializesItsField(string read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var result = await ResultAsync(
            "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); " +
                "var m = new Mark(x); var p = new PlainInStruct(in m); return " + read + "; }"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); return new Box<int>(x).N; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); return new Primary(x).Value; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 7); return new FloatInitializerImplicit().Value; }")]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); return new FloatInitializerDeclared(x).Value; }"
    )]
    [TestCase("[EnforcePure] public static object M(int x) { return new Box<int>(x); }")]
    [TestCase("[EnforcePure] public static object M(int x) { return new Primary(x); }")]
    [TestCase("[EnforcePure] public static object M(int x) { return new FloatInitializerImplicit(); }")]
    [TestCase("[EnforcePure] public static object M(int x) { return new FloatInitializerDeclared(x); }")]
    [TestCase("[ZeroAllocations] public static object M(int x) { return new Primary(x); }")]
    [TestCase("[ZeroAllocations] public static object M(int x) { return new FloatInitializerImplicit(); }")]
    [TestCase("[EnforcePure] public static object M(int x) { return new Loud(x); }")]
    [TestCase("[DoesNotThrow] public static object M(int x) { return new Loud(x); }")]
    [TestCase("[ZeroAllocations] public static object M(int x) { return new Loud(x); }")]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); var d = new DerivedFloatOverPrecondition(); return x + 1; }"
    )]
    public async Task TheConstructionStaysConservative(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("41", "Proven")]
    [TestCase("0", "Refuted")]
    public async Task BeforeFieldInitKeepsConstantInstanceStores(string expected, string outcome)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(outcome);
        var result = await ResultAsync(
            "public static int M() { Contract.Ensures(Contract.Result<int>() == " + expected + "); return new BeforeFieldInitEntry().Count; }"
        );
        Assert.That(result.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public static object M() => new BrokenEntry();")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); BrokenEntry.State = 0; _ = new BrokenEntry(); return BrokenEntry.State; }")]
    public async Task FailedInitializerCannotEraseAnEarlierSideEffect(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("x + 1", "Proven")]
    [TestCase("x + 2", "Refuted")]
    public async Task StaticFreeConstructionPreservesScalarResultsButLeavesInitializerEffectsUnknown(string expression, string expected)
    {
        ArgumentNullException.ThrowIfNull(expression);
        var results = await ResultsAsync(
            "[EnforcePure, DoesNotThrow, ZeroAllocations] public static int M(int x) { "
                + "Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); "
                + "var l = new FieldsOnlyLoud(x); return " + expression + "; }"
        );
        var effects = results.Where(static item => item.Kind == WorkerClaimKind.Effect).ToArray();
        Assert.That(effects, Has.Length.EqualTo(3));
        foreach (var effect in effects)
        {
            Assert.That(effect.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), effect.Result.Reason.ToString());
        }
        var postcondition = results.Single(static item => item.Kind == WorkerClaimKind.Postcondition).Result;
        Assert.That(postcondition.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(expected)), postcondition.Reason.ToString());
    }

    [TestCase("var item = new Row(7); return item.Number;", 7, "Proven")]
    [TestCase("var item = new Row(7); return item.Number;", 6, "Refuted")]
    [TestCase("var item = new Packet(7); return item.Number + item.Offset;", 39, "Proven")]
    [TestCase("var item = new Packet(7); return item.Number + item.Offset;", 7, "Refuted")]
    public async Task DeclaredConstructorsWithoutStaticReadsPreserveTheirStores(string body, int expected, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);
        var results = await ResultsAsync($$"""
            [EnforcePure, DoesNotThrow] public static int M(int divisor)
            {
                Contract.Requires(divisor != 0);
                Contract.Ensures(Contract.Result<int>() == {{expected}});
                _ = 10 / divisor;
                {{body}}
            }
            """);
        var effects = results.Where(static item => item.Kind == WorkerClaimKind.Effect).ToArray();
        Assert.That(effects, Has.Length.EqualTo(2));
        Assert.That(effects.Select(static item => item.Result.Outcome), Is.All.EqualTo(WorkerClaimOutcome.Unknown));
        var postcondition = results.Single(static item => item.Kind == WorkerClaimKind.Postcondition).Result;
        Assert.That(postcondition.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), postcondition.Reason.ToString());
    }

    [Test]
    public async Task AnInitializerThatReadsItsOwnerCannotUseTheDefaultFieldValue()
    {
        var result = await ResultAsync("""
            public static int M(int divisor)
            {
                Contract.Requires(divisor != 0);
                Contract.Ensures(Contract.Result<int>() == 0);
                _ = 10 / divisor;
                return new ReadingPacket(7).Offset;
            }
            """);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static int M(int x) { Contract.Requires(x >= 0); Contract.Ensures(Contract.Result<int>() == 2); return new CachedExtension(x) { Id = 2 }.Id; }",
        "Proven"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(int x) { Contract.Requires(x < 0); return new CachedExtension(x) { Id = 2 }.Id; }",
        "Refuted"
    )]
    [TestCase(
        "[ZeroAllocations] public static int M(int x) { Contract.Requires(x >= 0); return new CachedExtension(x) { Id = 2 }.Id; }",
        "Unknown"
    )]
    public async Task AReadOnlyListCachePreservesConstructorEffectsAndInitializedValues(string member, string expected)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(expected);
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(expected)), result.Reason.ToString());
    }

    // The float has no field slot, but its initializer still runs and the
    // remaining fields keep their values.
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 7); return new RateImplicit().Value; }", "Proven")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 8); return new RateImplicit().Value; }", "Refuted")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); return new RateDeclared(x).Value; }", "Proven")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 0); return new RateDeclared(x).Value; }", "Refuted")]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 1); return new RateImplicit().Rate == 0f ? 1 : 0; }",
        "Unknown"
    )]
    [TestCase("[EnforcePure] public static object M(int x) { return new RateImplicit(); }", "Proven")]
    [TestCase("[EnforcePure] public static object M(int x) { return new RateDeclared(x); }", "Proven")]
    [TestCase("[EnforcePure] public static object M(int x) { return new RateFromImpureCall(); }", "Unknown")]
    [TestCase("[DoesNotThrow] public static object M(int x) { return new RateThatThrows(); }", "Refuted")]
    [TestCase("[ZeroAllocations] public static object M(int x) { return new RateImplicit(); }", "Refuted")]
    public async Task AFloatInitializerKeepsItsEffectsAndTheOtherFields(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(outcome);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), result.Reason.ToString());
    }

    [TestCase("x + 1", "Proven")]
    [TestCase("x + 2", "Refuted")]
    public async Task ConstructionOverAViolatedBasePreconditionStillReportsTheViolation(string returned, string outcome)
    {
        ArgumentNullException.ThrowIfNull(returned);
        ArgumentNullException.ThrowIfNull(outcome);

        var results = await ResultsAsync(
            "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); "
                + "var d = new DerivedRateOverPrecondition(); return " + returned + "; }"
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                results.Single(static item => item.Kind == WorkerClaimKind.CallPrecondition).Result.Outcome,
                Is.EqualTo(WorkerClaimOutcome.Refuted)
            );
            Assert.That(
                results.Single(static item => item.Kind == WorkerClaimKind.Postcondition).Result.Outcome,
                Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome))
            );
        }
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var results = await ResultsAsync(member);
        return results.Single(static item => item.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect).Result;
    }

    private static async Task<(WorkerClaimKind Kind, WorkerClaimResult Result)[]> ResultsAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "\npublic static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        return
        [
            .. response.Manifest.Claims
                .Where(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal))
                .Select(claim => (claim.Kind, response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId)))
        ];
    }
}
