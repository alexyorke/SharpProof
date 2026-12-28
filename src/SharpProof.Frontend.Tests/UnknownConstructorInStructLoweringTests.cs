using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A declared constructor of a class that the lowerer does not expand runs as an unknown call. The frame it is
// prepared with admits an `in` parameter of a struct as an unexpanded method's frame does: the call forgets the
// argument afterwards. The callee check below is the signature check of the production callback, which the
// default test callback does not make, so a struct parameter that the frame refuses shows here.
[TestFixture]
public sealed class UnknownConstructorInStructLoweringTests
{
    private const string Modeled =
        "public readonly struct S { public readonly int A; public readonly int B; public S(int a, int b) { A = a; B = b; } } "
        + "public sealed class P : System.Exception { public P(S s) : base(\"m\") { } public P(in S s, int n = 0) : base(\"m\") { } }";
    private const string Unmodeled =
        "public readonly struct S { public readonly double A; public S(double a) { A = a; } } "
        + "public sealed class P : System.Exception { public P(in S s, string m = null) : base(m) { } }";
    private const string Two =
        "public readonly struct S { public readonly int A; public S(int a) { A = a; } } "
        + "public readonly struct W { public readonly int X; public W(int x) { X = x; } } "
        + "public sealed class P : System.Exception { public P(string m, in S s, in W w, int? extra = null) : base(m) { } }";
    private const string Optional =
        "public readonly struct S { public readonly int A; public S(int a) { A = a; } } "
        + "public sealed class P : System.Exception { public P(in S s, in S? other = null) : base(\"m\") { } }";

    [TestCase(Modeled, "object Target(S s) => new P(in s);")]
    [TestCase(Modeled, "object Target(int x) { var s = new S(x, 2); return new P(in s); }")]
    [TestCase(Modeled, "object Target(int x) => new P(new S(x, 2), 1);")]
    [TestCase(Modeled, "object Target(int x) => new P(Make(x)); static S Make(int x) => new S(x, 1);")]
    [TestCase(Unmodeled, "object Target(S s) => new P(s);")]
    [TestCase(Unmodeled, "object Target(double d) => new P(new S(d), \"text\");")]
    [TestCase(Two, "object Target(S s, W w) => new P(\"a\", s, w);")]
    [TestCase(Two, "object Target(S s, W w) => new P(\"a\", in s, in w, 3);")]
    [TestCase(Optional, "object Target(S s) => new P(s);")]
    public void AnInStructReachesAnUnknownConstructor(string declaration, string member)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, declaration);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();

        // The creation of `P` allocates and is one unknown call; building the struct through its own constructor adds more.
        Assert.That(instructions.OfType<IrAllocationInstruction>().Count(), Is.GreaterThanOrEqualTo(1));
        Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.GreaterThanOrEqualTo(1));
    }

    // A place that something may write while the call runs, a `ref` argument and a creation in a protected region
    // keep their refusal.
    [TestCase(Modeled + " public static class Holder { public static S F; }", "object Target() => new P(in Holder.F);")]
    [TestCase(Modeled + " public sealed class Box { public S F; }", "object Target(Box b) => new P(in b.F);")]
    [TestCase(Modeled, "object Target(S[] a) => new P(in a[0]);")]
    [TestCase(Modeled, "object Target(S s) { try { return new P(in s); } catch (System.Exception) { return null!; } }")]
    [TestCase(
        "public struct S { public int A; } public sealed class P : System.Exception { public P(ref S s) : base(\"m\") { s.A = 1; } }",
        "object Target(S s) => new P(ref s);"
    )]
    public void APlaceThatMayChangeKeepsTheRefusal(string declaration, string member)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, declaration);

        Assert.That(Lower(subject).IsExact, Is.False);
    }

    // A direct constructor taking a struct by `in` still keeps its narrow expansion frame (not expanded without opaque
    // calls), and falls back to an unknown call when opaque calls are allowed.
    [Test]
    public void ADirectConstructorFallsBackToAnUnknownCallForInStruct()
    {
        using var subject = TypedProgramSubject.Create(
            "object Target(S s) => new P(in s);",
            "public readonly struct S { public readonly int A; public S(int a) { A = a; } } public sealed class P { public readonly int V; public P(in S s) { V = s.A; } }"
        );

        Assert.That(
            RoslynProgramLowering
                .LowerCandidate(
                    subject.Graph,
                    subject.Context,
                    static frame => frame.HasScalarSignature,
                    null,
                    TestContext.CurrentContext.CancellationToken,
                    opaqueCalls: false
                )
                .IsExact,
            Is.False
        );

        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(
            lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(),
            Has.Exactly(1).Items
        );
    }

    private static FrontendProgramLoweringResult Lower(TypedProgramSubject subject)
    {
        return RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            static frame => frame.HasScalarSignature,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
    }
}
