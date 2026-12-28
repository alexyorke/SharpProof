using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class NativeIntegerComparisonTests
{
    [TestCase("nint", "<")]
    [TestCase("nint", "<=")]
    [TestCase("nuint", ">")]
    [TestCase("nuint", ">=")]
    public async Task OrderedComparisonProducesOnlyAnUnknownBoolean(string type, string comparison)
    {
        using var subject = TypedProgramSubject.Create($"bool Target({type} x, {type} y) => x {comparison} y;");
        var tree = subject.Compilation.SyntaxTrees.Single();
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<BinaryExpressionSyntax>()
            .Single();
        var operation = (IBinaryOperation)subject.Compilation.GetSemanticModel(tree).GetOperation(syntax)!;

        Assert.That(CSharpOperationSemantics.IsNativeIntegerComparison(operation), Is.True);

        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();

        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrAllocationInstruction>(), Is.Empty);

        var havoc = instructions.OfType<IrHavocInstruction>().Single(static item => item.Origin == IrHavocOrigin.Approximation);

        Assert.That(subject.Factory.GetVariableInfo(havoc.Variables.Single()).Type, Is.EqualTo(subject.Factory.BooleanType));
    }

    [TestCase("bool Target(nint? x, nint? y) => x < y;")]
    [TestCase("bool Target(int x, int y) => x > y;")]
    [TestCase("nint Target(nint x, nint y) => x + y;")]
    [TestCase("bool Target(nint x, nint y) => x == y;")]
    public async Task OtherOperationsKeepTheirOwnRules(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var tree = subject.Compilation.SyntaxTrees.Single();
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<BinaryExpressionSyntax>()
            .Single();
        var operation = (IBinaryOperation)subject.Compilation.GetSemanticModel(tree).GetOperation(syntax)!;

        Assert.That(CSharpOperationSemantics.IsNativeIntegerComparison(operation), Is.False);
    }

    [TestCase("nint Target(nint? value) => value.Value;")]
    [TestCase("nuint Target(nuint? value) => value.Value;")]
    [TestCase("System.IntPtr Target(System.IntPtr? value) => value.Value;")]
    public void AValueReadRetainsThePossibleAbsenceFault(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.Select(block => block.Terminator).OfType<IrThrowInstruction>(), Is.Not.Empty);
    }

    [TestCase("bool Target(nint x, nint y) => x + y > y;")]
    [TestCase("bool Target(nint x, nint y) => x < y + x;")]
    [TestCase("nint Target(nint? value, nint delta) => (value + delta).Value;")]
    public void UnsupportedOperandStillRefusesTheComparison(string member)
    {
        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }
}
