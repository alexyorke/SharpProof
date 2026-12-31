using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// Census lost-entry shapes in construction-admission territory, re-verdicted
// on current master with Effectful (framework-call) static seeds:
//  - nzbdav RemoveUnlinkedFilesTask lambda `new DavItem { ... }`
//  - masstransit MessagePackSerializerFactory `new Lazy<T>(() => new T())`
//  - mudblazor MudTreeView `_projection ??= new()` (generic projection type)
//  - radarr FileNameValidation `new ValidMovieFormatValidator()` (metadata base)
//  - botw-save-manager App `View = new()` (metadata base)
//  - beatmapexporter ClientSettings `return new()` after framework calls
// Metadata-base param-assign forms flip refused -> exact with the
// terminal-metadata admission in construction. Branch allocations
// (if/??/??= to a pre-declared local or field) stay refused: allocating
// inside a conditional branch is the audit-open remainder.
[TestFixture]
public sealed class LostEntryCensusShapeTests
{
    private const string Supporting = """
        public class DavItemLike
        {
            public static readonly int Seed = System.Console.Read();
            public static readonly DavItemLike Root = MakeRoot();
            private static DavItemLike MakeRoot() => new DavItemLike { Id = 1 };
            public int Id { get; init; }
            public string Name = null!;
            public int F;
        }
        public class SerLike
        {
            public static readonly int Seed = System.Console.Read();
            public static readonly string Content = Make();
            private static string Make() => new string('x', 1);
            public int F;
        }
        public class FactoryLike
        {
            private readonly System.Lazy<SerLike> _serializer;
            public FactoryLike() { _serializer = new System.Lazy<SerLike>(() => new SerLike()); }
            public int GetF() => _serializer.Value.F;
        }
        public sealed class Proj<T>
        {
            public static readonly int Seed = System.Console.Read();
            private static readonly System.Collections.Generic.List<T> Empty = new System.Collections.Generic.List<T>();
            public readonly System.Collections.Generic.List<int> Items = new System.Collections.Generic.List<int>();
            public System.Collections.Generic.IEqualityComparer<T?> Cmp = System.Collections.Generic.EqualityComparer<T?>.Default;
            public int F;
            public int Touch() => Empty.Count + Items.Count + F;
        }
        public class HolderLike
        {
            public Proj<int>? P;
        }
        public class MyList : System.Collections.Generic.List<int>
        {
            public static readonly int Seed = System.Console.Read();
            public int F;
        }
        public class BadMyList : System.Collections.Generic.List<int>
        {
            public static readonly int Seed = System.Console.Read();
            public int F = Seed;
        }
        public class BadCtorList : System.Collections.Generic.List<int>
        {
            static BadCtorList() { System.Console.Read(); }
            public int F;
        }
        public class MyEx : System.Exception
        {
            public static readonly int Seed = System.Console.Read();
            public int F;
        }
        public static class ExSink
        {
            public static MyEx? Current;
        }
        public static class ListSink
        {
            public static MyList? Current;
        }
        public class ClientSettingsLike
        {
            public static readonly int Seed = System.Console.Read();
            public static readonly string Dir = System.IO.Path.Combine("a", "b");
            private static readonly string ConfigPath = System.IO.Path.Combine(Dir, "x.json");
            public string ExportPath = "lazerexport";
            public bool Merge = true;
            public System.Collections.Generic.List<int> Filters = [];
            public int Touch() => Filters.Count + ExportPath.Length + ConfigPath.Length;
        }
        public static class Sink { public static int Touch(int x) => x + 1; }
        """;

    private static void AssertExact(string member)
    {
        using var subject = TypedProgramSubject.Create(member, Supporting, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, member + " => " + lowered.Classification.Abstention);
    }

