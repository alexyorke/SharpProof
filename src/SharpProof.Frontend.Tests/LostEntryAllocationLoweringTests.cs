using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// Pilot-measured lost entries (exact at c11da3a97, refused now):
//  - chansort SvlTable.LoadAll: `new SvlTable()` implicit constructor, instance
//    initializers allocating lists, static byte[] initializers.
//  - radarr FileNameValidation: `new IllegalCharactersValidator()` implicit
//    constructor, static readonly char[] initialized via Path.GetInvalidPathChars().
[TestFixture]
public sealed class LostEntryAllocationLoweringTests
{
    private const string Supporting = """
        public class IllegalCharsValidator
        {
            private static readonly char[] InvalidChars = System.IO.Path.GetInvalidPathChars();
            public int V;
            public int Count() => InvalidChars.Length;
        }
        public class ExplicitValidator
        {
            private static readonly char[] InvalidChars = System.IO.Path.GetInvalidPathChars();
            public int V;
            public ExplicitValidator() { V = InvalidChars.Length; }
            public int Count() => V;
        }
        public class Table
        {
            private static readonly byte[] Magic = System.Text.Encoding.ASCII.GetBytes("magic");
            public readonly int[] Data = new int[2];
            public int Touch() => Magic.Length + Data.Length;
        }
        public class PlainTable
        {
            public readonly int[] Data = new int[2];
            public int Touch() => Data.Length;
        }
        public static class Sink { public static int Touch(int x) => x + 1; public static int Set(object value) => value == null ? 0 : 1; }
        """;

    [TestCase("int Target(int x) { var v = new IllegalCharsValidator(); return v.V + x; }")]
    [TestCase("int Target(int x) { int y = Sink.Touch(x); var v = new IllegalCharsValidator(); return v.V + y; }")]
    [TestCase("int Target(int x) { var v = new IllegalCharsValidator(); return v.Count() + x; }")]
    [TestCase("int Target(int x) { var v = new ExplicitValidator(); return v.Count() + x; }")]
    [TestCase("int Target(int x) { int y = x; var t = new Table(); return t.Data.Length + y; }")]
    [TestCase("int Target(int x) { var t = new Table(); return t.Data.Length + x; }")]
    [TestCase("int Target(int x) { int y = x; var t = new Table(); return t.Touch() + y; }")]
    [TestCase("int Target(int x) { int y = x; var t = new PlainTable(); return t.Touch() + y; }")]
    [TestCase("int Target(int x) { var list = new System.Collections.Generic.List<Table>(); for (int i = 0; i < x; i++) { var t = new Table(); list.Add(t); } return list.Count; }")]
    [TestCase("int Target(int x) { var first = new Table(); int n = first.Touch(); var second = new Table(); return n + second.Touch() + x; }")]
    [TestCase("int Target<T>(T value) { int n = Sink.Set(new PlainTable()); n += Sink.Set(new IllegalCharsValidator()); return n; }")]
    public void ImplicitConstructorAllocationsWithStaticInitializersLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Supporting, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, member + " => " + lowered.Classification.Abstention);
    }

    // benchmarkdotnet shard100 lost entry: GcModeExtensions.WithCore
    // (GcModeExtensions.cs:74) assigns `new GcMode()` (implicit ctor over a
    // source base chain with call-initialized statics) to its parameter.
    private const string WithCoreSupporting = """
        public class CharLike
        {
            public CharLike(string id) { System.ArgumentException.ThrowIfNullOrEmpty(id); }
            public static CharLike Create(string id) => new CharLike(id);
        }
        public class CharacteristicObj
        {
            public static readonly CharLike IdChar = CharLike.Create("Id");
            private object shared;
            protected CharacteristicObj() { shared = new object(); }
            public CharacteristicObj ApplyCore(CharacteristicObj other) => this;
            public int Touch() => shared.GetHashCode();
        }
        public class JobMode<T> : CharacteristicObj where T : JobMode<T>, new()
        {
            public static readonly T Default = new T();
            protected JobMode() { }
            public new T Apply(CharacteristicObj other) => (T)ApplyCore(other);
        }
        public class GcModeLike : JobMode<GcModeLike>
        {
            public static readonly CharLike ServerChar = CharLike.Create("Server");
            public bool Server { get; set; }
        }
        public class BadBase
        {
            public static readonly CharLike Seed = CharLike.Create("Seed");
            public int F;
            protected BadBase() { F = Seed.GetHashCode(); }
        }
        public class BadDerived : BadBase
        {
            public static readonly CharLike Seed2 = CharLike.Create("Seed2");
            public bool Server { get; set; }
        }
        public class BadInitBase
        {
            public static readonly CharLike Seed = CharLike.Create("Seed");
            public int F = Seed.GetHashCode();
        }
        public class BadInitDerived : BadInitBase
        {
            public static readonly CharLike Seed2 = CharLike.Create("Seed2");
            public bool Server { get; set; } }
        """;

    [TestCase("GcModeLike Target(GcModeLike mode) { mode = new GcModeLike(); return mode; }")]
    [TestCase("GcModeLike Target(GcModeLike mode) { mode = new GcModeLike().Apply(mode); return mode; }")]
    [TestCase("GcModeLike Target(GcModeLike mode, System.Action<GcModeLike> updateCallback) { mode = new GcModeLike().Apply(mode); updateCallback(mode); return mode; }")]
    public void ImplicitConstructorAllocationsWithSourceBaseChainLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, WithCoreSupporting, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, member + " => " + lowered.Classification.Abstention);
    }

    [TestCase("BadDerived Target(BadDerived mode) { mode = new BadDerived(); return mode; }")]
    [TestCase("BadInitDerived Target(BadInitDerived mode) { mode = new BadInitDerived(); return mode; }")]
    public void SourceBaseChainWithStaticAccessRemainsRejected(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, WithCoreSupporting, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False, member);
        Assert.That(lowered.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedOperationKind), member);
    }

    [TestCase("int Target(int x) { int y = Sink.Touch(x); var v = new ExplicitValidator(); return v.Count() + y; }")]
    public void UnsafeOrNonLeadingAllocationsRemainRejected(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Supporting, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False, member);
        Assert.That(lowered.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedOperationKind), member);
    }
}
