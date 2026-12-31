using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DelegateLocalEscapeTests
{
    private const string Sink = "static void Sink() { }";

    [TestCase("object Target() { System.Action a = new System.Action(Sink); return a; }", true)]
    [TestCase("object Target() { object a = (object)new System.Action(Sink); return a; }", true)]
    [TestCase("object Target() { System.Action a = (new System.Action(Sink)); return (object)a; }", true)]
    [TestCase("object Target() { System.Action a = true ? new System.Action(Sink) : null; return a; }", true)]
    [TestCase("object Target() { System.Action a; a = new System.Action(Sink); return a; }", true)]
    [TestCase("object Target() { System.Action a = new System.Action(Sink); a = null; return a; }", true)]
    [TestCase("object Target() { System.Action a = new System.Action(Sink); return true ? a : null; }", true)]
    [TestCase("object Target() { System.Action a = new System.Action(Sink); return a ?? null; }", true)]
    [TestCase("object Target() { System.Action a = new System.Action(Sink); return a as object; }", true)]
    [TestCase("object Target() { System.Action a = new System.Action(Sink); return null; }", false)]
    [TestCase("object Target() { System.Action a = new System.Action(Sink); a(); return null; }", false)]
    [TestCase("object Target() { System.Action a = new System.Action(Sink); Take(a); return null; } static void Take(System.Action a) { }", false)]
    [TestCase("object Target() { System.Action a = new System.Action(Sink); _ = a; return null; }", false)]
    [TestCase("object Target() { System.Action a = new System.Action(Sink); System.Func<object> f = () => a; return f(); }", false)]
    [TestCase("object Target() { System.Action a = new System.Action(Sink); object Local() { return a; } return Local(); }", false)]
    [TestCase("object Target() { return new System.Action(Sink); }", false)]
    [TestCase("object Target() { _ = new System.Action(Sink); return null; }", false)]
    [TestCase("object Target() { Holder = new System.Action(Sink); return Holder; } static System.Action Holder;", false)]
    public async Task LocalStoredCreationEscapesOnlyWhenTheLocalIsReturned(string members, bool escapes)
    {
        using var subject = TypedProgramSubject.Create(members + " " + Sink);
        var tree = subject.Compilation.SyntaxTrees.Single();
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(syntax => syntax.Identifier.ValueText == "Target");
        var body = subject.Compilation.GetSemanticModel(tree).GetOperation(method)!;
        var creation = body.DescendantsAndSelf().OfType<IDelegateCreationOperation>().Single(
            operation => operation.Syntax.ToString().Contains("Sink", System.StringComparison.Ordinal));

        Assert.That(
            CSharpOperationSemantics.DelegateValueEscapesThroughLocal(creation, subject.Compilation),
            Is.EqualTo(escapes)
        );
    }

    [TestCase("object Target() { System.Func<string> a = new System.Func<string>(((string)null).Trim); return a; }")]
    [TestCase("object Target() { System.Func<string> a = (new System.Func<string>(((string)null).Trim)); return (object)a; }")]
    [TestCase("object Target() { System.Func<string> a; a = new System.Func<string>(((string)null).Trim); return true ? a : null; }")]
    public void LocalEscapedCreationKeepsTheExactReceiverCheck(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var execution = subject.Execute(lowered, []);
        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(execution.Exception?.Kind, Is.EqualTo(IrExceptionKind.Argument));
    }
}
