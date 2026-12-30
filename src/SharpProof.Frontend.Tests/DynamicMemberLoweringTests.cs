using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DynamicMemberLoweringTests
{
    [TestCase("object Target(dynamic d) => d.Name;", "dynamic-get", 1)]
    [TestCase("object Target(object input) { dynamic x = input; return x.Member; }", "dynamic-get", 1)]
    [TestCase("int Target(dynamic d) => (int)d.Count;", "dynamic-get", 1)]
    [TestCase("void Target(dynamic d) { d.Name = null; }", "dynamic-set", 2)]
    [TestCase("object Target(dynamic d, string text) => d.Name = text;", "dynamic-set", 2)]
    [TestCase("object Target(dynamic d, int i) => d[i, 1];", "dynamic-index-get", 3)]
    [TestCase("int Target(dynamic d) => d[0] = 1;", "dynamic-index-set", 3)]
    [TestCase("void Target(dynamic d) { d[1, 2] = 3; }", "dynamic-index-set", 4)]
    [TestCase("void Target(Holder h, string s) { h.Bag.Message = s; } public abstract class Holder { public abstract dynamic Bag { get; } }", "dynamic-set", 2)]
    public void DynamicMemberAccessPreservesInputsAndBinderEffects(string member, string boundary, int inputs)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(boundary);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single(call =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:" + boundary);
        Assert.That(call.Arguments, Has.Length.EqualTo(inputs));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(instructions.OfType<IrThrowInstruction>().Select(static t => t.ExceptionKind), Does.Contain(IrExceptionKind.Unknown));
    }

    [Test]
    public void IndexStoreEvaluatesTheReceiverThenTheIndexThenTheAssignedValue()
    {
        using var subject = TypedProgramSubject.Create("void Target(dynamic d) { d.Items[d.Next()] = d[0]; }");
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var calls = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>();
        Assert.That(calls.Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)),
            Is.EqualTo(new[] { "opaque-call:dynamic-get", "opaque-call:dynamic-dispatch", "opaque-call:dynamic-index-get", "opaque-call:dynamic-index-set" }));
    }

    [TestCase("void Target(dynamic d, int i) { d.Name = d.Read(ref i); }", "dynamic-set")]
    [TestCase("void Target(dynamic d, int i) { d[d.Read(ref i)] = 1; }", "dynamic-index-set")]
    [TestCase("object Target(dynamic d, int i) => d.Read(ref i).Name;", "dynamic-get")]
    public void AReferenceArgumentRunsBeforeTheEnclosingMemberAccess(string member, string boundary)
    {
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var calls = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>();
        Assert.That(calls.Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)),
            Is.EqualTo(new[] { "opaque-call:dynamic-dispatch", "opaque-call:" + boundary }));
    }

    [TestCase("object Target(dynamic d) => d.Name;", false)]
    [TestCase("void Target(dynamic d) { d[1] = 2; }", false)]
    public void ReadsAndWritesRequireOpaqueCallsAndSupportedChildren(string member, bool opaque)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: opaque).IsExact, Is.False);
    }
}
