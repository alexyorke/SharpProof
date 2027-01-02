using System.Collections.Concurrent;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class CollectionInitializerTests
{
    private const string Generic = "System.Collections.Generic.";
    private const string Body = "public static int Target(int x) { return x; }";

    [TestCase("private static readonly " + Generic + "List<int> Items = new();")]
    [TestCase("private static readonly " + Generic + "List<Key> Items = new " + Generic + "List<Key>(4);")]
    [TestCase("private static readonly " + Generic + "Queue<string> Pending = new();")]
    [TestCase("private static readonly " + Generic + "Stack<Key> Frames = new(0);")]
    [TestCase("private static readonly " + Generic + "Dictionary<Key, int> Cache = new();")]
    [TestCase("private static readonly " + Generic + "HashSet<Key> Seen = new();")]
    [TestCase("private static readonly System.Collections.Concurrent.ConcurrentDictionary<Key, string> Cache = new();")]
    [TestCase(
        "private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Cache = new(System.StringComparer.OrdinalIgnoreCase);"
    )]
    [TestCase(
        "private static readonly "
            + Generic
            + "HashSet<string> Reserved = new(System.StringComparer.Ordinal) { \"class\", \"end\", \"class\" };"
    )]
    [TestCase("private static readonly " + Generic + "HashSet<string> Reserved = [\"class\", \"end\", \"class\"];")]
    [TestCase("private static readonly " + Generic + "HashSet<int> Codes = [17, 23, 17];")]
    [TestCase("private static readonly " + Generic + "HashSet<Shade> Colors = [Shade.Red, Shade.Dark];")]
    [TestCase("private static readonly " + Generic + "HashSet<System.Type> Known = [typeof(int), typeof(string)];")]
    [TestCase("private const string Word = \"class\"; private static readonly " + Generic + "HashSet<string> Reserved = [Word, \"end\"];")]
    [TestCase(
        "private static readonly "
            + Generic
            + "HashSet<string> Reserved = new(8, System.StringComparer.OrdinalIgnoreCase) { \"Class\", \"class\" };"
    )]
    [TestCase(
        "private static readonly "
            + Generic
            + "Dictionary<long, string> Ordinals = new() { { 1, \"first\" }, { 2, \"second\" }, { 12, \"twelfth\" } };"
    )]
    [TestCase(
        "private static readonly "
            + Generic
            + "Dictionary<char, string> Suffixes = new "
            + Generic
            + "Dictionary<char, string> { { 'a', \"first\" }, { 'e', \"second\" } };"
    )]
    [TestCase(
        "private static readonly "
            + Generic
            + "Dictionary<string, Shade> Shades = new(System.StringComparer.OrdinalIgnoreCase) { [\"red\"] = Shade.Red, [\"RED\"] = Shade.Dark };"
    )]
    [TestCase(
        "private static readonly "
            + Generic
            + "Dictionary<Shade, string> Names = new() { { Shade.Red, \"red\" }, { Shade.Dark, \"dark\" } };"
    )]
    [TestCase("private static readonly " + Generic + "Dictionary<int, int[]> Tables = new() { { 1, new int[2] }, { 2, new[] { 3, 4 } } };")]
    [TestCase(
        "private static readonly " + Generic + "Dictionary<string, System.Func<int, int>> Steps = new() { { \"twice\", x => x * 2 } };"
    )]
    [TestCase("private static readonly " + Generic + "List<object> Gates = new() { new object(), \"name\", 3, null };")]
    [TestCase("private static readonly " + Generic + "Dictionary<int, Key> Map = new() { { 1, new Key { Id = 2 } } };")]
    public async Task FreshCollectionsProvePurityButNotAllocation(string members)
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

    [Test]
    public async Task CallersInlineCalleesUnderAFreshCollectionInitializer()
    {
        const string body = "public static int Target(int x) { return Words.Twice(x); }";
        var purity = await VerifyAsync("", "[EnforcePure]", NativeEffectSiteVerifier.VerifyPurityAsync, body);
        var allocation = await VerifyAsync("", "[ZeroAllocations]", NativeEffectSiteVerifier.VerifyAsync, body);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(purity.Outcome, Is.TypeOf<ProvenOutcome>());
            Assert.That(allocation.Outcome, Is.Null);
        }
    }

    [TestCase("private static readonly " + Generic + "HashSet<string> Names = new(new Loose());")]
    [TestCase("private static readonly " + Generic + "HashSet<string> Names = new(" + Generic + "EqualityComparer<string>.Default);")]
    [TestCase("private static readonly " + Generic + "HashSet<string> Names = new(System.StringComparer.CurrentCulture);")]
    [TestCase("private static readonly " + Generic + "HashSet<string> Names = new(System.StringComparer.InvariantCultureIgnoreCase);")]
    [TestCase("private static readonly " + Generic + "Dictionary<Key, int> Map = new() { { new Key(), 1 } };")]
    [TestCase("private static readonly " + Generic + "HashSet<Key> Seen = new() { new Key() };")]
    [TestCase("private static readonly " + Generic + "HashSet<Key> Seen = [new Key()];")]
    [TestCase(
        "private static int Count; private static int Next() => ++Count; private static readonly " + Generic + "HashSet<int> Codes = [Next()];"
    )]
    [TestCase(
        "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)] "
            + "private struct Packed { [System.Runtime.InteropServices.FieldOffset(0)] public int Value; } "
            + "private static readonly " + Generic + "HashSet<System.Type> Known = [typeof(Packed)];"
    )]
    [TestCase(
        "private static readonly "
            + Generic
            + "HashSet<string> Names = [Name()]; private static string Name() => System.Environment.MachineName;"
    )]
    [TestCase("private static readonly " + Generic + "HashSet<string> Names = [.. new[] { \"a\" }];")]
    [TestCase("private static readonly " + Generic + "Dictionary<double, int> Map = new() { { 0.5, 1 } };")]
    [TestCase("private static readonly " + Generic + "Dictionary<int, int> Map = new() { { 1, 2 }, { 1, 3 } };")]
    [TestCase(
        "private static readonly "
            + Generic
            + "Dictionary<string, int> Map = new(System.StringComparer.OrdinalIgnoreCase) { { \"a\", 1 }, { \"A\", 2 } };"
    )]
    [TestCase(
        "private static readonly "
            + Generic
            + "Dictionary<string, int> Map = new(System.StringComparer.OrdinalIgnoreCase) { { \"é\", 1 } };"
    )]
    [TestCase("private static readonly " + Generic + "Dictionary<string, int> Map = new() { { null, 1 } };")]
    [TestCase(
        "private static readonly "
            + Generic
            + "Dictionary<string, int> Map = new() { [Name()] = 1 }; private static string Name() => \"a\";"
    )]
    [TestCase(
        "private static readonly "
            + Generic
            + "Dictionary<int, Noisy> Map = new() { { 1, new Noisy { Id = 2 } } }; "
            + "private sealed class Noisy { public int Id { get => 0; set { System.Console.WriteLine(); } } }"
    )]
    [TestCase("private static readonly " + Generic + "List<int> Items = new(-1);")]
    [TestCase("private static readonly " + Generic + "List<int> Items = new(1 << 20);")]
    [TestCase("private static readonly " + Generic + "List<int> Items = new() { Capacity = 4 };")]
    [TestCase("private static readonly " + Generic + "List<int> Items = new(new[] { 1, 2 });")]
    [TestCase("private static readonly " + Generic + "List<int> Items = new() { System.Environment.ProcessorCount };")]
    [TestCase("private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, int> Map = new(2, 8);")]
    [TestCase("private static readonly System.Collections.Generic.SortedDictionary<int, int> Map = new();")]
    [TestCase("private static readonly Bag Items = new() { 1 };")]
    [TestCase("[System.ThreadStatic] private static " + Generic + "List<int> items = new();")]
    public async Task OtherCollectionsLeavePurityUnknown(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        var purity = await VerifyAsync(members, "[EnforcePure]", NativeEffectSiteVerifier.VerifyPurityAsync);

        Assert.That(purity.Outcome, Is.Null);
        Assert.That(purity.Reason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [Test]
    public async Task AConstantRegexWithInlineOptionsProvesPurity()
    {
        var purity = await VerifyAsync(
            "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"(?i)a+\");",
            "[EnforcePure]",
            NativeEffectSiteVerifier.VerifyPurityAsync
        );

        Assert.That(purity.Outcome, Is.TypeOf<ProvenOutcome>());
    }

    [TestCase("public static int Target(int x) { return Items.Count + x; }")]
    [TestCase("public static bool Target(long x) { return Ordinals.ContainsKey(x); }")]
    [TestCase("public static bool Target(int x) { return Reserved.Contains(\"class\"); }")]
    [TestCase("public static void Target(int x) { Items.Add(x); }")]
    public async Task ReadsOfTheCollectionsAreNotProven(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var purity = await VerifyAsync(
            "private static readonly "
                + Generic
                + "List<int> Items = new(); "
                + "private static readonly "
                + Generic
                + "Dictionary<long, string> Ordinals = new() { { 1, \"first\" } }; "
                + "private static readonly "
                + Generic
                + "HashSet<string> Reserved = [\"class\", \"end\"];",
            "[EnforcePure]",
            NativeEffectSiteVerifier.VerifyPurityAsync,
            body
        );

        Assert.That(purity.Outcome, Is.Not.TypeOf<ProvenOutcome>());
    }

    [Test]
    public void ConstructionRunsNoCodeOfTheElementType()
    {
        Witness.Calls = 0;
        var made = new object[]
        {
            new List<Spy>(),
            new List<Spy>(4),
            new Queue<Spy>(),
            new Queue<Spy>(4),
            new Stack<Spy>(),
            new Stack<Spy>(4),
            new Dictionary<Spy, int>(),
            new Dictionary<Spy, int>(4),
            new HashSet<Spy>(),
            new HashSet<Spy>(4),
            new ConcurrentDictionary<Spy, int>(),
            new Dictionary<string, Spy>(StringComparer.Ordinal),
            new Dictionary<string, Spy>(4, StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.Ordinal),
            new HashSet<string>(4, StringComparer.OrdinalIgnoreCase),
            new ConcurrentDictionary<string, Spy>(StringComparer.OrdinalIgnoreCase),
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(made, Has.All.Not.Null);
            Assert.That(Witness.Calls, Is.Zero);
        }
    }

    [Test]
    public void DuplicateKeysThrowOnlyInDictionaryAdd()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                new Action(() =>
                {
                    _ = new Dictionary<int, int> { { 1, 2 }, { 1, 3 } };
                }),
                Throws.TypeOf<ArgumentException>()
            );
            Assert.That(
                new Action(() =>
                {
                    _ = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { { "a", 1 }, { "A", 2 } };
                }),
                Throws.TypeOf<ArgumentException>()
            );
            Assert.That(
                new Action(() =>
                {
                    _ = new Dictionary<string, int> { { null!, 1 } };
                }),
                Throws.TypeOf<ArgumentNullException>()
            );
            Assert.That(new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["a"] = 1, ["A"] = 2 }["a"], Is.EqualTo(2));
            Assert.That(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Class", "class" }, Has.Count.EqualTo(1));
            Assert.That(
                new Action(() =>
                {
                    _ = new List<int>(-1);
                }),
                Throws.TypeOf<ArgumentOutOfRangeException>()
            );
        }
    }

    private static class Witness
    {
        internal static int Calls;
    }

    private sealed class Spy
    {
        static Spy()
        {
            Witness.Calls++;
        }

        public override bool Equals(object? obj)
        {
            Witness.Calls++;
            return false;
        }

        public override int GetHashCode()
        {
            Witness.Calls++;
            return 0;
        }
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
            + "public sealed class Key { public int Id { get; set; } public override bool Equals(object other) => true; public override int GetHashCode() => Id; } "
            + "public sealed class Loose : "
            + Generic
            + "IEqualityComparer<string> { public bool Equals(string a, string b) => true; public int GetHashCode(string a) => 0; } "
            + "public sealed class Bag : System.Collections.IEnumerable { public void Add(int item) { } public System.Collections.IEnumerator GetEnumerator() => null; } "
            + "public enum Shade { Red, Dark } "
            + "public static class Words { private static readonly "
            + Generic
            + "Dictionary<long, string> Ordinals = new "
            + Generic
            + "Dictionary<long, string> "
            + "{ { 1, \"first\" }, { 2, \"second\" } }; private static readonly string[] Units = { \"zero\", \"one\" }; public static int Twice(int x) { return unchecked(x + x); } } "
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
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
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
