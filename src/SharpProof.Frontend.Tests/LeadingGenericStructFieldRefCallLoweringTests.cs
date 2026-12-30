using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// Slice A3 tranche 2: leading beforefieldinit static calls whose ref/out
// argument is a field of a generic struct value held in a local or
// parameter. Taking that address reads no contents and cannot fault (the
// same rule as the non-generic own-struct-field cases), and the containing
// storage for aliasing is the local/parameter slot itself, even though
// generic structs are not "modeled" structs for field-level lowering. The
// call stays unexpanded/opaque with the initializer effects incomplete.
[TestFixture]
public sealed class LeadingGenericStructFieldRefCallLoweringTests
{
    private const string Declarations = """
        public static class BeforeFieldInitParser
        {
            private static readonly int s_seed = System.Environment.ProcessorCount;
            public static void Step(ref int value) { value += s_seed; }
            public static bool TryParse(string text, out int value)
            {
                value = s_seed;
                return text != null;
            }
            public static int ReadIn(in int value) => value + s_seed;
        }
        public static class BeforeFieldInitParser<T>
        {
            private static readonly int s_seed = System.Environment.ProcessorCount;
            public static void Step(ref int value) { value += s_seed; }
            public static void StepT(ref T value) { value = default!; }
            public static bool TryParse(string text, out int value)
            {
                value = s_seed;
                return text != null;
            }
        }
        public struct Cell<T> { public T V; public int N; }
        public struct OuterCell<T> { public Cell<T> Inner; }
        public struct VolatileCell { public volatile int N; }
        public class Box { public int Count; }
        """;

    [TestCase("void Target(Cell<int> c) { var local = c; BeforeFieldInitParser.Step(ref local.N); }")]
    [TestCase("int Target(Cell<int> c) { BeforeFieldInitParser.Step(ref c.N); return c.N; }")]
    [TestCase("bool Target(string s, Cell<int> c) { var local = c; return BeforeFieldInitParser.TryParse(s, out local.N); }")]
    [TestCase("void Target(OuterCell<int> c) { var local = c; BeforeFieldInitParser.Step(ref local.Inner.N); }")]
    [TestCase("bool Target(string s, OuterCell<string> c) { var local = c; return BeforeFieldInitParser<string>.TryParse(s, out local.Inner.N); }")]
    [TestCase("void Target(Cell<string> c) { var local = c; BeforeFieldInitParser<int>.Step(ref local.N); }")]
    [TestCase("void Target(Cell<int> c) { var local = c; BeforeFieldInitParser<int>.StepT(ref local.V); }")]
    [TestCase("int Target(Cell<int> c) { var local = c; return BeforeFieldInitParser.ReadIn(in local.N); }")]
    public void LeadingCallsWithGenericStructFieldAddressesLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Declarations, admitsUnknownCalls: true);
        subject.Context.AdmitsReferenceParameters = true;
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            static frame => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
    }

    [TestCase("bool Target(string s, Box b) => BeforeFieldInitParser.TryParse(s, out b.Count);")]
    [TestCase("void Target(int[] values) { BeforeFieldInitParser.Step(ref values[0]); }")]
    [TestCase("void Target(VolatileCell c) { var local = c; BeforeFieldInitParser.Step(ref local.N); }")]
    public void LeadingCallsWithFaultingOrVolatileAddressesStayRejected(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Declarations, admitsUnknownCalls: true);
        subject.Context.AdmitsReferenceParameters = true;
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            static frame => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.False, lowered.Classification.Abstention.ToString());
    }
}
