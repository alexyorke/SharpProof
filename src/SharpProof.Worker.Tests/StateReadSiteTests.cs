using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Analyzer;
using SharpProof.Ir;

namespace SharpProof.Worker.Test;

// The editor and the verifier each decide which approximations read state. A
// site only one of them counts is a claim the other proves or reports wrongly.
[TestFixture]
internal sealed class StateReadSiteTests
{
    [Test]
    public void TheEditorAndTheVerifierCountEveryStateRead()
    {
        Assert.That(IrOperationSites.StateReadPrefixes, Has.Length.EqualTo(8));
        foreach (var prefix in IrOperationSites.StateReadPrefixes)
        {
            Assert.That(Counted(prefix + "1"), Is.EqualTo((true, true)), prefix);
        }
        foreach (var other in ImmutableArray.Create(IrOperationSites.ImmutableStaticRead(1), IrOperationSites.At("Binary", 1)))
        {
            Assert.That(Counted(other.Text!), Is.EqualTo((false, false)), other.Text);
        }
    }

    private static (bool Editor, bool Verifier) Counted(string text)
    {
        var subject = new PassiveCallableVcTests.ScalarSubject();
        var factory = subject.Factory;
        var block = subject.Builder.CreateBlock();
        subject.Builder.Havoc(
            block,
            factory.CreateOperation(text),
            IrHavocKind.Variables,
            IrHavocOrigin.Approximation,
            factory.CreateVariable("read", factory.IntegerType)
        );
        subject.Builder.Return(block, subject.Site, factory.Integer(0));
        var candidate = subject.Candidate(factory.Boolean(true));
        var editor = AdvisoryEffectSites.Analyze(
            candidate.Program,
            static _ => null,
            Location.None,
            TestContext.CurrentContext.CancellationToken
        );
        Assert.That(editor.Gap, Is.Null);
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(candidate, out var plan, out var failure, TestContext.CurrentContext.CancellationToken),
            Is.True,
            failure.ToString()
        );
        // With only reads forbidden, the goal is trivial unless the plan holds one.
        var goal = plan!.EffectSiteQuery(static (_, _) => false, true, false, static _ => false).Goal.Predicate;
        return (editor.Sites.Any(static site => site.Kind == AdvisoryEffectSiteKind.Read), goal != factory.Boolean(true));
    }
}
