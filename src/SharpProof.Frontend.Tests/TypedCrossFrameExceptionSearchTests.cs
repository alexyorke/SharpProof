using NUnit.Framework;
using SharpProof.Compiler.Semantics;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class TypedCrossFrameExceptionSearchTests
{
    [TestCase(1)]
    [TestCase(14)]
    public void FilteredSourcePipelineLowersEachBodyOnce(int layers)
    {
        var source = $"int Target(int divisor) {{ try {{ return Stage{layers}(divisor); }} " +
            "catch (System.DivideByZeroException) when (divisor == 0) { return -1; } } " +
            "static int Stage0(int divisor) => 120 / divisor; " +
            string.Join(" ", Enumerable.Range(1, layers).Select(index =>
                $"static int Stage{index}(int divisor) => Stage{index - 1}(divisor);"));
        using var subject = TypedProgramSubject.Create(source, admitsUnknownCalls: true);
        var token = TestContext.CurrentContext.CancellationToken;
        var session = TotalSourceCallSession.CreatePrepared(subject.Compilation, static _ => true, null, token,
            opaqueCalls: true, unknownInitializerCalls: true, budgetScale: 8);
        var factory = subject.Factory;
        var start = factory.Mark();
        var result = new RoslynTotalProgramLowerer(subject.Context, token, session).Lower(subject.Graph);
        var end = factory.Mark();
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var literal = subject.Source.IndexOf("120", StringComparison.Ordinal);
        var generated = Enumerable.Range(start.Operations, end.Operations - start.Operations)
            .Select(factory.OperationAt).Where(id => factory.GetOperationInfo(id).SourceSpan is { Length: 3 } span &&
                span.Start == literal).ToArray();
        var attached = instructions.Where(instruction => factory.GetOperationInfo(instruction.Operation).SourceSpan is
            { Length: 3 } span && span.Start == literal).Select(static instruction => instruction.Operation).Distinct().ToArray();
        TestContext.Out.WriteLine($"layers={layers}, generated={generated.Length}, attached={attached.Length}, " +
            $"callee work={session.TotalSpent}, instructions={instructions.Length}, opaque calls={instructions.OfType<IrCallInstruction>().Count()}");
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(attached, Has.Length.EqualTo(1));
        Assert.That(generated, Is.EquivalentTo(attached));
        foreach (var divisor in new[] { 0, 3, -6 })
        {
            var replay = subject.Execute(result, [divisor]);
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ConsumedApproximation, Is.False);
            Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(subject.Invoke([divisor])));
        }
    }

    [Test]
    public void AnIncompleteFilteredCalleeLeavesOnlyItsOpaqueEffects()
    {
        using var subject = TypedProgramSubject.Create("""
            int Target(int x, object rows)
            {
                try { return Update(x, rows); }
                catch (System.DivideByZeroException) when (x == 0) { return -1; }
            }
            static int Counter;
            static int Update(int x, object rows)
            {
                Counter = x;
                return __refvalue(__makeref(x), int);
            }
            """, admitsUnknownCalls: true);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(instructions.OfType<IrWriteInstruction>().Where(static write => write.Region == IrWriteRegion.Static), Is.Empty);
    }

    [Test]
    public void TheNestedPreconditionStaysOnItsImportedAssignment()
    {
        using var subject = TypedProgramSubject.Create("""
            int Target(int x)
            {
                try { return Forward(x); }
                catch (System.DivideByZeroException) when (x == 0) { return -1; }
            }
            static int Forward(int value) => Divide(value);
            static int Divide(int value)
            {
                SharpProof.Attributes.Contract.Requires(value > 0);
                return 120 / value;
            }
            """, admitsUnknownCalls: true, references: TestMetadataReferences.WithSharpProof);
        var token = TestContext.CurrentContext.CancellationToken;
        var session = TotalSourceCallSession.CreatePrepared(subject.Compilation, candidate =>
        {
            var binding = new TotalContractBinder(subject.Compilation, subject.Factory).BindTotal(candidate);
            Assert.That(binding.IsSuccess, Is.True, binding.Failure.ToString());
            candidate.SourceCallPreconditions =
            [
                .. binding.Clauses.Select(clause => new TotalSourcePrecondition(clause.Value, clause.SafeCondition, clause.SourceOperation)),
            ];
            return true;
        }, null, token, opaqueCalls: true, unknownInitializerCalls: true);
        var result = new RoslynTotalProgramLowerer(subject.Context, token, session).Lower(subject.Graph);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var marker = result.CallPreconditions.Single().Key;
        Assert.That(result.Program.Blocks.SelectMany(static block => block.Instructions), Does.Contain(marker));
        var site = subject.Factory.GetOperationInfo(marker.Operation).SourceSpan!;
        Assert.That(subject.Source.Substring(site.Start, site.Length), Is.EqualTo("Divide(value)"));
    }

    [Test]
    public void TheCallerFilterObservesStorageBeforeTheNestedFinally()
    {
        using var subject = TypedProgramSubject.Create("""
            int Target(int x)
            {
                var account = new Account();
                try { return Forward(account, x); }
                catch (System.DivideByZeroException) when (account.Count == 0) { return account.Count; }
                catch (System.DivideByZeroException) { return -1; }
            }
            static int Forward(Account account, int x) => Divide(account, x);
            static int Divide(Account account, int x)
            {
                try { return 120 / x; }
                finally { account.Count = 7; }
            }
            """, "public sealed class Account { public int Count; }", admitsUnknownCalls: true);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var replay = subject.Execute(result, [0]);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(subject.Invoke([0]), Is.EqualTo(7));
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(7));
    }

    [TestCase(
        "int Target(int x) { try { return Callee(x); } catch (System.DivideByZeroException) when (++x > 100) { return 7; } catch (System.DivideByZeroException) when (++x > 0) { return x; } catch (System.OverflowException) when (++x > 0) { return x; } } static int Callee(int value) { try { return 10 / value; } finally { value = checked((byte)(value + 256)); } }",
        0,
        3,
        3
    )]
    [TestCase(
        "int Target(int x) { try { return Callee(x); } catch (System.DivideByZeroException) when ((++x > 0) && Filter(x - 1)) { return 7; } catch (System.DivideByZeroException) { return x; } } static int Callee(int value) { try { return 10 / value; } finally { value++; } } static bool Filter(int value) { try { return value > 0; } finally { value = 10 / value; } }",
        0,
        1,
        1
    )]
    [TestCase(
        "int Target(int x) { try { return Callee(x); } catch (System.DivideByZeroException) when ((++x > 0) && Filter(x - 1)) { return 7; } catch (System.DivideByZeroException) { return x; } } static int Callee(int value) { return 10 / value; } static bool Filter(int value) { try { return More(value); } finally { value++; } } static bool More(int value) { try { return value > 0; } finally { value = checked((byte)(value + 256)); } }",
        0,
        1,
        1
    )]
    [TestCase(
        "int Target(int x) { try { return Callee(x); } catch (System.DivideByZeroException) when (++x > 0) { return x; } finally { x += 10; } } static int Callee(int value) { try { return value; } finally { value += 100; } }",
        3,
        3,
        13
    )]
    [TestCase(
        "int Target(int x) { try { return Callee(x); } catch (System.DivideByZeroException) when (++x > 0) { return x; } finally { x += 10; } } static int Callee(int value) { try { return 10 / value; } finally { value++; } }",
        0,
        1,
        11
    )]
    [TestCase(
        "int Target(int x) { try { return Callee(x); } catch (System.DivideByZeroException) when (++x > 0) { return 7; } catch (System.NullReferenceException) { return x; } } static int Callee(int value) { try { try { return 10 / value; } catch (System.DivideByZeroException) { return 2; } } finally { throw null!; } }",
        0,
        0,
        0
    )]
    [TestCase(
        "int Target(int x) { try { return Callee(x); } catch (System.DivideByZeroException) when (++x > 0) { return 7; } } static int Callee(int value) { try { return 10 / value; } catch (System.DivideByZeroException) when (Filter(value)) { return 5; } catch (System.DivideByZeroException) { return 2; } finally { value++; } } static bool Filter(int value) { try { return true; } finally { value = 10 / value; } }",
        0,
        2,
        0
    )]
    [TestCase(
        "int Target(int x) { try { return Callee(x); } catch (System.DivideByZeroException) when (++x > 0) { return 7; } catch (System.OverflowException) { return x; } } static int Callee(int value) { try { return More(value); } finally { value = checked((byte)(value + 256)); } } static int More(int value) { try { return 10 / value; } finally { value++; } }",
        0,
        1,
        1
    )]
    [TestCase(
        "int Target(int x) { try { return Callee(x); } catch (System.DivideByZeroException) when (++x > 0) { return x; } } static int Callee(int value) { try { return 10 / value; } catch (System.DivideByZeroException) when (++value > 0) { throw; } finally { value++; } }",
        0,
        1,
        1
    )]
    [TestCase(
        "int Target(int x) { try { return Callee(x); } catch (System.DivideByZeroException) when (++x > 0) { return 7; } catch (System.OverflowException) { return x; } } static int Callee(int value) { try { return 10 / value; } catch (System.DivideByZeroException) { try { throw; } finally { value = checked((byte)(value + 256)); } } }",
        0,
        1,
        1
    )]
    [TestCase(
        "int Target(int x) { try { return Callee(x); } catch (System.DivideByZeroException) when (++x > 0) { return x; } } static int Callee(int value) { try { return 10 / value; } finally { value = 10 / value; } }",
        0,
        2,
        2
    )]
    public void CompiledSearchUnwindAndCapturedStateMatchExpandedOriginal(string members, int input, int expected, int current)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.Invoke([input]), Is.EqualTo(expected));

        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var execution = subject.Execute(lowering, [input]);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(expected)));
        Assert.That(
            execution.GetCurrentValue(subject.Context.Parameters[0].Current)!.IntegerNumericValue,
            Is.EqualTo(new System.Numerics.BigInteger(current))
        );
    }

    [Test]
    public void NestedRethrowKeepsItsOriginalCalleeThrowSiteAcrossFrames()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { try { return Outer(x); } catch (System.DivideByZeroException) when (++x > 0) { try { int y = 1 / (x - 1); } catch (System.DivideByZeroException) { } throw; } } "
                + "static int Outer(int value) { try { return Inner(value); } finally { value++; } } static int Inner(int value) { return 20 / value; }"
        );

        Assert.That(subject.Invoke([0]), Is.TypeOf<DivideByZeroException>());

        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True);

        var execution = subject.Execute(lowering, [0]);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(execution.Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));

        var span = subject.Factory.GetOperationInfo(execution.Instruction!.Operation).SourceSpan!;

        Assert.That(subject.Source.Substring(span.Start, span.Length), Is.EqualTo("20 / value"));
        Assert.That(
            execution.GetCurrentValue(subject.Context.Parameters[0].Current)!.IntegerNumericValue,
            Is.EqualTo(new System.Numerics.BigInteger(1))
        );
    }

    [Test]
    public async Task SharedFramesCloseIncompleteFragmentsAndRetainConstructionAndCancellationBounds()
    {
        using var unsupported = TypedProgramSubject.Create(
            "int Target(int x) { try { return Callee(x); } catch (System.DivideByZeroException) when (x > 0) { return x; } } static int Callee(int value) { value++; return System.Math.Abs(value); }"
        );

        Assert.That(unsupported.LowerSourceCalls().IsExact, Is.False);

        var steps = string.Concat(Enumerable.Repeat("value++; ", 500));
        const string root = "int Target(int x) { try { return A(x); } catch (System.DivideByZeroException) when (x > 0) { return x; } } ";
        using var individual = TypedProgramSubject.Create(root + "static int A(int value) { " + steps + "return value; }");

        Assert.That(individual.LowerSourceCalls().IsExact, Is.True);

        using var nested = TypedProgramSubject.Create(
            root + "static int A(int value) { " + steps + "return B(value); } static int B(int value) { " + steps + "return value; }"
        );

        Assert.That(nested.Invoke([0]), Is.EqualTo(1000));
        Assert.That(nested.LowerSourceCallsOnce().IsExact, Is.False);

        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        Assert.Throws<OperationCanceledException>((Action)(() => individual.LowerSourceCalls(canceled.Token)));
    }
}
