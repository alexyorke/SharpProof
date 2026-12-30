using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// F4 tranche 2: writes to static properties preceded by a call observation on a
// beforefieldinit type. The leading call has already taken the type's
// initializer boundary (exactly as a leading read does), so later compound,
// increment, string-append, coalesce and simple writes in the same body lower
// instead of refusing at the initialization gate.
[TestFixture]
public sealed class StaticPropertyWriteAfterCallLoweringTests
{
    private const string Types =
        "public sealed class Counters { private static int Compute() { System.Console.WriteLine(); return 1; } "
        + "public static int Seed = Compute(); "
        + "public static int Count { get; set; } public static string Name { get; set; } "
        + "public static void Touch() { System.Console.WriteLine(Count); } } "
        + "public sealed class ExplicitCounters { private static int Compute() { System.Console.WriteLine(); return 1; } "
        + "public static int Seed = Compute(); private static int count; private static string name; "
        + "public static int Count { get => count; set => count = value; } "
        + "public static string Name { get => name; set => name = value; } "
        + "public static void Touch() { System.Console.WriteLine(Count); } } "
        + "public sealed class OtherCounters { "
        + "public static int Count { get; set; } "
        + "public static void Touch() { System.Console.WriteLine(Count); } } "
        + "public sealed class GenericCounters<T> { private static int Compute() { System.Console.WriteLine(); return 1; } "
        + "public static int Seed = Compute(); "
        + "public static int Count { get; set; } "
        + "public static void Touch() { System.Console.WriteLine(Count); } } "
        + "public sealed class OuterCounters { public static class Inner { "
        + "private static int Compute() { System.Console.WriteLine(); return 1; } "
        + "public static int Seed = Compute(); "
        + "public static int Count { get; set; } "
        + "public static void Touch() { System.Console.WriteLine(Count); } } }";

    private static FrontendProgramLoweringResult LowerOpaque(TypedProgramSubject subject)
    {
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
        };
        return RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
    }

    [TestCase("int Target(int x) { Counters.Touch(); Counters.Count = x; return Counters.Count; }")]
    [TestCase("int Target(int x) { Counters.Touch(); Counters.Count += 2; return Counters.Count; }")]
    [TestCase("int Target(int x) { Counters.Touch(); Counters.Count++; return Counters.Count; }")]
    [TestCase("int Target(int x) { Counters.Touch(); return --Counters.Count; }")]
    [TestCase("int Target(int x) { Counters.Touch(); Counters.Name += \"!\"; return Counters.Name.Length; }")]
    [TestCase("int Target(int x) { Counters.Touch(); Counters.Name ??= \"z\"; return Counters.Name.Length; }")]
    [TestCase("int Target(int x) { ExplicitCounters.Touch(); ExplicitCounters.Count += 2; return ExplicitCounters.Count; }")]
    [TestCase("int Target(int x) { ExplicitCounters.Touch(); ExplicitCounters.Count++; return ExplicitCounters.Count; }")]
    [TestCase("int Target(int x) { ExplicitCounters.Touch(); ExplicitCounters.Name += \"!\"; return ExplicitCounters.Name.Length; }")]
    [TestCase("int Target(int x) { GenericCounters<int>.Touch(); GenericCounters<int>.Count += 2; return GenericCounters<int>.Count; }")]
    [TestCase("int Target(int x) { OuterCounters.Inner.Touch(); OuterCounters.Inner.Count++; return OuterCounters.Inner.Count; }")]
    [TestCase("int Target(int x) { Counters.Count = x; Counters.Count += 2; return Counters.Count; }")]
    public void WritesAfterCallObservationOnStaticPropertiesLower(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);
        var lowering = LowerOpaque(subject);

        Assert.That(lowering.IsExact, Is.True, member + " => " + lowering.Classification.Abstention);
        Assert.That(lowering.HasUncheckedStaticInitializer, Is.True, member);
        Assert.That(lowering.SourceInitializationEffectsComplete, Is.False, member);
        var writes = lowering.Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrWriteInstruction>().Where(static write => write.Region == IrWriteRegion.Static).ToArray();
        Assert.That(writes, Is.Not.Empty, member);
    }

    [Test]
    public void WriteAfterAnotherTypesCallStaysRefused()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { OtherCounters.Touch(); Counters.Count += 2; return Counters.Count; }",
            Types);
        var lowering = LowerOpaque(subject);

        Assert.That(lowering.IsExact, Is.False);
    }
}
