using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class WrittenReferenceAndDecimalCaptureLoweringTests
{
    [TestCase(
        "int Target(int value) { string s = \"a\"; int F() { s += \"b\"; return s.Length; } F(); return s.Length; }",
        "",
        2
    )]
    [TestCase(
        "int Target(int value) { string s = \"a\"; int F() { s = \"bc\"; return s.Length; } F(); return s.Length; }",
        "",
        2
    )]
    [TestCase(
        "int Target(int value) { object o = value; int F() { o = null; return o == null ? 1 : 0; } F(); return o == null ? 2 : 0; }",
        "",
        2
    )]
    [TestCase(
        "int Target(int value) { decimal y = value; decimal F() { y++; return y; } F(); return (int)y; }",
        "",
        4
    )]
    [TestCase(
        "int Target(int value) { decimal y = value; decimal F() { y += 1.5m; return y; } F(); return (int)y; }",
        "",
        4
    )]
    [TestCase(
        "int Target(int value) { int[] a = new int[1]; int F() { a = null; return a == null ? 1 : 0; } F(); return a == null ? 2 : 0; }",
        "",
        2
    )]
    [TestCase(
        "int Target(int value) { Box b = new Box { V = value }; int F() { b = null; return b == null ? 1 : 0; } F(); return b == null ? 2 : 0; }",
        "public sealed class Box { public int V; }",
        2
    )]
    public void ALocalFunctionMayWriteAReferenceOrDecimalLocalSharedWithItsOwner(string members, string additional, int expected)
    {
        using var subject = TypedProgramSubject.Create(members, additional);
        var local = SingleLocalFunction(subject);
        var method = (IMethodSymbol)LocalModel(subject).GetDeclaredSymbol(local)!;

        Assert.That(
            SourceBodyGraphs.CreateGraph(local, method, LocalModel(subject), default),
            Is.Null,
            "standalone entry without modeled capture inputs");
        Assert.That(
            SourceBodyGraphs.SharedOwnerStorage(local, method, subject.Context.Target, LocalModel(subject), default).Captures,
            Is.Not.Empty);

        var lowered = subject.LowerSourceCalls();
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(subject.Invoke([3]), Is.EqualTo(expected));
    }

    [TestCase("int Target(int value) { nint y = value; nint F() { y++; return y; } F(); return (int)y; }", 4)]
    [TestCase("int Target(int value) { nuint y = (nuint)value; nuint F() { y++; return y; } F(); return (int)y; }", 4)]
    public void ALocalFunctionMayWriteANativeIntLocalSharedWithItsOwner(string members, int expected)
    {
        using var subject = TypedProgramSubject.Create(members);
        var local = SingleLocalFunction(subject);
        var method = (IMethodSymbol)LocalModel(subject).GetDeclaredSymbol(local)!;

        Assert.That(
            SourceBodyGraphs.SharedOwnerStorage(local, method, subject.Context.Target, LocalModel(subject), default).Captures,
            Is.Not.Empty);

        var lowered = subject.LowerSourceCalls(true, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(subject.Invoke([3]), Is.EqualTo(expected));
    }

    [TestCase("int Target(string s) { string F() { s += \"b\"; return s; } F(); return s.Length; }", "")]
    [TestCase("int Target(decimal v) { decimal F() { v++; return v; } F(); return (int)v; }", "")]
    [TestCase("int Target(nint v) { nint F() { v++; return v; } F(); return (int)v; }", "")]
    [TestCase("int Target(object o) { object F() { o = null; return o; } F(); return o == null ? 2 : 0; }", "")]
    [TestCase(
        "int Target(int value) { P p = new P { X = value }; int F() { p.X++; return p.X; } return F(); }",
        "public struct P { public int X; }"
    )]
    [TestCase("int Target(int value) { var p = (value, 2); int F() { p.Item1++; return p.Item1; } return F(); }", "")]
    public void WrittenParametersAndStructCapturesDoNotShareOwnerStorage(string members, string additional)
    {
        using var subject = TypedProgramSubject.Create(members, additional);
        var local = SingleLocalFunction(subject);
        var method = (IMethodSymbol)LocalModel(subject).GetDeclaredSymbol(local)!;

        Assert.That(
            SourceBodyGraphs.SharedOwnerStorage(local, method, subject.Context.Target, LocalModel(subject), default).Captures
                .IsDefault,
            Is.True);
    }

    private static SemanticModel LocalModel(TypedProgramSubject subject) =>
        subject.Compilation.GetSemanticModel(subject.Compilation.SyntaxTrees.Single());

    private static LocalFunctionStatementSyntax SingleLocalFunction(TypedProgramSubject subject) =>
        subject.Compilation.SyntaxTrees.Single().GetRoot().DescendantNodes().OfType<LocalFunctionStatementSyntax>().Single();
}
