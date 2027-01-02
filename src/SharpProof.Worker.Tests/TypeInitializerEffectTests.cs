using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
internal sealed class TypeInitializerEffectTests
{
    private const string Body = "public static int Target(int x) { return x; }";
    private const string ForwardedPage =
        "private class Header { public readonly string Title; "
        + "protected Header(string title) { Title = title ?? throw new System.ArgumentNullException(nameof(title)); } } "
        + "private sealed class Page<T> : Header { public readonly T Item; "
        + "public Page(T item, string title) : this(title: title, count: 1, item: item) {} "
        + "private Page(T item, string title, int count) : base(title) { Item = item; } }";

    private const string FreshEntryEffects =
        "SharpProofEffect.Allocates | SharpProofEffect.ReadsStaticState | SharpProofEffect.WritesStaticState";

    [TestCase("private static readonly int[] Cache = new int[3];", FreshEntryEffects, Body, true)]
    [TestCase("private static int Size = 1;", FreshEntryEffects, Body, true)]
    [TestCase("private static readonly int[] Cache = Admitted.Data;", FreshEntryEffects, Body, true)]
    [TestCase(
        "private static readonly int[] Cache = new int[3];",
        "SharpProofEffect.ReadsStaticState | SharpProofEffect.WritesStaticState", Body, false
    )]
    [TestCase("private static int Size = 1;", "SharpProofEffect.Allocates | SharpProofEffect.ReadsStaticState", Body, false)]
    [TestCase(
        "private static readonly int[] Cache = Admitted.Data;",
        "SharpProofEffect.Allocates | SharpProofEffect.WritesStaticState", Body, false
    )]
    [TestCase("static C() { System.Console.WriteLine(); }", FreshEntryEffects, Body, false)]
    [TestCase(
        "private static readonly int[] Cache = new int[3];", FreshEntryEffects,
        "public static int Target(int[] a) { Contract.Requires(a != null && a.Length > 0); a[0] = 1; return 0; }", false
    )]
    [TestCase(
        "private static readonly int[] Cache = new int[3];", FreshEntryEffects,
        "public static int Target(int x) { return 1 / x; }", false
    )]
    public async Task ExplicitEffectsMustCoverBothInitializationAndTheBody(string members, string effects, string body, bool proven)
    {
        ArgumentNullException.ThrowIfNull(effects);
        var result = await VerifyAsync(
            members, "[EffectContract(" + effects + ", Complete = true)]", NativeEffectSiteVerifier.VerifyEffectContractAsync, body
        );
        Assert.That(result.Outcome, proven ? Is.TypeOf<ProvenOutcome>() : Is.Not.TypeOf<ProvenOutcome>(), result.Reason.ToString());
    }

