using System.Text;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class SourceTypeMemberBudgetCoverageTests
{
    [TestCase(8, false)]
    [TestCase(4100, true)]
    public void OrdinaryConstantMembersRespectSharedSourceExpansionBudget(int memberCount, bool expectedLimit)
    {
        var additional = new StringBuilder("public static class External { ");
        for (var index = 0; index < memberCount; index++)
        {
            additional.Append("public const int Padding").Append(index).Append(" = 0; ");
        }
        additional.Append("public static int Step(int value) => value + 1; }");
        using var subject = TypedProgramSubject.Create(
            "int Target(int input) { int value = External.Step(input); value++; return value; }",
            additional.ToString()
        );

        Assert.That(subject.Invoke([4]), Is.EqualTo(6));

        var lowering = subject.LowerSourceCallsOnce();

        Assert.That(lowering.ConstructionLimitExceeded, Is.EqualTo(expectedLimit));
        Assert.That(lowering.IsExact, Is.EqualTo(!expectedLimit));
        if (!expectedLimit)
        {
            var execution = subject.Execute(lowering, [4]);
            Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(6)));
        }
    }

    // The members past the usual budget are read again in the larger session of the retry, which lowers the body.
    [Test]
    public void ConstantMembersPastTheUsualBudgetLowerThroughTheRetry()
    {
        var additional = new StringBuilder("public static class External { ");
        for (var index = 0; index < 4100; index++)
        {
            additional.Append("public const int Padding").Append(index).Append(" = 0; ");
        }
        additional.Append("public static int Step(int value) => value + 1; }");
        using var subject = TypedProgramSubject.Create(
            "int Target(int input) { int value = External.Step(input); value++; return value; }",
            additional.ToString()
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(subject.LowerSourceCallsOnce().IsExact, Is.False);
            Assert.That(subject.LowerSourceCalls().IsExact, Is.True);
        }
    }
}
