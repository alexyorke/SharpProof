using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class CaughtExceptionLoweringTests
{
    [TestCase("int Target(int x) { try { return 10 / x; } catch (System.DivideByZeroException e) { return 1; } }")]
    [TestCase("int Target(int x) { try { return 10 / x; } catch (System.Exception e) { return 1; } }")]
    [TestCase("int Target(int x) { try { return 10 / x; } catch (System.Exception e) { throw e; } }")]
    [TestCase(
        "int Target(int x) { try { return 10 / x; } catch (System.Exception e) { throw new System.InvalidOperationException(\"x\", e); } }"
    )]
    [TestCase("int Target(int x) { try { return 10 / x; } catch (System.Exception e) { return e == null ? 1 : 2; } }")]
    [TestCase(
        "int Target(int x) { try { return 10 / x; } catch (System.Exception e) when (e is System.DivideByZeroException) { return 1; } }"
    )]
    [TestCase("int Target(int x) { try { return 10 / x; } catch (System.Exception e) when (e != null) { return 1; } }")]
    [TestCase(
        "int Target(int x) { try { return 10 / x; } catch (System.DivideByZeroException e) { try { throw; } catch (System.Exception inner) { return 3; } } }"
    )]
    [TestCase(
        "int Target(int x) { try { return 10 / x; } catch (System.Exception e) { return Log(\"a\", e); } } static int Log(string text, System.Exception e) { return text.Length; }"
    )]
    [TestCase(
        "void Target(Box b, int x) { b.Check(x); } public sealed class Box { public void Check(int x) { try { Step(x); } catch (System.Exception ex) { throw new System.ArgumentException(\"m\", ex); } } static void Step(int x) { if (x == 0) throw new System.InvalidOperationException(); } }"
    )]
    public void NamedCatchVariableLowersExactly(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToImmutableArray();

        Assert.That(
            instructions
                .OfType<IrHavocInstruction>()
                .Any(havoc =>
                    havoc.Origin == IrHavocOrigin.Approximation
                    && lowered.Program.Factory.GetTypeInfo(lowered.Program.Factory.GetVariableInfo(havoc.Variables.Single()).Type).Kind
                        == IrTypeKind.Reference
                ),
            Is.True
        );
        Assert.That(instructions.OfType<IrAssumeInstruction>(), Is.Empty);
    }

    [TestCase("int Target(int x) { try { return 10 / x; } catch (System.Exception e) { return e.Message.Length; } }")]
    public void ReadsOfTheVariableThatNeedItsObjectStillAbstain(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.Lower();

        Assert.That(lowered.IsExact, Is.False);
        Assert.That(lowered.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedOperationKind));
    }

    [TestCase("catch (System.Exception e) when (e != null) { return 1; } catch { return 2; }", 1)]
    [TestCase("catch (System.Exception e) { var saved = e; e = null; return saved != null && e == null ? 2 : 1; }", 2)]
    public void OnlyTheIncomingCaughtValueExcludesNull(string handler, int expected)
    {
        ArgumentNullException.ThrowIfNull(handler);
        using var subject = TypedProgramSubject.Create("int Target(int x) { try { return 10 / x; } " + handler + " }");
        Assert.That(subject.Invoke([0]), Is.EqualTo(expected));
        var lowered = subject.Lower();
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var factory = subject.Factory;
        var entry = subject.Context.Parameters.Single().Entry;
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, subject.Value(entry, 0));
        var interpreter = new IrProgramInterpreter(factory);
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var rejected = interpreter.Execute(lowered.Program, inputs, 128,
            new IrProgramReplayOptions(request => factory.CreateNullValue(factory.GetVariableInfo(request.Variable).Type)), cancellation);
        Assert.That(rejected.Status, Is.EqualTo(IrProgramExecutionStatus.Unsupported));
        Assert.That(rejected.Instruction, Is.TypeOf<IrHavocInstruction>());

        var valid = interpreter.Execute(lowered.Program, inputs, 128,
            new IrProgramReplayOptions(request => factory.CreateReferenceValue(
                factory.GetVariableInfo(request.Variable).Type, new DivideByZeroException())), cancellation);
        Assert.That(valid.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(valid.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(expected)));
        Assert.That(valid.ConsumedApproximation, Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ThrowAfterAnOpaqueWriteReachesTheHandlerOrExceptionalExit(bool caught)
    {
        const string failure = "if (n != \"ok\") { hook(); throw new System.InvalidOperationException(\"bad\"); }";
        var branch = caught ? "try { " + failure + " } catch (System.InvalidOperationException) { return n; }" : failure;
        using var subject = TypedProgramSubject.Create("string Target(string n, System.Action hook) { " + branch + " return n; }");
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToImmutableArray();
        Assert.That(instructions.OfType<IrCallInstruction>().Any(call =>
            (IrOpaqueCallSite.Effects(subject.Factory, call.Operation) & IrOpaqueCallEffects.Writes) != 0), Is.True);
        var thrown = instructions.OfType<IrThrowInstruction>().Single(instruction => instruction.ExceptionKind == IrExceptionKind.Explicit);
        var target = lowered.Program.GetBlock(thrown.Target);
        Assert.That(target.Terminator is IrExceptionalExitInstruction, Is.EqualTo(!caught));
    }

    [Test]
    public void PathThatAvoidsTheHandlerMatchesTheCompiledProgram()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { try { return 10 / x; } catch (System.DivideByZeroException e) { return 1; } }"
        );

        Assert.That(subject.Invoke([2]), Is.EqualTo(5));

        var lowered = subject.Lower();

        Assert.That(lowered.IsExact, Is.True);

        var execution = subject.Execute(lowered, [2]);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(5)));
    }

    [Test]
    public void PathThroughTheHandlerStopsAtTheUnconstrainedValue()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { try { return 10 / x; } catch (System.DivideByZeroException e) { return 1; } }"
        );

        Assert.That(subject.Invoke([0]), Is.EqualTo(1));

        var execution = subject.Execute(subject.Lower(), [0]);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Unsupported));
        Assert.That(execution.Instruction, Is.TypeOf<IrHavocInstruction>());
    }

    [Test]
    public void CalleeHandlerVariablesThatExceedTheWorkBudgetStillLower()
    {
        var padding = string.Concat(Enumerable.Repeat("n = n + 1; ", 100));
        var calls = string.Concat(Enumerable.Repeat("b.C(n); ", 40));
        var members =
            "void Target(Box b, int n) { b.A(n); "
            + calls
            + " } public sealed class Box { "
            + "public void A(int n) { try { "
            + padding
            + " } catch (System.Exception e) { throw new System.ArgumentException(\"m\", e); } } "
            + "public void C(int n) { n = n + 1; } }";
        using var retried = TypedProgramSubject.Create(members);

        Assert.That(retried.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.True);
    }
}