    [TestCase("private static readonly int[] Cache = new int[3];")]
    [TestCase("private static readonly string[] Names = [\"First\", \"Second\"];")]
    [TestCase("private static readonly object Gate = new object();")]
    [TestCase("private static readonly object Boxed = 5;")]
    [TestCase("public static System.Func<int, int> Twice { get; } = x => x * 2;")]
    [TestCase("private static readonly System.Func<int, int> Same = Identity; private static int Identity(int x) => x;")]
    [TestCase("private static readonly Era Common = new Era(\"CE\");")]
    [TestCase(
        "private static readonly Page Default = new Page { Count = 3 }; "
            + "private sealed class Page { public int Count; public Page() : this(2) {} private Page(int count) { Count = count; } }"
    )]
    [TestCase(
        "private static readonly Page Default = new Page { Count = 3 }; "
            + "private class Header { public int Size; protected Header(int size) { Size = size; } } "
            + "private sealed class Page : Header { public int Count; public Page() : this(size: 2, id: 1) {} "
            + "private Page(int id, int size) : base(size) { Count = id; } }"
    )]
    [TestCase(
        "private static readonly Page<int> Default = new Page<int>(7); "
            + "private sealed class Page<T> { public readonly T Item; public readonly int Count; public Page(T item) : this(item, 1) {} "
            + "private Page(T item, int count) { Item = item; Count = count; } }"
    )]
    [TestCase(
        "private static readonly Page<int> Default = new Page<int>(7); "
            + "private class Header { public readonly int Count; protected Header(int count) { Count = count; } } "
            + "private sealed class Page<T> : Header { public readonly T Item; public Page(T item) : this(count: 2, item: item) {} "
            + "private Page(T item, int count) : base(count) { Item = item; } }"
    )]
    [TestCase("private static readonly Page<int> Default = new Page<int>(7, \"first\"); " + ForwardedPage)]
    [TestCase("private static readonly object Gate; static C() { Gate = new object(); }")]
    [TestCase(
        "private static readonly int Cached = Load(); static int Load() { int x = Data.Value.Number; return x; } "
            + "private static class Data { public static readonly Cell Value; } "
            + "private readonly struct Cell { public readonly int Number; public readonly object Reference; }"
    )]
    [TestCase(
        "private sealed class Prices { private readonly int[] values = { 7, 12, 20 }; "
            + "public int this[int index] { get { return values[index]; } } } "
            + "private static readonly int Standard = new Prices()[1];"
    )]
    [TestCase(
        "private sealed class Settings { public int Size { get; set; } } private static readonly int Limit; "
            + "static C() { var options = new Settings(); options.Size = 4; options.Size += 2; Limit = options.Size; }"
    )]
    [TestCase("private static readonly int[] Copy = Admitted.Data;")]
    [TestCase("private static readonly object[] NoArguments = System.Array.Empty<object>();")]
    [TestCase("private static readonly Era[] NoEras = System.Array.Empty<Era>();")]
    [TestCase("private static readonly Era[] NoEras = [];")]
    [TestCase("private static readonly System.Type Key = typeof(Era);")]
    [TestCase("private static readonly int Months = new[] { new System.DateTime(2024, 1, 1), new System.DateTime(2024, 4, 1) }.Length;")]
    [TestCase("private static readonly System.Type[] NoTypes = System.Type.EmptyTypes;")]
    [TestCase("private static readonly System.Collections.Generic.IEqualityComparer<string> Names = System.StringComparer.Ordinal;")]
    [TestCase("private static readonly object Half = 0.5m;")]
    [TestCase("private static readonly System.Globalization.IdnMapping Mapping = new();")]
    [TestCase("private static readonly int Mask = (int)(((System.Numerics.BigInteger.One << 70) | 9) & 15);")]
    [TestCase("private static readonly System.Buffers.SearchValues<char> Chars = System.Buffers.SearchValues.Create(\"<>&\");")]
    [TestCase("private static readonly System.TimeSpan Window = System.TimeSpan.FromSeconds(30);")]
    [TestCase("private static readonly System.Threading.AsyncLocal<Era> Current = new();")]
    [TestCase("private static readonly System.Threading.SemaphoreSlim Gate = new(1, 4);")]
    [TestCase("private static readonly System.Text.UTF8Encoding Utf8 = new(false);")]
    [TestCase("private static readonly System.Lazy<int> Size = new(() => 4, true);")]
    [TestCase("private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"^\\\\d{3}-[a-z]+$\");")]
    [TestCase(
        "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"\\\\s+\", System.Text.RegularExpressions.RegexOptions.Compiled, System.TimeSpan.FromSeconds(1));"
    )]
    [TestCase("private static readonly System.Version Floor = new(\"1.2.3\");")]
    [TestCase("private static readonly System.DateTime Epoch = new(1970, 1, 1, 0, 0, 0, 0, System.DateTimeKind.Utc);")]
    [TestCase("private static readonly System.Net.Http.HttpMethod Verb = new(\"PATCH\");")]
    [TestCase("private static readonly System.Net.Http.HttpRequestOptionsKey<string> Key = new(\"Name\");")]
    [TestCase("private static readonly System.Threading.Tasks.Task<bool> True = System.Threading.Tasks.Task.FromResult(true);")]
    [TestCase("private static readonly string Name = typeof(Era).Name;")]
    [TestCase("private static readonly string Ns = typeof(System.Collections.Generic.List<int>).Namespace;")]
    [TestCase("private static readonly System.Version Floor = new(1, 2, 3);")]
    [TestCase("private static readonly System.Version Floor = new(0, 0, 0, 0);")]
    [TestCase("private static readonly System.DateTime Epoch = new(2020, 2, 29);")]
    [TestCase("private static readonly System.DateTime Stamp = new(2021, 12, 31, 23, 59, 59);")]
    [TestCase("private static readonly System.DateTime Ticks = new(3155378975999999999L, System.DateTimeKind.Utc);")]
    [TestCase("private static readonly int[] Copy = Exposed.Table;")]
    [TestCase("private static readonly System.Collections.Generic.IEnumerable<Era> NoEras = System.Linq.Enumerable.Empty<Era>();")]
    [TestCase("private static readonly System.Collections.Concurrent.ConcurrentQueue<Era> Pool = new();")]
    [TestCase(
        "private static readonly System.Collections.Generic.Dictionary<System.Type, int> Codes = new() { { typeof(int), 1 }, { typeof(Era), 2 } };"
    )]
    [TestCase("private static readonly System.Collections.Generic.HashSet<System.Type> Scalars = new() { typeof(bool), typeof(string) };")]
    [TestCase("private static readonly System.Text.Encoding Utf8 = System.Text.Encoding.UTF8;")]
    [TestCase("private static readonly System.Text.UTF8Encoding Utf8 = new();")]
    [TestCase("private static readonly System.Threading.Lock Guard = new();")]
    [TestCase("private static readonly System.Globalization.CultureInfo Culture = System.Globalization.CultureInfo.InvariantCulture;")]
    [TestCase("private static readonly System.TimeSpan Zero = System.TimeSpan.Zero;")]
    [TestCase("private static readonly System.Threading.ThreadLocal<int> Local = new(() => 1);")]
    [TestCase("private static readonly byte[] Buffer = System.GC.AllocateUninitializedArray<byte>(16);")]
    [TestCase("private static readonly System.Collections.Generic.List<int> Empty = [];")]
    [TestCase(
        "private static readonly System.Collections.ObjectModel.ReadOnlyDictionary<int, int> Map = new(new System.Collections.Generic.Dictionary<int, int> { { 1, 2 } });"
    )]
    [TestCase("private static readonly System.Threading.Tasks.TaskScheduler DefaultScheduler = System.Threading.Tasks.TaskScheduler.Default;")]
    [TestCase("private static readonly System.Net.Http.HttpMethod Verb = System.Net.Http.HttpMethod.Get;")]
    [TestCase("private static readonly System.Net.IPAddress Loopback = System.Net.IPAddress.Loopback;")]
    [TestCase("private static readonly System.Guid Id = new System.Guid(\"01234567-89ab-cdef-0123-456789abcdef\");")]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableHashSet<string> Names = System.Collections.Immutable.ImmutableHashSet.Create(System.StringComparer.Ordinal, \"a\");"
    )]
    public async Task FreshValuesProvePurityAndCapabilities(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        var purity = await VerifyAsync(members, "[EnforcePure]", NativeEffectSiteVerifier.VerifyPurityAsync);
        var capabilities = await VerifyAsync(
            members,
            "[AllowedCapabilities(SharpProofCapability.None)]",
            NativeEffectSiteVerifier.VerifyCapabilitiesAsync
        );
        var allocation = await VerifyAsync(members, "[ZeroAllocations]", NativeEffectSiteVerifier.VerifyAsync);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(purity.Outcome, Is.TypeOf<ProvenOutcome>());
            Assert.That(capabilities.Outcome, Is.TypeOf<ProvenOutcome>());
            Assert.That(allocation.Outcome, Is.Null);
            Assert.That(allocation.Reason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
        }
    }

    [TestCase("private static readonly string Name = \"CE\";")]
    [TestCase("static C() { }")]
    [TestCase("private static readonly int Limit; static C() { Limit = 3; }")]
    [TestCase("private static readonly Point Origin = new Point(0);")]
    [TestCase(
        "private static readonly int Cached = Load(); static int Load() { int x = Data.Value.Number; return x; } "
            + "private static class Data { public static readonly Cell Value; } "
            + "private readonly struct Cell { public readonly int Number; }"
    )]
    [TestCase("private static readonly string Empty = string.Empty;")]
    [TestCase("private static readonly string Separator = System.Environment.NewLine;")]
    [TestCase("private static readonly int Count; static C() { byte n = 250; n += 10; Count = n; }")]
    [TestCase(
        "private static readonly double Scale = 3 / 1024.0; private static readonly long Bits = (long)System.Math.Ceiling(-Scale * 8);"
    )]
    public async Task ConstantsProveAllocationClaims(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        var allocation = await VerifyAsync(members, "[ZeroAllocations]", NativeEffectSiteVerifier.VerifyAsync);

        Assert.That(allocation.Outcome, Is.TypeOf<ProvenOutcome>());
    }

    [TestCase(
        "private static readonly int[] Cache = Create(); private static int[] Create() => new int[System.Environment.ProcessorCount];"
    )]
    [TestCase("private static readonly System.Collections.Generic.Dictionary<int, int> Map = new() { { 1, 2 }, { 1, 3 } };")]
    [TestCase("private static readonly int[] Copy = Effectful.Data;")]
    [TestCase(
        "private static readonly Page Default = new Page { Count = 3 }; "
            + "private sealed class Page { public int Count; public Page() : this(Counter.Count++) {} private Page(int count) {} }"
    )]
    [TestCase(
        "private static readonly Page<int> Default = new Page<int>(7); "
            + "private sealed class Page<T> { public readonly T Item; public Page(T item) : this(item, Counter.Count++) {} "
            + "private Page(T item, int count) { Item = item; } }"
    )]
    [TestCase("private static readonly Page<int> Default = new Page<int>(7, null); " + ForwardedPage)]
    [TestCase(
        "private static readonly Page Default = new Page { Count = 3 }; "
            + "private class Header { public int Stamp = Counter.Count++; protected Header() : this(2) {} private Header(int size) {} } "
            + "private sealed class Page : Header { public int Count; }"
    )]
    [TestCase(
        "private static readonly Page Default = new Page { Count = 3 }; "
            + "private class Header { public virtual int Size { get; set; } protected Header() : this(2) {} private Header(int size) { Size = size; } } "
            + "private sealed class Page : Header { public int Count; public override int Size { get => 0; set => Counter.Count = value; } }"
    )]
    [TestCase("private static readonly object Value = (object)null ?? throw new System.InvalidOperationException();")]
    [TestCase("static C() { throw new System.InvalidOperationException(); }")]
    [TestCase("public static readonly object Gate = Cycle.Back;")]
    [TestCase("private static readonly int Limit; static C() { if (System.Environment.ProcessorCount > 1) { Limit = 1; } }")]
    [TestCase("private static readonly Counter Instance = new Counter();")]
    [TestCase(
        "private sealed class Prices { private readonly int[] values = { 7, 12, 20 }; "
            + "public int this[int index] { get { return values[index]; } } } "
            + "private static readonly int Standard = new Prices()[3];"
    )]
    [TestCase(
        "private sealed class Prices { public int this[int index] { get { Counter.Count++; return index; } } } "
            + "private static readonly int Standard = new Prices()[1];"
    )]
    [TestCase(
        "private sealed class Settings { public int Size { get; set; } } "
            + "private static class Cache { public static readonly Settings Shared = new Settings(); } "
            + "static C() { Cache.Shared.Size = 4; }"
    )]
    [TestCase(
        "private sealed class Settings { public int Size { set { Counter.Count = value; } } } "
            + "static C() { var options = new Settings(); options.Size = 4; }"
    )]
    [TestCase("[System.ThreadStatic] public static int State = 1;")]
    [TestCase("private static readonly System.StringComparer Names = System.StringComparer.CurrentCulture;")]
    [TestCase("private static readonly int[] Copy = Exposed.Settable;")]
    [TestCase(
        "private static readonly System.Buffers.SearchValues<char> Chars = System.Buffers.SearchValues.Create(System.Environment.NewLine);"
    )]
    [TestCase("private static readonly System.TimeSpan Window = System.TimeSpan.FromSeconds(1e12);")]
    [TestCase("private static readonly System.Threading.SemaphoreSlim Gate = new(2, 1);")]
    [TestCase("private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"(\");")]
    [TestCase(
        "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"a\", System.Text.RegularExpressions.RegexOptions.None, System.TimeSpan.FromDays(100));"
    )]
    [TestCase("private static readonly System.Net.Http.HttpMethod Verb = new(\"GE T\");")]
    [TestCase("private static readonly System.Version Floor = new(\"1\");")]
    [TestCase("private static readonly System.DateTime Epoch = new(2020, 1, 1, 0, 0, 0, 1000);")]
    [TestCase("private static readonly System.Version Floor = new(-1, 0);")]
    [TestCase("private static readonly System.DateTime Epoch = new(2021, 2, 29);")]
    [TestCase("private static readonly System.DateTime Epoch = new(2020, 1, 1, 0, 0, 60);")]
    [TestCase("private static readonly System.DateTime Epoch = new(3155378976000000000L);")]
    [TestCase("private static readonly double Scale = 2.0; private static readonly long Bits = checked((long)Scale);")]
    [TestCase("private static readonly double Scale = 2.0; private static readonly int Sign = Scale > 0 ? 1 : 0;")]
    [TestCase(
        "private static readonly System.Collections.Generic.Dictionary<System.Type, int> Codes = new() { { typeof(nint), 1 }, { typeof(System.IntPtr), 2 } };"
    )]
    [TestCase(
        "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)] private struct BadLayout { "
            + "[System.Runtime.InteropServices.FieldOffset(0)] public object Reference; [System.Runtime.InteropServices.FieldOffset(0)] public int Number; } "
            + "private static readonly System.Type Key = typeof(BadLayout);"
    )]
    [TestCase("private static readonly int[] Copy = LockedTable.Table;")]
    [TestCase("private static readonly System.Globalization.CultureInfo Culture = System.Globalization.CultureInfo.CurrentCulture;")]
    [TestCase("private static readonly System.Threading.ThreadLocal<int> Local = new((System.Func<int>)null);")]
    [TestCase("private static readonly byte[] Buffer = System.GC.AllocateUninitializedArray<byte>(16, true);")]
    public async Task OtherInitializersLeavePurityUnknown(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        var purity = await VerifyAsync(members, "[EnforcePure]", NativeEffectSiteVerifier.VerifyPurityAsync);

        Assert.That(purity.Outcome, Is.Null);
        Assert.That(purity.Reason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [Test]
    public async Task TupleInitializerCanCallASourceConstructor()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Audit { public static int Writes; }
            namespace System {
                public struct ValueTuple<T, U> {
                    public T Item1;
                    public U Item2;
                    public ValueTuple(T a, U b) { Item1 = a; Item2 = b; Audit.Writes++; }
                }
            }
            public static class C {
                static readonly (int, string) Pair = (1, "a");
                static C() { }
                [EnforcePure] public static int Target(int x) => x;
            }
            """;
        using var image = new MemoryStream();

        Assert.That(TestCompilation.Create("TupleInitializer", source).Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new System.Runtime.Loader.AssemblyLoadContext("tuple-initializer", isCollectible: true);
        try
        {
            var assembly = runtime.LoadFromStream(image);
            var target = assembly.GetType("C")!.GetMethod("Target")!.CreateDelegate<Func<int, int>>();
            Assert.That(target(1), Is.EqualTo(1));
            Assert.That(assembly.GetType("Audit")!.GetField("Writes")!.GetValue(null), Is.EqualTo(1));
        }
        finally
        {
            runtime.Unload();
        }
        var purity = await NativeEffectSiteVerifier.VerifyPurityAsync(
            Prepare(source),
            new WorkerBudgets(),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(purity.Outcome, Is.Null);
        Assert.That(purity.Reason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [TestCase("")]
    [TestCase("private static readonly int[] Cache = new int[3];")]
    public async Task AnImpureBodyIsStillRefuted(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        var purity = await VerifyAsync(
            members,
            "[EnforcePure]",
            NativeEffectSiteVerifier.VerifyPurityAsync,
            "public static void Target(int[] items) { items[0] = 1; }"
        );

        Assert.That(purity.Outcome, Is.TypeOf<RefutedOutcome>());
    }

    [TestCase("public static int Target(System.Func<int, int> f, int x) { return f(x); }")]
    [TestCase(
        "public static int Target(System.Collections.Generic.IEnumerable<int> source, System.Func<int, int, int> f) "
            + "{ var a = 0; foreach (var item in source) { a = f(a, item); } return a; }"
    )]
    [TestCase("public static int Target(int[] items) { return items.Length; }")]
    [TestCase("public static int Target(int x) { return Helper(x); } private static int Helper(int x) { return x; }")]
    [TestCase("public static void Target(int[] items) { Store(items); } private static void Store(int[] items) { items[0] = 1; }")]
    public async Task AdmissionDoesNotChangeTheBodyVerdict(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var without = await VerifyAsync("", "[EnforcePure]", NativeEffectSiteVerifier.VerifyPurityAsync, body);
        var with = await VerifyAsync(
            "private static readonly string[] Names = [\"First\"];",
            "[EnforcePure]",
            NativeEffectSiteVerifier.VerifyPurityAsync,
            body
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(with.Outcome?.GetType(), Is.EqualTo(without.Outcome?.GetType()));
            Assert.That(with.Reason, Is.EqualTo(without.Reason));
        }
    }

    private const string SameTypeCall =
        "public static int Target(int x) { return Helper(x); } private static int Helper(int x) { return x; }";

    [TestCase("private static readonly int[] Cache = new int[3];")]
    [TestCase("private static readonly object Gate = new object();")]
    [TestCase("private static readonly string Name = \"CE\";")]
    public async Task SameTypeCalleeIsInlinedUnderAnAdmittedInitializer(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        var purity = await VerifyAsync(members, "[EnforcePure]", NativeEffectSiteVerifier.VerifyPurityAsync, SameTypeCall);

        Assert.That(purity.Outcome, Is.TypeOf<ProvenOutcome>());
    }

    [Test]
    public async Task SameTypeCalleeStillPaysForFreshValueAllocation()
    {
        var allocation = await VerifyAsync(
            "private static readonly int[] Cache = new int[3];",
            "[ZeroAllocations]",
            NativeEffectSiteVerifier.VerifyAsync,
            SameTypeCall
        );

        Assert.That(allocation.Outcome, Is.Null);
    }

    [TestCase("[System.ThreadStatic] public static int State = 1;")]
    [TestCase(
        "private static readonly int[] Cache = Create(); private static int[] Create() => new int[System.Environment.ProcessorCount];"
    )]
    public async Task SameTypeCalleeDoesNotAdmitAnEffectfulInitializer(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        var purity = await VerifyAsync(members, "[EnforcePure]", NativeEffectSiteVerifier.VerifyPurityAsync, SameTypeCall);

        Assert.That(purity.Outcome, Is.Null);
    }

    [TestCase(
        "private static readonly int Seed = System.Environment.ProcessorCount; private static class Nested { internal static int Helper(int x) { return x; } }",
        "public static int Target(int x) { return Nested.Helper(x); }"
    )]
    [TestCase("", "public static int Target(int x) { return Effectful.Helper(x); }")]
    [TestCase(
        "private static readonly int Seed = System.Environment.ProcessorCount; private static int Helper(int x) { return x; } "
            + "private static class Nested { internal static int Twice(int x) { return Helper(x); } }",
        "public static int Target(int x) { return Nested.Twice(x); }"
    )]
    public async Task CalleeOutsideTheCallerTypeKeepsTheStricterRule(string members, string body)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(body);

        var purity = await VerifyAsync(members, "[EnforcePure]", NativeEffectSiteVerifier.VerifyPurityAsync, body);

        Assert.That(purity.Outcome, Is.Null);
    }

    [TestCase(
        "private static readonly int[] Cache = new int[3]; private static class Nested { internal static int Helper(int x) { return x; } }",
        "public static int Target(int x) { return Nested.Helper(x); }"
    )]
    [TestCase("", "public static int Target(int x) { return Other.Helper(x); }")]
    [TestCase(
        "private static readonly int[] Cache = new int[3]; private static int Helper(int x) { return x; } "
            + "private static class Nested { internal static int Twice(int x) { return Helper(x); } }",
        "public static int Target(int x) { return Nested.Twice(x); }"
    )]
    [TestCase(
        "private static readonly System.Text.Encoding Utf8 = System.Text.Encoding.UTF8; private static class Nested { internal static int Helper(int x) { return x; } }",
        "public static int Target(int x) { return Nested.Helper(x); }"
    )]
    public async Task CalleeOutsideTheCallerTypeIsInlinedUnderFreshValueInitializers(string members, string body)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(body);

        var purity = await VerifyAsync(members, "[EnforcePure]", NativeEffectSiteVerifier.VerifyPurityAsync, body);
        var allocation = await VerifyAsync(members, "[ZeroAllocations]", NativeEffectSiteVerifier.VerifyAsync, body);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(purity.Outcome, Is.TypeOf<ProvenOutcome>());
            Assert.That(allocation.Outcome, Is.Null);
        }
    }

    [TestCase("private static readonly System.Type Key = typeof(T[]);", true, false)]
    [TestCase("private static readonly System.Type Key = typeof(System.Collections.Generic.List<T>);", true, false)]
    [TestCase("private static readonly T[][] Empty = System.Array.Empty<T[]>();", true, false)]
    [TestCase(
        "private static readonly bool References = System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<T[]>();",
        true,
        true
    )]
    [TestCase("private static readonly System.Type Key = typeof(T[]); private static readonly int Hidden = ++Counter.Count;", false, false)]
    [TestCase(
        "private static readonly System.Collections.Generic.Dictionary<System.Type, int> Keys = new() { { typeof(T[]), 1 }, { typeof(int[]), 2 } };",
        false,
        false
    )]
    public async Task GenericCacheInitializationPreservesPurityAndAllocationEffects(string fields, bool pure, bool allocationFree)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var members = "private static class Cache<T> { " + fields + " internal static int Identity(int value) => value; }";
        const string body = "public static int Target(int x) => Cache<int>.Identity(x);";
        var purity = await VerifyAsync(members, "[EnforcePure]", NativeEffectSiteVerifier.VerifyPurityAsync, body);
        var allocation = await VerifyAsync(members, "[ZeroAllocations]", NativeEffectSiteVerifier.VerifyAsync, body);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(purity.Outcome is ProvenOutcome, Is.EqualTo(pure), purity.Reason.ToString());
            Assert.That(allocation.Outcome is ProvenOutcome, Is.EqualTo(allocationFree), allocation.Reason.ToString());
        }
    }

    [Test]
    public async Task CalleeUnderAClosedComputationInitializerIsInlined()
    {
        const string members =
            "private readonly struct Span { private readonly int seconds; public static readonly Span Max = FromSeconds(64800); "
            + "public static Span FromSeconds(int seconds) { if (seconds < -64800 || seconds > 64800) { throw new System.ArgumentOutOfRangeException(); } "
            + "return new Span(seconds); } private Span(int seconds) { this.seconds = seconds; } public static int Twice(int x) { return x + x; } }";
        const string body = "public static int Target(int x) { return unchecked(Span.Twice(x)); }";
        var purity = await VerifyAsync(members, "[EnforcePure]", NativeEffectSiteVerifier.VerifyPurityAsync, body);
        var allocation = await VerifyAsync(members, "[ZeroAllocations]", NativeEffectSiteVerifier.VerifyAsync, body);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(purity.Outcome, Is.TypeOf<ProvenOutcome>());
            Assert.That(allocation.Outcome, Is.TypeOf<ProvenOutcome>());
        }
    }

    private const string Factories =
        "private sealed class Step { private readonly System.Func<int, int> run; private static int count; "
        + "internal Step(System.Func<int, int> run) { this.run = run ?? throw new System.ArgumentNullException(nameof(run)); } "
        + "internal static readonly Step Same = Create(x => x); "
        + "internal static Step Create(System.Func<int, int> run) => new Step(run); "
        + "internal static Step Swap(System.Func<int, int> first, System.Func<int, int> second) => Create(second); "
        + "internal static Step Loop(System.Func<int, int> run) => Loop(run); "
        + "internal static object Counted() => count; } "
        + "private sealed class Box<T> { private readonly T item; internal Box(T item) { this.item = item; } } "
        + "private static Box<T> Wrap<T>(T item) => new Box<T>(item); "
        + "private static System.Collections.Generic.List<string> One(string name) => new() { name ?? \"none\" }; ";

    [TestCase("private static readonly Step Double = Step.Create(x => x * 2);")]
    [TestCase("private static readonly Step Double = new Step(x => x * 2);")]
    [TestCase("private static readonly Step Double = Step.Swap(null, x => x * 2);")]
    [TestCase("private static readonly Box<Step> Double = Wrap(Step.Create(x => x * 2));")]
    [TestCase("private static readonly System.Collections.Generic.List<string> Names = One(null);")]
    [TestCase("private static readonly bool Wide = true; private static readonly Step Scale = Wide ? Step.Create(x => x * 2) : Step.Same;")]
    public async Task ASourceFactoryHasTheEffectOfTheValueItReturns(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        var purity = await VerifyAsync(Factories + members, "[EnforcePure]", NativeEffectSiteVerifier.VerifyPurityAsync);
        var allocation = await VerifyAsync(Factories + members, "[ZeroAllocations]", NativeEffectSiteVerifier.VerifyAsync);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(purity.Outcome, Is.TypeOf<ProvenOutcome>());
            Assert.That(allocation.Outcome, Is.Null);
        }
    }

    [TestCase("private static readonly Step Missing = Step.Create(null);")]
    [TestCase("private static readonly Step Missing = new Step(null);")]
    [TestCase("private static readonly Step Missing = Step.Swap(x => x, null);")]
    [TestCase("private static readonly Step Double = Step.Create(x => x * 2); private static readonly Step Missing = Step.Create(null);")]
    [TestCase("private static readonly Step Endless = Step.Loop(x => x);")]
    [TestCase("private static readonly object Count = Step.Counted();")]
    [TestCase("private static readonly Box<int> Count = Wrap(System.Environment.ProcessorCount);")]
    [TestCase(
        "private static readonly bool Wide = true; private static readonly Step Scale = Wide ? throw new System.Exception() : Step.Same;"
    )]
    [TestCase(
        "private static readonly object Shared = Audited.Create(); private static class Audited { "
            + "static Audited() { Counter.Count++; } internal static object Create() => new object(); }"
    )]
    public async Task ASourceFactoryKeepsTheEffectsOfTheValueItReturns(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        var purity = await VerifyAsync(Factories + members, "[EnforcePure]", NativeEffectSiteVerifier.VerifyPurityAsync);

        Assert.That(purity.Outcome, Is.Null);
        Assert.That(purity.Reason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [TestCase("private static readonly object Shared = Make(); private static object Make() => Counter.Count++;")]
    [TestCase("private static readonly object Shared = Make(); private static object Make() => Counter.Count = 1;")]
    [TestCase("private static readonly object Shared = Make(Counter.Count++); private static object Make(int count) => new object();")]
    [TestCase("private static readonly object Shared = Outer(); private static object Outer() => Make(Counter.Count = 1); private static object Make(int count) => count;")]
    [TestCase("private static readonly object Shared = Make(); private static object Make() => new Counter();")]
    public async Task ASourceFactoryThatWritesAStaticIsNeverProvenPure(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        var unrelated = await VerifyAsync(members, "[EnforcePure]", NativeEffectSiteVerifier.VerifyPurityAsync);
        var reader = await VerifyAsync(
            members,
            "[EnforcePure]",
            NativeEffectSiteVerifier.VerifyPurityAsync,
            "public static int Target(int x) { return Shared == null ? x : Counter.Count; }"
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(unrelated.Outcome, Is.Null);
            Assert.That(reader.Outcome, Is.Not.TypeOf<ProvenOutcome>());
        }
    }

    [TestCase("private static readonly System.Func<int, int> Maybe = null; private static readonly Step Value = Step.Create(Maybe);")]
    [TestCase("private static readonly System.Func<int, int> Maybe = x => x; private static readonly Step Value = new Step(Maybe);")]
    [TestCase("private static readonly Step Value = Forward(null); private static Step Forward(System.Func<int, int> run) => new Step(run);")]
    [TestCase("private static readonly Step Value = Step.Create(true ? null : x => x);")]
    [TestCase("private static readonly Step Value = Step.Create(Missing()); private static System.Func<int, int> Missing() => null;")]
    public async Task AThrowingNullCheckReachedByAPossiblyNullValueIsNotProven(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        var purity = await VerifyAsync(Factories + members, "[EnforcePure]", NativeEffectSiteVerifier.VerifyPurityAsync);

        Assert.That(purity.Outcome, Is.Null);
    }

    private static async Task<PassiveCallableCheckResult> VerifyAsync(
        string members,
        string attribute,
        Func<CompilerCallablePreparation, WorkerBudgets, CancellationToken, MethodResourceBudget?, Task<PassiveCallableCheckResult>> verify,
        string body = Body
    )
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(attribute);
        ArgumentNullException.ThrowIfNull(verify);
        ArgumentNullException.ThrowIfNull(body);
        var source =
            "using SharpProof.Attributes; "
            + "public sealed class Era { public Era(string name) { Name = name; } public string Name { get; } } "
            + "public struct Point { private readonly int x; public Point(int x) { this.x = x; } } "
            + "public static class Admitted { public static readonly int[] Data = new int[2]; } "
            + "public static class Other { private static readonly int[] Table = new int[2]; public static int Helper(int x) { return x; } } "
            + "public static class Effectful { public static readonly int[] Data = Make(); private static int[] Make() => new int[System.Environment.ProcessorCount]; "
            + "public static int Helper(int x) { return x; } } "
            + (
                members.Contains("Cycle.", StringComparison.Ordinal)
                    ? "public static class Cycle { public static readonly object Back = C.Gate; } "
                    : ""
            )
            + "public sealed class Counter { public static int Count; public Counter() { Count++; } } "
            + "public static class Exposed { public static int[] Table { get; } = new int[2]; public static int[] Settable { get; set; } = new int[2]; } "
            + "public static class LockedTable { public static int[] Table { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] get; } = new int[2]; } "
            + "public static class C { "
            + members
            + " "
            + attribute
            + " "
            + body
            + " }";
        return await verify(Prepare(source), new WorkerBudgets(), TestContext.CurrentContext.CancellationToken, null);
    }

    private static CompilerCallablePreparation Prepare(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source, implementationReferences: true);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        return preparations.Single(preparation => preparation.EffectClaims.Length != 0);
    }
}
