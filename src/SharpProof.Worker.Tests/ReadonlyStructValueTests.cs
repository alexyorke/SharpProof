using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class ReadonlyStructValueTests
{
    private const string Types = """
        using SharpProof.Attributes;
        public readonly struct Span
        {
            private readonly long ticks;
            public Span(long ticks) { this.ticks = ticks; }
            public long Ticks => ticks;
            public static Span operator +(Span left, Span right) => new Span(left.ticks + right.ticks);
            public static Span operator -(Span value) => new Span(-value.ticks);
            public static bool operator ==(Span left, Span right) => left.ticks == right.ticks;
            public static bool operator !=(Span left, Span right) => left.ticks != right.ticks;
            public Span Twice() => new Span(ticks * 2);
            public Span Plus(Span other) => this + other;
            public override bool Equals(object? other) => false;
            public override int GetHashCode() => 0;
        }
        public readonly struct Token
        {
            public readonly int Index;
            public Token(int index) { Index = index; }
            public static bool operator ==(in Token a, in Token b) => a.Index == b.Index;
            public static bool operator !=(in Token a, in Token b) => a.Index != b.Index;
            public static Token operator +(in Token a, int offset) => new Token(a.Index + offset);
            public bool Same(Token other) => this == other;
            public int ReadWith(Token other) => Sum(this, other);
            public static int Sum(in Token a, in Token b) => a.Index + b.Index;
        }
        public readonly struct Pair
        {
            public Pair(Span first, int second) { First = first; Second = second; }
            public Span First { get; }
            public int Second { get; }
        }
        public sealed class Holder
        {
            private readonly Span value;
            public Holder(Span value) { this.value = value; }
            public Span Value => value;
        }
        public sealed class Ledger { public Span Total; }
        public struct Mutable
        {
            public long Ticks;
            public Mutable(long ticks) { Ticks = ticks; }
        }
        public readonly struct Chained
        {
            private readonly long ticks;
            private readonly long extra = 7;
            public Chained(long ticks) { this.ticks = ticks; }
            public Chained(int ticks) : this((long)ticks) { }
            public Chained(int a, int b) : this(a + b) { extra = extra + 1; }
            public Chained(int a, int b, int c) : this(a, b + c) { }
            public long Ticks => ticks;
            public long Extra => extra;
        }
        public readonly struct Zeroed
        {
            private readonly long ticks;
            private readonly long seven = 7;
            public Zeroed(long ticks, bool keep) : this() { if (keep) { this.ticks = ticks; } }
            public Zeroed(long ticks) : this(ticks, true) { }
            public long Ticks => ticks;
            public long Seven => seven;
        }
        public sealed class Box
        {
            private readonly long v;
            private readonly long w = 3;
            public Box(long v) { this.v = v; }
            public Box(int v) : this(v * 2L) { w = w + v; }
            public long V => v;
            public long W => w;
        }
        public readonly struct Initialized
        {
            static Initialized() { C.State = 1; }
            public Initialized(long ticks) { Ticks = ticks; }
            public long Ticks { get; }
        }
        public sealed class Bumped
        {
            private readonly long w = Bump();
            public Bumped(long v) { V = v; }
            public Bumped(int v) : this((long)v) { }
            public long V { get; }
            private static long Bump() { C.State = 1; return 3; }
        }
        public readonly struct Limits
        {
            private readonly Span low;
            private readonly long high;
            private Limits(Span low, long high) { this.low = low; this.high = high; }
            public static Limits Wide { get; } = new Limits(new Span(-5), 9);
            public static readonly Limits Narrow = new Limits(Wide.low, 2);
            public static readonly long Edge = 40L * 3;
            public static readonly bool Flag = Edge > 100;
            public Span Low => low;
            public long High => high;
        }
        public static class Counter
        {
            public static long Shared = 3;
        }
        public readonly struct Late
        {
            public static readonly Late First = Make();
            private readonly long v;
            private Late(long v) { this.v = v; }
            public long V => v;
            public static Late Make() => new Late(First.v + 1);
        }
        public readonly struct Loud
        {
            static Loud() { C.State = 1; }
            public static Loud Four { get; } = new Loud(4);
            private Loud(long ticks) { Ticks = ticks; }
            public long Ticks { get; }
        }
        public readonly struct Noisy
        {
            public static int Count;
            private readonly long ticks;
            public Noisy(long ticks) { this.ticks = ticks; Count = 1; }
            public long Ticks => ticks;
        }
        """;

    [TestCase("[EnforcePure] public static long M(long x) { return new Span(x).Ticks; }")]
    [TestCase("[EnforcePure] public static long M(Span s) { return s.Ticks; }")]
    [TestCase(
        "public static bool M(int x, int y) { Contract.Ensures(Contract.Result<bool>() == (x != y)); return new Token(x) != new Token(y); }"
    )]
    [TestCase("public static bool M(int x) { Contract.Ensures(Contract.Result<bool>()); return new Token(x).Same(new Token(x)); }")]
    [TestCase(
        "public static bool M(int x) { Contract.Ensures(Contract.Result<bool>()); " +
            "Token? a = null; Token? b = new Token(x); return a != b; }"
    )]
    [TestCase(
        "public static bool M(int x, int y) { Contract.Ensures(Contract.Result<bool>() == (x == y)); " +
            "Token? a = new Token(x); Token? b = new Token(y); return a == b; }"
    )]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); Token? a = null; Token? b = null; return a == b; }")]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x + 3); " +
            "return new Token(x).ReadWith(new Token(3)); }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 8); " +
            "var a = new Token(x); return Token.Sum(in a, a = new Token(4)); }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x + 1); var t = new Token(x); t += 1; return t.Index; }"
    )]
    [TestCase(
        "[AllowedCapabilities(SharpProofCapability.None)] public static long M(long x) { return (new Span(x) + new Span(1)).Ticks; }"
    )]
    [TestCase("public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x); return new Span(x).Ticks; }")]
    [TestCase(
        "public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x + x); return (new Span(x) + new Span(x)).Ticks; }"
    )]
    [TestCase("public static long M(long x) { Contract.Ensures(Contract.Result<long>() == -x); return (-new Span(x)).Ticks; }")]
    [TestCase("public static long M(long x) { Contract.Ensures(Contract.Result<long>() == 2 * x); return new Span(x).Twice().Ticks; }")]
    [TestCase("public static bool M(long x) { Contract.Ensures(Contract.Result<bool>()); return new Span(x) == new Span(x); }")]
    [TestCase(
        "public static bool M(long x, long y) { Contract.Ensures(Contract.Result<bool>() == (x != y)); return new Span(x) != new Span(y); }"
    )]
    [TestCase("public static long M() { Contract.Ensures(Contract.Result<long>() == 0); return default(Span).Ticks; }")]
    [TestCase("public static long M() { Contract.Ensures(Contract.Result<long>() == 0); return new Span().Ticks; }")]
    [TestCase(
        "public static bool M(long x) { Contract.Ensures(Contract.Result<bool>() == (x == 0)); return new Span(x) == default(Span); }"
    )]
    [TestCase(
        "public static long M(long x, int y) { Contract.Ensures(Contract.Result<long>() == x + y); var p = new Pair(new Span(x), y); return p.First.Ticks + p.Second; }"
    )]
    [TestCase(
        "public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x); return new Holder(new Span(x)).Value.Ticks; }"
    )]
    [TestCase(
        "public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x); var a = new Span(x); var b = a; return b.Ticks; }"
    )]
    [TestCase("public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x); Span s = new(x); return s.Ticks; }")]
    [TestCase("public static long M() { Contract.Ensures(Contract.Result<long>() == 0); Span s = new(); return s.Ticks; }")]
    [TestCase(
        "public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x + x); return Make(x).Plus(Make(x)).Ticks; } "
            + "private static Span Make(long x) => new(x);"
    )]
    [TestCase("[EnforcePure] public static long M(int x) { return new Chained(x).Ticks; }")]
    [TestCase("[EnforcePure] public static long M(long x) { return new Zeroed(x, true).Ticks; }")]
    [TestCase("[EnforcePure] public static long M(int x) { return new Box(x).V; }")]
    [TestCase("[EnforcePure] public static long M(long x) { return new Chained(x).Ticks; }")]
    [TestCase("[EnforcePure] public static long M(long x) { return new Box(x).V; }")]
    [TestCase("public static long M(int x) { Contract.Ensures(Contract.Result<long>() == x); return new Chained(x).Ticks; }")]
    [TestCase("public static long M(int x) { Contract.Ensures(Contract.Result<long>() == 7); return new Chained(x).Extra; }")]
    [TestCase(
        "public static long M(int a, int b) { Contract.Requires(a >= 0 && a < 1000 && b >= 0 && b < 1000); "
            + "Contract.Ensures(Contract.Result<long>() == a + b + 8); var c = new Chained(a, b); return c.Ticks + c.Extra; }"
    )]
    [TestCase(
        "public static long M(int a, int b, int c) { Contract.Requires(a >= 0 && a < 1000 && b >= 0 && b < 1000 && c >= 0 && c < 1000); "
            + "Contract.Ensures(Contract.Result<long>() == a + b + c + 8); var v = new Chained(a, b, c); return v.Ticks + v.Extra; }"
    )]
    [TestCase("public static long M(long x) { Contract.Ensures(Contract.Result<long>() == 0); return new Zeroed(x, false).Ticks; }")]
    [TestCase("public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x); return new Zeroed(x, true).Ticks; }")]
    [TestCase("public static long M(long x) { Contract.Ensures(Contract.Result<long>() == 7); return new Zeroed(x, false).Seven; }")]
    [TestCase(
        "public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x + 7); var z = new Zeroed(x); return z.Ticks + z.Seven; }"
    )]
    [TestCase(
        "public static long M(int x) { Contract.Ensures(Contract.Result<long>() == 2L * x + 3 + x); var b = new Box(x); return b.V + b.W; }"
    )]
    [TestCase("[EnforcePure] public static long M() { return Limits.Wide.High; }")]
    [TestCase(
        "public static long M() { Contract.Ensures(Contract.Result<long>() == 4); return Limits.Wide.Low.Ticks + Limits.Wide.High; }"
    )]
    [TestCase(
        "public static long M() { Contract.Ensures(Contract.Result<long>() == -3); return Limits.Narrow.Low.Ticks + Limits.Narrow.High; }"
    )]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); return Limits.Edge == 120 && Limits.Flag; }")]
    [TestCase(
        "public static bool M(long x) { Contract.Ensures(Contract.Result<bool>() == (x == -5)); return Limits.Wide.Low == new Span(x); }"
    )]
    [TestCase("public static long M() { Contract.Ensures(Contract.Result<long>() == 2); return Late.Make().V; }")]
    [TestCase(
        "public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x + x); var s = new Span(x); s += s; return s.Ticks; }"
    )]
    [TestCase("[EnforcePure] public static long M(long x) { var s = new Span(x); s += new Span(1); return s.Ticks; }")]
    [TestCase(
        "public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x + 1); "
            + "var ledger = new Ledger(); ledger.Total = new Span(x); ledger.Total += new Span(1); return ledger.Total.Ticks; }"
    )]
    [TestCase(
        "public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x + 4); "
            + "var a = new Ledger(); var b = new Ledger(); a.Total = new Span(x); b.Total = new Span(4); "
            + "var p = a; p.Total += (p = b).Total; return a.Total.Ticks; }"
    )]
    public async Task ModeledStructClaimsAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x + 1); return new Span(x).Ticks; }")]
    [TestCase("public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x); return (new Span(x) + new Span(x)).Ticks; }")]
    [TestCase("public static long M() { Contract.Ensures(Contract.Result<long>() == 1); return default(Span).Ticks; }")]
    [TestCase("public static bool M(long x, long y) { Contract.Ensures(Contract.Result<bool>()); return new Span(x) == new Span(y); }")]
    [TestCase("public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x + 1); Span s = new(x); return s.Ticks; }")]
    [TestCase("public static long M(int a, int b) { Contract.Ensures(Contract.Result<long>() == 7); return new Chained(a, b).Extra; }")]
    [TestCase("public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x); return new Zeroed(x, false).Ticks; }")]
    [TestCase("public static long M(long x) { Contract.Ensures(Contract.Result<long>() == 0); return new Zeroed(x, false).Seven; }")]
    [TestCase("public static long M(int x) { Contract.Ensures(Contract.Result<long>() == 3); return new Box(x).W; }")]
    [TestCase("public static long M() { Contract.Ensures(Contract.Result<long>() == 8); return Limits.Wide.High; }")]
    [TestCase("public static long M() { Contract.Ensures(Contract.Result<long>() == 3); return Counter.Shared; }")]
    [TestCase("public static object M() { Contract.Ensures(Contract.Result<object>() == null); return (object)default(Span); }")]
    [TestCase("public static object M(Span s) { Contract.Ensures(Contract.Result<object>() == null); return s; }")]
    [TestCase("public static long M(Span s) { Contract.Ensures(Contract.Result<long>() == 0); return s.Ticks; }")]
    [TestCase(
        "public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x); var s = new Span(x); s += new Span(1); return s.Ticks; }"
    )]
    [TestCase(
        "public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x); "
            + "var ledger = new Ledger(); ledger.Total = new Span(x); ledger.Total += new Span(1); return ledger.Total.Ticks; }"
    )]
    [TestCase(
        "public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x + 4); "
            + "var a = new Ledger(); var b = new Ledger(); a.Total = new Span(x); b.Total = new Span(4); "
            + "var p = a; p.Total += (p = b).Total; return b.Total.Ticks; }"
    )]
    public async Task WrongPostconditionsAreNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        Assert.That((await ResultAsync(member)).Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public async Task StaticsAreNotValuedForCodeTheirInitializationRuns()
    {
        var result = await ResultAsync(
            "public static long M() => L.First.V + 1;",
            "public readonly struct L { public static readonly L First = new L(C.M()); private readonly long v; "
                + "public L(long v) { this.v = v; } public long V => v; } "
                + "[ContractFor(typeof(C))] public static class Companion { "
                + "public static long M() { Contract.Ensures(Contract.Result<long>() == 2); return 0; } }"
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public async Task StaticsAreValuedForCodeTheirInitializationDoesNotRun()
    {
        var result = await ResultAsync(
            "public static long M() => L.First.V + 1;",
            "public readonly struct L { public static readonly L First = new L(Seed()); private readonly long v; "
                + "public L(long v) { this.v = v; } public long V => v; private static long Seed() => 1; } "
                + "[ContractFor(typeof(C))] public static class Companion { "
                + "public static long M() { Contract.Ensures(Contract.Result<long>() == 2); return 0; } }"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[ZeroAllocations] public static long M(long x) { return new Span(x).Ticks; }")]
    [TestCase("[EffectContract(SharpProofEffect.None)] public static long M(long x) { return new Span(x).Ticks; }")]
    [TestCase("[ZeroAllocations] public static long M() { return Limits.Wide.High; }")]
    public async Task MakingAValueIsNotAnAllocation(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        Assert.That((await ResultAsync(member)).Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("[EnforcePure] public static long M(long x) { return new Noisy(x).Ticks; }")]
    [TestCase("[EnforcePure] public static long M(long x) { State = 1; return new Span(x).Ticks; }")]
    [TestCase("[EnforcePure] public static long M() { return default(Initialized).Ticks; }")]
    [TestCase("[EnforcePure] public static long M(Initialized value) { return value.Ticks; }")]
    [TestCase("[EnforcePure] public static long M(long x) { return new Initialized(x).Ticks; }")]
    [TestCase("[EnforcePure] public static long M() { return Loud.Four.Ticks; }")]
    [TestCase("[EnforcePure] public static long M(long x) { return new Bumped(x).V; }")]
    [TestCase("[EnforcePure] public static long M(int x) { return new Bumped(x).V; }")]
    [TestCase("[EnforcePure] public static void M(ref Span s) { s += new Span(1); }")]
    [TestCase("[EnforcePure] public static void M(Ledger ledger) { ledger.Total += new Span(1); }")]
    public async Task RealEffectsAreNotProvenPure(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        Assert.That((await ResultAsync(member)).Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("[EnforcePure] public static Span[] M(long x) { var a = new Span[2]; a[0] = new Span(x); return a; }", false)]
    [TestCase(
        "[EnforcePure] public static Limits[] M() { var a = new Limits[2]; for (int i = 0; i < a.Length; i++) { a[i] = Limits.Wide; } return a; }",
        false
    )]
    [TestCase("[EnforcePure] public static void M(Span[] a, long x) { a[0] = new Span(x); }", true)]
    public async Task ElementStoresAreRefutedOnlyForTheCallersArrays(string member, bool refuted)
    {
        ArgumentNullException.ThrowIfNull(member);

        var outcome = (await ResultAsync(member)).Outcome;

        Assert.That(outcome == WorkerClaimOutcome.Refuted, Is.EqualTo(refuted), outcome.ToString());
    }

    [Test]
    public async Task MutableStructsAreModeled()
    {
        var result = await ResultAsync(
            "public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x); return new Mutable(x).Ticks; }"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(4, true)]
    [TestCase(5, false)]
    public async Task InitOnlyUpdatesPreserveTheOriginalValueAndChangeTheCopy(int units, bool valid)
    {
        var result = await ResultAsync(
            "public static bool M(int n) { Contract.Ensures(Contract.Result<bool>()); " +
                $"var p = new Price(n, 3); var q = p with {{ Units = {units} }}; " +
                "return p.Units == n && q.Units == 4 && q.Rate == 3; }",
            "public readonly record struct Price(int Units, int Rate);"
        );

        Assert.That(result.Outcome, Is.EqualTo(valid ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [Test]
    public async Task ACustomInitAccessorCannotBeTreatedAsAFieldStore()
    {
        var result = await ResultAsync(
            "public static int M() { Contract.Ensures(Contract.Result<int>() == 4); " +
                "var p = default(Price); return (p with { Units = 4 }).Units; }",
            "public readonly struct Price { private readonly int units; " +
                "public int Units { get => units; init => units = value + 1; } }"
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task GenericStructsStayUnknown()
    {
        var result = await ResultAsync(
            "public static long M(long x) { Contract.Ensures(Contract.Result<long>() == x); return new Box<long>(x).Ticks; }",
            "public struct Box<T> { public T Ticks; public Box(T ticks) { Ticks = ticks; } }"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member, string outside = "")
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(outside);
        using var project = await ShadowTestProject.CreateAsync(
            Types + "\npublic static class C { public static int State; " + member + " }\n" + outside + "\n"
        );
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
