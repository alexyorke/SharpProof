using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class PatternChildAdmissionCoverageTests
{
    [TestCase("[]", false)]
    [TestCase("[..]", false)]
    [TestCase("[_, _]", false)]
    [TestCase("[_, .., _]", false)]
    [TestCase("['a', 'b']", true)]
    [TestCase("['a', .., 'b']", true)]
    [TestCase("['a', _, ..]", true)]
    [TestCase("not ['a', ..]", true)]
    [TestCase("['a'] or ['b', ..]", true)]
    [TestCase("['z', '/' or '.' or ',']", true)]
    [TestCase("\"B\" or ['x', ..] or ['X', ..]", true)]
    public void StringListPatternsCheckLengthAndLeaveCharacterContentUnknown(string pattern, bool testsCharacters)
    {
        using var subject = TypedProgramSubject.Create($"bool Target(string s) => s is {pattern};");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrAllocationInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrHavocInstruction>().Any(), Is.EqualTo(testsCharacters));
    }

    [TestCase("[]", null, false)]
    [TestCase("[]", "", true)]
    [TestCase("['a', .., 'b']", "a", false)]
    [TestCase("['a', .., 'b']", "ab", true)]
    [TestCase("['a', .., 'b']", "axb", true)]
    [TestCase("[_, _]", "\uD83D\uDE03", true)]
    [TestCase("not ['a', ..]", null, true)]
    public void StringListPatternsUseUtf16UnitsAndDoNotThrowForNullOrShortStrings(string pattern, string? text, bool expected)
    {
        using var subject = TypedProgramSubject.Create($"bool Target(string s) => s is {pattern};");
        Assert.That(subject.Invoke([text!]), Is.EqualTo(expected));
    }

    [TestCase("bool Target(string s) => s is [var first, ..] && first == 'a';")]
    [TestCase("bool Target(string s) => s is ['a', .. var rest] && rest.Length == 1;")]
    [TestCase("bool Target(string s) => s is ['a', ..] matched && matched.Length > 0;")]
    [TestCase("bool Target(string s) => s is [> 'a', ..];")]
    [TestCase("bool Target(string s) => s is ['a' or > 'b', ..];")]
    [TestCase("bool Target(char[] s) => s is ['a', ..];")]
    public void StringListPatternAdmissionExcludesBindingsAndOtherReceivers(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void ActualPatternInputKeepsUnboxingClosureAndIntegerReplayControl()
    {
        using var rejected = TypedProgramSubject.Create("bool Target(object value) => (int)(decimal)value is >= 0;");
        Assert.That(rejected.Invoke([0m]), Is.True);
        var tree = rejected.Compilation.SyntaxTrees.Single();
        var pattern = tree.GetRoot().DescendantNodes().OfType<IsPatternExpressionSyntax>().Single();
        var operation = rejected.Compilation.GetSemanticModel(tree).GetOperation(pattern)!;
        var builder = new IrProgramBuilder(rejected.Factory);
        var entry = builder.CreateBlock("entry");
        builder.SetEntry(entry);
        var child = new RoslynTotalExpressionLowerer(rejected.Context, builder).LowerBodyValue(operation, entry);
        Assert.That(child.Classification.IsExact, Is.False);
        Assert.That(child.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedType));
        var rejectedProgram = rejected.Lower();
        Assert.That(rejectedProgram.IsExact, Is.False);
        Assert.That(rejectedProgram.ConstructionLimitExceeded, Is.False);

        using var supported = TypedProgramSubject.Create("bool Target(int value) => value is >= 0;");
        Assert.That(supported.Invoke([0]), Is.True);
        var lowering = supported.Lower();
        Assert.That(lowering.IsExact, Is.True);
        var execution = supported.Execute(lowering, [0]);
        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ReturnValue!.Boolean, Is.True);
    }
}
