using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// `var (a, b) = value` through a `Deconstruct` method, and `foreach (var (a, b) in items)`: the method runs as
// an unknown call and each local target then takes an unknown value. A tuple element needs no call.
[TestFixture]
public sealed class DeconstructMethodLoweringTests
{
    private const string Types =
        "public class Pt { public int X; public void Deconstruct(out int x, out int y) { x = X; y = X; } } "
        + "public sealed class Derived : Pt { } "
        + "public struct Frozen { public int X; public readonly void Deconstruct(out int x, out int y) { x = X; y = X; } } "
        + "public struct Loose { public int X; public void Deconstruct(out int x, out int y) { X++; x = X; y = X; } } "
        + "public interface IParts { void Deconstruct(out int x, out int y); } "
        + "public static class Ext { public static void Deconstruct(this System.Version v, out int a, out int b) { a = v.Major; b = v.Minor; } "
        + "public static void Deconstruct(this System.Collections.Generic.List<int> v, out int a, out int b) { v.Add(1); a = 1; b = 2; } "
        + "public static void Deconstruct<T>(this System.Lazy<T> v, out T a, out T b) { a = v.Value; b = v.Value; } } "
        + "public static class Touched { public static int Count = System.Environment.TickCount; "
        + "public static void Deconstruct(this System.Random v, out int a, out int b) { a = 1; b = 2; } }";

    [TestCase("Pt v", "var (a, b) = v; return a;")]
    [TestCase("Pt v", "int a; (a, _) = v; return a;")]
    [TestCase("Pt v", "var (_, _) = v; return 1;")]
    [TestCase("Derived v", "(int a, int b) = v; return b;")]
    [TestCase("Frozen v", "var (a, b) = v; return a;")]
    [TestCase("IParts v", "var (a, b) = v; return a;")]
    [TestCase("System.Version v", "var (a, b) = v; return a;")]
    [TestCase("int x", "var list = new System.Collections.Generic.List<int>(); list.Add(x); var (a, b) = list; return list.Count;")]
    [TestCase("System.Lazy<string> v", "var (a, b) = v; return a.Length + b.Length;")]
    [TestCase("System.Collections.Generic.KeyValuePair<int, string> v", "var (a, b) = v; return a;")]
    [TestCase("System.Collections.Generic.Dictionary<int, string> v", "var t = 0; foreach (var (a, b) in v) { t += a; } return t;")]
    [TestCase("System.Collections.Generic.Dictionary<int, string> v", "var t = 0; foreach (var (a, _) in v) { t += a; } return t;")]
    [TestCase(
        "System.Collections.Generic.IEnumerable<System.Collections.Generic.KeyValuePair<int, string>> v",
        "var t = 0; foreach ((int a, string b) in v) { t += a; } return t;"
    )]
    [TestCase("System.Collections.Generic.List<(int, string)> v", "var t = 0; foreach (var (a, b) in v) { t += a; } return t;")]
    [TestCase("(int, string)[] v", "var t = 0; foreach (var (a, b) in v) { t += a; } return t;")]
    [TestCase("System.Collections.Generic.KeyValuePair<int, string>[] v", "var t = 0; foreach (var (a, b) in v) { t += a; } return t;")]
    [TestCase("System.Version[] v", "var t = 0; foreach (var (a, b) in v) { t += a; } return t;")]
    [TestCase("System.Collections.Generic.List<Pt> v", "var t = 0; foreach (var (a, b) in v) { t += a; } return t;")]
    public void TheDeconstructionLowers(string parameter, string body)
    {
        using var subject = TypedProgramSubject.Create("int Target(" + parameter + ") { " + body + " }", Types, admitsUnknownCalls: true);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    // A static initializer would run unaccounted, a struct the heap model holds
    // could change in place, and a conversion or a nested deconstruction runs code this does not model.
    [TestCase("System.Random v", "var (a, b) = v; return a;")]
    [TestCase("Loose v", "var (a, b) = v; return a;")]
    [TestCase("Pt v", "var (a, b) = __refvalue(__makeref(v), Pt); return a;")]
    [TestCase("Pt v", "long a; int b; (a, b) = v; return b;")]
    [TestCase("Pt v", "int[] z = new int[2]; (z[0], z[1]) = v; return z[0];")]
    [TestCase("System.Collections.Generic.List<(Pt, int)> v", "var t = 0; foreach (var ((a, b), c) in v) { t += a; } return t;")]
    [TestCase("System.Collections.Generic.List<(long, int)> v", "var t = 0; foreach ((object a, int b) in v) { t += b; } return t;")]
    public void TheDeconstructionKeepsTheRefusal(string parameter, string body)
    {
        using var subject = TypedProgramSubject.Create("int Target(" + parameter + ") { " + body + " }", Types, admitsUnknownCalls: true);

        Assert.That(Lower(subject).IsExact, Is.False);
    }

    // One unknown call per deconstruction, and one unknown value per local target.
    [Test]
    public void TheMethodRunsOnce()
    {
        using var subject = TypedProgramSubject.Create("int Target(Pt v) { var (a, b) = v; return a; }", Types);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();

        Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.EqualTo(1));
    }

    private static FrontendProgramLoweringResult Lower(TypedProgramSubject subject)
    {
        return RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
    }
}
