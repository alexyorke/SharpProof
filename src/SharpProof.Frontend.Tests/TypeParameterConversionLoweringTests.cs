using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A built-in conversion to or from a type parameter may box or unbox: it may allocate where the value is not known to be a
// reference, an explicit one may throw, and between reference types it keeps the object. `x as T` throws nothing.
[TestFixture]
public sealed class TypeParameterConversionLoweringTests
{
    private const string Null = nameof(IrExceptionKind.NullReference);
    private const string Cast = nameof(IrExceptionKind.InvalidCast);

    [TestCase("T Target<T>(object o) { return (T)o; }", 0, new[] { Null, Cast })]
    [TestCase("T Target<T>(object o) where T : class { return (T)o; }", 0, new[] { Cast })]
    [TestCase("T Target<T>(object o) where T : struct { return (T)o; }", 0, new[] { Null, Cast })]
    [TestCase("T Target<T>(System.IDisposable d) where T : System.IDisposable { return (T)d; }", 0, new[] { Null, Cast })]
    [TestCase("T Target<T>(System.IO.Stream s) { return (T)(object)s; }", 0, new[] { Null, Cast })]
    [TestCase("T Target<T, U>(U u) where T : U { return (T)u; }", 1, new[] { Null, Cast })]
    [TestCase("System.IComparable Target<T>(T x) { return (System.IComparable)x; }", 1, new[] { Cast })]
    [TestCase("object Target<T>(T x) { object o = x; return o; }", 1, new string[0])]
    [TestCase("object Target<T>(T x) where T : class { object o = x; return o; }", 0, new string[0])]
    [TestCase("System.IDisposable Target<T>(T x) where T : System.IDisposable { return x; }", 1, new string[0])]
    [TestCase("U Target<T, U>(T x) where T : U { return x; }", 1, new string[0])]
    [TestCase("T Target<T>(object o) where T : class { return o as T; }", 0, new string[0])]
    [TestCase("System.IDisposable Target<T>(T x) { return x as System.IDisposable; }", 1, new string[0])]
    [TestCase("T Target<T>(T x) { return (T)x; }", 0, new string[0])]
    public void AConversionBoxesOrUnboxes(string members, int allocations, string[] thrown)
    {
        ArgumentNullException.ThrowIfNull(members);
        using var subject = TypedProgramSubject.Create(members);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.EqualTo(allocations));
            Assert.That(instructions.OfType<IrCallInstruction>().Select(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation)),
                Is.All.EqualTo(IrOpaqueCallEffects.Allocates));
            Assert.That(instructions.OfType<IrThrowInstruction>().Select(static instruction => instruction.ExceptionKind.ToString()),
                Is.EquivalentTo(thrown));
        }
    }

    // `??`, `?.` and `using` test a type-parameter value for null.
    [TestCase("string Target<T>(T v) { return v?.ToString(); }")]
    [TestCase("T Target<T>(T v, T w) { return v ?? w; }")]
    [TestCase("T Target<T>(T v) { return v ?? throw new System.ArgumentNullException(); }")]
    [TestCase("int Target<T>(T v) where T : System.IDisposable { using (v) { return 1; } }")]
    public void ANullTestLowers(string members)
    {
        ArgumentNullException.ThrowIfNull(members);
        using var subject = TypedProgramSubject.Create(members);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    // The compiler tests a value-type T through `box`, which only an optimizing JIT folds.
    [TestCase(Microsoft.CodeAnalysis.OptimizationLevel.Release, 0)]
    [TestCase(Microsoft.CodeAnalysis.OptimizationLevel.Debug, 1)]
    public void ANullTestMayAllocateInADebugBuild(Microsoft.CodeAnalysis.OptimizationLevel optimization, int allocations)
    {
        using var subject = TypedProgramSubject.Create("T Target<T>(T v, T w) { return v ?? w; }", optimization: optimization);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Count(),
            Is.EqualTo(allocations));
    }

    // A nullable of a type parameter is not one of these conversions, and neither is one whose operand does not lower.
    [TestCase("T? Target<T>(object o) where T : struct { return (T?)o; }")]
    [TestCase("T Target<T>(int x) { return (T)(object)(x * 2m).ToString(); }")]
    public void OtherConversionsStayUnlowered(string members)
    {
        ArgumentNullException.ThrowIfNull(members);
        using var subject = TypedProgramSubject.Create(members);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void WithoutOpaqueCallsTheConversionIsNotLowered()
    {
        using var subject = TypedProgramSubject.Create("T Target<T>(object o) { return (T)o; }");
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
    }
}
