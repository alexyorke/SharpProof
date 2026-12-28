using System.Collections.Immutable;
using System.Numerics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class NestedLocalCfgFilteredExceptionBoundaryTests
{
    // SP-COV-NESTED-CFG-EH-001: filter search shares the same graph boundary.
    [TestCase(false, 2)]
    [TestCase(false, 0)]
    [TestCase(true, 2)]
    [TestCase(true, 0)]
    public void LocalFilterAndFinallyExecutionStopsAtItsOwnGraphBoundary(bool enclosingFinally, int input)
    {
        const string local =
            "static int Local(int n) { try { return 10 / n; } catch (System.DivideByZeroException) when (n > 0) { return 17; } finally { n = unchecked(n + 1); } }";
        var members = enclosingFinally
            ? "int Target(int value) { try { " + local + " return Local(value); } finally { value = unchecked(value + 1); } }"
            : "int Target(int value) { " + local + " return Local(value); }";
        using var subject = TypedProgramSubject.Create(members);
        var actual = subject.Invoke([input]);
        if (input == 0)
        {
            Assert.That(actual, Is.TypeOf<DivideByZeroException>());
        }
        else
        {
            Assert.That(actual, Is.EqualTo(5));
        }

        var method = subject.Graph.LocalFunctions.Single();
        var graph = subject.Graph.GetLocalFunctionControlFlowGraph(method);
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, method);

        Assert.That(context.OwnsBody(graph.OriginalOperation), Is.True);
        Assert.That(graph.OriginalOperation.SemanticModel!.Compilation, Is.SameAs(subject.Compilation));

        var pending = ImmutableStack<ControlFlowRegion>.Empty;
        pending = pending.Push(graph.Root);
        var ownFilter = false;
        while (!pending.IsEmpty)
        {
            pending = pending.Pop(out var region);
            ownFilter |= region.Kind == ControlFlowRegionKind.Filter;
            foreach (var child in region.NestedRegions)
            {
                pending = pending.Push(child);
            }
        }

        Assert.That(ownFilter, Is.True);

        var externalFinally = false;
        for (var region = graph.Root.EnclosingRegion; region != null; region = region.EnclosingRegion)
        {
            externalFinally |= region.Kind == ControlFlowRegionKind.TryAndFinally;
        }

        Assert.That(externalFinally, Is.EqualTo(enclosingFinally));

        var lowered = RoslynProgramLowering.LowerCandidate(graph, context);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.ConstructionLimitExceeded, Is.False);

        var parameter = context.Parameters.Single();
        var execution = new IrProgramInterpreter(factory).Execute(
            lowered.Program,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(
                parameter.Entry,
                factory.CreateIntegerValue(factory.GetVariableInfo(parameter.Entry).Type, input)
            )
        );

        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(execution.Values[parameter.Current].IntegerNumericValue, Is.EqualTo(new BigInteger(input + 1)));
        if (input == 0)
        {
            Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
            Assert.That(execution.Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));
        }
        else
        {
            Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(5)));
        }
    }
}
