using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// `new D()` where D's constructor runs over a base class that declares no constructor, or reaches a declared one
// through classes that declare none: every implicit level runs its initializers on the object before the declared
// constructor, and the lowering agrees with the compiled program.
[TestFixture]
internal sealed class ImplicitBaseConstructionCoverageTests
{
    private static readonly (string Name, string Members, string Source, bool Exact)[] Cases =
    [
        (
            "explicit-over-implicit",
            "long Target() => new D().Y;",
            "public class B { public long X = 1; } public class D : B { public long Y; public D() { Y = X + 1; } }",
            true
        ),
        (
            "explicit-base-call-over-implicit",
            "long Target() => new D().Y;",
            "public class B { public long X = 1; } public class D : B { public long Y; public D() : base() { Y = X + 1; } }",
            true
        ),
        (
            "explicit-over-two-implicit",
            "long Target() => new D().Y;",
            "public class T { public long A = 1; } public class M : T { public long B = 2; } public class D : M { public long Y; public D() { Y = A + B; } }",
            true
        ),
        (
            "implicit-over-declared-root",
            "long Target() => new L().V;",
            "public class R { public long V = 4; public R() { V = V + 1; } } public class M : R { public long W = 2; } public class L : M { public long Z = 3; }",
            true
        ),
        (
            "explicit-over-implicit-over-declared",
            "long Target() => new D().Y;",
            "public class R { public long V = 4; public R() { V = V + 1; } } public class M : R { public long W = 2; } public class D : M { public long Y; public D() { Y = V + W; } }",
            true
        ),
        (
            "implicit-over-argument-root",
            "long Target() => new L().V;",
            "public class R { public long V; public R(long v) { V = v; } } public class M : R { public M() : base(7) { } } public class L : M { }",
            true
        ),
        (
            "implicit-chain-with-virtual-root",
            "long Target() => new L().V;",
            "public class R { public long V = 1; public R() { Show(); } public virtual void Show() { } } public class M : R { } public class L : M { }",
            false
        ),
        (
            "this-chain-over-implicit",
            "long Target() => new D(1).Y;",
            "public class B { public long X = 1; } public class D : B { public long Y; public D() : this(2) { } public D(long v) { Y = X + v; } }",
            true
        ),
    ];

    private static IEnumerable<TestCaseData> Data()
    {
        foreach (var (name, members, source, exact) in Cases)
        {
            yield return new TestCaseData(members, source, exact).SetName(name);
        }
    }

    [TestCaseSource(nameof(Data))]
    public void TheLoweringAgreesWithTheCompiledProgram(string members, string source, bool exact)
    {
        using var subject = TypedProgramSubject.Create(members, source);
        var lowered = subject.LowerSourceCalls(false);

        Assert.That(lowered.IsExact, Is.EqualTo(exact), lowered.Classification.Abstention.ToString());
        if (!exact)
        {
            return;
        }

        var actual = subject.Invoke(ImmutableArray<object>.Empty);
        var execution = subject.Execute(lowered, ImmutableArray<object>.Empty);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(
            execution.ReturnValue!.IntegerNumericValue,
            Is.EqualTo(new System.Numerics.BigInteger(Convert.ToInt64(actual, System.Globalization.CultureInfo.InvariantCulture)))
        );
    }
}
