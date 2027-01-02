using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class NestedInitGateSessionLoweringTests
{
    private const string EffectfulOuter =
        "public static class Outer { static Outer() { System.Console.WriteLine(); } ";

    private static ImmutableArray<string> CallNames(TypedProgramSubject subject, FrontendProgramLoweringResult lowered)
    {
        return lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
            .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)).ToImmutableArray();
    }

    private static void AssertConversionLowers(string entry, bool wrapsResult, bool nestedStruct)
    {
        var kind = nestedStruct ? "struct" : "sealed class";
        using var subject = TypedProgramSubject.Create(
            entry,
            EffectfulOuter + $"public {kind} Inner {{ public static int Seed = 3; public int X; public static implicit operator int(Inner v) => v.X + Seed; }} }}",
            admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrHavocInstruction>()
            .Count(read => IrOperationSites.ReadsStaticField(subject.Factory, read.Operation)), Is.EqualTo(1));
        Assert.That(instructions.OfType<IrThrowInstruction>().Any(static t => t.ExceptionKind == IrExceptionKind.NullReference),
            Is.EqualTo(!nestedStruct));
        Assert.That(instructions.OfType<IrWriteInstruction>().Count(static write => write.IsFieldStore),
            Is.EqualTo(wrapsResult ? 1 : 0));
    }

    [Test] public void PlainConversionOnCleanNestedClassLowersExactly() =>
        AssertConversionLowers("int Target(Outer.Inner v) => v;", wrapsResult: false, nestedStruct: false);

    [Test] public void LiftedConversionOnCleanNestedClassLowersExactly() =>
        AssertConversionLowers("int? Target(Outer.Inner v) => v;", wrapsResult: true, nestedStruct: false);

    [Test] public void PlainConversionOnCleanNestedStructLowersExactly() =>
        AssertConversionLowers("int Target(Outer.Inner v) => v;", wrapsResult: false, nestedStruct: true);

    [Test] public void LiftedConversionOnCleanNestedStructLowersExactly() =>
        AssertConversionLowers("int? Target(Outer.Inner v) => v;", wrapsResult: true, nestedStruct: true);

    [Test] public void PlainConversionOnEffectfulNestedClassStillAbstains()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(Outer.Inner v) => v;",
            EffectfulOuter + "public sealed class Inner { public static int Seed = System.Console.Read(); public int X; public static implicit operator int(Inner v) => v.X + Seed; } }",
            admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.False);
    }

    [Test] public void PlainConversionOnEffectfulNestedStructStillAbstains()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(Outer.Inner v) => v;",
            EffectfulOuter + "public struct Inner { public static int Seed = System.Console.Read(); public int X; public static implicit operator int(Inner v) => v.X + Seed; } }",
            admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.False);
    }

    [Test] public void LazyAndOnCleanNestedClassLowersExactly()
    {
        using var subject = TypedProgramSubject.Create(
            "Outer.Inner Target(Outer.Inner a, Outer.Inner b) => a && b;",
            EffectfulOuter + "public sealed class Inner { public static int Seed = 3; public bool V; public static bool operator true(Inner v) => v.V; public static bool operator false(Inner v) => !v.V; public static Inner operator &(Inner a, Inner b) => new Inner { V = a.V && b.V }; } }",
            admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        // The type-local initializer rule now admits the combine operator
        // through expansion instead of an unexpanded call snapshot.
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
    }

    [Test] public void LiftedAdditionOnCleanNestedStructLowersExactly()
    {
        using var subject = TypedProgramSubject.Create(
            "Outer.Inner? Target(Outer.Inner? a, Outer.Inner? b) => a + b;",
            EffectfulOuter + "public struct Inner { public static int Seed = 3; public int X; public static Inner operator +(Inner a, Inner b) => new Inner { X = a.X + b.X + Seed }; } }",
            admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(CallNames(subject, lowered).Any(name => name.Contains("op_Addition", StringComparison.Ordinal)), Is.True,
            "addition operator call expected");
    }
}