    private static void AssertRefused(string member)
    {
        using var subject = TypedProgramSubject.Create(member, Supporting, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.False, member);
        Assert.That(lowered.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedOperationKind), member);
    }

    [Test]
    public void NzbdavLambdaConvertAllLowerExactly() =>
        AssertExact("int Target(System.Collections.Generic.List<int> xs) { var ys = xs.ConvertAll(x => new DavItemLike { Id = x }); return ys.Count; }");

    [Test]
    public void NzbdavLambdaLocalLowerExactly() =>
        AssertExact("int Target(int x) { System.Func<int, DavItemLike> f = v => new DavItemLike { Id = v, Name = \"n\" }; var d = f(x); return d.Id; }");

    [Test]
    public void MasstransitFactoryCtorLowerExactly() =>
        AssertExact("int Target(int x) { var f = new FactoryLike(); return f.GetF() + x; }");

    [Test]
    public void MasstransitLazyInRootLowerExactly() =>
        AssertExact("int Target(int x) { var lazy = new System.Lazy<SerLike>(() => new SerLike()); return lazy.Value.F + x; }");

    [Test]
    public void MudblazorPlainLocalLowerExactly() =>
        AssertExact("int Target(int x) { var p = new Proj<int>(); return p.Touch() + x; }");

    [Test]
    public void MudblazorPlainBranchTouchLowerExactly() =>
        AssertExact("int Target(int x) { var p = new Proj<int>(); if (p != null) { return p.Touch() + x; } return x; }");

    [Test]
    public void RadarrMetadataBaseLocalLowerExactly() =>
        AssertExact("int Target(int x) { var v = new MyList(); return v.F + x; }");

    [Test]
    public void RadarrMetadataBaseStaticStoreLowerExactly() =>
        AssertExact("int Target(int x) { ListSink.Current = new MyList(); return x; }");

    [Test]
    public void RadarrMetadataBaseCallArgLowerExactly() =>
        AssertExact("int Target(int x) { return Sink.Touch(new MyList().Count) + x; }");

    [Test]
    public void RadarrMetadataBaseLocalReturnLowerExactly() =>
        AssertExact("MyList Target() { var v = new MyList(); return v; }");

    [Test]
    public void RadarrMetadataBaseParamAssignLowerExactly() =>
        AssertExact("MyList Target(MyList m) { m = new MyList(); return m; }");

    [Test]
    public void RadarrMetadataBaseParamAssignReadFLowerExactly() =>
        AssertExact("int Target(MyList m, int x) { m = new MyList(); return m.F + x; }");

    [Test]
    public void BotwMetadataBaseStaticStoreLowerExactly() =>
        AssertExact("int Target(int x) { ExSink.Current = new MyEx(); return x; }");

    [Test]
    public void BotwMetadataBaseParamAssignLowerExactly() =>
        AssertExact("MyEx Target(MyEx m) { m = new MyEx(); return m; }");

    [Test]
    public void BeatmapReturnNewAfterCallLowerExactly() =>
        AssertExact("int Target(int x) { int y = Sink.Touch(x); var s = new ClientSettingsLike(); return s.Touch() + y; }");

    // Negative control: a source level whose instance initializer reads its
    // own statics keeps the refusal (verified refused on current master
    // before this change and after it).
    [Test]
    public void MetadataBaseInitializerReadingOwnStaticRemainsRejected() =>
        AssertRefused("BadMyList Target(BadMyList m) { m = new BadMyList(); return m; }");

    // Under unknown-initializer admission the explicit initializer is taken
    // at the construction site (effects incomplete), so this stays exact.
    [Test]
    public void MetadataBaseExplicitStaticCtorLowerExactly() =>
        AssertExact("BadCtorList Target(BadCtorList m) { m = new BadCtorList(); return m; }");

    // Audit-open: allocation inside a conditional branch (if/??/??=) to a
    // pre-declared local or field. Sequential allocation (above) is exact.
    [Test]
    public void MudblazorIfBranchAllocationWithoutStaticReadRemainsRejected() =>
        AssertRefused("int Target(int x) { Proj<int>? p = null; if (p == null) { p = new Proj<int>(); } return p.F + x; }");

    [Test]
    public void MudblazorIfBranchAllocationWithStaticReadRemainsRejected() =>
        AssertRefused("int Target(int x) { Proj<int>? p = null; if (p == null) { p = new Proj<int>(); } return p.Touch() + x; }");

    [Test]
    public void MudblazorCoalesceWithoutStaticReadRemainsRejected() =>
        AssertRefused("int Target(int x) { Proj<int>? p = null; var q = p ?? new Proj<int>(); return q.F + x; }");

    [Test]
    public void MudblazorCoalesceValueWithStaticReadRemainsRejected() =>
        AssertRefused("int Target(int x) { Proj<int>? p = null; var q = p ?? new Proj<int>(); return q.Touch() + x; }");

    [Test]
    public void MudblazorLocalCoalesceAssignRemainsRejected() =>
        AssertRefused("int Target(int x) { Proj<int>? p = null; p ??= new Proj<int>(); return p.Touch() + x; }");

    [Test]
    public void MudblazorFieldCoalesceAssignRemainsRejected() =>
        AssertRefused("int Target(int x) { var h = new HolderLike(); var p = h.P ??= new Proj<int>(); p.F = x; return p.F; }");
}
