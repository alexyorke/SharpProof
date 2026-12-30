using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// A beforefieldinit type's implicit initializer runs at its first storage
// access, wherever that access occurs. A static call whose callee accesses
// that storage therefore covers the initializer at the access site, including
// inside exception regions (try, catch, finally, and exception filters).
[TestFixture]
public sealed class StaticCallExceptionRegionInitializerTests
{
    private const string Declarations = """
        public static class Side
        {
            public static int Hits;
            public static int Touch() { Hits++; return 1; }
        }
        public static class Lookup
        {
            public static readonly int Seed = Side.Touch();
            public static int Read() => Seed;
            public static bool Check() => Seed > 0;
        }
        """;

    [TestCase("int Target() { try { return Lookup.Read(); } catch { return 0; } }")]
    [TestCase("int Target(bool f) { try { if (f) throw new System.Exception(); return 1; } catch { return Lookup.Read(); } }")]
    [TestCase("int Target() { try { throw new System.Exception(); } catch { return Lookup.Read(); } }")]
    [TestCase("int Target() { try { return 1; } finally { _ = Lookup.Read(); } }")]
    [TestCase("int Target() { try { throw new System.Exception(); } catch (System.Exception) when (Lookup.Check()) { return 1; } }")]
    public void StaticCallsInAndAfterExceptionRegionsTakeTheStorageInitializer(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Declarations, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
    }
}
