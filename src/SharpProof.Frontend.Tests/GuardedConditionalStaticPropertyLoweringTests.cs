using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class GuardedConditionalStaticPropertyLoweringTests
{
    private const string ExtraTypes =
        """
        public static class Cache<T>
        {
            public static int Direct = System.Environment.TickCount;
            public static int Value { get; set; }
            public static int Repeated => Direct;
            public static int Computed { get { System.Console.WriteLine(); return Direct; } }
        }
        """;

    // A switch on an entry value captures its discriminant before the case
    // tests, like the guarded string selectors admitted earlier. The implicit
    // initializer effects therefore stay on the arm that reads the property.
    [TestCase("int Target(int n) { switch (n) { case 1: return Cache<int>.Value; default: return 0; } }")]
    [TestCase("int Target(bool flag) { switch (flag) { case true: return Cache<int>.Computed; default: return 0; } }")]
    [TestCase("int Target(int n) { switch (n) { case 1: return Cache<int>.Value; case 2: return Cache<int>.Repeated; default: return 0; } }")]
    [TestCase("int Target(int n) => n switch { 1 => Cache<int>.Value, _ => 0 };")]
    [TestCase("int Target(bool flag) => flag switch { true => Cache<int>.Value, _ => 0 };")]
    [TestCase("int Target(object arg, int n) { if (arg is null) throw new System.ArgumentNullException(nameof(arg)); switch (n) { case 1: return Cache<int>.Value; default: return 0; } }")]
    [TestCase("int Target(string text) { switch (text) { case \"a\": return Cache<int>.Value; default: return 0; } }")]
    [TestCase("int Target(string text) => text switch { \"a\" => Cache<int>.Computed, _ => 0 };")]
    [TestCase("int Target(int n) { var m = n; switch (m) { case 1: return Cache<int>.Value; default: return 0; } }")]
    public void EntrySwitchArmsKeepImplicitInitializerEffectsOnThePropertyPath(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        Check(member);
    }

    // Entry stores before the first branch observe nothing. The guarded
    // traversal therefore starts from that fallthrough block and keeps the
    // initializer effects on the conditional path that reads the property.
    [TestCase("int Target(bool flag) { var f = flag; return f ? Cache<int>.Value : 0; }")]
    [TestCase("int Target(object arg) { var a = arg; return a is not null ? Cache<int>.Value : 0; }")]
    public void EntryStoresBeforeAConditionalKeepImplicitInitializerEffectsOnThePropertyPath(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        Check(member);
    }

    // A user-defined equality operator whose body delegates to a benign
    // readonly comparison method still guards the conditional path: the
    // body proof in IsComparisonMethod is load-bearing, not the name of
    // the delegated method.
    [Test]
    public void OperatorDelegatingToBenignComparisonMethodKeepsInitializerEffectsOnThePropertyPath()
    {
        Check(
            "int Target(Key left, Key right) => left == right ? Cache<int>.Value : 0;",
            ExtraTypes + """
                public readonly struct Key
                {
                    public readonly int Value;
                    public Key(int value) { Value = value; }
                    public bool SameAs(Key other) => Value == other.Value;
                    public static bool operator ==(Key left, Key right) => left.SameAs(right);
                    public static bool operator !=(Key left, Key right) => !left.SameAs(right);
                }
                """);
    }

    private static void Check(string member, string extraTypes = ExtraTypes)
    {
        using var subject = TypedProgramSubject.Create(member, extraTypes, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        Assert.That(
            instructions.OfType<IrCallInstruction>().Any(call =>
                IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All &&
                subject.Factory.GetOperationInfo(call.Operation).SourceSpan is { } span &&
                subject.Source.Substring(span.Start, span.Length).Contains("Cache<", StringComparison.Ordinal)),
            Is.True
        );
        Assert.That(
            instructions.OfType<IrThrowInstruction>().Any(thrown => thrown.ExceptionKind == IrExceptionKind.Unknown),
            Is.True
        );
    }
}
