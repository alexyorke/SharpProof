using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class NativeIntegerMutationTests
{
    [TestCase("nint Target(nint x) => x++;", true)]
    [TestCase("nuint Target(nuint x) => x--;", true)]
    [TestCase("nint Target(nint x) => --x;", false)]
    [TestCase("nuint Target(nuint x) => ++x;", false)]
    public void StoreUpdatesTheParameterAndPostfixReturnsTheOldValue(string member, bool postfix)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var parameter = subject.Context.Parameters.Single();
        var factory = subject.Factory;
        var type = factory.GetVariableInfo(parameter.Entry).Type;
        var before = new object();
        var after = new object();
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(parameter.Entry, factory.CreateReferenceValue(type, before));
        var options = new IrProgramReplayOptions(_ => factory.CreateReferenceValue(type, after));
        var replay = new IrProgramInterpreter(factory).Execute(
            result.Program, inputs, 1000, options, TestContext.CurrentContext.CancellationToken
        );
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.Payload, Is.SameAs(postfix ? before : after));
        Assert.That(replay.GetCurrentValue(parameter.Current)!.Payload, Is.SameAs(after));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ACheckedUpdateWritesOnlyOnTheNormalPath(bool overflow)
    {
        using var subject = TypedProgramSubject.Create("nint Target(nint x) => checked(++x);");
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var parameter = subject.Context.Parameters.Single();
        var factory = subject.Factory;
        var type = factory.GetVariableInfo(parameter.Entry).Type;
        var before = new object();
        var after = new object();
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(parameter.Entry, factory.CreateReferenceValue(type, before));
        var options = new IrProgramReplayOptions(request =>
            factory.GetVariableInfo(request.Variable).Type == factory.BooleanType
                ? factory.CreateBooleanValue(overflow)
                : factory.CreateReferenceValue(type, after));
        var replay = new IrProgramInterpreter(factory).Execute(
            result.Program, inputs, 1000, options, TestContext.CurrentContext.CancellationToken
        );
        Assert.That(replay.Status, Is.EqualTo(overflow ? IrProgramExecutionStatus.Exception : IrProgramExecutionStatus.Returned));
        Assert.That(replay.GetCurrentValue(parameter.Current)!.Payload, Is.SameAs(overflow ? before : after));
    }

    [TestCase("void Target(System.IntPtr count) { for (System.IntPtr i = 0; i < count; i++) { } }", false)]
    [TestCase("nint Target(nint x) => checked(x++);", true)]
    [TestCase("nuint Target(nuint x) => checked(--x);", true)]
    public void OnlyCheckedUpdatesCanOverflow(string member, bool overflow)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var faults = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrThrowInstruction>();
        Assert.That(faults.Any(static fault => fault.ExceptionKind == IrExceptionKind.Overflow), Is.EqualTo(overflow));
    }

    [TestCase("nint Target(nint x) => x++;", false)]
    [TestCase("nuint? Target(nuint? x) => --x;", true)]
    public void StrictAndLiftedMutationsRemainUnsupported(string member, bool opaque)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: opaque).IsExact, Is.False);
    }
}
