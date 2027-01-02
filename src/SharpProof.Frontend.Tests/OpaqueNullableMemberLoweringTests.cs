using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class OpaqueNullableMemberLoweringTests
{
    private const string CellDeclaration =
        "public struct Cell { public double Tag; public int Count; }";

    [TestCase("bool Target(double? value) => value.HasValue;")]
    [TestCase("double Target(double? value) => value.GetValueOrDefault();")]
    [TestCase("double Target(double? value, double fallback) => value.GetValueOrDefault(fallback);")]
    [TestCase("decimal Target(decimal? value) => value.GetValueOrDefault(1m);")]
    [TestCase("bool Target(nint? value) => value.HasValue;")]
    [TestCase("nint Target(nint? value) => value.GetValueOrDefault();")]
    [TestCase("bool Target(System.Guid? value) => value.HasValue;")]
    [TestCase("System.Guid Target(System.Guid? value, System.Guid fallback) => value.GetValueOrDefault(fallback);")]
    [TestCase("bool Target(Cell? value) => value.HasValue;")]
    [TestCase("Cell Target(Cell? value) => value.GetValueOrDefault();")]
    [TestCase("Cell Target(Cell? value, Cell fallback) => value.GetValueOrDefault(fallback);")]
    [TestCase("bool Target<T>(T? value) where T : struct => value.HasValue;")]
    [TestCase("T Target<T>(T? value, T fallback) where T : struct => value.GetValueOrDefault(fallback);")]
    [TestCase("double? Target(double? value) => (double?)value;")]
    [TestCase("double? Target() => default(double?);")]
    public void OpaqueNullableQueriesLowerWithoutAbsenceFault(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, CellDeclaration);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.Select(static block => block.Terminator).OfType<IrThrowInstruction>(), Is.Empty);
    }

    [TestCase("double Target(double? value) => value.Value;")]
    [TestCase("decimal Target(decimal? value) => value.Value;")]
    [TestCase("System.Guid Target(System.Guid? value) => value.Value;")]
    [TestCase("Cell Target(Cell? value) => value.Value;")]
    [TestCase("T Target<T>(T? value) where T : struct => value.Value;")]
    public void OpaqueNullableValueReadsRetainAbsenceFaultAndOpaqueGetterCall(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, CellDeclaration);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(
            lowered.Program.Blocks.Select(static block => block.Terminator).OfType<IrThrowInstruction>()
                .Any(static t => t.ExceptionKind == IrExceptionKind.Unknown),
            Is.True);
        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
            .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name))
            .ToArray();
        Assert.That(calls.Any(static name => name.Contains("get_Value", StringComparison.Ordinal)), Is.True);
    }

    [Test]
    public void OpaqueNullableGetValueOrDefaultEvaluatesMutatingFallbackSafely()
    {
        using var subject = TypedProgramSubject.Create(
            "double Target(double? input) { double? value = input; return value.GetValueOrDefault(Mutate(ref value)); } static double Mutate(ref double? target) { System.Console.WriteLine(); target = null; return 5.0; }");
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
            .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name))
            .ToArray();
        Assert.That(calls.Any(static name => name.Contains("WriteLine", StringComparison.Ordinal)), Is.True);
        var havocs = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrHavocInstruction>()
            .Where(static item => item.Origin == IrHavocOrigin.Approximation)
            .SelectMany(static item => item.Variables)
            .ToArray();
        // Receiver parts are re-derived from the tracked receiver before and after the
        // fallback; the remaining approximation is the mutating call itself.
        Assert.That(havocs.Length, Is.GreaterThanOrEqualTo(1));
    }

    [TestCase("bool Target(double? value) => value.HasValue;")]
    [TestCase("double Target(double? value) => value.Value;")]
    [TestCase("double Target(double? value) => value.GetValueOrDefault();")]
    [TestCase("bool Target(Cell? value) => value.HasValue;")]
    [TestCase("Cell Target(Cell? value) => value.Value;")]
    public void OpaqueNullableMembersStillAbstainWithoutOpaqueCallAdmission(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, CellDeclaration);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: false);

        Assert.That(lowered.IsExact, Is.False);
    }
}
