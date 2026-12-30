using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ConditionalStaticFieldReadLoweringTests
{
    private const string ExtraTypes =
        """
        public static class BeforeFieldInit
        {
            public static readonly int Value = Create();
            public static readonly string Text = CreateText();
            public static int Mutable = Create();
            private static int Create() { System.Console.WriteLine(); return 1; }
            private static string CreateText() { System.Console.WriteLine(); return "x"; }
        }
        public struct BeforeInitStruct
        {
            public static int Seed = CreateSeed();
            private static int CreateSeed() { System.Console.WriteLine(); return 1; }
        }
        """;

    [TestCase("int Target(bool flag) => flag ? BeforeFieldInit.Value : 0;")]
    [TestCase("string Target(bool flag) => flag ? \"\" : BeforeFieldInit.Text;")]
    [TestCase("bool Target(bool flag) => flag && BeforeFieldInit.Value > 0;")]
    [TestCase("bool Target(bool flag) => flag || BeforeFieldInit.Value > 0;")]
    [TestCase("int Target(bool flag) { if (flag) { return BeforeFieldInit.Value; } return 0; }")]
    [TestCase("int Target(string? s) { if (s == null) { return 0; } return BeforeFieldInit.Value; }")]
    [TestCase("int Target(int x) { switch (x) { case 1: return BeforeFieldInit.Value; default: return 0; } }")]
    [TestCase("int Target(int x) => x switch { 1 => BeforeFieldInit.Value, _ => 0 };")]
    [TestCase("int Target(int x) { switch (x) { case 1: return BeforeFieldInit.Value; case 2: return BeforeFieldInit.Value + 1; default: return 0; } }")]
    [TestCase("int Target(bool flag) => flag ? BeforeFieldInit.Mutable : 0;")]
    [TestCase("int Target(bool flag) { int r = flag ? BeforeFieldInit.Value : 3; return r; }")]
    [TestCase("int Target(string? s) { if (string.IsNullOrEmpty(s)) { return 0; } return BeforeFieldInit.Value; }")]
    [TestCase("int Target(bool flag) => flag ? BeforeInitStruct.Seed : 0;")]
    public void ConditionalOrProtectedStaticFieldReadsKeepInitializerEffects(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, ExtraTypes, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True,
            lowered.Classification.Abstention + ": " + string.Join(",", lowered.Abstentions.Select(static abstention => abstention.Reason.ToString())));
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
        var blocks = lowered.Program.Blocks;
        var calls = blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        Assert.That(calls, Is.Not.Empty);
        Assert.That(calls.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
        Assert.That(blocks.SelectMany(block => block.Instructions).OfType<IrThrowInstruction>()
            .Any(thrown => thrown.ExceptionKind == IrExceptionKind.Unknown), Is.True);
    }
}
