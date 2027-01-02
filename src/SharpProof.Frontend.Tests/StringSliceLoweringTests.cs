using System;
using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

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
    [TestCase("return s[(System.Index)a] == 'x' ? 1 : 0;")]
    [TestCase("return s[(System.Index)(a + 1)] == 'x' ? 1 : 0;")]
    [TestCase("return s[s.IndexOf('/')..].Length;")]
    [TestCase("return s[(a == 0 ? 0 : a)..(b < 0 ? s.Length : b)].Length;")]
    [TestCase("return s[^a..(b < 0 ? s.Length : b)].Length;")]
    [TestCase("System.Range r = a..b; return s[r].Length;")]
    [TestCase("System.Index i = a; return s[i..].Length;")]
    [TestCase("System.Index i = a; return s[..i].Length;")]
    [TestCase("return s[(System.Index)a..(b < 0 ? s.Length : b)].Length;")]
    [TestCase("return s[..(b < 0 ? ^a : ^b)].Length;")]
    [TestCase("System.Index i = a; return s[i..(b < 0 ? s.Length : b)].Length;")]
    [TestCase("int[][] v = new int[3][]; return v[a..b].Length;")]
    public void TheVerifiedBodyLowers(string body)
    {
        using var subject = Create(body);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("char Target(string s) => s[^2];")]
    [TestCase("char Target(string s, int n) => s[^n];")]
    [TestCase("char Target(string s, int n) => s[^(n + 1)];")]
    public void FromEndCharacterReadsLowerWithoutOpaqueCalls(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.Lower();
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("s[(s = \"x\").Length]")]
    [TestCase("s[^(s = \"x\").Length]")]
    [TestCase("s[^(1 / n)]")]
    public void CharacterReadsPreserveReceiverAndOperandFaultOrder(string read)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int n) { string s = null; try { _ = " + read + "; return 0; } " +
            "catch (System.DivideByZeroException) { return 1; } catch (System.NullReferenceException) { return 2; } }");
        var lowering = subject.Lower();
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        foreach (var divisor in new[] { 0, 1 })
        {
            var replay = subject.Execute(lowering, [divisor]);
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(subject.Invoke([divisor])));
        }
    }

    [TestCase("s[(System.Index)(1 / n)]")]
    public void ConvertedIndexReadsWithFaultingOperandsLowerExactly(string read)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int n) { string s = null; try { _ = " + read + "; return 0; } " +
            "catch (System.DivideByZeroException) { return 1; } catch (System.NullReferenceException) { return 2; } }");
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void ConvertedIndexReadsCaptureTheReceiverBeforeTheOperand()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target() { string s = \"abcdef\"; try { _ = s[(System.Index)(s = \"x\").Length]; return 1; } " +
            "catch (System.IndexOutOfRangeException) { return -1; } }");
        var lowering = Lower(subject);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var replay = Execute(subject, lowering, []);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(1L));
        Assert.That(replay.ReturnValue.Integer, Is.EqualTo(subject.Invoke([])));
    }

    private static IrProgramExecutionResult Execute(TypedProgramSubject subject, FrontendProgramLoweringResult lowering,
        ImmutableArray<object> arguments)
    {
        var factory = subject.Factory;
        var inputs = ImmutableDictionaryCapture.Create(
            subject.Context.Parameters, binding => binding.Entry, binding => subject.Value(binding.Entry, arguments[binding.Parameter.Ordinal])
        );
        var options = new IrProgramReplayOptions(request =>
            factory.GetTypeInfo(factory.GetVariableInfo(request.Variable).Type).CreateDefaultValue(factory)
        );
        return new IrProgramInterpreter(factory).Execute(
            lowering.Program, inputs, 1000, options, TestContext.CurrentContext.CancellationToken
        );
    }

    [TestCase("(i = -1)..(first ? ++i : i++)")]
    [TestCase("^(-i)..(first ? ++i : i++)")]
    [TestCase("i++..(first ? (i = 0) : (i = 1))")]
    public void CapturedArrayBoundsFaultAtTheirOriginalEvaluationPoints(string range)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(bool first) { int i = 2; var data = new int[4]; try { _ = data[" + range
            + "]; return 42; } catch (System.ArgumentOutOfRangeException) { return i; } }",
            admitsUnknownCalls: true
        );
        var lowering = subject.LowerSourceCalls(arrayModels: true, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        foreach (var first in new[] { false, true })
        {
            var replay = subject.Execute(lowering, [first]);
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
            Assert.That(replay.ConsumedApproximation, Is.False);
            Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(subject.Invoke([first])));
        }
    }

    [TestCase("System.Index i = a; return s[i];")]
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
