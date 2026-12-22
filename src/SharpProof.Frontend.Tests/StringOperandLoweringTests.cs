using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// The lowering of a string `+` with an operand that is not a string, and of a
// string `+=`: see RoslynTotalExpressionLowerer.StringOperands.cs.
[TestFixture]
public sealed class StringOperandLoweringTests
{
    private const string Types = "public struct P { public override string ToString() => \"p\"; } public enum C { A } public sealed class Box { public string F; }";

    [TestCase("string Target(string s, int i) => s + i;")]
    [TestCase("string Target(string s, int i) => i + s;")]
    [TestCase("string Target(string s, char c) => s + c;")]
    [TestCase("string Target(string s, bool b) => b + s;")]
    [TestCase("string Target(string s, object o) => s + o;")]
    [TestCase("string Target(string s) => s + (object)s;")]
    [TestCase("string Target(string s, P p) => s + p;")]
    [TestCase("string Target(string s, int? p) => s + p;")]
    [TestCase("string Target(string s, C p) => s + p + \"x\";")]
    [TestCase("string Target<T>(string s, T p) => s + p;")]
    [TestCase("string Target(object o, string s) => \"a\" + o + s;")]
    [TestCase("string Target(object o, object p) => \"a\" + o + \"b\" + p;")]
    [TestCase("string Target(Box b, int n) => \"a\" + n + b.F;")]
    [TestCase("string Target(string s, int i) => (string)(s + i) + \"a\";")]
    [TestCase("string Target(object o, int n) => \"a\" + o + n;")]
    [TestCase("string Target(string s, string t) { s += t; return s; }")]
    [TestCase("string Target(string s, char t) { s += t; return s; }")]
    [TestCase("string Target(string s, int t) { s += \"a\" + t; return s; }")]
    [TestCase("string Target(string s, object o) { s += o; return s; }")]
    [TestCase("string Target(string s, bool b) { s += b ? \"a\" : \"b\"; return s; }")]
    [TestCase("string Target(string s) { s += $\"{s}-{s}-\"; return s; }")]
    public void ShapesLowerExactly(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True,
            string.Join(", ", lowering.Abstentions.Select(static abstention => abstention.Reason)));
    }

    // A nullable of a user struct has no formatting call to stand for it, and an
    // operand whose ToString may run user code is refused before one it could
    // change, or that a compiler may evaluate on either side of the call.
    [TestCase("string Target(string s, P? p) => s + p;")]
    [TestCase("string Target(object o, Box b) => \"a\" + o + b.F;")]
    [TestCase("string Target(object o, ref string s) => \"a\" + o + s;")]
    [TestCase("string Target(object o, string s) { System.Action a = () => s = null; return \"a\" + o + s; }")]
    [TestCase("string Target(object o, string s) { var t = s; void L() { t = null; } return \"a\" + o + t; }")]
    [TestCase("string Target(object o, bool b) => \"a\" + o + (b ? \"c\" : \"d\");")]
    [TestCase("string Target(object o, bool b) => \"a\" + o + (b ? 1 : 2);")]
    [TestCase("string Target(C c, object o) => \"a\" + c + o.ToString();")]
    [TestCase("string Target(object o, object p) => \"a\" + o + (string)p;")]
    [TestCase("string Target(string s, P? p) { s += p; return s; }")]
    [TestCase("string Target(string s, decimal m) => s + m * 2m;")]
    public void UnsafeOrUnmodeledShapesStayRefused(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.False);
    }

    // A callee's formatted operand or `+=` binds only as the lowering admits it: a retry that refuses the extension leaves
    // the callee an unknown call, which is what it was before.
    [TestCase("public System.IFormattable Make(int i) => $\"{i}\"; public string Run(string s, int i) { var f = Make(i); return s; }", false, true)]
    [TestCase("public string Run(string s, int i) => s + i;", false, true)]
    [TestCase("public string Run(string s, int i) => s + i;", true, false)]
    [TestCase("public string Run(string s, int i) { s += \"a\"; return s; }", false, true)]
    [TestCase("public string Run(string s, int i) { s += \"a\"; return s; }", true, false)]
    public void ACalleesStringShapeBindsUnlessTheRetryRefusesIt(string callee, bool refuse, bool bound)
    {
        const string member = "string Target(Runner runner, string s) { return runner.Run(s, 1); }";
        using var subject = TypedProgramSubject.Create(member, "public sealed class Runner { " + callee + " }");
        var session = TotalSourceCallSession.CreatePrepared(subject.Compilation, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true,
            refuseCalleeExtensions: refuse ? CalleeExtension.All : CalleeExtension.None);
        var lowered = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session)
            .Lower(subject.Graph);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That((session.BoundExtensions & CalleeExtension.StringBuilding) != CalleeExtension.None, Is.EqualTo(bound));
    }

    [TestCase("System.FormattableString Target(string s, int i) => $\"a/{s}/{i,4:X}\";")]
    [TestCase("System.IFormattable Target(object o) => $\"{o}\";")]
    [TestCase("System.FormattableString Target() => $\"plain\";")]
    [TestCase("object Target(Box b, bool h) { System.FormattableString f = $\"{(h ? b.F : null)}\"; return f; }")]
    public void FormattableStringsLowerExactly(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True,
            string.Join(", ", lowering.Abstentions.Select(static abstention => abstention.Reason)));
    }

    [TestCase("System.FormattableString Target(P? p) => $\"{p}\";")]
    [TestCase("System.FormattableString Target(string s) => $\"{s.ToCharArray().LongLength * 2.5m}\";")]
    public void FormattableStringsWithAnUnmodeledHoleStayRefused(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Types);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    // An interpolation converted to FormattableString has no string parts, so a concatenation never splices it.
    [Test]
    public void AFormattableStringHasNoInterpolationParts()
    {
        using var subject = TypedProgramSubject.Create("System.FormattableString Target(string s) => $\"a{s}\";");
        var syntax = subject.Compilation.SyntaxTrees.SelectMany(static tree => tree.GetRoot().DescendantNodes())
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InterpolatedStringExpressionSyntax>().Single();
        var operation = (Microsoft.CodeAnalysis.Operations.IInterpolatedStringOperation)subject.Compilation
            .GetSemanticModel(syntax.SyntaxTree).GetOperation(syntax)!;
        Assert.That(CSharpOperationSemantics.InterpolationParts(operation).IsDefault, Is.True);
    }

    [TestCase("string Target(string s, object o) => s + o;")]
    [TestCase("string Target(string s, int i) => s + i;")]
    [TestCase("System.FormattableString Target(int i) => $\"{i}\";")]
    public void AFormattingCallNeedsUnknownCalls(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Types);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
    }
}
