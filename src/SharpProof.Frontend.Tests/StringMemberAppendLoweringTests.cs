using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// The lowering of a string `+=` on a field, property, indexer or array element:
// see RoslynTotalExpressionLowerer.StringMembers.cs.
[TestFixture]
public sealed class StringMemberAppendLoweringTests
{
    private const string Types =
        "public sealed class Box { public string F; public static string S; public static string T { get; set; } "
        + "public string P { get; set; } public string E { get => F; set => F = value; } public string this[int i] { get => F; set => F = value; } "
        + "public string this[params string[] keys] { get => F; set => F = value; } public Box Inner; } public struct V { public int N; public string F; public string P { get; set; } }";

    [TestCase("void Target(Box b, string s) { b.F += s; }")]
    [TestCase("void Target(Box b, int n) { b.F += n; }")]
    [TestCase("void Target(string s) { Box.S += s; }")]
    [TestCase("void Target(string s) { Box.T += s; }")]
    [TestCase("void Target(Box b, string s) { b.P += s; }")]
    [TestCase("void Target(Box b, string s) { b.E += s; }")]
    [TestCase("void Target(Box b, bool c) { b.E += c ? \"a\" : \"b\"; }", false)]
    [TestCase("void Target(Box b, string s) { b[1] += s; }")]
    [TestCase("void Target(System.Collections.Generic.Dictionary<string, string> d, string s) { d[s] += s; }")]
    [TestCase("void Target(System.Collections.Generic.List<string> d, string s) { d[0] += s; }")]
    [TestCase("void Target(System.Collections.Generic.List<string> d, string s) { d[^1] += s; }")]
    [TestCase("void Target(System.Collections.Generic.List<string> d, string s) { d[^2] = s; }")]
    [TestCase("void Target(System.Collections.Generic.List<string> d) { d[^1] = d[^1].TrimEnd(); }")]
    [TestCase("void Target(System.Collections.Generic.List<string> d, nint n) { d[^1] = (n + 1).ToString(); }", false)]
    [TestCase("void Target(System.Collections.Generic.List<string> d, int n, string s) { d[^n] = s; }", false)]
    [TestCase("void Target(System.Collections.Generic.IList<string> d, string s) { d[^1] = s; }", false)]
    [TestCase("void Target(System.Collections.Generic.List<string> d, string s) { d[^2] += s; }", false)]
    [TestCase("void Target(System.Collections.Generic.List<string> d, bool c) { d[^1] = c ? \"a\" : \"b\"; }", false)]
    [TestCase("string Target(System.Collections.Generic.List<string> d, string s) => d[^1] += \", \" + s;")]
    [TestCase(
        "void Target(System.Collections.Generic.List<string> d, string s) { ((System.Collections.Generic.List<string>)((dynamic)d).GetList())[^1] += s; }",
        false
    )]
    [TestCase("void Target(System.Collections.Generic.List<string> d, nint n) { d[^1] += n + 1; }", false)]
    [TestCase("void Target(System.Collections.Generic.List<string> d, int n, string s) { d[^n] += s; }", false)]
    [TestCase("void Target(System.Collections.Generic.IList<string> d, string s) { d[^1] += s; }", false)]
    [TestCase("void Target(System.Collections.Generic.List<int> d, int n) { d[^1] += n; }", false)]
    [TestCase("void Target(System.Exception e, string s) { e.HelpLink += s; }")]
    [TestCase("void Target(string[] a, string s) { a[0] += s; }")]
    [TestCase("void Target(string[] a, string s) { a[^1] += s; }")]
    [TestCase("string Target(string[] a, string s) => a[^1] += s;")]
    [TestCase("void Target(string[] a, string s) { a[^2] += s; }", false)]
    [TestCase("void Target(string[] a, int n, string s) { a[^n] += s; }", false)]
    [TestCase("void Target(string[] a, System.Index i, string s) { a[i] += s; }", false)]
    [TestCase("void Target(int[] a, int n) { a[^1] += n; }")]
    [TestCase("void Target(long[] a, long n) { a[^1] += n; }", false)]
    [TestCase("void Target(string[] a, nint n) { a[^1] += n + 1; }", false)]
    [TestCase("void Target(string[] a, int i) { a[i] += i; }")]
    [TestCase("void Target(string[,] a, string s) { a[0, 1] += s; }")]
    [TestCase("void Target(V v, string s) { v.F += s; }")]
    [TestCase("void Target(V v, string s) { v.P += s; }")]
    // A captured target of another object, an element captured before a
    // branch, a nested receiver, a span element and an argument that is not
    // written at the call stay refused, as does a value or an index this
    // lowering does not model.
    [TestCase("void Target(Box b, bool c) { b.F += c ? \"a\" : \"b\"; }", false)]
    [TestCase("void Target(string[] a, bool c) { a[0] += c ? \"a\" : \"b\"; }", false)]
    [TestCase("void Target(Box b, string s) { b.Inner.F += s; }", false)]
    [TestCase("void Target(System.Span<string> a, string s) { a[0] += s; }", false)]
    [TestCase("void Target(Box b, string s) { b[s, s] += s; }", false)]
    [TestCase("void Target(Box b, nint m) { b.F += m + 1; }", false)]
    [TestCase("void Target(Box b, nint m) { b.P += m + 1; }", false)]
    [TestCase("void Target(string[] a, nint m) { a[0] += m + 1; }", false)]
    [TestCase("void Target(Box b, nint m, string s) { b[(int)m] += s; }", false)]
    [TestCase("void Target(V v, nint m) { v.F += m + 1; }", false)]
    [TestCase("void Target(V v, nint m) { v.N = (int)m; }", false)]
    public void MemberAppendsLowerOrStayRefused(string member, bool exact = true)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(
            lowering.IsExact,
            Is.EqualTo(exact),
            string.Join(", ", lowering.Abstentions.Select(static abstention => abstention.Reason))
        );
    }

    // A callee that appends to a member or an element is expanded.
    [TestCase("public string F; public void Run(string s) { F += s; }")]
    [TestCase("public void Run(string s) { var a = new string[1]; a[0] += s; }")]
    public void ACalleesMemberAppendBinds(string callee)
    {
        const string member = "void Target(Runner runner, string s) { runner.Run(s); }";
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
}
