using System.Globalization;
using System.Numerics;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ReferenceParameterBranchingStoreLoweringTests
{
    [TestCase("void Target(out dynamic result) { result = null; }")]
    [TestCase("void Target(ref dynamic result) { result = null; }")]
    [TestCase("void Target(out dynamic result, object value) { result = value; }")]
    [TestCase("void Target(ref dynamic result, object value) { result = value; }")]
    [TestCase("void Target(out dynamic result, string value) { result = value; }")]
    [TestCase("object Target(out dynamic result, object value) { result = value; return result; }")]
    [TestCase("bool Target(out dynamic result, object value) { result = null; if (value == null) return false; result = value; return true; }")]
    public void DynamicOutputStoresAnObjectInCallerStorage(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.Context.HasScalarSignature, Is.False);
        subject.Context.AdmitsReferenceParameters = true;

        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrWriteInstruction>().Any(write => write.Region == IrWriteRegion.Parameter), Is.True);
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
    }

    [TestCase("void Target(ref dynamic result) { result = null; }", true)]
    [TestCase("object Target(ref dynamic result, object value) { result = value; return result; }", true)]
    [TestCase("object Target(ref dynamic result) => result;", false)]
    public void DynamicOutputAdmitsRefInputs(string member, bool writes)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        subject.Context.AdmitsReferenceParameters = true;
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrWriteInstruction>().Any(write => write.Region == IrWriteRegion.Parameter), Is.EqualTo(writes));
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
    }

    [TestCase("object Target(in dynamic value) => value;")]
    [TestCase("object Target(ref readonly dynamic value) => value;")]
    public void ReadOnlyDynamicReferenceParametersPreserveTheObjectReference(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        subject.Context.AdmitsReferenceParameters = true;

        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrWriteInstruction>().Any(write => write.Region == IrWriteRegion.Parameter), Is.False);
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
    }

    [TestCase("object Target(ref dynamic result) => result + 1;")]
    [TestCase("void Target(ref dynamic result) { result.Foo(); }")]
    public void DynamicOutputLowersRuntimeBinderOperationsAsOpaqueCalls(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        subject.Context.AdmitsReferenceParameters = true;
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        Assert.That(calls, Is.Not.Empty);
    }

    [TestCase("int Target(bool h, out int y) { y = h ? 1 : 2; return y; }", "true 0")]
    [TestCase("int Target(bool h, out int y) { y = h ? 1 : 2; return y; }", "false 0")]
    [TestCase("int Target(bool a, bool b, out bool r) { r = a && b; return r ? 1 : 0; }", "true true false")]
    [TestCase("int Target(bool a, bool b, out bool r) { r = a && b; return r ? 1 : 0; }", "true false false")]
    [TestCase("int Target(bool a, bool b, out bool r) { r = a || b; return r ? 1 : 0; }", "false false false")]
    [TestCase("int Target(bool a, bool b, out bool r) { r = a || b; return r ? 1 : 0; }", "false true false")]
    [TestCase("int Target(int n, out int a) { a = n > 5 && n < 10 ? 1 : n; return a * 3; }", "7 0")]
    [TestCase("int Target(int n, out int a) { a = n > 5 && n < 10 ? 1 : n; return a * 3; }", "12 0")]
    [TestCase("int Target(int n, out int a) { a = n > 5 && n < 10 ? 1 : n; return a * 3; }", "-4 0")]
    [TestCase("long Target(bool h, out long a) { a = h ? 10000000000L : -1L; return a; }", "true 0L")]
    [TestCase("int Target(bool h, ref int y) { y = h ? y + 1 : y - 1; return y; }", "true 5")]
    [TestCase("int Target(bool h, ref int y) { y = h ? y + 1 : y - 1; return y; }", "false 5")]
    [TestCase("int Target(bool h, ref int y) { y += h ? 1 : 2; return y; }", "true 5")]
    [TestCase("int Target(bool h, ref int y) { y += h ? 1 : 2; return y; }", "false 5")]
    [TestCase("int Target(bool h, ref int y) { y += h ? (y = 5) : 0; return y; }", "true 3")]
    [TestCase("int Target(bool h, ref int y) { y += h ? (y = 5) : 0; return y; }", "false 3")]
    [TestCase("int Target(bool h, ref int y) { y += h ? y : 1; return y; }", "true 6")]
    [TestCase("int Target(bool h, ref int y) { return y -= h ? 1 : 0; }", "true 5")]
    [TestCase("int Target(bool h, ref int y) { var r = (y *= h ? 3 : 4); return r * 100 + y; }", "false 5")]
    [TestCase("long Target(bool h, ref long y) { y *= h ? 3 : 2; return y; }", "true 7L")]
    [TestCase("int Target(bool h, ref int y) { y ^= h ? 6 : 12; return y; }", "true 5")]
    [TestCase("int Target(bool h, ref int y) { for (int i = 0; i < 3; i++) { y += h ? i : 1; } return y; }", "true 4")]
    [TestCase("int Target(bool h, out int y) { y = 0; if (h) { y = y > 0 ? 1 : 7; } return y; }", "true 0")]
    public void AStoreOfABranchingValueToAReferenceParameterRunsLikeTheCompiledCode(string member, string arguments)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(arguments);

        using var subject = TypedProgramSubject.Create(member);
        subject.Context.AdmitsReferenceParameters = true;
        subject.Context.AdmitsOutParameters = true;
        var lowered = subject.Lower();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var values = Parse(arguments);
        var expected = subject.Invoke([.. values]);
        var execution = subject.Execute(lowered, [.. values]);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(
            execution.ReturnValue!.IntegerNumericValue,
            Is.EqualTo(new BigInteger(Convert.ToInt64(expected, CultureInfo.InvariantCulture)))
        );
    }

    [TestCase("int Target(bool h, ref int y) { y /= h ? 0 : 1; return y; }", "true 5")]
    [TestCase("int Target(bool h, ref int y) { y %= h ? 0 : 1; return y; }", "true 5")]
    [TestCase("int Target(bool h, ref int y) { checked { y += h ? 1 : 2; } return y; }", "true 2147483647")]
    [TestCase("int Target(bool h, ref int y) { unchecked { y += h ? 1 : 2; } return y; }", "true 2147483647")]
    public void AStoreOfABranchingValueToAReferenceParameterFaultsLikeTheCompiledCode(string member, string arguments)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(arguments);

        using var subject = TypedProgramSubject.Create(member);
        subject.Context.AdmitsReferenceParameters = true;
        subject.Context.AdmitsOutParameters = true;
        var lowered = subject.Lower();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var values = Parse(arguments);
        var expected = subject.Invoke([.. values]);
        var execution = subject.Execute(lowered, [.. values]);
        if (expected is Exception exception)
        {
            Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
            Assert.That(
                execution.Exception!.Kind,
                Is.EqualTo(exception is DivideByZeroException ? IrExceptionKind.DivideByZero : IrExceptionKind.Overflow)
            );
        }
        else
        {
            Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)expected!)));
        }
    }

    [TestCase("int Target(bool h, ref int a, ref int b) { a = h ? 1 : 2; return b; }")]
    [TestCase("void Target(out dynamic a, ref object b) { a = null; }")]
    public void AReferenceStoreIsVisibleToTheCallerAndInvalidatesPossibleAliases(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        subject.Context.AdmitsReferenceParameters = true;
        var lowered = subject.Lower();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();

        Assert.That(instructions.OfType<IrWriteInstruction>().Count(write => write.Region == IrWriteRegion.Parameter), Is.EqualTo(1));

        var other = subject.Context.Parameters.Single(binding => binding.Parameter.Name == "b").Current;
        var forgotten = instructions
            .OfType<IrHavocInstruction>()
            .Where(havoc => havoc.Origin == IrHavocOrigin.Approximation)
            .SelectMany(havoc => havoc.Variables)
            .ToHashSet();

        Assert.That(
            instructions
                .OfType<IrAssignInstruction>()
                .Any(assign => assign.Target == other && assign.Value is IrVariableTerm variable && forgotten.Contains(variable.Variable)),
            Is.True
        );
    }

    [TestCase("void Target(bool h, out string s) { s = h ? \"a\" : \"b\"; }", true)]
    [TestCase("void Target(string? x, out string? s) { s = x?.Trim(); }", true)]
    [TestCase("void Target(string? x, out string s) { s = x ?? \"d\"; }", true)]
    [TestCase(
        "void Target(bool h, out System.Collections.Generic.List<string> v) { v = h ? new System.Collections.Generic.List<string>() : null!; }",
        true
    )]
    [TestCase("void Target(bool h, out object o) { o = h ? \"x\" : new object(); }", true)]
    [TestCase("void Target(int n, out int a, out int b) { a = n > 0 ? n : -n; b = n > 5 && n < 10 ? 1 : 0; }", true)]
    [TestCase("void Target(bool h, ref int a, ref int b) { a = h ? 1 : 2; b = h ? 3 : 4; }", true)]
    [TestCase("void Target(bool h, ref int y) { y += h ? 1 : 2; }", true)]
    [TestCase("void Target(bool h, ref string s) { s += h ? \"a\" : \"b\"; }", true)]
    [TestCase("void Target(bool h, ref double d) { d += h ? 1.5 : 2.5; }", true)]
    [TestCase("void Target(bool h, ref decimal d) { d += h ? 1.5m : 2.5m; }", true)]
    [TestCase("void Target(bool h, ref int? n) { n += h ? 1 : 2; }", true)]
    public void AReferenceParameterTakesABranchingStoreOnlyWhereTheOtherStoresAreAdmitted(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
            AdmitsOutParameters = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [TestCase("void Target(bool h, out string s) { s = h ? \"a\" : \"b\"; }")]
    [TestCase("void Target(bool h, ref int y) { y += h ? 1 : 2; }")]
    public void AReferenceParameterIsRefusedWhereTheRootDoesNotAdmitIt(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.Lower().IsExact, Is.False);
    }

    private static object[] Parse(string arguments)
    {
        return
        [
            .. arguments
                .Split(' ')
                .Select(static token =>
                    token switch
                    {
                        "true" => (object)true,
                        "false" => false,
                        _ when token.EndsWith('L') => long.Parse(token[..^1], CultureInfo.InvariantCulture),
                        _ => int.Parse(token, CultureInfo.InvariantCulture),
                    }
                ),
        ];
    }
}
