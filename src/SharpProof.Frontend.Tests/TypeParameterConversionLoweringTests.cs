using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class TypeParameterConversionLoweringTests
{
    private const string Null = nameof(IrExceptionKind.NullReference);
    private const string Cast = nameof(IrExceptionKind.InvalidCast);

    [TestCase("object", false)]
    [TestCase("string", true)]
    [TestCase("Widget", true)]
    [TestCase("int[]", true)]
    [TestCase("string[]", true)]
    [TestCase("int[][]", true)]
    public void BoundReferenceCastsLowerWithoutOpaqueCalls(string type, bool mayThrow)
    {
        using var subject = TypedProgramSubject.Create(
            type + " Target(object value) => Cast<" + type + ">(value); "
                + "static T Cast<T>(object value) where T : class => (T)value;",
            "public sealed class Widget { }"
        );
        var lowering = subject.LowerSourceCalls();
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(
            instructions.OfType<IrThrowInstruction>().Any(static instruction => instruction.ExceptionKind == IrExceptionKind.InvalidCast),
            Is.EqualTo(mayThrow)
        );
    }

    [Test]
    public void BoundInterfaceCastLowersWithoutOpaqueCallsWithInvalidCastFault()
    {
        using var subject = TypedProgramSubject.Create(
            "System.IDisposable Target(System.IO.MemoryStream value) => Cast<System.IDisposable>(value); "
                + "static T Cast<T>(object value) where T : class => (T)value;"
        );
        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(
            instructions.OfType<IrThrowInstruction>().Any(static instruction => instruction.ExceptionKind == IrExceptionKind.InvalidCast),
            Is.True
        );
    }

    [TestCase("int[]")]
    [TestCase("string[]")]
    [TestCase("int[][]")]
    public void BoundArrayTryCastsLowerWithoutOpaqueCallsOrInvalidCast(string type)
    {
        using var subject = TypedProgramSubject.Create(
            type + " Target(object value) => As<" + type + ">(value); "
                + "static T As<T>(object value) where T : class => value as T;"
        );
        var lowering = subject.LowerSourceCalls();
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var terms = instructions.SelectMany(static instruction => IrInstructionFacts.ReadTerms(instruction)).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
            Assert.That(instructions.OfType<IrThrowInstruction>(), Is.Empty);
            Assert.That(terms.Any(term => IrTraversal.Any(term, static node => node is IrTypeTestTerm)), Is.True);
        }
    }

    [Test]
    public void BoundOpenArrayTypeParameterCastUsesUnknownTestAndRetainsInvalidCast()
    {
        using var subject = TypedProgramSubject.Create(
            "T[] Target<T>(object value) => Cast<T[]>(value); "
                + "static U Cast<U>(object value) where U : class => (U)value;"
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: false);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var terms = instructions.SelectMany(static instruction => IrInstructionFacts.ReadTerms(instruction)).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(terms.Any(term => IrTraversal.Any(term, static node => node is IrTypeTestTerm)), Is.False);
            Assert.That(
                instructions.OfType<IrThrowInstruction>().Any(static instruction => instruction.ExceptionKind == IrExceptionKind.InvalidCast),
                Is.True
            );
        }
    }

    [Test]
    public void BoundArrayCastFromMismatchedArrayRetainsInvalidCastThrow()
    {
        using var subject = TypedProgramSubject.Create(
            "int[] Target(string[] value) => Cast<int[]>(value); "
                + "static T Cast<T>(object value) where T : class => (T)value;"
        );
        var lowering = subject.LowerSourceCalls();
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(
            instructions.OfType<IrThrowInstruction>().Any(static instruction => instruction.ExceptionKind == IrExceptionKind.InvalidCast),
            Is.True
        );
    }

    [Test]
    public void BoundArrayCastFromPlainObjectRetainsInvalidCastThrow()
    {
        using var subject = TypedProgramSubject.Create(
            "int[] Target() => Cast<int[]>(new object()); "
                + "static T Cast<T>(object value) where T : class => (T)value;"
        );
        var lowering = subject.LowerSourceCalls();
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(
            instructions.OfType<IrThrowInstruction>().Any(static instruction => instruction.ExceptionKind == IrExceptionKind.InvalidCast),
            Is.True
        );
    }

    [Test]
    public void RepeatedCastsTestTheActualReferenceArgumentOfEachCall()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(First first, Second second) { Cast<First>(first); Cast<Second>(first); return 1; } "
                + "static T Cast<T>(object value) where T : class => (T)value;",
            "public sealed class First { } public sealed class Second { }"
        );
        var lowering = subject.LowerSourceCalls();
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var terms = lowering.Program.Blocks.SelectMany(static block => block.Instructions)
            .SelectMany(static instruction => IrInstructionFacts.ReadTerms(instruction)).ToArray();
        foreach (var binding in subject.Context.Parameters)
        {
            var type = subject.Factory.GetVariableInfo(binding.Entry).Type;
            Assert.That(terms.Any(term => IrTraversal.Any(term, node => node is IrTypeTestTerm test && test.Tested == type)),
                Is.True, binding.Parameter.Name);
        }
    }

    [TestCase("T Target<T>(object o) { return (T)o; }", 0, new[] { Null, Cast }, true)]
    [TestCase("T Target<T>(object o) where T : class { return (T)o; }", 0, new[] { Cast }, true)]
    [TestCase("T Target<T>(object o) where T : struct { return (T)o; }", 0, new[] { Null, Cast }, false)]
    [TestCase("T Target<T>(System.IDisposable d) where T : System.IDisposable { return (T)d; }", 0, new[] { Null, Cast }, true)]
    [TestCase("T Target<T>(System.IO.Stream s) { return (T)(object)s; }", 0, new[] { Null, Cast }, true)]
    [TestCase("T Target<T, U>(U u) where T : U { return (T)u; }", 1, new[] { Null, Cast }, true)]
    [TestCase("System.IComparable Target<T>(T x) { return (System.IComparable)x; }", 1, new[] { Cast }, true)]
    [TestCase("object Target<T>(T x) { object o = x; return o; }", 1, new string[0], false)]
    [TestCase("object Target<T>(T x) where T : class { object o = x; return o; }", 0, new string[0], false)]
    [TestCase("System.IDisposable Target<T>(T x) where T : System.IDisposable { return x; }", 1, new string[0], false)]
    [TestCase("U Target<T, U>(T x) where T : U { return x; }", 1, new string[0], false)]
    [TestCase("T Target<T>(object o) where T : class { return o as T; }", 0, new string[0], true)]
    [TestCase("T? Target<T>(object o) where T : struct { return (T?)o; }", 0, new[] { Cast }, false)]
    [TestCase("T? Target<T>(object o) where T : struct { return o as T?; }", 0, new string[0], false)]
    [TestCase("T? Target<T>(System.IComparable o) where T : struct, System.IComparable { return (T?)o; }", 0, new[] { Cast }, false)]
    [TestCase("uint? Target<T>(T input) { return input as uint?; }", 1, new string[0], false)]
    [TestCase("int? Target<T>(T input) where T : class { return input as int?; }", 0, new string[0], false)]
    [TestCase("System.IDisposable Target<T>(T x) { return x as System.IDisposable; }", 1, new string[0], true)]
    [TestCase("T Target<T>(T x) { return (T)x; }", 0, new string[0], false)]
    [TestCase("T? Target<T>(int x) where T : struct { return (T?)(object)((nint)x + 1).ToString(); }", 0, new[] { Cast }, true)]
    [TestCase("T Target<T>(int x) { return (T)(object)((nint)x + 1).ToString(); }", 0, new[] { Null, Cast }, true)]
    public void AConversionBoxesOrUnboxes(string members, int allocations, string[] thrown, bool asks)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var all = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var asked = all.OfType<IrCallInstruction>()
            .Where(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All)
            .ToArray();
        var instructions = all.Except(asked).ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(asked, asks ? Is.Not.Empty : Is.Empty);
            Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.EqualTo(allocations));
            Assert.That(
                instructions.OfType<IrCallInstruction>().Select(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation)),
                Is.All.EqualTo(IrOpaqueCallEffects.Allocates)
            );
            Assert.That(
                instructions
                    .OfType<IrThrowInstruction>()
                    .Where(instruction => !asks || instruction.ExceptionKind != IrExceptionKind.Unknown)
                    .Select(static instruction => instruction.ExceptionKind.ToString()),
                Is.EquivalentTo(thrown)
            );
        }
    }

    [TestCase("string Target<T>(T v) { return v?.ToString(); }")]
    [TestCase("T Target<T>(T v, T w) { return v ?? w; }")]
    [TestCase("T Target<T>(T v) { return v ?? throw new System.ArgumentNullException(); }")]
    [TestCase("int Target<T>(T v) where T : System.IDisposable { using (v) { return 1; } }")]
    [TestCase("T? Target<T>(int x) where T : struct { return (T?)(object)((nint?)x + 1).ToString(); }")]
    [TestCase("T Target<T>(int x) { return (T)(object)((nint?)x + 1).ToString(); }")]
    public void ANullTestLowers(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase(Microsoft.CodeAnalysis.OptimizationLevel.Release, 0)]
    [TestCase(Microsoft.CodeAnalysis.OptimizationLevel.Debug, 1)]
    public void ANullTestMayAllocateInADebugBuild(Microsoft.CodeAnalysis.OptimizationLevel optimization, int allocations)
    {
        using var subject = TypedProgramSubject.Create("T Target<T>(T v, T w) { return v ?? w; }", optimization: optimization);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(
            lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Count(),
            Is.EqualTo(allocations)
        );
    }

    [Test]
    public void WithoutOpaqueCallsTheConversionIsNotLowered()
    {
        using var subject = TypedProgramSubject.Create("T Target<T>(object o) { return (T)o; }");

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
    }
}
