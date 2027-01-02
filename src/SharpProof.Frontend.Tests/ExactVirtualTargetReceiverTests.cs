using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// Exact dispatch resolution unwraps value-preserving conversions (identity,
// reference and boxing) to the concrete receiver, then resolves the most
// derived override visible from a sealed receiver type (or from the slot's
// containing type when dispatch is pinned by a base call or a sealed
// slot/type). A boxed receiver is a copy, so a mutating struct implementation
// reached through boxing must stay dispatched instead of writing back.
[TestFixture]
public sealed class ExactVirtualTargetReceiverTests
{
    private const string Types = """
        public interface IFoo { int M(); }
        public readonly struct RS : IFoo { public readonly int X; public RS(int x) { X = x; } public int M() => X; }
        public struct MSR : IFoo { public int X; public readonly int M() => X; }
        public struct MS : IFoo { public int X; public int M() { X++; return X; } }
        public class A { public virtual int M() => 1; }
        public sealed class B : A { public override int M() => 2; public int CallBase() => base.M(); }
        """;

    [TestCase("int Target() { var s = new RS(7); return ((IFoo)s).M(); }")]
    [TestCase("int Target() { var s = new MSR { X = 7 }; return ((IFoo)s).M(); }")]
    [TestCase("int Target() { B b = new B(); return ((A)b).M(); }")]
    [TestCase("int Target() { var b = new B(); return b.CallBase(); }")]
    public void AReceiverBehindAValuePreservingConversionLowersExactlyAndExecutes(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);
        var lowered = subject.LowerSourceCalls(false);

        Assert.That(lowered.IsExact, Is.True, member + " :: " + lowered.Classification.Abstention);

        var actual = subject.Invoke(ImmutableArray<object>.Empty);
        var execution = subject.Execute(lowered, ImmutableArray<object>.Empty);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(
            execution.ReturnValue!.IntegerNumericValue,
            Is.EqualTo(new System.Numerics.BigInteger(Convert.ToInt64(actual, System.Globalization.CultureInfo.InvariantCulture))));
    }

    [TestCase("int Target(B b) => b.M();")]
    [TestCase("int Target(A a) => ((B)a).M();")]
    [TestCase("int Target(RS s) => ((IFoo)s).M();")]
    public void ASealedReceiverDispatchLowersExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);

        Assert.That(subject.LowerSourceCalls(false).IsExact, Is.True, member);
    }

    [TestCase("int Target() { var s = new MS { X = 7 }; return ((IFoo)s).M(); }")]
    [TestCase("int Target() { B b = new B(); A a = b; return a.M(); }")]
    [TestCase("int Target<T>(T b) where T : A => b.M();")]
    [TestCase("int Target<T>(T b) where T : struct, IFoo => b.M();")]
    public void AnUnresolvedOrMutatingBoxedReceiverStaysRefused(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);

        Assert.That(subject.LowerSourceCalls(false).IsExact, Is.False, member);
    }
}
