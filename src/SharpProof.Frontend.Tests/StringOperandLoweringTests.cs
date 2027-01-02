using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class StringOperandLoweringTests
{
    private const string Types =
        "public struct P { public override string ToString() => \"p\"; } public enum C { A } public sealed class Box { public string F; }";

    [TestCase("string Target(string s, int i) => s + i;")]
    [TestCase("string Target(string s, nint m) => s + (m + 1);")]
    [TestCase("string Target(string s, int i) => i + s;")]
    [TestCase("string Target(string s, char c) => s + c;")]
    [TestCase("string Target(string s, bool b) => b + s;")]
    [TestCase("string Target(string s, object o) => s + o;")]
    [TestCase("string Target(string s) => s + (object)s;")]
    [TestCase("string Target(string s, P p) => s + p;")]
    [TestCase("string Target(string s, int? p) => s + p;")]
    [TestCase("string Target(string s, C p) => s + p + \"x\";")]
    [TestCase("string Target(C? c, Box b) => \"a\" + c + b.F;")]
    [TestCase("string Target(C? c, bool b) => \"a\" + c + (b ? \"x\" : \"y\");")]
    [TestCase("string Target(C c, object o) => \"a\" + c + o.ToString();")]
    [TestCase("string Target(int? id, string[] labels) => \"item \" + id + labels[0];")]
    [TestCase("string Target(decimal amount, bool taxed) => \"total \" + amount + (taxed ? \" tax\" : \" net\");")]
    [TestCase("string Target(double price, Box box) => \"price \" + price + box.F;")]
    [TestCase("string Target(char? c, bool flag) => \"key \" + c + (flag ? \"a\" : \"b\");")]
    [TestCase("string Target(System.Guid id, string[] labels) => \"id \" + id + labels[0];")]
    [TestCase("string Target(System.Guid? id, Box b) => \"id \" + id + b.F;")]
    [TestCase("string Target(System.DateTime when, bool utc) => \"at \" + when + (utc ? \"Z\" : \"\");")]
    [TestCase("string Target(System.DateTime? when, string[] labels) => \"at \" + when + labels[0];")]
    [TestCase("string Target(System.DateTimeOffset when, Box b) => \"at \" + when + b.F;")]
    [TestCase("string Target(System.TimeSpan elapsed, Box b) => \"in \" + elapsed + b.F;")]
    [TestCase(
        "string Target(System.IO.DriveInfo drive) => \"volume \" + drive?.Name + \"/\" + drive?.DriveType + \"/\" + drive?.DriveFormat;"
    )]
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
    [TestCase("string Target(string s, P? p) => s + p;")]
    [TestCase("string Target(string s, P? p) { s += p; return s; }")]
    [TestCase("string Target(object o, Box b) => \"a\" + o + b.F;")]
    [TestCase("string Target(object o, ref string s) => \"a\" + o + s;")]
    [TestCase("string Target(object o, string s) { System.Action a = () => s = null; return \"a\" + o + s; }")]
    [TestCase("string Target(object o, string s) { var t = s; void L() { t = null; } return \"a\" + o + t; }")]
    [TestCase("string Target(P? p, Box b) => \"a\" + p + b.F;")]
    [TestCase("string Target(object o, object p) => \"a\" + o + (string)p;")]
    [TestCase("string Target<TVertex>(TVertex vertex, System.Collections.Generic.KeyValuePair<TVertex, int> edge) => \"edge \" + vertex + \"-\" + edge.Key + \" is not relaxed\";")]
    public void ShapesLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, string.Join(", ", lowering.Abstentions.Select(static abstention => abstention.Reason)));
    }

    [TestCase("string Target(object o, bool b) => \"a\" + o + (b ? \"c\" : \"d\");")]
    [TestCase("string Target(object o, bool b) => \"a\" + o + (b ? 1 : 2);")]
    [TestCase("string Target(string s, nint? m) => s + (m + 1);")]
    public void UnsafeOrUnmodeledShapesStayRefused(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.False);
    }

    [TestCase("public System.IFormattable Make(int i) => $\"{i}\"; public string Run(string s, int i) { var f = Make(i); return s; }")]
    [TestCase("public string Run(string s, int i) => s + i;")]
    [TestCase("public string Run(string s, int i) { s += \"a\"; return s; }")]
    public void ACalleesStringShapeBinds(string callee)
    {
        const string member = "string Target(Runner runner, string s) { return runner.Run(s, 1); }";
        using var subject = TypedProgramSubject.Create(member, "public sealed class Runner { " + callee + " }");
        var session = TotalSourceCallSession.CreatePrepared(
            subject.Compilation,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
        var lowered = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session).Lower(
            subject.Graph
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("System.FormattableString Target(string s, int i) => $\"a/{s}/{i,4:X}\";")]
    [TestCase("System.FormattableString Target(string s) => $\"{(nint)s.Length + 1}\";")]
    [TestCase("System.IFormattable Target(object o) => $\"{o}\";")]
    [TestCase("System.FormattableString Target() => $\"plain\";")]
    [TestCase("object Target(Box b, bool h) { System.FormattableString f = $\"{(h ? b.F : null)}\"; return f; }")]
    [TestCase("System.FormattableString Target(P? p) => $\"{p}\";")]
    public void FormattableStringsLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, string.Join(", ", lowering.Abstentions.Select(static abstention => abstention.Reason)));
    }

    [Test]
    public void AFormattableStringCapturesADynamicObjectForLaterFormatting()
    {
        using var subject = TypedProgramSubject.Create("System.FormattableString Target(object o) => $\"{(dynamic)o}\";");
        var value = new object();
        var text = (FormattableString)subject.Invoke([value])!;
        Assert.That(text.GetArgument(0), Is.SameAs(value));

        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var call = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name), Does.Contain("FormattableStringFactory"));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("System.FormattableString Target(string s) => $\"{(nint?)s.Length + 1}\";")]
    public void FormattableStringsWithAnUnmodeledHoleStayRefused(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void SourceGuidBeforeHeapReadDefersToStringUntilAfterFieldRead()
    {
        const string declarations =
            "namespace System { public struct Guid { public override string ToString() { Subject.Count++; return \"guid\"; } } } "
            + "public sealed class Box { public string F; }";
        using var subject = TypedProgramSubject.Create(
            "string Target(System.Guid g, Box b) => \"id \" + g + b.F; public static int Count;",
            declarations
        );

        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToList();
        var fieldReadIndex = instructions.FindIndex(instruction =>
            instruction is IrAssignInstruction assign && IrFieldSites.IsFieldRead(subject.Factory, assign.Value));
        var callIndex = instructions.FindIndex(instruction =>
            instruction is IrCallInstruction call &&
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name).Contains("ToString", StringComparison.Ordinal));
        Assert.That(fieldReadIndex, Is.GreaterThanOrEqualTo(0));
        Assert.That(callIndex, Is.GreaterThan(fieldReadIndex));
    }

    [Test]
    public void HandledConcatenationFormatsOperandBeforePrefixLengthCheck()
    {
        const string declarations =
            "namespace System { public struct Guid { public override string ToString() { Subject.Count++; return \"guid\"; } } } "
            + "public sealed class Box { public string F; }";
        using var subject = TypedProgramSubject.Create(
            "string Target(System.Guid g, string s, Box b) => \"id \" + g + $\"{s}-{s}-{b.F}\"; public static int Count;",
            declarations
        );

        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var blocks = lowered.Program.Blocks;
        var instructions = blocks.SelectMany(static block => block.Instructions).ToList();
        var callIndex = instructions.FindIndex(instruction =>
            instruction is IrCallInstruction call &&
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name).Contains("ToString", StringComparison.Ordinal));
        var prefixCheckIndex = instructions.FindIndex(instruction =>
            instruction is IrBranchInstruction branch &&
            blocks.Single(block => block.Id == branch.WhenTrue).Name is { } name &&
            subject.Factory.GetString(name) == "interpolation:prefix");
        Assert.That(callIndex, Is.GreaterThanOrEqualTo(0));
        Assert.That(prefixCheckIndex, Is.GreaterThan(callIndex));
        var havocIndex = instructions.FindIndex(callIndex + 1, instruction => instruction is IrHavocInstruction);
        Assert.That(havocIndex, Is.GreaterThan(callIndex).And.LessThan(prefixCheckIndex));
    }

    [Test]
    public void AFormattableStringHasNoInterpolationParts()
    {
        using var subject = TypedProgramSubject.Create("System.FormattableString Target(string s) => $\"a{s}\";");
        var syntax = subject
            .Compilation.SyntaxTrees.SelectMany(static tree => tree.GetRoot().DescendantNodes())
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InterpolatedStringExpressionSyntax>()
            .Single();
        var operation = (Microsoft.CodeAnalysis.Operations.IInterpolatedStringOperation)
            subject.Compilation.GetSemanticModel(syntax.SyntaxTree).GetOperation(syntax)!;

        Assert.That(CSharpOperationSemantics.InterpolationParts(operation).IsDefault, Is.True);
    }

    [TestCase("string Target(string s, object o) => s + o;")]
    [TestCase("string Target(string s, int i) => s + i;")]
    [TestCase("System.FormattableString Target(int i) => $\"{i}\";")]
    public void AFormattingCallNeedsUnknownCalls(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
    }
}
