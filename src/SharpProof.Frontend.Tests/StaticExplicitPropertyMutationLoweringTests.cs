using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// F4 slice: compound assignments and increments to explicit (non-auto) static properties.
// Simple writes and coalesce stores to the same properties already lower; read-modify-write
// needs the getter value pinned before the right-hand side, then the setter store.
[TestFixture]
public sealed class StaticExplicitPropertyMutationLoweringTests
{
    private const string Types =
        "public sealed class ExplicitStatics { private static int count; private static string name; "
        + "public static int Count { get => count; set => count = value; } "
        + "public static string Name { get => name; set => name = value; } } "
        + "public sealed class GenericStatics<T> { private static int level; "
        + "public static int Level { get => level; set => level = value; } } "
        + "public sealed class OuterStatics { public static class Inner { private static int level; "
        + "public static int Level { get => level; set => level = value; } } }";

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

    [TestCase("int Target(int x) { ExplicitStatics.Count = x; ExplicitStatics.Count += 2; return ExplicitStatics.Count; }")]
    [TestCase("int Target(int x) { ExplicitStatics.Count = x; ExplicitStatics.Count++; return ExplicitStatics.Count; }")]
    [TestCase("int Target(int x) { ExplicitStatics.Count = x; --ExplicitStatics.Count; return ExplicitStatics.Count; }")]
    [TestCase("int Target(int x) { ExplicitStatics.Count = x; return ++ExplicitStatics.Count; }")]
    [TestCase("int Target(int x) { ExplicitStatics.Count = x; if (ExplicitStatics.Count == 0) ExplicitStatics.Count += 5; return ExplicitStatics.Count; }")]
    [TestCase("int Target(int x) { ExplicitStatics.Count = x; ExplicitStatics.Count += ExplicitStatics.Count; return ExplicitStatics.Count; }")]
    [TestCase("int Target(int x) { ExplicitStatics.Name = x > 0 ? \"a\" : \"bb\"; ExplicitStatics.Name += \"!\"; return ExplicitStatics.Name.Length; }")]
    [TestCase("int Target(int x) { GenericStatics<int>.Level = x; GenericStatics<int>.Level += 2; return GenericStatics<int>.Level; }")]
    [TestCase("int Target(int x) { OuterStatics.Inner.Level = x; OuterStatics.Inner.Level++; return OuterStatics.Inner.Level; }")]
    public void CompoundAndIncrementOnExplicitStaticPropertiesLower(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);
        var lowering = LowerOpaque(subject);

        Assert.That(lowering.IsExact, Is.True, member + " => " + lowering.Classification.Abstention);
        Assert.That(lowering.SourceInitializationEffectsComplete, Is.True, member);
        // Location-based static stores need a memory host to execute concretely
        // (see UnknownInitializerTimingIsNotAConcreteExecution), so assert the
        // emitted static write instead of replaying through the interpreter.
        var writes = lowering.Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrWriteInstruction>().Where(static write => write.Region == IrWriteRegion.Static).ToArray();
        Assert.That(writes, Is.Not.Empty, member);
    }
}
