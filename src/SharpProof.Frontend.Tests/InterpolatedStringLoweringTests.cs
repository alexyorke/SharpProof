using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// The lowering of interpolated strings whose holes are enums or built-in value
// types: see RoslynTotalExpressionLowerer.Interpolation.cs.
[TestFixture]
public sealed class InterpolatedStringLoweringTests
{
    private const string Enums = "public enum Color { Red, Green }";

    [TestCase("string Target(Color c) => $\"{c}\";", Enums)]
    [TestCase("string Target(Color c, int x) => $\"{c}:{x}\";", Enums)]
    [TestCase("string Target(double d) => $\"{d}\";", "")]
    [TestCase("string Target(float f) => $\"{f}\";", "")]
    [TestCase("string Target(decimal m) => $\"{m}\";", "")]
    [TestCase("string Target(System.Guid g) => $\"{g}\";", "")]
    [TestCase("string Target(System.DateTime t) => $\"{t}\";", "")]
    [TestCase("string Target(System.DateTimeOffset t) => $\"{t}\";", "")]
    [TestCase("string Target(System.TimeSpan s) => $\"{s}\";", "")]
    public void ValueTypeHolesLowerExactly(string member, string declarations)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        System.ArgumentNullException.ThrowIfNull(declarations);
        using var subject = TypedProgramSubject.Create(member, declarations);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True,
            string.Join(", ", lowering.Abstentions.Select(static abstention => abstention.Reason)));
    }

    // Holes outside the enum and built-in value shapes stay refused: a nullable
    // value, a user struct, and a format specifier.
    [TestCase("string Target(int? n) => $\"{n}\";", "")]
    [TestCase("string Target(P p) => $\"{p}\";", "public struct P { public override string ToString() => \"p\"; }")]
    [TestCase("string Target(double d) => $\"{d:N2}\";", "")]
    public void UnmodeledValueHolesStayRefused(string member, string declarations)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        System.ArgumentNullException.ThrowIfNull(declarations);
        using var subject = TypedProgramSubject.Create(member, declarations);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.False);
    }
}
