using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// An omitted optional argument of a nullable type takes its default value. The default is
// an IDefaultValueOperation, not the null conversion an explicit `null` produces, and it
// was lowered as a bare Boolean. A parameter bound that way cannot be captured as the
// nullable it is declared as, so the body abstained with UnsupportedOperationKind.
[TestFixture]
public sealed class OmittedNullableDefaultArgumentTests
{
    [TestCase("int Target(int x) { return F(1) ? 1 : 0; } static bool F(int s, bool? ff = null) { return ff == true; }")]
    [TestCase("int Target(int x) { return F(1, null) ? 1 : 0; } static bool F(int s, bool? ff = null) { return ff == true; }")]
    [TestCase(
        "int Target(int x) { return Add(1) ? 1 : 0; } static bool Add(int s, bool? fillForward = null) { var securityFillForward = fillForward ??= Default; return securityFillForward; } static bool Default => true;"
    )]
    [TestCase("int Target(int x) { return G(1); } static int G(int s, int? v = null) { return v ?? s; }")]
    public void OmittedNullableDefaultLowersExactly(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention + " :: " + members);
    }

    // The nested call copies the result of ??=, then changes the copy on
    // one path. Reading the original parameter must still see its own value.
    private const string NestedDefault = """
        int Target(int x) => new Service().Run(x);
        sealed class Service
        {
            public bool Enabled { get; } = true;
            public int Run(int x) => x < 0 ? Add(x, false) : Add(x);
            private int Add(int x, bool? enabled = null)
            {
                var copy = enabled ??= Enabled;
                if (x > 0) copy = false;
                return (enabled.Value ? 2 : 0) + (copy ? 1 : 0);
            }
        }
        """;

    [TestCase(NestedDefault, -1)]
    [TestCase(NestedDefault, 0)]
    [TestCase(NestedDefault, 1)]
    [TestCase("int Target(int x) { return F(x) ? 1 : 0; } static bool F(int s, bool? ff = null) { return ff == true; }", 3)]
    [TestCase(
        "int Target(int x) { return Add(x) ? 1 : 0; } static bool Add(int s, bool? fillForward = null) { var securityFillForward = fillForward ??= Default; return securityFillForward; } static bool Default => true;",
        3
    )]
    [TestCase("int Target(int x) { return G(x); } static int G(int s, int? v = null) { return v ?? s; }", 3)]
    public void OmittedNullableDefaultMatchesCompiledCSharp(string members, int input)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var arguments = ImmutableArray.Create<object>(input);
        var actual = subject.Invoke(arguments);
        var execution = subject.Execute(lowered, arguments);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));

        var expected = subject.Value(subject.Context.Result!.Value, actual!);

        Assert.That(execution.ReturnValue!.Type, Is.EqualTo(expected.Type));
        Assert.That(
            execution.ReturnValue.Kind == IrValueKind.Boolean
                ? (object)execution.ReturnValue.Boolean
                : execution.ReturnValue.IntegerNumericValue,
            Is.EqualTo(expected.Kind == IrValueKind.Boolean ? (object)expected.Boolean : expected.IntegerNumericValue)
        );
    }
}
