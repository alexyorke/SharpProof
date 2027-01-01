using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class FloatingWrittenCaptureLoweringTests
{
    [TestCase("double")]
    [TestCase("float")]
    public void ALocalFunctionMayWriteACapturedFloatingLocalSharedWithItsOwner(string kind)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int value) { " + kind + " y = value; " + kind + " F() { y++; return y; } F(); return (int)y; }"
        );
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
        Assert.That(subject.Invoke([3]), Is.EqualTo(4));
    }

    [Test]
    public void ALocalFunctionMayNotWriteACapturedDoubleParameter()
    {
        using var subject = TypedProgramSubject.Create(
            "double Target(double value) { double F() { value++; return value; } return F(); }"
        );
        var local = SingleLocalFunction(subject);
        var method = (IMethodSymbol)LocalModel(subject).GetDeclaredSymbol(local)!;

        Assert.That(
            SourceBodyGraphs.SharedOwnerStorage(local, method, subject.Context.Target, LocalModel(subject), default).Captures
                .IsDefault,
            Is.True);
    }

    [TestCase("System.DateTime y = System.DateTime.UnixEpoch; int F() { y = y.AddDays(1); return y.Year; } return F();")]
    [TestCase("int? y = value; int? F() { y++; return y; } return F() ?? 0;")]
    public void StructWrittenCapturesDoNotShareOwnerStorage(string body)
    {
        using var subject = TypedProgramSubject.Create("int Target(int value) { " + body + " }");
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
