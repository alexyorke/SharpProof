using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class InterpolatedStringLoweringTests
{
    private const string Enums = "public enum Color { Red, Green }";

    [TestCase("""string Target(string first, string last, bool line) => $"{first}:{(line ? System.Environment.NewLine : " ")}'{last}'";""", 1)]
    [TestCase("""string Target(string a, string b, string c) => $"{a}-{b}-{c ?? a}";""", 2)]
    // One check before the first condition, then one on each arm before the second.
    [TestCase("""string Target(string a, string b, string c, bool first, bool second) => $"{a}|{(first ? a : b)}|{(second ? b : c)}";""", 3)]
    public void StringHolesBeforeABranchKeepTheirLengthChecks(string member, int checks)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var prefixes = lowered.Program.Blocks.Count(block => block.Name is { } name && subject.Factory.GetString(name) == "interpolation:prefix");
        Assert.That(prefixes, Is.EqualTo(checks));
        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrAllocationInstruction>(), Is.Not.Empty);
        Assert.That(instructions.OfType<IrThrowInstruction>(), Is.Not.Empty);
    }

    [Test]
    public void CapturedStringsDoNotRequireFormattingCalls()
    {
        using var subject = TypedProgramSubject.Create("""string Target(string a, string b, bool f) => $"{a}:{(f ? a : b)}:{b}";""");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: false);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
    }

    [Test]
    public void JoinedHandlerCarriesItsPrefixAcrossAConditionalAccess()
    {
        using var subject = TypedProgramSubject.Create(
            """string Target(string a, System.Type outer, System.Type? inner) => $"Could not get {nameof(a)} type {outer.FullName}. " + $"Set {nameof(inner)} on {nameof(outer)} for {inner?.FullName}.{a}.";""");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var checks = lowered.Program.Blocks.Count(block => block.Name is { } name && subject.Factory.GetString(name) == "interpolation:prefix");
        Assert.That(checks, Is.EqualTo(4));
    }

    [Test]
    public void JoinedHandlerChecksTheLeftPrefixBeforeTheFirstBranch()
    {
        using var subject = TypedProgramSubject.Create(
            """string Target(string a, string b, bool flag) => $"[{a} : {b}]" + $"key {(flag ? a : b)} = {b}.";""");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: false);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var checks = lowered.Program.Blocks.Count(block => block.Name is { } name && subject.Factory.GetString(name) == "interpolation:prefix");
        Assert.That(checks, Is.EqualTo(1));
    }

    [Test]
    public void AShortRightSideSharesTheHandlerWhenBothOperandsBranch()
    {
        using var subject = TypedProgramSubject.Create(
            """string Target(string a, string b, bool f, bool g) => $"first {(f ? "yes" : "no")} = {a}." + $"second {(g ? "yes" : "no")} = {b}";""");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: false);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var checks = lowered.Program.Blocks.Count(block => block.Name is { } name && subject.Factory.GetString(name) == "interpolation:prefix");
        Assert.That(checks, Is.EqualTo(1));
    }

    [Test]
    public void ABranchInThePrefixKeepsItsOwnLengthCheck()
    {
        using var subject = TypedProgramSubject.Create(
            """string Target(string a, string b, bool f, bool g) => $"{a} + {(f ? a : b)} = {b}" + $"{b} + {(g ? a : b)} = {a}";""");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: false);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var checks = lowered.Program.Blocks.Count(block => block.Name is { } name && subject.Factory.GetString(name) == "interpolation:prefix");
        Assert.That(checks, Is.EqualTo(3));
    }

    [Test]
    public void APrecedingExpressionIsOutsideTheHandlerLengthChecks()
    {
        using var subject = TypedProgramSubject.Create(
            """string Target(string prefix, string a, string b, bool f) => prefix + $"{a}:{(f ? a : b)}:{b}";"""
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: false);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var prefix = subject.Graph.Blocks.SelectMany(block => block.Operations).OfType<IFlowCaptureOperation>()
            .Single(capture => capture.Value.Syntax.ToString() == "prefix");
        var prefixVariable = subject.Context.Capture(prefix.Id, prefix.Value.Type);
        var blocks = lowered.Program.Blocks;
        var checks = blocks.SelectMany(block => block.Instructions).OfType<IrBranchInstruction>()
            .Where(branch => blocks.Single(block => block.Id == branch.WhenTrue).Name is { } name &&
                subject.Factory.GetString(name) == "interpolation:prefix");
        Assert.That(IrTermAnalysis.CollectVariables(checks.Single().Condition), Does.Not.Contain(prefixVariable));
    }

    [Test]
    public void ABoxedObjectCastToDynamicKeepsTheFormattingCall()
    {
        using var subject = TypedProgramSubject.Create("string Target(object value) => $\"{(dynamic)value}\";");

        Assert.That(subject.Invoke([null!]), Is.EqualTo(""));
        Assert.That(subject.Invoke(["text"]), Is.EqualTo("text"));
        Assert.That(FormattingEffects(subject), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
    }

    [TestCase("""string Target(dynamic value, string tail) => $"{value}:{tail.Trim()}";""")]
    [TestCase("""string Target(object value, string tail, bool pick) => $"{(dynamic)value,4}:{(pick ? tail : "")}:{tail.Trim()}";""")]
    public void DynamicInterpolationEvaluatesAllArgumentsBeforeFormatting(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var calls = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>()
            .OrderBy(call => call.Id.Value).ToArray();
        Assert.That(calls, Has.Length.EqualTo(2));
        Assert.That(subject.Factory.GetString(subject.Factory.GetMemberInfo(calls[0].Member).Name), Does.Contain("Trim"));
        Assert.That(subject.Factory.GetString(subject.Factory.GetMemberInfo(calls[1].Member).Name), Does.Contain("ToString"));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, calls[1].Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [Test]
    public void DynamicInterpolationEvaluatesALaterWriteEvenWhenTheFirstFormatterThrows()
    {
        using var subject = TypedProgramSubject.Create(
            """
            int Target()
            {
                int count = 0;
                object value = new FailingDisplay();
                try { _ = $"{(dynamic)value}{++count}"; }
                catch (System.InvalidOperationException) { }
                return count;
            }
            """,
            "public sealed class FailingDisplay { public override string ToString() => throw new System.InvalidOperationException(); }"
        );
        Assert.That(subject.Invoke([]), Is.EqualTo(1));
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        var offset = subject.Source.IndexOf("++count", StringComparison.Ordinal);
        var write = instructions.OfType<IrWriteInstruction>().Single(item =>
            subject.Factory.GetOperationInfo(item.Operation).SourceSpan?.Start == offset);
        var format = instructions.OfType<IrCallInstruction>().Single(item =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(item.Member).Name).Contains("ToString", StringComparison.Ordinal)
            && IrOpaqueCallSite.Effects(subject.Factory, item.Operation) == IrOpaqueCallEffects.All);
        Assert.That(write.Id.Value, Is.LessThan(format.Id.Value));
    }

    [TestCase("string Target(object o) => $\"{((dynamic)o).Read()}\";")]
    [TestCase("string Target(object o) => $\"{(dynamic)o + 1}\";")]
    [TestCase("string Target(object o) => $\"{(dynamic)o,4}\";")]
    [TestCase("string Target(object o) => $\"{(dynamic)o}{o}\";")]
    [TestCase("string Target(int n) => $\"{(dynamic)n}\";")]
    [TestCase("string Target(dynamic d) => $\"{d}\";")]
    [TestCase("string Target(object o, bool f) => $\"{(dynamic)o}{(f ? 1 : 2)}\";")]
    public void DynamicInterpolationKeepsTheFormattingEffects(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>();
        Assert.That(calls.Any(call =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name).Contains("ToString", StringComparison.Ordinal)
            && IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
    }

    [TestCase("$\"{value}\"")]
    [TestCase("\"x\" + value")]
    public void ASourceGuidCanWriteStateWhenFormatted(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);

        const string declarations = """
            namespace System
            {
                public struct Guid
                {
                    public override string ToString() { Subject.Count++; return "guid"; }
                }
            }
            """;
        using var subject = TypedProgramSubject.Create(
            "int Target(System.Guid value) { var before = Count; var text = "
                + expression
                + "; return Count - before; } public static int Count;",
            declarations
        );

        Assert.That(subject.Invoke([null!]), Is.EqualTo(1));
        Assert.That(FormattingEffects(subject), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [Test]
    public void NestedNullableSystemTimeSpanUsesFullEffects()
    {
        const string declarations = "namespace System { public class Box { public struct TimeSpan { } } }";
        using var subject = TypedProgramSubject.Create("string Target(System.Box.TimeSpan? p) => $\"{p}\";", declarations);

        Assert.That(FormattingEffects(subject), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("System.Guid")]
    [TestCase("System.DateTime")]
    [TestCase("System.DateTimeOffset")]
    [TestCase("System.TimeSpan")]
    [TestCase("System.Guid?")]
    public void FrameworkValuesKeepTheirFormattingEffects(string type)
    {
        ArgumentNullException.ThrowIfNull(type);

        using var subject = TypedProgramSubject.Create("string Target(" + type + " value) => $\"{value}\";");

        Assert.That(
            FormattingEffects(subject),
            Is.EqualTo(IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.ReadsAmbient | IrOpaqueCallEffects.Allocates)
        );
    }

    private static IrOpaqueCallEffects FormattingEffects(TypedProgramSubject subject)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var call = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        return IrOpaqueCallSite.Effects(subject.Factory, call.Operation);
    }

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
    [TestCase(
        "string Target(P p) => $\"{p:X}\";",
        "public struct P : System.IFormattable { public string ToString(string f, System.IFormatProvider p) => f; }"
    )]
    [TestCase("string Target(System.ReadOnlySpan<char> s) => $\"{s}\";", "")]
    [TestCase("string Target(P? p) => $\"{p}\";", "public struct P { public override string ToString() => \"p\"; }")]
    [TestCase("string Target(string s) => $\"{s,5}\";", "")]
    [TestCase("string Target(string s) => $\"{s:X}\";", "")]
    [TestCase("string Target(char c) => $\"{c,3}\";", "")]
    [TestCase("string Target(bool b) => $\"{b:X}\";", "")]
    [TestCase("string Target(string a, string b, bool f) => $\"{a}{(f ? \"\" : $\":{b}\")}->\" + $\"{b}\";", "")]
    [TestCase("void Target(System.Text.StringBuilder sb, int x, string s) { sb.Append($\"x={x}, s={s}\"); }", "")]
    public void ValueTypeHolesLowerExactly(string member, string declarations)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(declarations);

        using var subject = TypedProgramSubject.Create(member, declarations);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, string.Join(", ", lowering.Abstentions.Select(static abstention => abstention.Reason)));
    }

    [TestCase("string Target(int x) => $\"\\uD800{x}\";", "")]
    [TestCase(
        "async System.Threading.Tasks.Task<string> Target(object o, bool f, System.Threading.Tasks.Task<int> t) => "
            + "$\"{o}{(f ? 1 : 2)}{await t}\";",
        ""
    )]
    public void UnmodeledValueHolesStayRefused(string member, string declarations)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(declarations);

        using var subject = TypedProgramSubject.Create(member, declarations);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.False);
    }

    [TestCase("string Target(object o, bool f) => $\"{o}{(f ? \"a\" : \"b\")}\";", "")]
    [TestCase("string Target(int x, string s) => $\"{x}: {s ?? \"none\"}\";", "")]
    [TestCase("string Target(object o, object p, int x) => $\"a {o} b {p?.ToString()} c {x}\";", "")]
    [TestCase("string Target(string a, string b, string c) => $\"{a}-{b}-{c ?? a}{1:D2}\";", "")]
    [TestCase("string Target(char c, bool g, int x, bool f) => $\"{x,4}{c}{g}{(f ? 1 : 2)}{(f ? c : 'z')}\";", "")]
    [TestCase("string Target(System.DateTime t, int? n, bool f) => $\"{t:yyyy}{n}{(f ? 1 : 2)}\";", "")]
    [TestCase(
        "string Target(Box b, bool f) => b.Show(f);",
        "public sealed class Box { private readonly object _value = new(); "
            + "public string Show(bool f) => $\"{this}{_value}{(f ? _value : null)}{(f ? 1 : 2)}\"; }"
    )]
    [TestCase("string Target(object o, bool f) => $\"{(f ? o : \"\")}{o ?? \"\"}{(f ? 1 : 2)}\";", "")]
    [TestCase(
        "string Target<T>(T t, bool f) { try { return $\"{t}{(f ? 1 : 2)}\"; } catch (System.FormatException) { return \"\"; } }",
        ""
    )]
    [TestCase("string Target(object o, bool f) => Show(o, f); static string Show(object o, bool f) => $\"{o}{(f ? 1 : 2)}\";", "")]
    public void HolesBeforeAHoistedHoleAreLowered(string member, string declarations)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(declarations);

        using var subject = TypedProgramSubject.Create(member, declarations);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, string.Join(", ", lowering.Abstentions.Select(static abstention => abstention.Reason)));
    }

    [TestCase("string Target(object o, bool f) => $\"{o}{(f ? 1 : 2)}\";")]
    [TestCase("string Target(string a, char c, bool f) => $\"{a}{c}{(f ? c : 'z')}\";")]
    public void AHoleBeforeAHoistedHoleNeedsUnknownCalls(string member)
    {
        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
    }

    [TestCase("public struct P { public override string ToString() => \"p\"; }", "P p", "$\"{p}{H(n)}\"")]
    [TestCase("", "int? p", "$\"{p}{H(n)}\"")]
    [TestCase("", "int p", "$\"{p:D4}{H(n)}\"")]
    [TestCase("", "double p", "$\"{p,8}{H(n)}\"")]
    public void CalleeHolesThatExceedTheWorkBudgetStillLower(string declarations, string parameter, string hole)
    {
        var padding = string.Concat(Enumerable.Repeat("n = n + 1; ", 60));
        var calls = string.Concat(Enumerable.Repeat("b.A(n, p); ", 40));
        var members =
            "void Target(Box b, int n, "
            + parameter
            + ") { "
            + calls
            + " } "
            + declarations
            + " public sealed class Box { public string A(int n, "
            + parameter
            + ") => "
            + hole
            + "; "
            + "public int H(int n) { "
            + padding
            + " return n; } }";
        using var retried = TypedProgramSubject.Create(members);
        var lowering = retried.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, string.Join(", ", lowering.Abstentions.Select(static abstention => abstention.Reason)));
    }
}
