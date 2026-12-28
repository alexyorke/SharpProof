using System;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class StringSliceLoweringTests
{
    [TestCase("string x = s[a..b]; return x.Length;")]
    [TestCase("string x = s[a..]; return x.Length;")]
    [TestCase("string x = s[..b]; return x.Length;")]
    [TestCase("string x = s[..]; return x.Length;")]
    [TestCase("string x = s[^a..^b]; return x.Length;")]
    [TestCase("short n = 1; string x = s[n..]; return x.Length;")]
    [TestCase("return s[^a];")]
    [TestCase("return s[^1];")]
    [TestCase("return s[s.IndexOf('/')..].Length;")]
    [TestCase("return s[(a == 0 ? 0 : a)..(b < 0 ? s.Length : b)].Length;")]
    [TestCase("return s[^a..(b < 0 ? s.Length : b)].Length;")]
    public void TheVerifiedBodyLowers(string body)
    {
        using var subject = Create(body);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("System.Index i = a; return s[i];")]
    [TestCase("System.Range r = a..b; return s[r].Length;")]
    [TestCase("System.Index i = a; return s[i..].Length;")]
    [TestCase("System.Index i = a; return s[..i].Length;")]
    [TestCase("return s[(System.Index)a..(b < 0 ? s.Length : b)].Length;")]
    [TestCase("return s[..(b < 0 ? ^a : ^b)].Length;")]
    [TestCase("System.Index i = a; return s[i..(b < 0 ? s.Length : b)].Length;")]
    [TestCase("int[][] v = new int[3][]; return v[a..b].Length;")]
    [TestCase("return s[__refvalue(__makeref(a), int)..].Length;")]
    [TestCase("return __refvalue(__makeref(s), string)[a..].Length;")]
    public void OtherShapesKeepTheirRefusal(string body)
    {
        using var subject = Create(body);

        Assert.That(Lower(subject).IsExact, Is.False);
    }

    [Test]
    public void OnlyTheVerifiedBodyWithUnknownCallsLowersASlice()
    {
        using var refused = TypedProgramSubject.Create("int Target(string s) { return s[1..].Length; }");
        using var callee = TypedProgramSubject.Create(
            "int Target(string s) { return Rest(s); } static int Rest(string s) { return s[1..].Length; }"
        );

        Assert.That(Lower(refused, opaqueCalls: false).IsExact, Is.False);
        Assert.That(Lower(callee).IsExact, Is.True);
    }

    // The order the lowering assumes is the compiler's: the receiver is read
    // before the operands, and the operands run before the receiver is checked.
    [Test]
    public void TheCompilerChecksTheReceiverAfterTheOperands()
    {
        string missing = null!;
        var text = "abcdef";
        var negative = -1;

        Assert.Throws<InvalidOperationException>((Action)(() => _ = missing[Fail()..]));
        Assert.Throws<InvalidOperationException>((Action)(() => _ = missing[^Fail()]));
        Assert.Throws<InvalidOperationException>((Action)(() => _ = text[negative..Fail()]));
        Assert.Throws<IndexOutOfRangeException>((Action)(() => _ = text[^negative]));
        Assert.Throws<ArgumentOutOfRangeException>((Action)(() => _ = text[^negative..]));
        Assert.Throws<ArgumentOutOfRangeException>((Action)(() => _ = text[5..3]));

        var select = text.Length == 6;

        Assert.Throws<InvalidOperationException>((Action)(() => _ = missing[negative..(select ? Fail() : 3)]));
        Assert.Throws<NullReferenceException>((Action)(() => _ = missing[negative..(select ? 1 : 3)]));

        var sliced = text[(text = "xy").Length..];

        Assert.That(sliced, Is.EqualTo("cdef"));
    }

    private static int Fail()
    {
        throw new InvalidOperationException();
    }

    private static TypedProgramSubject Create(string body)
    {
        return TypedProgramSubject.Create("int Target(string s, int a, int b) { " + body + " }");
    }

    private static FrontendProgramLoweringResult Lower(TypedProgramSubject subject, bool opaqueCalls = true)
    {
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsReferenceParameters = true };
        return RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            static _ => null,
            opaqueCalls: opaqueCalls
        );
    }
}
