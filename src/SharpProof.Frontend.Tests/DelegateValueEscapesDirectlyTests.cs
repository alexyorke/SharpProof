using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DelegateValueEscapesDirectlyTests
{
    private const string Sink = "static void Sink() { }";

    [TestCase("object Target() { return new System.Action(Sink); }", true)]
    [TestCase("object Target() { return (new System.Action(Sink)); }", true)]
    [TestCase("object Target() { return (object)((new System.Action(Sink))); }", true)]
    [TestCase("object Target() { return checked(new System.Action(Sink)); }", true)]
    [TestCase("object Target() => (new System.Action(Sink));", true)]
    [TestCase("object Target() { return true ? new System.Action(Sink) : null; }", true)]
    [TestCase("object Target() { return (object)(true ? (new System.Action(Sink)) : null); }", true)]
    [TestCase("object Target() { return new System.Action(Sink) ?? (System.Action)null; }", true)]
    [TestCase("object Target() { return (System.Action)null ?? new System.Action(Sink); }", true)]
    [TestCase("object Target() { return new System.Action(Sink) as object; }", true)]
    [TestCase("object Target() { System.Action a = null; return a = new System.Action(Sink); }", true)]
    [TestCase("object Target() { System.Action a = new System.Action(Sink); return a; }", false)]
    [TestCase("object Target() { object a = (object)new System.Action(Sink); return a; }", false)]
    [TestCase("object Target() { Take(new System.Action(Sink)); return null; } static void Take(System.Action a) { }", false)]
    [TestCase("object Target() { return new System.Action(Sink) != null; }", false)]
    [TestCase("object Target() { return (new System.Action(Sink) != null) ? (object)null : null; }", false)]
    [TestCase("object Target() { return new System.Action(Sink) is System.Action a ? a : null; }", false)]
    [TestCase("object Target(bool b) { return b switch { _ => (object)(new System.Action(Sink)) }; }", true)]
    [TestCase("object Target(bool b) { return b switch { true => (object)(new System.Action(Sink)), false => null }; }", true)]
    [TestCase("object Target() { return new System.Action(Sink) switch { _ => (object)null }; }", false)]
    [TestCase("object Target(bool b) { System.Action a = b switch { _ => new System.Action(Sink) }; return a; }", false)]
    [TestCase("object Target() { return (new System.Action(Sink), 1); }", true)]
    [TestCase("object Target() { return (new System.Action(Sink), 1).Item1; }", true)]
    [TestCase("object Target() { return (1, new System.Action(Sink)).Item2; }", true)]
    [TestCase("object Target() { var t = (new System.Action(Sink), 1); return t.Item1; }", false)]
    [TestCase("object Target() { (System.Action a, _) = (new System.Action(Sink), 1); return a; }", false)]
    public async Task ValueConveyingWrappersEscapeLikeADirectReturn(string members, bool escapes)
    {
        using var subject = TypedProgramSubject.Create(members + " " + Sink);
        var tree = subject.Compilation.SyntaxTrees.Single();
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(syntax => syntax.Identifier.ValueText == "Target");
        var body = subject.Compilation.GetSemanticModel(tree).GetOperation(method)!;
        var creation = body.DescendantsAndSelf().OfType<IDelegateCreationOperation>().Single();

        Assert.That(CSharpOperationSemantics.DelegateValueEscapesDirectly(creation), Is.EqualTo(escapes));
    }

    [TestCase("object Target() { return (new System.Func<string>(((string)null).Trim)); }")]
    [TestCase("object Target() => ((new System.Func<string>(((string)null).Trim)));")]
    [TestCase("object Target() { return (object)(new System.Func<string>(((string)null).Trim)); }")]
    [TestCase("object Target() { return true switch { _ => (object)(new System.Func<string>(((string)null).Trim)) }; }")]
    [TestCase("object Target() { return (new System.Func<string>(((string)null).Trim), 1).Item1; }")]
    public void WrappedEscapingCreationKeepsTheExactReceiverCheck(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var execution = subject.Execute(lowered, []);
        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(execution.Exception?.Kind, Is.EqualTo(IrExceptionKind.Argument));
    }
}
