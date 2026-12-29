using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DynamicInvocationLoweringTests
{
    [TestCase("dynamic Target(object value) => ((dynamic)value).Read();", 1)]
    [TestCase("bool Target(dynamic d) => object.ReferenceEquals(d, null);", 2)]
    [TestCase("int Target(dynamic d) { if (object.ReferenceEquals(d, null)) return 0; return 1; }", 2)]
    [TestCase("object Target(dynamic d) => string.Concat(d, 2, 3);", 3)]
    [TestCase("int Target(dynamic d) => (int)d.Get();", 1)]
    [TestCase("object Target(dynamic d) => d.Run(3, 4);", 3)]
    [TestCase("object Target(dynamic d) => d(4);", 2)]
    [TestCase("void Target(dynamic d) { d.Write(1, 2); }", 3)]
    [TestCase("void Target(dynamic d) { d.Write(d.Value); }", 2)]
    [TestCase("void Target(Holder h) { h.Service.Write(1); } public class Holder { public readonly dynamic Service; }", 2)]
    [TestCase("object Target(Host host, dynamic d) => host.Ok(d); public class Host { public object Ok(object x) => x; }", 2)]
    public void AByValueInvocationKeepsItsInputsAndRuntimeEffects(string member, int inputCount)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single(call =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:dynamic-dispatch");
        Assert.That(call.Arguments, Has.Length.EqualTo(inputCount));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(instructions.OfType<IrThrowInstruction>().Select(static t => t.ExceptionKind), Does.Contain(IrExceptionKind.Unknown));
    }

    [TestCase("void Target(Box b, System.Action h) { b.Other += (System.Action)((dynamic)h).GetHandler(); }")]
    [TestCase("void Target(object x, bool h) { ((byte[])((dynamic)x).Read())[0] |= h ? (byte)4 : (byte)8; }")]
    [TestCase("void Target(byte[] a, bool h) { a[(int)((dynamic)a).Read()] |= h ? (byte)4 : (byte)8; }")]
    [TestCase("string Target(string[] a, int i, string x) => ((string[])((dynamic)a).GetArray())[i] ??= x;")]
    [TestCase("string Target(string[] a, int i, string x) => a[(int)((dynamic)a).GetIndex()] ??= x;")]
    [TestCase("int Target(System.Collections.Generic.List<int> data) => ((System.Collections.Generic.List<int>)((dynamic)data).GetList())[^1]++;")]
    [TestCase("void Target(System.Collections.Generic.List<string> d, string s) { ((System.Collections.Generic.List<string>)((dynamic)d).GetList())[^1] += s; }")]
    [TestCase("void Target(System.Text.StringBuilder s, char c) { ((System.Text.StringBuilder)((dynamic)s).GetBuilder())[^1] = c; }")]
    public void AnExplicitDynamicCastKeepsTheCallWhenComputingAStore(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, "public sealed class Box { public System.Action Other; }", admitsUnknownCalls: true);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var calls = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>();
        var dispatch = calls.Single(call =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:dynamic-dispatch");
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, dispatch.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [Test]
    public void RuntimeOverloadSelectionCannotSkipAnUncheckedSourceContract()
    {
        using var subject = TypedProgramSubject.Create(
            "object Target(dynamic d) => Host.Run(d); " +
            "public class Host { public static object Run(object x) => x; public static object Run(string x) => x; }");
        var result = RoslynProgramLowering.LowerCandidate(
            subject.Graph, subject.Context, static _ => false, null, TestContext.CurrentContext.CancellationToken, null, opaqueCalls: true);
        Assert.That(result.IsExact, Is.False);
    }

    [Test]
    public void AConditionRunsBothTheDynamicCallAndItsTruthTest()
    {
        using var subject = TypedProgramSubject.Create("int Target(dynamic d) { if (d.Read()) return 1; return 0; }");
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var calls = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>();
        Assert.That(calls.Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)),
            Is.EquivalentTo(new[] { "opaque-call:dynamic-dispatch", "opaque-call:dynamic-truth" }));
    }

    [Test]
    public void EarlierArgumentsAreCapturedBeforeLaterArgumentsOverwriteTheirStorage()
    {
        using var subject = TypedProgramSubject.Create("void Target(dynamic d, int x) { d.Update(x, x = 2); }");
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var args = instructions.OfType<IrCallInstruction>().Single().Arguments;
        var first = ((IrVariableTerm)args[1]).Variable;
        var last = ((IrVariableTerm)args[2]).Variable;
        var assignments = instructions.OfType<IrAssignInstruction>().ToArray();
        var capture = Array.FindIndex(assignments, assignment => assignment.Target == first);
        var overwrite = Array.FindIndex(assignments, static assignment => assignment.Value is IrIntegerTerm);
        var second = Array.FindIndex(assignments, assignment => assignment.Target == last);
        Assert.That(capture, Is.GreaterThanOrEqualTo(0).And.LessThan(overwrite));
        Assert.That(second, Is.GreaterThan(overwrite));
    }

    [TestCase("int Target(dynamic d) => (int)d.Get();", false)]
    [TestCase("void Target(dynamic d, int x) { d.Write(ref x); }", true)]
    [TestCase("void Target(dynamic d) { int x; d.Write(out x); }", true)]
    [TestCase("void Target(dynamic d, int i) { d.Write(d.Read(ref i)); }", true)]
    public void DynamicCallsRequireOpaqueCallsByValueAndSupportedArguments(string member, bool opaque)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: opaque).IsExact, Is.False);
    }
}
