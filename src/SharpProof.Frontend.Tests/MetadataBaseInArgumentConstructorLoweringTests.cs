using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class MetadataBaseInArgumentConstructorLoweringTests
{
    private const string Counter =
        "public sealed class P : System.Exception { public readonly int V; public P(in int v) : base(\"m\") { V = v; } }";
    private const string Plain =
        "public struct S { public int A; public int B; } "
        + "public sealed class P : System.Exception { public readonly int V; public P(in S s) : base(\"m\") { V = s.A; } }";
    private const string Unmodeled =
        "public struct S { public double A; public int B; } "
        + "public sealed class P : System.Exception { public readonly int V; public P(in S s) : base(\"m\") { V = s.B; } }";
    private const string Pair =
        "public sealed class P : System.Exception { public readonly int V; public P(in int a, in int b) : base(\"m\") { V = a + b; } }";
    private const string Mixed =
        "public sealed class P : System.Exception { public readonly int V; public P(string m, in int a, int b) : base(m) { V = a + b; } }";

    [TestCase(Counter, "object Target(int x) => new P(x);", 3)]
    [TestCase(Counter, "object Target(int x) => new P(in x);", 3)]
    [TestCase(Counter, "object Target(int x) { var l = x + 1; return new P(l); }", 3)]
    [TestCase(Counter, "object Target(int x) => new P(x + 1);", 3)]
    [TestCase(Counter, "object Target(int x) => new P(Make()); static int Make() => 4;", 3)]
    [TestCase(Pair, "object Target(int x, int y) => new P(x, y);", 3, 4)]
    [TestCase(Mixed, "object Target(int x, int y) => new P(\"text\", x, y);", 3, 4)]
    public void AnInArgumentReachesAnUnknownConstructor(string declaration, string member, params object[] arguments)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, declaration);

        Assert.That(subject.Invoke([.. arguments]), Is.Not.Null);

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();

        Assert.That(instructions.OfType<IrAllocationInstruction>().Count(), Is.EqualTo(1));
        Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.EqualTo(1));
    }

    [TestCase(Plain, "object Target(S s) => new P(s);")]
    [TestCase(Unmodeled, "object Target(S s) => new P(s);")]
    [TestCase(Counter, "object Target(in int x) => new P(x);")]
    public void AStructOrAnInParameterReachesAnUnknownConstructor(string declaration, string member)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, declaration);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(
            lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Count(),
            Is.EqualTo(1)
        );
    }

    [TestCase(Counter + " public static class Holder { public static int F; }", "object Target() => new P(Holder.F);")]
    [TestCase(Counter, "object Target(int[] a) => new P(a[0]);")]
    [TestCase(Counter, "object Target(int x) { try { return new P(x); } catch (System.Exception) { return null!; } }")]
    [TestCase(
        "public sealed class P : System.Exception { public P(ref int v) : base(\"m\") { v = 1; } }",
        "object Target(int x) => new P(ref x);"
    )]
    public void APlaceThatMayChangeKeepsTheRefusal(string declaration, string member)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, declaration);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.False);
    }

    [Test]
    public void ADirectConstructorStillRunsItsBody()
    {
        using var subject = TypedProgramSubject.Create(
            "object Target(int x) => new P(x);",
            "public sealed class P { public readonly int V; public P(in int v) { V = v; } }"
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
    }
}
