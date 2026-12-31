using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// C# captures variables, not values: a nested or sibling local function
// that references an enclosing variable denotes the same hoisted cell as
// the enclosing body. These shapes therefore share the owner's cell
// exactly when a direct capture would, subject to the same writable
// predicate for writes. Expected values are the runtime results of the
// emitted assemblies (subject.Invoke), replayed through the IR.
[TestFixture]
public sealed class NestedAndTransitiveCaptureSharingTests
{
    [TestCase("int y = value; int G() { y++; return y; } int F() => G(); return F();", 4)]
    [TestCase("int y = value; int G() => y; int F() { int r = G(); y++; return r + y; } return F();", 7)]
    [TestCase("int y = value; int H() { y++; return y; } int G() => H(); int F() => G(); return F();", 4)]
    [TestCase("int y = value; int K() { y++; return y; } int G() => K(); int H() => K(); int F() => G() + H(); return F();", 9)]
    [TestCase("int y = value; int F() { int G() { y++; return y; } return G(); } return F() + y;", 8)]
    [TestCase("int F() { int G() { value++; return value; } return G(); } return F() + value;", 8)]
    [TestCase("int F() { int z = value; int G() => z + 1; return G(); } return F();", 4)]
    // Depth-invariance: the captured write flips the same refusal at
    // lexical nesting depths 3 and 4 as at depth 2 (runtime values pinned
    // by subject.Invoke below: y 3->4 through the chain, F() == 4, + y == 8).
    [TestCase("int y = value; int F() { int G() { int H() { y++; return y; } return H(); } return G(); } return F() + y;", 8)]
    [TestCase("int y = value; int F() { int G() { y++; int H() => y; return H(); } return G(); } return F() + y;", 8)]
    [TestCase("int y = value; int F() { int G() { int H() { int I() { y++; return y; } return I(); } return H(); } return G(); } return F() + y;", 8)]
    [TestCase("int F() { int z = value; int G() { z++; return z; } return G(); } return F();", 4)]
    [TestCase("int y = value; int F() { int G() => y + 100; return y; } return F();", 3)]
    public void NestedAndSiblingCapturesShareOwnerStorage(string members, int expected)
    {
        using var subject = TypedProgramSubject.Create("int Target(int value) { " + members + " }");

        Assert.That(subject.Invoke([3]), Is.EqualTo(expected), "runtime pinned value");

        var lowered = subject.LowerSourceCalls();
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var replay = subject.Execute(lowered, [3]);
        Assert.That(replay.Status.ToString(), Is.EqualTo("Returned"));
        Assert.That((int)replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(expected));
    }

    [TestCase("System.DateTime y = System.DateTime.UnixEpoch; int F() { int G() { y = y.AddDays(1); return y.Year; } return G(); } return F();")]
    [TestCase("int? y = value; int F() { int G() { y++; return y ?? 0; } return G(); } return F() + (y ?? 0);")]
    public void NestedWritesToNonWritableCellsDoNotShareOwnerStorage(string members)
    {
        using var subject = TypedProgramSubject.Create("int Target(int value) { " + members + " }");
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var local = tree.GetRoot().DescendantNodes().OfType<LocalFunctionStatementSyntax>()
            .Single(node => node.Identifier.ValueText == "F");
        var method = (IMethodSymbol)model.GetDeclaredSymbol(local)!;

        // Each writes a cell the writable predicate rejects, through a
        // nested function, so the write must not become a shared write.
        Assert.That(
            SourceBodyGraphs.SharedOwnerStorage(local, method, subject.Context.Target, model, default).IsDefault,
            Is.True);
        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }

    [Test]
    public void ASiblingWritingAStructFieldDoesNotShareOwnerStorage()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int value) { P p = new P { X = value }; int G() { p.X++; return p.X; } int F() => G(); return F() + p.X; }",
            "public struct P { public int X; }"
        );
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var local = tree.GetRoot().DescendantNodes().OfType<LocalFunctionStatementSyntax>()
            .Single(node => node.Identifier.ValueText == "F");
        var method = (IMethodSymbol)model.GetDeclaredSymbol(local)!;

        Assert.That(
            SourceBodyGraphs.SharedOwnerStorage(local, method, subject.Context.Target, model, default).IsDefault,
            Is.True);
        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }
}
