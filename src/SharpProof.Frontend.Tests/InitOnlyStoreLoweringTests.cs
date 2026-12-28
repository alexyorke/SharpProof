using System.Numerics;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// An `init` accessor of an auto-property stores its backing field, as a `set` does. C# allows the assignment only in an
// object initializer, a `with` expression or the type's own constructors and init accessors.
[TestFixture]
public sealed class InitOnlyStoreLoweringTests
{
    private const string Types =
        "public sealed class P { public int A { get; init; } public int B { get; init; } public string? S { get; init; } public P? Next { get; init; } "
        + "public bool F { get; init; } public byte Small { get; init; } public long Wide { get; init; } } "
        + "public sealed class Q { public int A { get; init; } public Q() { A = 7; } public Q(int x) { A = x + 1; } } "
        + "public sealed class R { public int A { get; set; } public int Total { get; init; } } "
        + "public struct V { public int A { get; init; } }";

    // The compiled result is the truth.
    [TestCase("var p = new P { A = 5 }; return p.A;")]
    [TestCase("var p = new P { A = 5, B = 6 }; return p.A * 10 + p.B;")]
    [TestCase("var p = new P { A = 5 }; return p.B;")]
    [TestCase("var p = new P { A = -3 }; return p.A;")]
    [TestCase("var p = new P { S = \"x\" }; return p.S == \"x\" ? 1 : 0;")]
    [TestCase("var p = new P(); return p.S == null ? 1 : 0;")]
    [TestCase("var p = new P { F = true }; return p.F ? 1 : 0;")]
    [TestCase("var p = new P { Small = 200 }; return p.Small;")]
    [TestCase("var p = new P { Wide = 5000000000 }; return p.Wide == 5000000000 ? 1 : 0;")]
    [TestCase("var p = new P { Next = new P { A = 3 } }; return p.Next!.A;")]
    [TestCase("var p = new P { Next = new P { A = 3, Next = new P { A = 4 } } }; return p.Next!.A * 10 + p.Next.Next!.A;")]
    // The values run in order, once.
    [TestCase("int i = 0; var p = new P { A = i++, B = i++ }; return p.A * 100 + p.B * 10 + i;")]
    [TestCase("int i = 5; var p = new P { A = i, B = i + 1 }; return p.A * 10 + p.B;")]
    // A value that faults stops the initializer.
    [TestCase(
        "int z = 0; int r = 0; try { var p = new P { A = 1, B = 10 / z }; r = p.A; } catch (System.DivideByZeroException) { r = -1; } return r;"
    )]
    // An object creation that is the target of a store of the initializer's value.
    [TestCase("P p = new P { A = 2 }; var q = new P { A = p.A + 1 }; return q.A * 10 + p.A;")]
    // A constructor of the type assigns its own init property.
    [TestCase("return new Q().A;")]
    [TestCase("return new Q(1).A;")]
    // A property with both accessors beside an init one.
    [TestCase("var r = new R { A = 1, Total = 2 }; r.A = 3; return r.A * 10 + r.Total;")]
    public void AnInitOnlyStoreRunsLikeTheCompiledCode(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", Types);
        var expected = subject.Invoke([]);
        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var execution = subject.Execute(lowering, []);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(
            execution.ReturnValue!.IntegerNumericValue,
            Is.EqualTo(new BigInteger(System.Convert.ToInt32(expected, System.Globalization.CultureInfo.InvariantCulture)))
        );
    }

    [TestCase("P Target(int x) { return new P { A = x }; }", true)]
    [TestCase("P Target(P q) { return new P { Next = q }; }", true)]
    [TestCase("int Target(int x) { var p = new P { A = x }; return p.A; }", true)]
    // A struct's init accessor is a place, which a copy would not change.
    [TestCase("V Target(int x) { return new V { A = x }; }", false)]
    public void AnInitOnlyStoreLowersOnlyForAClass(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }
}
