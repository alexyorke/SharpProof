using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class InitializedStaticPropertyReadTests
{
    private const string Types = """
        using SharpProof.Attributes;
        public static class Cache
        {
            private static int _hits = 5;
            public static System.Collections.Generic.List<int> Items { get; } = new System.Collections.Generic.List<int>();
            public static int Hits { get; set; } = 5;
            public static int Misses => _hits;
            public static int Total { get { return _hits; } }
        }
        public static class Loud
        {
            public static int Count { get; set; }
            static Loud() { System.Console.WriteLine(); }
        }
        public static class Eager
        {
            public static int Count { get; set; } = Touch();
            public static int Constant => 3;
            public static int Computed { get { System.Console.WriteLine(); return Count; } }
            public static int Read(int x) => Count + x;
            public static int Choose(int x) => x > 0 ? Count : Count + 1;
            private static int _custom;
            public static int Custom { get => _custom + Count; set => _custom = value + Count; }
            private static int Touch() { System.Console.WriteLine(); return 1; }
        }
        public sealed class EagerReader
        {
            private static readonly int Token = System.Console.Read();
            public int Value => Token;
        }
        public struct EagerStruct
        {
            public static int Count = Touch();
            public static int Auto { get; set; } = Touch();
            public static int Computed { get { System.Console.WriteLine(); return Count; } }
            private static int Touch() { System.Console.WriteLine(); return 1; }
        }
        public sealed class OptionBox { public int Count; public string Label { get; set; } }
        public static class OptionsCache
        {
            public static readonly OptionBox Default = new OptionBox { Count = 5, Label = "ok" };
        }
        public sealed class Box { public int Value; }
        public static class H
        {
            public static int Tag(object o, int x) { return x + 1; }
        }
        """;

    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); return Cache.Hits >= 0 ? x + 1 : x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); return H.Tag(Cache.Items, x); }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); return Cache.Misses >= 0 ? x + 1 : x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); return Cache.Total >= 0 ? x + 1 : x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); return Loud.Count >= 0 ? x + 1 : x + 1; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); return Eager.Count >= 0 ? x + 1 : x + 1; }"
    )]
    [TestCase(
        "public static int M(bool read, int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); if (read) _ = Eager.Count; return x + 1; }"
    )]
    [TestCase("public static int M(EagerReader reader, bool read) { Contract.Ensures(Contract.Result<int>() == 1); if (read) _ = reader.Value; return 1; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 3); var ignored = Eager.Count; return 3; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 3); return Eager.Constant; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 3); var ignored = Eager.Computed; return 3; }")]
    [TestCase(
        "public static int M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 3); int before = b.Value; var _ = EagerStruct.Auto; return 3; }"
    )]
    [TestCase(
        """
        static C() { System.Console.WriteLine(); }
        public readonly struct Token
        {
            public static System.Collections.Generic.IList<Token> None => System.Array.Empty<Token>();
        }
        public static int M(string sql)
        {
            Contract.Ensures(Contract.Result<int>() == 3);
            if (string.IsNullOrEmpty(sql)) _ = Token.None;
            return 3;
        }
        """
    )]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 3); var ignored = EagerStruct.Count; return 3; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 3); var ignored = EagerStruct.Computed; return 3; }")]
    [TestCase("public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); return H.Tag(OptionsCache.Default, x); }")]
    [TestCase("public static int M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 3); _ = Eager.Read(b.Value + 1); return 3; }")]
    [TestCase("public static int M(int x) { Contract.Requires(x > 0 && x < 100); Contract.Ensures(Contract.Result<int>() == 3); _ = Eager.Choose(x); return 3; }")]
    public async Task AdmittedInitializerStaticPropertiesAreRead(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("new System.Lazy<int>(() => 42)", 7)]
    [TestCase("new System.Lazy<int>(() => 42)", 8)]
    [TestCase("new System.Collections.Generic.List<int>(4)", 7)]
    [TestCase("new System.Collections.Generic.List<int>(4)", 8)]
    public async Task FinishedFrameworkCreationPreservesTheLaterStaticValue(string creation, int expected)
    {
        ArgumentNullException.ThrowIfNull(creation);
        var result = await ResultAsync(
            $$"""
            public static int M()
            {
                Contract.Ensures(Contract.Result<int>() == {{expected}});
                return FrameworkCache.Done;
            }
            """,
            $$"""
            public static class FrameworkCache
            {
                private static readonly object Cache = {{creation}};
                public static readonly int Done = 7;
            }
            """);

        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(expected == 7), result.Reason.ToString());
    }

    [TestCase("left.Length == right.Length", "offset", true)]
    [TestCase("left.Length == right.Length", "selected", false)]
    [TestCase("-left.Length < -right.Length", "offset", true)]
    [TestCase("-left.Length < -right.Length", "selected", false)]
    [TestCase("~left.Length == -1", "offset", true)]
    [TestCase("~left.Length == -1", "selected", false)]
    [TestCase("unchecked((byte)left.Length) == right.Length", "offset", true)]
    [TestCase("unchecked((byte)left.Length) == right.Length", "selected", false)]
    public async Task ComposedSelectorsPreserveEntryValuesAndForgetInitializerResults(string condition, string returned, bool proven)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(returned);
        var result = await ResultAsync($$"""
            public static int M(string left, string right, int offset)
            {
                Contract.Ensures(Contract.Result<int>() == offset);
                int selected = {{condition}} ? SelectorCache<int>.Value : SelectorCache<int>.Direct;
                return {{returned}};
            }
            """, """
            public static class SelectorCache<T>
            {
                public static int Direct = System.Environment.TickCount;
                public static int Value { get; set; }
            }
            """);

        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody), result.Diagnostic?.ToString());
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 5); return Cache.Hits; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 5); return Cache.Misses; }")]
    [TestCase("public static object M() { Contract.Ensures(Contract.Result<object>() != null); return Cache.Items; }")]
    [TestCase("[EnforcePure] public static int M() { return Cache.Hits; }")]
    [TestCase("[EnforcePure] public static int M() { return Cache.Total; }")]
    [TestCase("[EnforcePure] public static object M() { return Cache.Items; }")]
    [TestCase("[ZeroAllocations] public static int M() { return Cache.Hits; }")]
    [TestCase("[DoesNotThrow] public static int M() { return Loud.Count; }")]
    [TestCase("[EnforcePure] public static int M() { return Loud.Count; }")]
    [TestCase("[ZeroAllocations] public static int M() { return Loud.Count; }")]
    [TestCase(
        "public static int M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); int before = b.Value; var _ = Loud.Count; return before == b.Value ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < 1000 && x > -1000); Contract.Ensures(Contract.Result<int>() == x + 1); return Eager.Count >= 0 ? x + 1 : x; }"
    )]
    [TestCase("public static int M(bool read) { Contract.Ensures(Contract.Result<int>() == 1); return read ? Eager.Count : 1; }")]
    [TestCase("[DoesNotThrow] public static int M(bool read) => read ? Eager.Count : 0;")]
    [TestCase("[EnforcePure] public static int M(bool read) => read ? Eager.Count : 0;")]
    [TestCase("[ZeroAllocations] public static int M(bool read) => read ? Eager.Count : 0;")]
    [TestCase("public static int M(EagerReader reader, bool read) { Contract.Ensures(Contract.Result<int>() == 1); return read ? reader.Value : 1; }")]
    [TestCase("[DoesNotThrow] public static int M(EagerReader reader, bool read) => read ? reader.Value : 0;")]
    [TestCase("[EnforcePure] public static int M(EagerReader reader, bool read) => read ? reader.Value : 0;")]
    [TestCase("[ZeroAllocations] public static int M(EagerReader reader, bool read) => read ? reader.Value : 0;")]
    [TestCase("[DoesNotThrow] public static int M() => Eager.Count;")]
    [TestCase("[DoesNotThrow] public static int M() => Eager.Constant;")]
    [TestCase("[EnforcePure] public static int M() => Eager.Constant;")]
    [TestCase("[ZeroAllocations] public static int M() => Eager.Constant;")]
    [TestCase("[EnforcePure] public static int M() => Eager.Count;")]
    [TestCase("[ZeroAllocations] public static int M() => Eager.Count;")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); return Eager.Count; }")]
    [TestCase("[DoesNotThrow] public static int M() => Eager.Computed;")]
    [TestCase("[EnforcePure] public static int M() => Eager.Computed;")]
    [TestCase("[ZeroAllocations] public static int M() => Eager.Computed;")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); return Eager.Computed; }")]
    [TestCase(
        "public static int M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); int before = b.Value; var _ = Eager.Computed; return before == b.Value ? 1 : 0; }"
    )]
    [TestCase("[DoesNotThrow] public static void M(int x) { Eager.Custom = x; }")]
    [TestCase("[EnforcePure] public static void M(int x) { Eager.Custom = x; }")]
    [TestCase("[ZeroAllocations] public static void M(int x) { Eager.Custom = x; }")]
    [TestCase(
        "public static int M(Box b) { Contract.Requires(b != null && b.Value == 1); Contract.Ensures(Contract.Result<int>() == 1); int before = b.Value; var _ = EagerStruct.Auto; return before; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(int[] a) => a[0] + EagerStruct.Auto;")]
    [TestCase("[EnforcePure] public static int M(Box b) => b.Value + EagerStruct.Auto;")]
    [TestCase("[ZeroAllocations] public static int M(Box b) => b.Value + EagerStruct.Auto;")]
    [TestCase(
        """
        static C() { System.Console.WriteLine(); }
        public readonly struct Token
        {
            public static System.Collections.Generic.IList<Token> None
            {
                get { System.Console.WriteLine(); return System.Array.Empty<Token>(); }
            }
        }
        [EnforcePure] public static object M() => Token.None;
        """
    )]
    [TestCase("[DoesNotThrow] public static int M() => EagerStruct.Count;")]
    [TestCase("[EnforcePure] public static int M() => EagerStruct.Count;")]
    [TestCase("[ZeroAllocations] public static int M() => EagerStruct.Count;")]
    [TestCase("[DoesNotThrow] public static int M() => EagerStruct.Computed;")]
    [TestCase("[EnforcePure] public static int M() => EagerStruct.Computed;")]
    [TestCase("[ZeroAllocations] public static int M() => EagerStruct.Computed;")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); return EagerStruct.Count; }")]
    [TestCase("[EnforcePure] public static object M() => OptionsCache.Default;")]
    [TestCase("[ZeroAllocations] public static object M() => OptionsCache.Default;")]
    [TestCase("public static int M(Box b) { Contract.Requires(b != null && b.Value == 1); Contract.Ensures(Contract.Result<int>() == 1); int before = b.Value; _ = Eager.Read(b.Value + 1); return before; }")]
    [TestCase("[EnforcePure] public static int M(Box b) { Contract.Requires(b != null); return Eager.Read(b.Value + 1); }")]
    [TestCase("[DoesNotThrow] public static int M(Box b) { Contract.Requires(b != null); return Eager.Read(b.Value + 1); }")]
    public async Task TheReadStaysConservative(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static object M(J? j) { Contract.Ensures(true); try { return (bool?)j; } catch (System.ArgumentException) { return null; } }"
    )]
    [TestCase("public static object M(J? j) { Contract.Ensures(true); return (bool?)j; }")]
    public async Task ABoxedUnsupportedNullableIsApproximatedAsTheBox(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(
            member,
            "public struct J { static int s = System.Environment.TickCount; public static explicit operator bool(J v) { return s != 0; } }\n"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member, string extra = "")
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(extra);
        using var project = await ShadowTestProject.CreateAsync(Types + extra + "\npublic static class C { " + member + " }\n");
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
