using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class StaticStateAndTypeInitializerSoundnessTests
{
    private const string SharedTypes = """
        using System.Threading.Tasks;
        using SharpProof.Attributes;

        public sealed class Box { public int Value; public static Box? Shared; }

        public class BeforeInit
        {
            private static readonly int s_token = Touch();
            private static int Touch() { if (Box.Shared != null) { Box.Shared.Value++; } return 1; }
            private readonly int _x;
            public BeforeInit(int x) { _x = x; }
            public int PureAdd(int y) => unchecked(_x + y);
            public static int ReadToken() => s_token;
            public int OpaqueBody() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
            public int ReadsStatic() => s_token;
        }

        public readonly struct BeforeStruct
        {
            private static readonly int s_token = Touch();
            private static int Touch() { if (Box.Shared != null) { Box.Shared.Value++; } return 1; }
            public readonly int X;
            public BeforeStruct(int x) { X = x; }
            public int Double() => unchecked(X + X);
            public int ReadsStatic() => s_token;
            public int ReadValue() => X + s_token;
        }

        public class ExplicitInit
        {
            static ExplicitInit() { if (Box.Shared != null) { Box.Shared.Value++; } }
            public static int Counter;
            public static volatile int Flag;
            public static event System.Action? OnTick;
            public static int Bump(ref int x) { x += 1; return x; }
            public static int Read(int value) => Counter + value;
            public static async Task RunAsync() { await Task.Yield(); }
            public static async Task<int> GetAsync() { await Task.Yield(); return 42; }
            public ExplicitInit() { }
            public ExplicitInit(int x) { Counter = x; }
        }

        public static class NewStructuralAdmitted
        {
            public static readonly Task Done = Task.CompletedTask;
            public static readonly Task DelayedZero = Task.Delay(0);
            public static readonly bool SameType = typeof(int) == typeof(int);
            public static readonly bool IsRef = System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<string>();
            public static int Identity(int x) => x;
        }

        public static class NewClosedAdmitted
        {
            public static readonly System.Numerics.BigInteger Unit = System.Numerics.BigInteger.One << 1074;
            public static readonly double MinMag = System.Math.ScaleB(1d, -200);
            public static int Identity(int x) => x;
        }
        """;

    [TestCase(
        "public static int M(BeforeInit c, int y) { Contract.Requires(c != null); Contract.Ensures(Contract.Result<int>() == 1); _ = c.PureAdd(y); return 1; }"
    )]
    [TestCase(
        "public static int M(BeforeInit c) { Contract.Requires(c != null); Contract.Ensures(Contract.Result<int>() == 1); _ = c.OpaqueBody(); return 1; }"
    )]
    [TestCase("public static int M(BeforeStruct s) { Contract.Ensures(Contract.Result<int>() == 1); _ = s.Double(); return 1; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 1); ExplicitInit.Bump(ref x); return 1; }")]
    [TestCase("public static async Task<int> M() { int x = 1; await ExplicitInit.RunAsync(); return Positive(x); }")]
    [TestCase("public static async Task<int> M() { int x = 1; _ = await ExplicitInit.GetAsync(); return Positive(x); }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); _ = new ExplicitInit(); return 1; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 1); _ = new ExplicitInit(x); return 1; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); _ = ExplicitInit.Flag; return 1; }")]
    [TestCase(
        "public static int M(System.Action h) { Contract.Ensures(Contract.Result<int>() == 1); ExplicitInit.OnTick += h; return 1; }"
    )]
    [TestCase(
        "public static int M(BeforeInit c) { Contract.Requires(c != null); Contract.Ensures(Contract.Result<int>() == 1); _ = c.ReadsStatic(); return 1; }"
    )]
    [TestCase("public static int M(BeforeStruct s) { Contract.Ensures(Contract.Result<int>() == 1); _ = s.ReadsStatic(); return 1; }")]
    [TestCase("public static int M(int? x) { Contract.Requires(x.HasValue); Contract.Ensures(Contract.Result<int>() == 1); if (x.HasValue) return Keep(x.Value); return BeforeInit.ReadToken(); } static int Keep(int n) => 1;")]
    [TestCase(
        "public static int M(BeforeStruct s, Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); int before = b.Value; _ = s.ReadValue(); return 1; }"
    )]
    [TestCase("[EnforcePure] public static int M(int x) => NewStructuralAdmitted.Identity(x);")]
    [TestCase("[EnforcePure] public static int M(int x) => NewClosedAdmitted.Identity(x);")]
    public async Task SoundLoweringProvesIndependentClaims(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await VerifyAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static int M(BeforeInit c, Box b) { Contract.Requires(c != null && b != null && b.Value == 1); Contract.Ensures(Contract.Result<int>() == 1); int before = b.Value; _ = c.ReadsStatic(); return before; }"
    )]
    [TestCase(
        "public static int M(BeforeStruct s, Box b) { Contract.Requires(b != null && b.Value == 1); Contract.Ensures(Contract.Result<int>() == 1); int before = b.Value; _ = s.ReadsStatic(); return before; }"
    )]
    [TestCase(
        "public static int M(BeforeInit c, Box b) { Contract.Requires(c != null && b != null && b.Value == 1); Contract.Ensures(Contract.Result<int>() == 1); _ = c.ReadsStatic(); return b.Value; }"
    )]
    [TestCase(
        "public static int M(BeforeStruct s, Box b) { Contract.Requires(b != null && b.Value == 1); Contract.Ensures(Contract.Result<int>() == 1); _ = s.ReadsStatic(); return b.Value; }"
    )]
    [TestCase("[EnforcePure] public static int M(int? x) { if (x.HasValue) return Keep(x.Value); return BeforeInit.ReadToken(); } static int Keep(int n) => n;")]
    [TestCase("[DoesNotThrow] public static int M(int? x) { if (x.HasValue) return Keep(x.Value); return BeforeInit.ReadToken(); } static int Keep(int n) => n;")]
    [TestCase("[EnforcePure] public static int M(BeforeInit c) => c == null ? 0 : c.ReadsStatic();")]
    [TestCase("[DoesNotThrow] public static int M(BeforeInit c) => c == null ? 0 : c.ReadsStatic();")]
    [TestCase("[EnforcePure] public static int M(BeforeStruct s) => s.ReadsStatic();")]
    [TestCase("[EnforcePure] public static int M(BeforeStruct s, Box b) => b.Value + s.ReadValue();")]
    [TestCase("[DoesNotThrow] public static int M(BeforeStruct s, Box b) => b.Value + s.ReadValue();")]
    [TestCase("[ZeroAllocations] public static int M(BeforeStruct s, Box b) => b.Value + s.ReadValue();")]
    [TestCase("[DoesNotThrow] public static int M(BeforeStruct s) => s.ReadsStatic();")]
    [TestCase("[EnforcePure] public static int M(BeforeInit c) => c == null ? 0 : c.OpaqueBody();")]
    [TestCase("[DoesNotThrow] public static int M(BeforeInit c) => c == null ? 0 : c.OpaqueBody();")]
    [TestCase("[ZeroAllocations] public static int M(BeforeInit c) => c == null ? 0 : c.OpaqueBody();")]
    [TestCase(
        "public static int M(Box b, int x) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); int before = b.Value; ExplicitInit.Bump(ref x); return b.Value == before ? 1 : 0; }"
    )]
    [TestCase(
        "public static async Task<int> M(Box b) { if (b == null || b.Value < 1) { return 0; } await ExplicitInit.RunAsync(); return Positive(b.Value); }"
    )]
    [TestCase(
        "public static int M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); int before = b.Value; _ = new ExplicitInit(); return b.Value == before ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M(Box b) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); int before = b.Value; _ = ExplicitInit.Flag; return b.Value == before ? 1 : 0; }"
    )]
    [TestCase("[DoesNotThrow] public static int M() => ExplicitInit.Flag;")]
    [TestCase("[EnforcePure] public static int M() => ExplicitInit.Flag;")]
    [TestCase("[ZeroAllocations] public static int M() => ExplicitInit.Flag;")]
    [TestCase("[DoesNotThrow] public static void M(System.Action h) { ExplicitInit.OnTick += h; }")]
    [TestCase("[EnforcePure] public static void M(System.Action h) { ExplicitInit.OnTick += h; }")]
    [TestCase("[ZeroAllocations] public static int M(int x) => NewStructuralAdmitted.Identity(x);")]
    [TestCase("[ZeroAllocations] public static int M(int x) => NewClosedAdmitted.Identity(x);")]
    public async Task UnsoundClaimsAreNeverProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await VerifyAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("new Quota()", 0, true)]
    [TestCase("new Quota()", 12, false)]
    [TestCase("new Quota(5)", 5, true)]
    [TestCase("new Quota(5)", 0, false)]
    public async Task StructDefaultConstructionUsesClrFieldValues(string creation, int expected, bool proven)
    {
        var result = await VerifySourceAsync($$"""
            using SharpProof.Attributes;
            public struct Quota
            {
                public int Limit = 12;
                public Quota(int limit) { Limit = limit; }
            }
            public static class Defaults
            {
                public static readonly int Initial = {{creation}}.Limit;
            }
            public static class Subject
            {
                public static int M()
                {
                    Contract.Ensures(Contract.Result<int>() == {{expected}});
                    return Defaults.Initial;
                }
            }
            """);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase("Defaults.Limit", 7, true)]
    [TestCase("Defaults.Limit", 5, false)]
    [TestCase("Defaults.Shared.Size", 7, false)]
    public async Task InitializerWritesThroughTheOriginalReceiver(string expression, int expected, bool proven)
    {
        var result = await VerifySourceAsync($$"""
            using SharpProof.Attributes;
            public sealed class Settings { public int Size { get; set; } }
            public static class Defaults
            {
                public static readonly Settings Shared = new Settings();
                public static readonly int Limit;
                static Defaults()
                {
                    var alias = Shared;
                    alias.Size = 4;
                    alias.Size++;
                    alias.Size += (alias = new Settings()).Size + 2;
                    Limit = Shared.Size;
                }
            }
            public static class Subject
            {
                public static int M()
                {
                    Contract.Ensures(Contract.Result<int>() == {{expected}});
                    return {{expression}};
                }
            }
            """);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase("byte n = 250; n += 10; Code = n;", 4, true)]
    [TestCase("byte n = 250; n += 10; Code = n;", 260, false)]
    [TestCase("sbyte n = -128; n >>>= 1; Code = n;", -64, true)]
    [TestCase("sbyte n = -128; n >>>= 1; Code = n;", 64, false)]
    [TestCase("short n = 1; n <<= 17; Code = n;", 0, true)]
    [TestCase("short n = 1; n <<= 17; Code = n;", 2, false)]
    [TestCase("byte n = 254; byte before = n++; n += 2; Code = before * 100 + n;", 25401, true)]
    [TestCase("byte n = 254; byte before = n++; n += 2; Code = before * 100 + n;", 25501, false)]
    [TestCase(
        "byte[] data = { 250, 1 }; var alias = data; int i = 0; int stored = data[i++] += (data = new byte[] { 10 })[0]; "
            + "Code = i * 1000 + alias[0] * 100 + data[0] * 10 + stored;",
        1504,
        true
    )]
    [TestCase(
        "byte[] data = { 250, 1 }; var alias = data; int i = 0; int stored = data[i++] += (data = new byte[] { 10 })[0]; "
            + "Code = i * 1000 + alias[0] * 100 + data[0] * 10 + stored;",
        2604,
        false
    )]
    [TestCase("byte n = 250; checked { n += 10; } Code = n;", 4, false)]
    [TestCase("byte n = 128; checked { n <<= 1; } Code = n;", 0, false)]
    [TestCase("short n = 10, divisor = 0; n %= divisor; Code = n;", 0, false)]
    public async Task ClosedIntegerUpdatesProveOnlyTheStoredValue(string body, int expected, bool proven)
    {
        var result = await VerifySourceAsync($$"""
            using SharpProof.Attributes;
            public static class Defaults
            {
                public static readonly int Code;
                static Defaults() { {{body}} }
            }
            public static class Subject
            {
                public static int M()
                {
                    Contract.Ensures(Contract.Result<int>() == {{expected}});
                    return Defaults.Code;
                }
            }
            """);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase("n", true)]
    [TestCase("b.Value", false)]
    public async Task ACallbackCanRunTheInitializerOfItsStaticCallee(string returned, bool proven)
    {
        ArgumentNullException.ThrowIfNull(returned);
        var result = await VerifyAsync($$"""
            public static int M(Box b, int n)
            {
                Contract.Requires(b != null && b.Value == n);
                Contract.Ensures(Contract.Result<int>() == n);
                Box.Shared = b;
                System.Func<int, int> read = value => ExplicitInit.Read(value);
                _ = read(n);
                return {{returned}};
            }
            """);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase(12, true)]
    [TestCase(7, false)]
    public async Task IndexerComputesAStaticPrice(int expected, bool proven)
    {
        var result = await VerifySourceAsync($$"""
            using SharpProof.Attributes;
            public sealed class Prices
            {
                private readonly int[] values = { 7, 12, 20 };
                public int this[int index] { get { return values[index]; } }
            }
            public static class Defaults
            {
                public static readonly int Standard = new Prices()[1];
            }
            public static class Subject
            {
                public static int M()
                {
                    Contract.Ensures(Contract.Result<int>() == {{expected}});
                    return Defaults.Standard;
                }
            }
            """);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase("((BigInteger.One << 70) | 9) & 15", 9, true)]
    [TestCase("((BigInteger.One << 70) | 9) & 15", 0, false)]
    [TestCase("(BigInteger.MinusOne ^ 3) & 15", 12, true)]
    [TestCase("(BigInteger.MinusOne ^ 3) & 15", 3, false)]
    [TestCase("BigInteger.One >> -3", 8, true)]
    [TestCase("BigInteger.One >> -3", 0, false)]
    [TestCase("(BigInteger.One << 70) | 9", 9, false)]
    [TestCase("(BigInteger.One | 9) / BigInteger.Zero", 9, false)]
    public async Task ClosedIntegerAlgebraProvesOnlyTheExactResult(string expression, int expected, bool proven)
    {
        var result = await VerifySourceAsync($$"""
            using System.Numerics;
            using SharpProof.Attributes;
            public static class Defaults
            {
                public static readonly int Mask = unchecked((int)({{expression}}));
            }
            public static class Subject
            {
                public static int M()
                {
                    Contract.Ensures(Contract.Result<int>() == {{expected}});
                    return Defaults.Mask;
                }
            }
            """);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase("public int M(string text) { Contract.Ensures(Contract.Result<int>() == 1); _ = Lookup.Read(Key(text), culture); return 1; }", true)]
    [TestCase("[EnforcePure] public int M(string text) => Lookup.Read(Key(text), culture);", false)]
    [TestCase("[DoesNotThrow] public int M(string text) => Lookup.Read(Key(text), culture);", false)]
    public async Task VirtualArgumentAndStaticLookupRetainTheirEffects(string member, bool proven)
    {
        ArgumentNullException.ThrowIfNull(member);
        var result = await VerifySourceAsync($$"""
            using SharpProof.Attributes;
            public static class Lookup
            {
                private static readonly int seed = System.Console.Read();
                public static int Read(string text, string culture) => seed;
            }
            public class Subject
            {
                private readonly string culture = "default";
                protected virtual string Key(string text) => text;
                {{member}}
            }
            """);
        Assert.That(result.Outcome, Is.EqualTo(proven ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [TestCase("new[] { new System.DateTime(2024, 1, 1), new System.DateTime(2024, 4, 1) }", 2, true)]
    [TestCase("new[] { new System.DateTime(2024, 1, 1), new System.DateTime(2024, 4, 1) }", 1, false)]
    [TestCase("new[] { new System.Guid(\"00000000-0000-0000-0000-000000000001\") }", 1, true)]
    [TestCase("new[] { new System.DateTime(2024, 1, 1), new System.DateTime(2023, 2, 29) }", 2, false)]
    [TestCase("new[] { new System.DateTime(2024, 1, 1), Fail() }", 2, false)]
    public async Task ClosedVectorLengthRequiresAValidInitializer(string expression, int expected, bool proven)
    {
        var result = await VerifySourceAsync($$"""
            using SharpProof.Attributes;
            public static class Defaults
            {
                static System.DateTime Fail() => throw new System.InvalidOperationException();
                public static readonly int Count = ({{expression}}).Length;
            }
            public static class Subject
            {
                public static int M()
                {
                    Contract.Ensures(Contract.Result<int>() == {{expected}});
                    return Defaults.Count;
                }
            }
            """);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase(221, true)]
    [TestCase(212, false)]
    public async Task ClosedVectorInitializerRetainsThePreviousArrayAndElementEffects(int expected, bool proven)
    {
        var result = await VerifySourceAsync($$"""
            using SharpProof.Attributes;
            public static class Defaults
            {
                public static readonly int Count;
                static Defaults()
                {
                    int count = 0;
                    var starts = new[]
                    {
                        ++count == 1 ? new System.DateTime(2024, 1, 1) : new System.DateTime(2024, 4, 31),
                        ++count == 2 ? new System.DateTime(2024, 4, 1) : new System.DateTime(2024, 4, 31)
                    };
                    var alias = starts;
                    starts = new[] { new System.DateTime(2024, 7, 1) };
                    Count = count * 100 + alias.Length * 10 + starts.Length;
                }
            }
            public static class Subject
            {
                public static int M()
                {
                    Contract.Ensures(Contract.Result<int>() == {{expected}});
                    return Defaults.Count;
                }
            }
            """);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    private static Task<WorkerClaimResult> VerifyAsync(string member)
    {
        return VerifySourceAsync(
            SharedTypes
                + "\npublic static class Subject { public static int Positive(int x) { Contract.Requires(x > 0); return x; } "
                + member
                + " }\n"
        );
    }

    private static async Task<WorkerClaimResult> VerifySourceAsync(string source)
    {
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("Subject.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect or WorkerClaimKind.CallPrecondition
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
