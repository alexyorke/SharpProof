using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class SourceTupleLiteralLoweringTests
{
    private const string Tuple = """
        namespace System
        {
            public readonly struct ValueTuple<T1, T2>(T1 first, T2 second)
            {
                public readonly T1 Item1 = first;
                public readonly T2 Item2 = second;
            }
        }
        """;

    [TestCase("(int Offset, int Length) Target(int x) => (x, 100 - x);")]
    [TestCase("(int, int) Target(bool b, int x) => b ? (x, 2) : (x, 3);")]
    [TestCase("object Target(int x) => (x, x + 1);")]
    public void PrimaryConstructorCopiesTheElements(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Tuple);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void GenericCallbackStateUsesAThreeElementTuple()
    {
        using var subject = TypedProgramSubject.Create(
            "object Target<T>(T value, System.Action<T>? handler, System.EventHandler<T>? changed) => (value, handler, changed);",
            """
            namespace System
            {
                internal readonly struct ValueTuple<T1, T2, T3>(T1 first, T2 second, T3 third)
                {
                    public readonly T1 Item1 = first;
                    public readonly T2 Item2 = second;
                    public readonly T3 Item3 = third;
                }
            }
            """
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void ElementsRunInOrderUntilAnException()
    {
        using var subject = TypedProgramSubject.Create(
            """
            int Target(int x)
            {
                try { var pair = (x++, 1 / (x - x)); }
                catch (System.DivideByZeroException) { return x; }
                return 0;
            }
            """,
            Tuple
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var replay = subject.Execute(lowered, [7]);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger((int)subject.Invoke([7])!)));
    }

    [TestCase("public readonly T1 Item1 = Fail(first); private static T1 Fail(T1 a) => throw new Exception();")]
    [TestCase("public readonly T1 Item1 = first; static ValueTuple() => throw new Exception();")]
    [TestCase("public readonly T1 Item1 = first; private readonly int extra = int.Parse(\"invalid\");")]
    public void ConstructorWithAdditionalEffectsIsRefused(string fields)
    {
        ArgumentNullException.ThrowIfNull(fields);

        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { var pair = (x, 2); return x; }",
            Tuple.Replace("public readonly T1 Item1 = first;", fields, StringComparison.Ordinal)
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
    }
}
