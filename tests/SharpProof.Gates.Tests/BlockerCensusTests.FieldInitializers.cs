using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [TestCase("public class Box { int first = 1; public event System.Action Changed = () => { }; public Box() { } }")]
    [TestCase("public partial class Box { int first = 1; } public partial class Box { string name = \"x\"; public Box() { } }")]
    [TestCase("public partial class Box { int first = 1; } public partial class Box { private readonly System.Collections.Generic.List<int> _items = []; public Box() { } }")]
    [TestCase("public readonly record struct Cell<T>(T Value); public class Box { Cell<string> _cell = new(\"a\"); public Box() { } }")]
    [TestCase("public class Box { private System.Threading.CancellationToken _token = default; public Box() { } }")]
    [TestCase("public class Box<T> { private T _value = default!; public T Current { get; set; } = default!; public Box() { } }")]
    [TestCase("public class Box { private dynamic _value = \"ok\"; public Box() { } }")]
    [TestCase("public class Box { private readonly System.Collections.Generic.List<int> _items = []; private readonly System.Collections.Generic.IEnumerable<string> _names = []; public Box() { } }")]
    [TestCase("public class Box { private readonly System.Collections.Generic.List<int> _items = new() { 1, 2 }; private readonly System.Collections.Generic.Dictionary<string, int> _map = new() { [\"a\"] = 1 }; public Box() { } }")]
    [TestCase("public class Opts { public int Timeout { get; set; } } public class Box { private readonly Opts _opts = new Opts { Timeout = 5 }; public Box() { } }")]
    [TestCase("public class Box { private static string? Read() => null; private readonly string _s = Read() ?? \"fallback\"; public Box() { } }")]
    public void DirectConstructorFieldInitializersLowerExactly(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (compilation, _) = Compile(source + " public static class MarkerHost { public static void M() { } }");
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var constructors = BlockerCensus.NonMethodEntries(compilation, token)
            .Where(static entry => entry.Kind == "constructor")
            .ToArray();
        Assert.That(constructors, Is.Not.Empty);
        foreach (var entry in constructors)
        {
            Assert.That(entry.Labels, Is.EqualTo(ExactRow), string.Join(" ; ", entry.Labels));
        }
    }

    [TestCase("public struct Rect { public double W; public double H; public double Area => W * H; } public static class C { public static double M(Rect r) => r.Area; }")]
    [TestCase("public struct S<T> { public T Value; public bool HasValue => Value != null; } public static class C { public static bool M(S<string> s) => s.HasValue; }")]
    [TestCase("public struct S<T> { public int this[int i] => i + 1; } public static class C { public static int M(S<int> s) => s[0]; }")]
    [TestCase("public ref struct SpanReader { public int Remaining => 1; } public static class C { public static int M(SpanReader r) => r.Remaining; }")]
    [TestCase("public struct Holder { int[] _a; public ref readonly int Current => ref _a[0]; } public static class C { public static int M(Holder h) => h.Current; }")]
    [TestCase("public struct Counter { public int N; public int Next { get { N++; return N; } } public void Bump() { N++; } } public static class C { public static int M(ref Counter c) => c.Next; }")]
    [TestCase("public struct Counter { public int N; public void Bump() { N++; } } public class Box { public Counter C; } public static class C { public static void M(Box b) { b.C.Bump(); } }")]
    [TestCase("public struct Counter { public int N; public readonly int Peek() => N; } public static class C { public static int M(in Counter c) => c.Peek(); }")]
    [TestCase("public struct Counter { static Counter() { System.Console.WriteLine(); } public int N; public void Bump() { N++; } } public static class C { public static void M(Counter c) { c.Bump(); } }")]
    public void SourceStructPropertiesAndInstanceCallsLowerExactly(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (compilation, declaration) = Compile(source);
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var labels = BlockerCensus.Blockers(compilation, declaration, token);
        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase("public struct Rect { public double W; public double Area => W * W; public double Scale(double k) => W * k; } public static class C { public static System.Func<Rect, double> M() => r => r.Area + r.Scale(2.0); }")]
    [TestCase("public struct Counter { public int N; public int Prop { get { this = default; return N; } } public void Reset() { this = default; } } public static class C { public static System.Func<Counter, int> M() => c => { c.Reset(); return c.Prop; }; }")]
    public void LambdasAccessingSourceStructMembersLowerExactly(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (compilation, declaration) = Compile(source);
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var lambda = declaration.DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, lambda, token);
        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }
}
