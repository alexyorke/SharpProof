using System.Linq;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// Expression shapes at the edge of what the body lowerer models.
[TestFixture]
public sealed class ExpressionBoundaryTests
{
    // An operand that does not lower leaves the expression around it unlowered.
    [TestCase("char Target(int x) => ((string)(object)(int)(double?)x)[0];")]
    [TestCase("char Target(string s, int x) => s[(int)(double?)x];")]
    [TestCase("bool Target(object o) => Is<int>(o); static bool Is<T>(object o) => (T)o is null;")]
    [TestCase("async System.Threading.Tasks.Task<int> Target(int x) => await System.Threading.Tasks.Task.FromResult((int)(double?)x);")]
    [TestCase(
        "async System.Threading.Tasks.Task<int> Target(int x) { await System.Threading.Tasks.Task.Delay((int)(double?)x); return 1; }"
    )]
    [TestCase("string Target(object o) => $\"a{o}\";")]
    [TestCase("int Target() { try { int[][] rows = null; return rows == null ? 0 : 1; } catch { return 2; } }")]
    [TestCase("int[] Target(int x) => new[] { x, (int)(double?)x };")]
    public void TheExpressionIsNotExact(string members)
    {
        System.ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }

    // Awaits outside claim lowering, and of a task it cannot see complete, never make a program unusable.
    [TestCase("async System.Threading.Tasks.Task<int> Target(int x) => await System.Threading.Tasks.Task.FromResult(x);")]
    [TestCase("async System.Threading.Tasks.Task<int> Target(int x) => await System.Threading.Tasks.Task.FromResult((int)(double?)x);")]
    [TestCase(
        "async System.Threading.Tasks.Task<int> Target(int x) { await System.Threading.Tasks.Task.Delay((int)(double?)x); return 1; }"
    )]
    public void AnAwaitLowersInEveryMode(string members)
    {
        System.ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, admitsAsync: true);

        foreach (var lowered in new[] { subject.LowerShadowSourceCalls(), subject.LowerSourceCalls(false, opaqueCalls: true) })
        {
            Assert.That(lowered.Program.Blocks, Is.Not.Empty);
        }
    }

    // A null-shaped test a type-parameter value answers, and an out argument stored in a field.
    [TestCase("bool Target(int x) => Is(x); static bool Is<T>(T value) => value is { };")]
    [TestCase("bool Target(string s) => int.TryParse(s, out F); static int F;")]
    [TestCase(
        "int Target(int x) { try { _ = Items(); } catch when (x > 0) { } return 1; } static System.Collections.Generic.IEnumerable<int> Items() { yield return 1; }"
    )]
    [TestCase(
        "bool Target() => new int[1] != null && new System.Collections.Generic.Dictionary<int, int>() != null && new System.Collections.Generic.HashSet<int>() != null && new System.Collections.Generic.List<int>() != null;"
    )]
    public void TheShapeNeverReplaysWrongly(string members)
    {
        System.ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.Program.Blocks, Is.Not.Empty);
    }

    // A modeled fault that may load its message from resources runs an unknown call inside its guard.
    [Test]
    public void AModeledFaultRunsItsResourceEffects()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) => Check(x); static int Check(int value) => value;");
        var overflow = subject.Factory.Boolean(false);

        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            static _ => true,
            resolveIl: null,
            cancellationToken: default,
            resolveScalarModel: method =>
                method.Name != "Check"
                    ? null
                    : new(
                        1,
                        arguments => new(arguments[0], [new(IrExceptionKind.Overflow, overflow)], FrontendSubsetClassification.Exact),
                        exceptionResourceEffects: true
                    )
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>(), Is.Not.Empty);
        Assert.That(lowered.Captures, Is.Empty);
    }
}
