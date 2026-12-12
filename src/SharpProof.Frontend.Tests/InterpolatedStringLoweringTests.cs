using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// The lowering of interpolated strings whose holes are enums, built-in value
// types, nullables of those, structs or type parameters, with or without an
// alignment or format clause: see RoslynTotalExpressionLowerer.Interpolation.cs.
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
    [TestCase("string Target(int? n) => $\"{n}\";", "")]
    [TestCase("string Target(bool? b) => $\"{b}\";", "")]
    [TestCase("string Target(char? c) => $\"{c}\";", "")]
    [TestCase("string Target(double? d) => $\"{d}\";", "")]
    [TestCase("string Target(System.DateTime? t) => $\"{t}\";", "")]
    [TestCase("string Target(Color? c) => $\"{c}\";", Enums)]
    [TestCase("string Target(P p) => $\"{p}\";", "public struct P { public override string ToString() => \"p\"; }")]
    [TestCase("string Target(P p) => $\"{p}\";", "public struct P { public int F; }")]
    [TestCase("string Target((int, string) t) => $\"{t}\";", "")]
    [TestCase("string Target<T>(T t) => $\"{t}\";", "")]
    [TestCase("string Target<T>(T t) where T : struct => $\"{t}\";", "")]
    [TestCase("string Target<T>(T t) where T : class => $\"{t}\";", "")]
    [TestCase("string Target(double d) => $\"{d:N2}\";", "")]
    [TestCase("string Target(double d) => $\"{d,8}\";", "")]
    [TestCase("string Target(double d) => $\"{d,-8:N2}\";", "")]
    [TestCase("string Target(int x) => $\"{x:D4}\";", "")]
    [TestCase("string Target(int x) => $\"{x,5}\";", "")]
    [TestCase("string Target(long x) => $\"{x:X}\";", "")]
    [TestCase("string Target(int? x) => $\"{x:D4}\";", "")]
    [TestCase("string Target(System.DateTime t) => $\"{t:yyyy-MM-dd}\";", "")]
    [TestCase("string Target(System.Guid g) => $\"{g:N}\";", "")]
    [TestCase("string Target(Color c) => $\"{c:X}\";", Enums)]
    [TestCase("string Target(object o) => $\"{o:X}\";", "")]
    [TestCase("string Target(object o) => $\"{o,5}\";", "")]
    [TestCase("string Target(P p) => $\"{p:X}\";", "public struct P : System.IFormattable { public string ToString(string f, System.IFormatProvider p) => f; }")]
    public void ValueTypeHolesLowerExactly(string member, string declarations)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        System.ArgumentNullException.ThrowIfNull(declarations);
        using var subject = TypedProgramSubject.Create(member, declarations);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True,
            string.Join(", ", lowering.Abstentions.Select(static abstention => abstention.Reason)));
    }

    // Holes outside those shapes stay refused: a ref struct, a nullable of a
    // user struct, and an alignment or format on a string, char or bool, whose
    // padded or formatted text is not modeled.
    [TestCase("string Target(System.ReadOnlySpan<char> s) => $\"{s}\";", "")]
    [TestCase("string Target(P? p) => $\"{p}\";", "public struct P { public override string ToString() => \"p\"; }")]
    [TestCase("string Target(string s) => $\"{s,5}\";", "")]
    [TestCase("string Target(string s) => $\"{s:X}\";", "")]
    [TestCase("string Target(char c) => $\"{c,3}\";", "")]
    [TestCase("string Target(bool b) => $\"{b:X}\";", "")]
    public void UnmodeledValueHolesStayRefused(string member, string declarations)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        System.ArgumentNullException.ThrowIfNull(declarations);
        using var subject = TypedProgramSubject.Create(member, declarations);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.False);
    }

    // A callee whose struct, nullable or formatted hole binds is expanded where it used to be an
    // unknown call, and with it the calls in its other holes, which are lowered only when the
    // interpolation is. That can leave the calls after it without the work they need. The lowering
    // is then repeated without those holes, so the body is exact, as it was before they were admitted.
    [TestCase("public struct P { public override string ToString() => \"p\"; }", "P p", "$\"{p}{H(n)}\"")]
    [TestCase("", "int? p", "$\"{p}{H(n)}\"")]
    [TestCase("", "int p", "$\"{p:D4}{H(n)}\"")]
    [TestCase("", "double p", "$\"{p,8}{H(n)}\"")]
    public void CalleeHoleThatExhaustsTheWorkBudgetIsRetriedWithoutIt(string declarations, string parameter, string hole)
    {
        var padding = string.Concat(Enumerable.Repeat("n = n + 1; ", 60));
        var calls = string.Concat(Enumerable.Repeat("b.A(n, p); ", 40));
        var members = "void Target(Box b, int n, " + parameter + ") { " + calls + " } " + declarations +
            " public sealed class Box { public string A(int n, " + parameter + ") => " + hole + "; " +
            "public int H(int n) { " + padding + " return n; } }";
        using var expanding = TypedProgramSubject.Create(members);
        var session = TotalSourceCallSession.CreatePrepared(expanding.Graph.OriginalOperation.SemanticModel!.Compilation, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
        var expanded = new RoslynTotalProgramLowerer(expanding.Context, TestContext.CurrentContext.CancellationToken, session).Lower(expanding.Graph);
        Assert.That(expanded.IsExact, Is.False);
        Assert.That(session.ConstructionLimitExceeded, Is.True);
        Assert.That(session.BoundExtensions & CalleeExtension.Interpolation, Is.EqualTo(CalleeExtension.Interpolation));
        using var retried = TypedProgramSubject.Create(members);
        var lowering = retried.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, string.Join(", ", lowering.Abstentions.Select(static abstention => abstention.Reason)));
    }
}
