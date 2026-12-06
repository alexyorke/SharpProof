using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DelegateVarianceReviewTests
{
    private const string Types = "public sealed class Box { } public sealed class Other { }";

    [TestCase("bool Target(System.Func<Box> value) { System.Func<object> wider = value; return object.ReferenceEquals(value, wider); }")]
    [TestCase("bool Target(System.Action<object> value) { System.Action<Box> narrower = value; return object.ReferenceEquals(value, narrower); }")]
    [TestCase("bool Target<T>(System.Func<T> value) where T : class { System.Func<object> wider = value; return object.ReferenceEquals(value, wider); }")]
    [TestCase("void Target(System.Func<object>[] values, System.Func<Box> value) { System.Func<object> wider = value; values[0] = wider; }")]
    public void CompilerBoundImplicitDelegateVarianceLowers(string member)
    {
        using var subject = TypedProgramSubject.Create(member, Types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void ExplicitDelegateNarrowingRemainsUnsupported()
    {
        using var subject = TypedProgramSubject.Create("System.Func<Box> Target(System.Func<object> value) => (System.Func<Box>)value;", Types);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void VarianceOperandRetainsSourceCallEffects()
    {
        const string member = "bool Target(System.Func<Box> value) { System.Func<object> wider = Touch(value); " +
            "return object.ReferenceEquals(value, wider); } static int count; " +
            "static System.Func<Box> Touch(System.Func<Box> value) { count++; return value; }";
        using var subject = TypedProgramSubject.Create(member, Types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrWriteInstruction>()
            .Any(static write => write.Region == IrWriteRegion.Static), Is.True);
    }

    [Test]
    public void UserDefinedConversionIsNotAReferenceUpcast()
    {
        const string types = "public sealed class Wrapper { " +
            "public static implicit operator System.Func<object>(Wrapper value) => throw new System.Exception(); }";
        using var subject = TypedProgramSubject.Create("System.Func<object> Target(Wrapper value) => value;", types);
        var conversion = subject.Graph.OriginalOperation.Descendants().OfType<IConversionOperation>()
            .Single(static operation => operation.OperatorMethod != null);
        Assert.That(CSharpOperationSemantics.ReferenceUpcast(conversion), Is.Null);
    }
}
