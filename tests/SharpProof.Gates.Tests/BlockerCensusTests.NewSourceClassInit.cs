using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

// Family slice E1 (GAPS.md: UnsupportedOperationKind: new source class, sole
// 4,108): leading allocations and allocations following earlier observations
// where the constructor can access static state, or where an allocation
// argument observes initialized static storage of another type while the
// allocated type carries a beforefieldinit initializer. #1519 covered
// non-leading allocations through plain constructors that avoid static state
// with entry-input arguments only.
public sealed partial class BlockerCensusTests
{
    // Allocation after an observation of the allocated type's own static
    // field; the constructor then reads that field.
    [TestCase("public class C { public static readonly int Seed = System.Console.Read(); public int F; public C() { F = Seed; } } public static class X { public static C M() { var s = C.Seed; return new C(); } }")]
    // Observation through the allocated type's own static property.
    [TestCase("public class C { public static readonly int Seed = System.Console.Read(); public static int Prop => Seed; public int F; public C() { F = Seed; } } public static class X { public static C M() { var s = C.Prop; return new C(); } }")]
    // Observation through the allocated type's own static method.
    [TestCase("public class C { public static readonly int Seed = System.Console.Read(); public static int GetSeed() => Seed; public int F; public C() { F = Seed; } } public static class X { public static C M() { var s = C.GetSeed(); return new C(); } }")]
    // Observation in a ternary condition before the allocation branch.
    [TestCase("public class C { public static readonly int Seed = System.Console.Read(); public int F; public C() { F = Seed; } } public static class X { public static C M() => C.Seed == 0 ? new C() : null; }")]
    // Constructor reaches the observed field through a helper method.
    [TestCase("public class C { public static readonly int Seed = System.Console.Read(); static int GetSeed() => Seed; public int F; public C() { F = GetSeed(); } } public static class X { public static C M() { var s = C.Seed; return new C(); } }")]
    // Implicit constructor; the instance initializer reads the observed field.
    [TestCase("public class C { public static readonly int Seed = System.Console.Read(); public int F = Seed; } public static class X { public static C M() { var s = C.Seed; return new C(); } }")]
    // Leading allocation whose argument reads the allocated type's own field;
    // the constructor reads it again.
    [TestCase("public class C { public static readonly int Seed = System.Console.Read(); public int F; public C(int v) { F = Seed + v; } } public static class X { public static C M() => new C(C.Seed); }")]
    // Leading allocation through a plain constructor; the argument observes
    // another type's initialized field and the allocated type has its own
    // beforefieldinit initializer.
    [TestCase("public static class Holder { public static readonly int Seed = System.Console.Read(); } public class C { static readonly int S2 = System.Console.Read(); public int F; public C(int v) { F = v; } } public static class X { public static C M() => new C(Holder.Seed); }")]
    // Argument observes Holder through a property.
    [TestCase("public static class Holder { public static readonly int Seed = System.Console.Read(); public static int Prop => Seed; } public class C { static readonly int S2 = System.Console.Read(); public int F; public C(int v) { F = v; } } public static class X { public static C M() => new C(Holder.Prop); }")]
    // Argument observes Holder through a static method call.
    [TestCase("public static class Holder { public static readonly int Seed = System.Console.Read(); public static int Get() => Seed; } public class C { static readonly int S2 = System.Console.Read(); public int F; public C(int v) { F = v; } } public static class X { public static C M() => new C(Holder.Get()); }")]
    // Allocation after an opaque call; the argument observes Holder.
    [TestCase("public static class Holder { public static readonly int Seed = System.Console.Read(); } public class C { static readonly int S2 = System.Console.Read(); public int F; public C(int v) { F = v; } } public static class X { public static C M() { System.Console.WriteLine(); return new C(Holder.Seed); } }")]
    // Leading allocation with an object initializer field store.
    [TestCase("public static class Holder { public static readonly int Seed = System.Console.Read(); } public class C { static readonly int S2 = System.Console.Read(); public int F; public C(int v) { F = v; } } public static class X { public static C M() => new C(Holder.Seed) { F = 1 }; }")]
    // Leading allocation whose argument reads the allocated type's own field;
    // the plain constructor only stores the argument.
    [TestCase("public class C { public static readonly int Seed = System.Console.Read(); public int F; public C(int v) { F = v; } } public static class X { public static C M() => new C(C.Seed); }")]
    // Static initializer creates a whitelisted framework value (ContentType).
    [TestCase("public class C { public static readonly System.Net.Mime.ContentType F = new(\"text/plain\"); } public static class X { public static object M() => new C(); }")]
    public void InitializedAllocationsAfterObservationsLowerExactly(string source)
    {
        var (compilation, declaration) = Compile(source);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }
}
