using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// Regression for the property source struct family (sole baseline 3,239):
// auto-property reads and direct field reads on source structs that are
// unmodeled as a whole (generic, sequential-layout, primary-constructor, or
// carrying a field outside the modeled set) abstained because the shared
// read predicates required IsModeledStruct on the containing type. Reading
// one field through an opaque member does not need the whole struct
// modeled: the receiver passes through opaquely and only the named field
// is projected, provided storage is independent and the field type is in
// the value domain. Ref-like structs (cannot cast to the object term the
// opaque read uses), explicit layouts (overlapping storage), and fields
// outside the value domain (Guid) remain refused.
[TestFixture]
public sealed class StructPropertyReadLoweringTests
{
    private const string Types =
        "public struct Gen<T> { private T _v; public T F; public Gen(T v) { _v = v; F = v; V = v; N = 4; } "
        + "public T V { get; } public int N { get; } public int Computed => N + 1; } "
        + "public struct Unmodeled { public System.Guid Id; public int Q { get; } public Unmodeled(int q) { Q = q; } } "
        + "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] "
        + "public struct Seq { public System.Guid Id; public int Q { get; } public Seq(int q) { Q = q; } } "
        + "public struct Prim(int x) { public int AutoGet { get; } = x; public int Field = x; } "
        + "public readonly ref struct RoRef { private readonly int _x; public RoRef(int x) { _x = x; } public int AutoGet { get; } } "
        + "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)] "
        + "public struct Expl { [System.Runtime.InteropServices.FieldOffset(0)] public int F; "
        + "[System.Runtime.InteropServices.FieldOffset(0)] private float _f; }";

    // Construction of these structs is a separate gate; reads are admitted
    // on parameter and local-copy receivers, which pass the value through
    // opaquely and project only the named field.
    [TestCase("int Target(Gen<int> g) { var h = g; return h.N + h.F; }")]
    [TestCase("int Target(Seq s) { var t = s; return t.Q; }")]
    [TestCase("int Target(Unmodeled u) { var v = u; return v.Q; }")]
    [TestCase("int Target(Gen<int> g) => g.N;")]
    [TestCase("int Target(Gen<int> g) => g.F;")]
    [TestCase("string Target(Gen<string> g) => g.V;")]
    [TestCase("int Target(Prim p) => p.AutoGet;")]
    [TestCase("int Target(Prim p) => p.Field;")]
    [TestCase("int Target(Unmodeled u) => u.Q;")]
    [TestCase("int Target(Seq s) => s.Q;")]
    public void FieldAndAutoPropertyReadsOnUnmodeledSourceStructParametersLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);
        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, member + " :: " + lowering.Classification.Abstention);
    }

    // Neighbours that must stay refused: ref-like receivers cannot use the
    // opaque member cast, explicit layouts alias storage, Guid fields are
    // outside the value domain, and computed getters on generic receivers
    // still go through source-getter inlining rather than field projection.
    [TestCase("int Target(RoRef r) => r.AutoGet;")]
    [TestCase("int Target(Expl e) => e.F;")]
    [TestCase("int Target(Unmodeled u) => u.Id == default ? 0 : 1;")]
    [TestCase("int Target(Gen<int> g) => g.Computed;")]
    public void StackOnlyOverlappingAndOpaqueFieldReadsStayRefused(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);
        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.False, member);
    }
}
