using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
internal sealed class FieldCompoundChildAdmissionCoverageTests
{
    private static readonly int[][] s_compoundInput =
    [
        [2],
    ];

    [TestCase(false, FrontendAbstention.UnsupportedType)]
    [TestCase(true, FrontendAbstention.None)]
    public async Task ActualFieldCompoundRetainsChildAdmissionAndTypedReplay(bool division, FrontendAbstention reason)
    {
        var members = division
            ? "int Target(int next) { var cell = new Cell(); cell.Value = 4; cell.Value /= next; return cell.Value; }"
            : "int Target(object next) { var cell = new Cell(); cell.Value = 1; cell.Value += ((int[][])next)[0][0]; return cell.Value; }";
        const string cell = "public sealed class Cell { public int Value; }";
        using var subject = TypedProgramSubject.Create(members, cell);
        var expected = division ? 2 : 3;

        Assert.That(subject.Invoke([division ? (object)2 : s_compoundInput]), Is.EqualTo(expected));

        var tree = subject.Compilation.SyntaxTrees.Single();
        var assignment = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<AssignmentExpressionSyntax>()
            .Single(node => node.OperatorToken.ValueText is "+=" or "/=");
        var operation = subject.Compilation.GetSemanticModel(tree).GetOperation(assignment)!;
        var builder = new IrProgramBuilder(subject.Factory);
        var entry = builder.CreateBlock("entry");
        var exceptionalExit = builder.CreateBlock("exceptional-exit");
        builder.SetEntry(entry);
        var child = new RoslynTotalExpressionLowerer(subject.Context, builder, exceptionalExit).LowerBodyValue(operation, entry);

        Assert.That(child.Classification.IsExact, Is.EqualTo(division));
        Assert.That(child.Classification.Abstention, Is.EqualTo(reason));

        var actualLowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(actualLowering.IsExact, Is.EqualTo(division));
        Assert.That(actualLowering.Classification.Abstention, Is.EqualTo(reason));
        Assert.That(actualLowering.ConstructionLimitExceeded, Is.False);

        var supportedMembers = division
            ? "int Target(int next) { var cell = new Cell(); cell.Value = 4; cell.Value -= next; return cell.Value; }"
            : "int Target(int next) { var cell = new Cell(); cell.Value = 1; cell.Value += next; return cell.Value; }";
        using var supported = TypedProgramSubject.Create(supportedMembers, cell);

        Assert.That(supported.Invoke([2]), Is.EqualTo(expected));

        var lowering = supported.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True);
        Assert.That(lowering.ConstructionLimitExceeded, Is.False);

        var execution = supported.Execute(lowering, [2]);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(expected)));
    }
}
