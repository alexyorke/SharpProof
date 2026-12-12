using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A handler's named exception variable lowers as an unconstrained reference. The IR carries a thrown exception as a kind, not as an object, so
// nothing the program asks of the variable's identity or type can be decided.
[TestFixture]
public sealed class CaughtExceptionLoweringTests
{
    [TestCase("int Target(int x) { try { return 10 / x; } catch (System.DivideByZeroException e) { return 1; } }")]
    [TestCase("int Target(int x) { try { return 10 / x; } catch (System.Exception e) { return 1; } }")]
    [TestCase("int Target(int x) { try { return 10 / x; } catch (System.Exception e) { throw e; } }")]
    [TestCase("int Target(int x) { try { return 10 / x; } catch (System.Exception e) { throw new System.InvalidOperationException(\"x\", e); } }")]
    [TestCase("int Target(int x) { try { return 10 / x; } catch (System.Exception e) { return e == null ? 1 : 2; } }")]
    [TestCase("int Target(int x) { try { return 10 / x; } catch (System.Exception e) when (e is System.DivideByZeroException) { return 1; } }")]
    [TestCase("int Target(int x) { try { return 10 / x; } catch (System.Exception e) when (e != null) { return 1; } }")]
    [TestCase("int Target(int x) { try { return 10 / x; } catch (System.DivideByZeroException e) { try { throw; } catch (System.Exception inner) { return 3; } } }")]
    [TestCase("int Target(int x) { try { return 10 / x; } catch (System.Exception e) { return Log(\"a\", e); } } static int Log(string text, System.Exception e) { return text.Length; }")]
    [TestCase("void Target(Box b, int x) { b.Check(x); } public sealed class Box { public void Check(int x) { try { Step(x); } catch (System.Exception ex) { throw new System.ArgumentException(\"m\", ex); } } static void Step(int x) { if (x == 0) throw new System.InvalidOperationException(); } }")]
    public void NamedCatchVariableLowersExactly(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls();
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToImmutableArray();
        Assert.That(instructions.OfType<IrHavocInstruction>().Any(havoc => havoc.Origin == IrHavocOrigin.Approximation &&
            lowered.Program.Factory.GetTypeInfo(lowered.Program.Factory.GetVariableInfo(havoc.Variables.Single()).Type).Kind == IrTypeKind.Reference),
            Is.True);
        // An assumption in a lowered program belongs to the user, so none is added.
        Assert.That(instructions.OfType<IrAssumeInstruction>(), Is.Empty);
    }

    // The value is not an object the program can inspect: reading it through the
    // exception's members is still refused, and so is anything that would need
    // its runtime type to be known.
    [TestCase("int Target(int x) { try { return 10 / x; } catch (System.Exception e) { return e.Message.Length; } }")]
    public void ReadsOfTheVariableThatNeedItsObjectStillAbstain(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.Lower();
        Assert.That(lowered.IsExact, Is.False);
        Assert.That(lowered.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedOperationKind));
    }

    [Test]
    public void PathThatAvoidsTheHandlerMatchesTheCompiledProgram()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { try { return 10 / x; } catch (System.DivideByZeroException e) { return 1; } }");
        Assert.That(subject.Invoke([2]), Is.EqualTo(5));
        var lowered = subject.Lower();
        Assert.That(lowered.IsExact, Is.True);
        var execution = subject.Execute(lowered, [2]);
        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(5)));
    }

    // Concrete execution does not invent the exception object: it stops at the
    // handler's nondeterministic value instead of continuing with a made-up one.
    [Test]
    public void PathThroughTheHandlerStopsAtTheUnconstrainedValue()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { try { return 10 / x; } catch (System.DivideByZeroException e) { return 1; } }");
        Assert.That(subject.Invoke([0]), Is.EqualTo(1));
        var execution = subject.Execute(subject.Lower(), [0]);
        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Unsupported));
        Assert.That(execution.Instruction, Is.TypeOf<IrHavocInstruction>());
    }

    // A callee whose handler variable binds is expanded where it used to be an
    // unknown call, and its expansion can leave the calls after it without the
    // work they need. The lowering is then repeated without those expansions,
    // so the body is exact, as it was when the variable did not bind.
    [Test]
    public void CalleeHandlerVariableThatExhaustsTheWorkBudgetIsRetriedWithoutIt()
    {
        var padding = string.Concat(Enumerable.Repeat("n = n + 1; ", 100));
        var calls = string.Concat(Enumerable.Repeat("b.C(n); ", 40));
        var members = "void Target(Box b, int n) { b.A(n); " + calls + " } public sealed class Box { " +
            "public void A(int n) { try { " + padding + " } catch (System.Exception e) { throw new System.ArgumentException(\"m\", e); } } " +
            "public void C(int n) { n = n + 1; } }";
        using var expanding = TypedProgramSubject.Create(members);
        var session = TotalSourceCallSession.CreatePrepared(expanding.Graph.OriginalOperation.SemanticModel!.Compilation, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
        var expanded = new RoslynTotalProgramLowerer(expanding.Context, TestContext.CurrentContext.CancellationToken, session).Lower(expanding.Graph);
        Assert.That(expanded.IsExact, Is.False);
        Assert.That(session.ConstructionLimitExceeded, Is.True);
        Assert.That(session.CalleeUnconstrainedReadBound, Is.True);
        using var retried = TypedProgramSubject.Create(members);
        Assert.That(retried.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.True);
    }
}
