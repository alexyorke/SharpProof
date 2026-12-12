using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// Type initializers the classification decides, one per shape: a user conversion, a static written through a ref, an
// address, an increment or a deconstruction, a property or event of another type, a constructor without a body and a
// base chain it cannot follow are Effectful; generic and constrained types and a base constructor it can follow admit.
[TestFixture]
internal sealed class TypeInitializationCoverageTests
{
    private const string Shared = """
        using System.Collections.Generic;
        public struct Conv { public int V; public static implicit operator Conv(int v) { Conv c; c.V = v; return c; } }
        public class Plain { public int V = 3; }
        public class Ext { public extern Ext(); }
        public class Generic<T> { public T Value; public static readonly List<T> Items = new List<T>(); }
        public class Constrained<T> where T : class { public T Value; }
        public class Unmanaged<T> where T : unmanaged { public T Value; }
        public class NewConstrained<T> where T : new() { public T Value; }
        public struct Wide { public int A; }
        public struct Holder { public Wide W; }
        public interface IMarker { }
        public class Marked : IMarker { }
        public class Base { public int V; public Base(int v) { V = v; } }
        public class Derived : Base { public Derived() : base(1) { } }
        public class Mismatched : Base { public Mismatched() : this(2) { } public Mismatched(int v) : base(v) { } }
        public static class Statics { public static int Count; public static int Prop { get; set; } public static event System.Action Fired; public static int[] Table = new int[2]; }
        """;

    [TestCaseSource(nameof(Cases))]
    public void AnInitializerIsClassifiedAsTheRulesDecide(string name, string members, InitializationEffect expected)
    {
        ArgumentNullException.ThrowIfNull(name);
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(Shared + "\npublic static class C { " + members + " }", new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: token);
        var compilation = CSharpCompilation.Create("TypeInit", [tree], TestMetadataReferences.Platform, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        Assert.That(compilation.GetDiagnostics(token).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty, name);
        Assert.That(TypeInitialization.Classify(compilation, compilation.GetTypeByMetadataName("C")!, token), Is.EqualTo(expected), name);
    }

    private static IEnumerable<TestCaseData> Cases()
    {
        yield return new TestCaseData("user-conversion", "static readonly Conv R = 5;", InitializationEffect.Effectful).SetName("user-conversion");
        yield return new TestCaseData("ref-argument", "static readonly int R; static C() { int x = 0; Bump(ref x); R = x; } static void Bump(ref int v) { v++; }", InitializationEffect.Effectful).SetName("ref-argument");
        yield return new TestCaseData("address-of", "static unsafe readonly int R; static unsafe C() { int x = 0; int* p = &x; R = *p; }", InitializationEffect.Effectful).SetName("address-of");
        yield return new TestCaseData("increment-static", "static readonly int R; static C() { Statics.Count++; R = 1; }", InitializationEffect.Effectful).SetName("increment-static");
        yield return new TestCaseData("deconstruct-static", "static readonly int R; static C() { (Statics.Count, R) = (1, 2); }", InitializationEffect.Effectful).SetName("deconstruct-static");
        yield return new TestCaseData("tuple-static", "static readonly int R; static C() { (Statics.Count, _) = (1, 2); R = 3; }", InitializationEffect.Effectful).SetName("tuple-static");
        yield return new TestCaseData("ref-local-static", "static readonly int R; static C() { ref int r = ref Statics.Count; r = 5; R = 1; }", InitializationEffect.Effectful).SetName("ref-local-static");
        yield return new TestCaseData("property-write", "static readonly int R; static C() { Statics.Prop = 3; R = 1; }", InitializationEffect.Effectful).SetName("property-write");
        yield return new TestCaseData("property-read", "static readonly int R = Statics.Prop;", InitializationEffect.Effectful).SetName("property-read");
        yield return new TestCaseData("event-add", "static readonly int R; static C() { Statics.Fired += null; R = 1; }", InitializationEffect.Effectful).SetName("event-add");
        yield return new TestCaseData("event-field", "static event System.Action E; static readonly int R; static C() { E += null; R = 1; }", InitializationEffect.Effectful).SetName("event-field");
        yield return new TestCaseData("extern-constructor", "static readonly Ext R = new Ext();", InitializationEffect.Effectful).SetName("extern-constructor");
        yield return new TestCaseData("generic-static", "static readonly List<int> R = Generic<int>.Items;", InitializationEffect.FreshValues).SetName("generic-static");
        yield return new TestCaseData("generic-open", "static readonly Generic<string> R = new Generic<string>();", InitializationEffect.FreshValues).SetName("generic-open");
        yield return new TestCaseData("constrained-class", "static readonly Constrained<string> R = new Constrained<string>();", InitializationEffect.FreshValues).SetName("constrained-class");
        yield return new TestCaseData("constrained-unmanaged", "static readonly Unmanaged<int> R = new Unmanaged<int>();", InitializationEffect.FreshValues).SetName("constrained-unmanaged");
        yield return new TestCaseData("constrained-new", "static readonly NewConstrained<Plain> R = new NewConstrained<Plain>();", InitializationEffect.FreshValues).SetName("constrained-new");
        yield return new TestCaseData("struct-holder", "static readonly Holder R = new Holder();", InitializationEffect.FreshValues).SetName("struct-holder");
        yield return new TestCaseData("interface-instance", "static readonly IMarker R = new Marked();", InitializationEffect.FreshValues).SetName("interface-instance");
        yield return new TestCaseData("derived-base", "static readonly Derived R = new Derived();", InitializationEffect.FreshValues).SetName("derived-base");
        yield return new TestCaseData("mismatched-chain", "static readonly Mismatched R = new Mismatched();", InitializationEffect.Effectful).SetName("mismatched-chain");
    }
}
