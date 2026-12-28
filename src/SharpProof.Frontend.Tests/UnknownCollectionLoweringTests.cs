using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A collection expression the exact models do not cover is lowered in the body being verified as its elements and
// unknown steps: the framework class it names runs its constructor and Add calls, a spread runs unknown code, and what
// the compiler builds for an interface or an array is a value the model does not know.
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
    [TestCase("object[] x = [a]; return Use([x, a]); } static int Use(object[] values) { return 1;")]
    [TestCase("string s = null; object[] o = new object[1]; object[] x = [.. o, s]; return x.Length;")]
    [TestCase("try { System.Collections.Generic.List<int> x = [a]; return x.Count; } catch (System.Exception) { return 0; }")]
    public void TheVerifiedBodyLowers(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target(int a) { " + body + " } " + Members, Types);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    // `[]` of a class declared here, or of a framework class whose constructor has only optional parameters, runs that
    // constructor as an unknown call.
    [TestCase("Ctx x = []; return a;")]
    [TestCase("Ctx x = []; return x.Count;")]
    [TestCase("System.Text.Json.Nodes.JsonObject x = []; return a;")]
    [TestCase("System.Text.Json.Nodes.JsonArray x = []; return a;")]
    public void AnEmptyClassCollectionLowers(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target(int a) { " + body + " }",
            "public sealed class Ctx : System.Collections.Generic.List<int> { public Ctx() { } }"
        );
        var lowering = subject.LowerSourceCalls(true, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    // An element of a class declared here, an implicit constructor and type initialization keep
    // their refusal.
    [TestCase("Ctx x = [a]; return a;")]
    [TestCase("Bag x = []; return a;")]
    [TestCase("Stateful x = []; return a;")]
    public void OtherClassCollectionsKeepTheirRefusal(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target(int a) { " + body + " }",
            Types
                + " public sealed class Ctx : System.Collections.Generic.List<int> { public Ctx() { } } "
                + "public sealed class Stateful : System.Collections.Generic.List<int> { static Stateful() { System.Console.WriteLine(); } public Stateful() { } }"
        );

        Assert.That(subject.LowerSourceCalls(true, opaqueCalls: true).IsExact, Is.False);
    }

    // A class declared here has code an unknown call would not check, a callee keeps its unknown call, a spread must
    // not be followed by an effect, and the compiler's steps for other targets are not known.
    [TestCase("Bag x = [a]; return x.Count;")]
    [TestCase("Bag x = []; return x.Count;")]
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

    // Without unknown calls, and in a callee, the expression keeps its earlier handling.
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
