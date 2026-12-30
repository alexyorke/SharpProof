using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class UnknownCollectionLoweringTests
{
    private const string Members = "static string Name(int n) => n > 0 ? \"pos\" : \"neg\";";
    private const string Types = "public sealed class Bag : System.Collections.Generic.List<int> { } public struct Cell { public int N; }";

    [TestCase("Cell[] x = [new Cell(), default]; return x.Length;")]
    [TestCase("Cell[] s = new Cell[2]; Cell[] x = [.. s]; return x.Length;")]
    [TestCase("System.Collections.Generic.IEnumerable<string> x = [Name(a), \"s\"]; return a;")]
    [TestCase("System.Collections.Generic.IReadOnlyList<int> x = [a, a++]; return x.Count;")]
    [TestCase("System.Collections.Generic.IReadOnlyCollection<object> x = [a, \"s\"]; return a;")]
    [TestCase("System.Collections.Generic.ICollection<int> x = []; return a;")]
    [TestCase("System.Collections.Generic.IList<int> x = [a]; return x.Count;")]
    [TestCase("System.Collections.Generic.List<int> x = [a, a + 1]; return x.Count;")]
    [TestCase("System.Collections.Generic.HashSet<string> x = [Name(a)]; return x.Count;")]
    [TestCase("System.Collections.Generic.SortedSet<int> x = [a]; return x.Count;")]
    [TestCase("System.Collections.ObjectModel.Collection<int> x = [a]; return x.Count;")]
    [TestCase("System.Collections.ObjectModel.ObservableCollection<int> x = [a]; return x.Count;")]
    [TestCase("System.Collections.Generic.LinkedList<int> x = []; return x.Count;")]
    [TestCase("System.Text.StringBuilder[] b = null; System.Collections.Generic.LinkedList<int> x = []; return a;")]
    [TestCase("int[] s = new int[2]; System.Collections.Generic.List<int> x = [.. s, a]; return x.Count;")]
    [TestCase("int[] s = new int[2]; int[] x = [.. s]; return x.Length;")]
    [TestCase("string s = Name(a); System.Collections.Generic.IEnumerable<char> x = [.. s, 'c']; return a;")]
    [TestCase("return Count([Name(a)]); } static int Count(string[] values) { return values.Length;")]
    [TestCase("return Count([a, a]); } static int Count(System.Collections.Generic.IReadOnlyList<int> values) { return values.Count;")]
    [TestCase("System.Collections.Immutable.ImmutableArray<int> x = [a]; return a;")]
    [TestCase("System.ReadOnlySpan<int> x = [a, 1]; return a;")]
    [TestCase("System.Span<byte> x = [1, 2]; return a;")]
    [TestCase("System.ReadOnlySpan<char> x = []; return a;")]
    [TestCase("System.Span<int> x = []; return a;")]
    [TestCase("System.ReadOnlySpan<int> s = [1, 2]; System.ReadOnlySpan<int> x = [.. s, a]; return a;")]
    [TestCase("int[] s = new int[2]; System.ReadOnlySpan<int> x = [.. s, a]; return a;")]
    [TestCase("System.Text.Json.Nodes.JsonArray x = [1, 2]; return a;")]
    [TestCase("object[] x = [a]; return Use([x, a]); } static int Use(object[] values) { return 1;")]
    [TestCase("string s = null; object[] o = new object[1]; object[] x = [.. o, s]; return x.Length;")]
    [TestCase("try { System.Collections.Generic.List<int> x = [a]; return x.Count; } catch (System.Exception) { return 0; }")]
    [TestCase("byte[] b = new byte[(long)a]; return b.Length;")]
    [TestCase("byte[] b = new byte[(uint)a]; return b.Length;")]
    [TestCase("byte[] b = new byte[(ulong)a]; return b.Length;")]
    [TestCase("byte[,] b = new byte[(long)a, 2L]; return a;")]
    [TestCase("double[,,] m = new double[,,] { { { 1.0, 2.0 } } }; return a;")]
    [TestCase("Cell[,] m = new Cell[,] { { new Cell(), default } }; return a;")]
    [TestCase("string[,] m = new string[,] { { Name(a), null } }; return a;")]
    [TestCase("double[] d = new double[2]; d[^1] = 1.5; return a;")]
    [TestCase("System.Collections.Generic.KeyValuePair<string, int>?[] p = new System.Collections.Generic.KeyValuePair<string, int>?[] { default, null }; return p.Length;")]
    public void TheVerifiedBodyLowers(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target(int a) { " + body + " } " + Members, Types);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("return UseSpan(a, 1); } static int UseSpan(params System.ReadOnlySpan<int> values) { return values.Length;")]
    [TestCase("return UseSpan(); } static int UseSpan(params System.ReadOnlySpan<int> values) { return values.Length;")]
    public void ParamsCollectionExpressionsLowerInCSharp13(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target(int a) { " + body + " }",
            languageVersion: Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp13
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("Ctx x = []; return a;")]
    [TestCase("Ctx x = []; return x.Count;")]
    [TestCase("Bag x = []; return a;")]
    [TestCase("Bag x = []; return x.Count;")]
    [TestCase("System.Text.Json.Nodes.JsonObject x = []; return a;")]
    [TestCase("System.Text.Json.Nodes.JsonArray x = []; return a;")]
    [TestCase("BuiltStruct x = [a, 1]; return a;")]
    [TestCase("BuiltStruct x = []; return a;")]
    [TestCase("PlainStruct x = []; return a;")]
    [TestCase("ExplicitStruct x = []; return a;")]
    public void AnEmptyClassCollectionLowers(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target(int a) { " + body + " }",
            Types
                + " public sealed class Ctx : System.Collections.Generic.List<int> { public Ctx() { } }"
                + " [System.Runtime.CompilerServices.CollectionBuilder(typeof(BuiltStruct), nameof(BuiltStruct.Create))]"
                + " public readonly struct BuiltStruct : System.Collections.Generic.IEnumerable<int>"
                + " { public static BuiltStruct Create(System.ReadOnlySpan<int> items) => default;"
                + "   public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null!;"
                + "   System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!; }"
                + " public struct PlainStruct : System.Collections.Generic.IEnumerable<int>"
                + " { public void Add(int item) { }"
                + "   public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null!;"
                + "   System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!; }"
                + " public struct ExplicitStruct : System.Collections.Generic.IEnumerable<int>"
                + " { public ExplicitStruct() { } public void Add(int item) { }"
                + "   public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null!;"
                + "   System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!; }"
        );
        var lowering = subject.LowerSourceCalls(true, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("Ctx x = [a]; return a;")]
    [TestCase("Stateful x = []; return a;")]
    [TestCase("StatefulImplicit x = []; return a;")]
    [TestCase("InitializerBag x = []; return a;")]
    [TestCase("StatefulBuilder x = [a]; return a;")]
    public void OtherClassCollectionsKeepTheirRefusal(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target(int a) { " + body + " }",
            Types
                + " public sealed class Ctx : System.Collections.Generic.List<int> { public Ctx() { } } "
                + "public sealed class Stateful : System.Collections.Generic.List<int> { static Stateful() { System.Console.WriteLine(); } public Stateful() { } } "
                + "public sealed class StatefulImplicit : System.Collections.Generic.List<int> { static StatefulImplicit() { System.Console.WriteLine(); } } "
                + "public sealed class InitializerBag : System.Collections.Generic.List<int> { public int Tag = System.Environment.ProcessorCount; } "
                + "[System.Runtime.CompilerServices.CollectionBuilder(typeof(StatefulBuilder), nameof(StatefulBuilder.Create))] "
                + "public readonly struct StatefulBuilder : System.Collections.Generic.IEnumerable<int> "
                + "{ static StatefulBuilder() { System.Console.WriteLine(); } public static StatefulBuilder Create(System.ReadOnlySpan<int> items) => default; "
                + "  public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null!; "
                + "  System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!; }"
        );

        Assert.That(subject.LowerSourceCalls(true, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("Bag x = [a]; return x.Count;")]
    [TestCase("int[] s = new int[2]; System.Collections.Generic.List<int> x = [.. s, a++]; return x.Count;")]
    [TestCase("System.Collections.Generic.List<int> x = [.. new Bag(), Name(a).Length]; return x.Count;")]
    [TestCase("System.Collections.Generic.List<int> x = [__refvalue(__makeref(a), int)]; return x.Count;")]
    public void OtherShapesKeepTheirRefusal(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target(int a) { " + body + " } " + Members, Types);

        Assert.That(Lower(subject).IsExact, Is.False);
    }

    [Test]
    public void EachElementIsOneUnknownStep()
    {
        using var subject = TypedProgramSubject.Create("int Target(int a) { System.Collections.Generic.List<int> x = [a, a]; return a; }");
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(
            lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Count(),
            Is.EqualTo(3)
        );
    }

    [Test]
    public void OnlyTheVerifiedBodyWithUnknownCallsLowers()
    {
        using var refused = TypedProgramSubject.Create("int Target(int a) { System.Collections.Generic.IList<int> x = [a]; return a; }");

        Assert.That(refused.LowerSourceCalls(true).IsExact, Is.False);

        using var callee = TypedProgramSubject.Create(
            "int Target(Box box) { return box.Run(); }",
            "public sealed class Box { public int Run() { System.Collections.Generic.IList<int> x = [1]; return 1; } }"
        );
        var lowering = callee.LowerSourceCalls(true, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(
            lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Count(),
            Is.EqualTo(1)
        );
    }

    private static FrontendProgramLoweringResult Lower(TypedProgramSubject subject)
    {
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        return RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            static _ => null,
            opaqueCalls: true
        );
    }
}
