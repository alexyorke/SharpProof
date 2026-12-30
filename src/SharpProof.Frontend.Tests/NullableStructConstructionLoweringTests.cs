using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class NullableStructConstructionLoweringTests
{
    private const string Wrapper = """
        namespace Fixtures
        {
            using System;
            using System.Collections.Generic;

            public readonly struct Wrapper<T>
            {
                private readonly IShape<T>? _mutable;
                private readonly IReadOnlyShape<T>? _readOnly;

                public Wrapper(IShape<T> value)
                {
                    _mutable = value ?? throw new ArgumentNullException(nameof(value));
                    _readOnly = null;
                }

                public Wrapper(IReadOnlyShape<T> value)
                {
                    _mutable = null;
                    _readOnly = value ?? throw new ArgumentNullException(nameof(value));
                }
            }
        }
        """;

    [TestCase("Collection")]
    [TestCase("List")]
    public void SwitchArmsConstructANullableGenericStruct(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);

        var member = """
            Fixtures.Wrapper<T>? Target<T>(System.Collections.Generic.IEnumerable<T> source) =>
                source switch
                {
                    null => throw new System.ArgumentNullException(nameof(source)),
                    System.Collections.Generic.IShape<T> mutable => new(mutable),
                    System.Collections.Generic.IReadOnlyShape<T> readOnly => new(readOnly),
                    _ => null
                };
            """;
        using var subject = TypedProgramSubject.Create(
            member.Replace("Shape", kind, StringComparison.Ordinal),
            Wrapper.Replace("Shape", kind, StringComparison.Ordinal)
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void WrappingTheValueRetainsOneOpaqueConstructorCall()
    {
        using var subject = TypedProgramSubject.Create(
            "Cell<int>? Target(int x) => new(x);",
            "public readonly struct Cell<T> { public Cell(T value) { System.Console.WriteLine(value); } }"
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [Test]
    public void ConstructorArgumentsRunOnceInOrderBeforeAnException()
    {
        using var subject = TypedProgramSubject.Create(
            """
            int Target(int x)
            {
                try { Cell<int>? cell = new(x++, 1 / (x - x)); }
                catch (System.DivideByZeroException) { return x; }
                return 0;
            }
            """,
            "public readonly struct Cell<T> { public Cell(int a, int b) { } }"
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var replay = subject.Execute(lowered, [7]);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger((int)subject.Invoke([7])!)));
    }
}
