using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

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
        var tree = CSharpSyntaxTree.ParseText(
            Shared + "\npublic static class C { " + members + " }",
            new CSharpParseOptions(LanguageVersion.Preview),
            cancellationToken: token
        );
        var compilation = CSharpCompilation.Create(
            "TypeInit",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );

        Assert.That(
            compilation.GetDiagnostics(token).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
            Is.Empty,
            name
        );
        Assert.That(TypeInitialization.Classify(compilation, compilation.GetTypeByMetadataName("C")!, token), Is.EqualTo(expected), name);
    }

    [TestCase(
        "class Page { public int Count; public Page() : this(2) {} private Page(int count) { Count = count; } }",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "class Page : Base { public int Count; public Page() : this(size: 2, id: 1) {} "
            + "private Page(int id, int size) : base(size) { Count = id; } }",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "class Page { public int Count; public Page() : this(Statics.Count++) {} private Page(int count) {} }",
        InitializationEffect.Effectful
    )]
    [TestCase(
        "class Page : Base { public int Count; public Page() : this(2) {} private Page(int size) : base(size) { Statics.Count = size; } }",
        InitializationEffect.Effectful
    )]
    [TestCase(
        "class Parent { static Parent() { Statics.Count++; } } "
            + "class Page : Parent { public int Count; public Page() : this(2) {} private Page(int size) {} }",
        InitializationEffect.Effectful
    )]
    [TestCase(
        "class Parent { public int Stamp = Statics.Count++; protected Parent() : this(2) {} private Parent(int size) {} } "
            + "class Page : Parent { public int Count; }",
        InitializationEffect.Effectful
    )]
    [TestCase(
        "class Parent { public virtual int Size { get; set; } protected Parent() : this(2) {} private Parent(int size) { Size = size; } } "
            + "class Page : Parent { public int Count; public override int Size { get => 0; set => Statics.Count = value; } }",
        InitializationEffect.Effectful
    )]
    public void DelegatedConstructionIncludesEveryInitializerAndBody(string declarations, InitializationEffect expected)
    {
        ArgumentNullException.ThrowIfNull(declarations);
        var token = TestContext.CurrentContext.CancellationToken;
        var (compilation, type) = Compile(declarations + " static readonly Page Default = new Page { Count = 3 };");

        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(TypeInitialization.Classify(compilation, type, token), Is.EqualTo(expected));
    }

    [TestCase(
        "class Page<T> { public readonly T Item; public readonly int Count; public Page(T item) : this(item, 1) {} "
            + "private Page(T item, int count) { Item = item; Count = count; } }",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "class Page<T> : Base { public readonly T Item; public Page(T item) : this(count: 2, item: item) {} "
            + "private Page(T item, int count) : base(count) { Item = item; } }",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "class Page<T> { public readonly T Item; public Page(T item) : this(item, Statics.Count++) {} "
            + "private Page(T item, int count) { Item = item; } }",
        InitializationEffect.Effectful
    )]
    public void GenericConstructorDelegationPreservesItsArgumentEffects(string declarations, InitializationEffect expected)
    {
        ArgumentNullException.ThrowIfNull(declarations);
        var token = TestContext.CurrentContext.CancellationToken;
        var (compilation, type) = Compile(declarations + " static readonly Page<int> Default = new Page<int>(7);");

        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(TypeInitialization.Classify(compilation, type, token), Is.EqualTo(expected));
    }

    [TestCase("static readonly object R = new object(); static C() { (R, _) = (new object(), 1); }")]
    [TestCase("static readonly object R = new object(); static C() { Set(ref R); } static void Set(ref object value) { }")]
    [TestCase("static readonly object R = new object(); static C() { ref object alias = ref R; alias = new object(); }")]
    public void AStaticItsInitializerMayOverwriteHoldsNoImmutableValue(string members)
    {
        var (compilation, type) = Compile(members);
        var field = type.GetMembers("R").OfType<IFieldSymbol>().Single();

        Assert.That(TypeInitialization.HoldsImmutableValue(compilation, field, TestContext.CurrentContext.CancellationToken), Is.False);
    }

    [TestCase("", true)]
    [TestCase("void M() { int x = 0; ref int y = ref x; }", false)]
    [TestCase("void M() { int x; int.TryParse(\"1\", out x); }", false)]
    public void AnAliasInTheConstructedTypeLeavesItsValueMutable(string member, bool immutable)
    {
        var (compilation, type) = Compile(
            "static readonly Box R = new Box(1);",
            "sealed class Box { private readonly int _v; public Box(int v) { _v = v; } " + member + " }"
        );
        var field = type.GetMembers("R").OfType<IFieldSymbol>().Single();

        Assert.That(
            TypeInitialization.HoldsImmutableValue(compilation, field, TestContext.CurrentContext.CancellationToken),
            Is.EqualTo(immutable)
        );
    }

    [Test]
    public void ASynchronizedInitializerLeavesAConstructedValueUnproven()
    {
        var (compilation, type) = Compile(
            "static readonly Box R = new Box(1); "
                + "[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] static C() { }",
            "sealed class Box { private readonly int _v; public Box(int v) { _v = v; } }"
        );
        var field = type.GetMembers("R").OfType<IFieldSymbol>().Single();

        Assert.That(TypeInitialization.HoldsImmutableValue(compilation, field, TestContext.CurrentContext.CancellationToken), Is.False);
    }

    [Test]
    public void ARecordConstructionDoesNotClaimAnImmutableStatic()
    {
        var (compilation, type) = Compile(
            "private static readonly Tag R = new Tag(1);",
            "sealed record Tag { private readonly int _v; public Tag(int v) { _v = v; } }"
        );
        var field = type.GetMembers("R").OfType<IFieldSymbol>().Single();

        Assert.That(TypeInitialization.HoldsImmutableValue(compilation, field, TestContext.CurrentContext.CancellationToken), Is.False);
    }

    [TestCase("[System.ThreadStatic] static int P { get; set; } static readonly int R; static C() { P = 1; R = 2; }")]
    [TestCase("struct A { public B Other; } struct B { public A Other; } static readonly System.Type R = typeof(A);")]
    [TestCase(
        "class Offsets { [System.Runtime.InteropServices.FieldOffset(0)] public int V; } static readonly System.Type R = typeof(Offsets);"
    )]
    [TestCase("class Uses : Base { public Uses() : base(missing) { } } static readonly Uses R = new Uses();")]
    public void ADeclarationCSharpRejectsIsClassifiedEffectful(string members)
    {
        var (compilation, type) = Compile(members);

        Assert.That(
            TypeInitialization.Classify(compilation, type, TestContext.CurrentContext.CancellationToken),
            Is.EqualTo(InitializationEffect.Effectful)
        );
    }

    [Test]
    public void ASourceDefinedStructLayoutAttributeHasNoRuntimeLayoutEffect()
    {
        var (compilation, type) = Compile(
            "static readonly System.Type R = typeof(Offsets);",
            "namespace System.Runtime.InteropServices { public sealed class StructLayoutAttribute : System.Attribute "
                + "{ public StructLayoutAttribute(int kind) { } public int Size { get; set; } } } "
                + "class Offsets { [System.Runtime.InteropServices.StructLayoutAttribute(1)] public int V; }"
        );

        Assert.That(
            TypeInitialization.Classify(compilation, type, TestContext.CurrentContext.CancellationToken),
            Is.EqualTo(InitializationEffect.FreshValues)
        );
    }

    [Test]
    public void ASourceMethodInTheReflectionNamespaceIsNotUntrackedStorage()
    {
        var (compilation, type) = Compile(
            "static readonly Box R = new Box(1);",
            "sealed class Box { private readonly int _v; public Box(int v) { _v = v; } "
                + "public int Probe() => System.Reflection.Helper.M(); } "
                + "namespace System.Reflection { public static class Helper { public static int M() => 1; } }"
        );
        var field = type.GetMembers("R").OfType<IFieldSymbol>().Single();

        Assert.That(
            TypeInitialization.HoldsImmutableValue(compilation, field, TestContext.CurrentContext.CancellationToken),
            Is.True
        );
    }

    [TestCase("static readonly string R = string.Empty;", "", true)]
    [TestCase("static readonly string R = System.Environment.NewLine;", "", true)]
    [TestCase("static readonly string R = default;", "", true)]
    [TestCase("static readonly object R = default;", "", true)]
    [TestCase("static readonly object R = 42;", "", true)]
    [TestCase("static readonly object R = new object();", "", true)]
    [TestCase(
        "private static readonly Outer R = new Outer(new Inner(1));",
        "sealed class Inner { private readonly int _v; public Inner(int v) { _v = v; } } "
            + "sealed class Outer { private readonly Inner _inner; public Outer(Inner inner) { _inner = inner; } }",
        true
    )]
    [TestCase(
        "private static readonly Box R = new Box(1);",
        "sealed class Box { private readonly object _v; public Box(object v) { _v = v; } }",
        true
    )]
    [TestCase(
        "private static readonly Box R = new Box(1);",
        "sealed class Box { private readonly object _v = 1; public Box(int ignored) { } }",
        true
    )]
    [TestCase("static readonly object R = new Mutable();", "struct Mutable { public int Value; }", false)]
    [TestCase("static readonly object R = System.Environment.ProcessorCount;", "", false)]
    [TestCase("static readonly System.Func<int, int> R = x => x + 1;", "", true)]
    [TestCase("static readonly System.Func<int> R = new Plain().GetHashCode;", "", false)]
    [TestCase("static readonly System.Func<int, int> R = Make(); static System.Func<int, int> Make() => x => x + 1;", "", false)]
    [TestCase("static readonly System.Threading.Tasks.Task R = System.Threading.Tasks.Task.CompletedTask;", "", false)]
    [TestCase("static readonly object R = System.Text.Encoding.UTF8;", "", false)]
    [TestCase(
        "private static readonly Outer R = new Outer(new Inner(1));",
        "sealed class Inner { private readonly int _v; public Inner(int v) { _v = v; } void M() { int x = 0; ref int y = ref x; } } "
            + "sealed class Outer { private readonly Inner _inner; public Outer(Inner inner) { _inner = inner; } }",
        false
    )]
    [TestCase(
        "private static readonly Outer R = new Outer(new Plain());",
        "sealed class Outer { private readonly object _v; public Outer(object v) { _v = v; } }",
        false
    )]
    [TestCase(
        "private static readonly Box R = new Box(new int[1]);",
        "sealed class Box { private readonly object _v; public Box(object v) { _v = v; } }",
        false
    )]
    [TestCase(
        "private static readonly Self R = new Self();",
        "sealed class Self { private readonly Self _next = new Self(); }",
        false
    )]
    [TestCase(
        "private static readonly SealedWithEvent R = new SealedWithEvent(1);",
        "public sealed class SealedWithEvent { private readonly int _x; public event System.Action? E; public SealedWithEvent(int x) => _x = x; }",
        false
    )]
    [TestCase(
        "private static readonly SealedImmutable R = new SealedImmutable(1);",
        "public sealed class SealedImmutable { private readonly int _x; public SealedImmutable(int x) => _x = x; }",
        true
    )]
    [TestCase(
        "private static readonly SealedWithStaticEvent R = new SealedWithStaticEvent(1);",
        "public sealed class SealedWithStaticEvent { private readonly int _x; public static event System.Action? S; public SealedWithStaticEvent(int x) => _x = x; }",
        true
    )]
    public void UnifiedValueEvaluationClassifiesImmutableStaticsSoundly(string members, string types, bool expected)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var (compilation, type) = Compile(members, types);
        CompilationAssert.NoErrors(compilation);
        var field = type.GetMembers("R").OfType<IFieldSymbol>().Single();

        Assert.That(TypeInitialization.HoldsImmutableValue(compilation, field, token), Is.EqualTo(expected));
    }

    private static (CSharpCompilation Compilation, INamedTypeSymbol Type) Compile(string members, string types = "")
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(
            Shared + "\n" + types + "\npublic static class C { " + members + " }",
            new CSharpParseOptions(LanguageVersion.Preview),
            cancellationToken: token
        );
        var compilation = CSharpCompilation.Create(
            "TypeInit",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
        return (compilation, compilation.GetTypeByMetadataName("C")!);
    }

    private static IEnumerable<TestCaseData> Cases()
    {
        yield return new TestCaseData("user-conversion", "static readonly Conv R = 5;", InitializationEffect.Effectful).SetName(
            "user-conversion"
        );
        yield return new TestCaseData(
            "ref-argument",
            "static readonly int R; static C() { int x = 0; Bump(ref x); R = x; } static void Bump(ref int v) { v++; }",
            InitializationEffect.Effectful
        ).SetName("ref-argument");
        yield return new TestCaseData(
            "address-of",
            "static unsafe readonly int R; static unsafe C() { int x = 0; int* p = &x; R = *p; }",
            InitializationEffect.Effectful
        ).SetName("address-of");
        yield return new TestCaseData(
            "increment-static",
            "static readonly int R; static C() { Statics.Count++; R = 1; }",
            InitializationEffect.Effectful
        ).SetName("increment-static");
        yield return new TestCaseData(
            "deconstruct-static",
            "static readonly int R; static C() { (Statics.Count, R) = (1, 2); }",
            InitializationEffect.Effectful
        ).SetName("deconstruct-static");
        yield return new TestCaseData(
            "tuple-static",
            "static readonly int R; static C() { (Statics.Count, _) = (1, 2); R = 3; }",
            InitializationEffect.Effectful
        ).SetName("tuple-static");
        yield return new TestCaseData(
            "ref-local-static",
            "static readonly int R; static C() { ref int r = ref Statics.Count; r = 5; R = 1; }",
            InitializationEffect.Effectful
        ).SetName("ref-local-static");
        yield return new TestCaseData(
            "property-write",
            "static readonly int R; static C() { Statics.Prop = 3; R = 1; }",
            InitializationEffect.Effectful
        ).SetName("property-write");
        yield return new TestCaseData("property-read", "static readonly int R = Statics.Prop;", InitializationEffect.Effectful).SetName(
            "property-read"
        );
        yield return new TestCaseData(
            "event-add",
            "static readonly int R; static C() { Statics.Fired += null; R = 1; }",
            InitializationEffect.Effectful
        ).SetName("event-add");
        yield return new TestCaseData(
            "event-field",
            "static event System.Action E; static readonly int R; static C() { E += null; R = 1; }",
            InitializationEffect.Effectful
        ).SetName("event-field");
        yield return new TestCaseData("extern-constructor", "static readonly Ext R = new Ext();", InitializationEffect.Effectful).SetName(
            "extern-constructor"
        );
        yield return new TestCaseData(
            "generic-static",
            "static readonly List<int> R = Generic<int>.Items;",
            InitializationEffect.FreshValues
        ).SetName("generic-static");
        yield return new TestCaseData(
            "generic-open",
            "static readonly Generic<string> R = new Generic<string>();",
            InitializationEffect.FreshValues
        ).SetName("generic-open");
        yield return new TestCaseData(
            "constrained-class",
            "static readonly Constrained<string> R = new Constrained<string>();",
            InitializationEffect.FreshValues
        ).SetName("constrained-class");
        yield return new TestCaseData(
            "constrained-unmanaged",
            "static readonly Unmanaged<int> R = new Unmanaged<int>();",
            InitializationEffect.FreshValues
        ).SetName("constrained-unmanaged");
        yield return new TestCaseData(
            "constrained-new",
            "static readonly NewConstrained<Plain> R = new NewConstrained<Plain>();",
            InitializationEffect.FreshValues
        ).SetName("constrained-new");
        yield return new TestCaseData(
            "struct-holder",
            "static readonly Holder R = new Holder();",
            InitializationEffect.None
        ).SetName("struct-holder");
        yield return new TestCaseData(
            "interface-instance",
            "static readonly IMarker R = new Marked();",
            InitializationEffect.FreshValues
        ).SetName("interface-instance");
        yield return new TestCaseData(
            "derived-base",
            "static readonly Derived R = new Derived();",
            InitializationEffect.FreshValues
        ).SetName("derived-base");
        yield return new TestCaseData(
            "static-property-store",
            "static int P { get; set; } static readonly int R; static C() { P = 1; R = 2; }",
            InitializationEffect.FreshValues
        ).SetName("static-property-store");
        yield return new TestCaseData(
            "local-store",
            "static readonly int R; static C() { int x = 0; x = 1; var a = new int[1]; a[0] = x; R = a[0]; }",
            InitializationEffect.FreshValues
        ).SetName("local-store");
        yield return new TestCaseData(
            "pointer-typeof",
            "static readonly System.Type R = typeof(int*[]);",
            InitializationEffect.Effectful
        ).SetName("pointer-typeof");
        yield return new TestCaseData(
            "constraint-not-met",
            "static readonly System.Type R = typeof(Constrained<string>);",
            InitializationEffect.Effectful
        ).SetName("constraint-not-met");
        yield return new TestCaseData(
            "constrained-interface",
            "interface IOnly<T> where T : class { } class Uses : IOnly<string> { } static readonly System.Type R = typeof(Uses);",
            InitializationEffect.Effectful
        ).SetName("constrained-interface");
        yield return new TestCaseData(
            "type-parameter-field",
            "class Of<T> where T : struct { public T Value; } static readonly System.Type R = typeof(Of<int>);",
            InitializationEffect.FreshValues
        ).SetName("type-parameter-field");
        yield return new TestCaseData(
            "synchronized-initializer",
            "static readonly int[] R; [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] static C() { R = new int[1]; }",
            InitializationEffect.FreshValues
        ).SetName("synchronized-initializer");
        yield return new TestCaseData(
            "ref-local-elsewhere",
            "static readonly int[] R = new int[1]; static void M() { int x = 0; ref int y = ref x; }",
            InitializationEffect.FreshValues
        ).SetName("ref-local-elsewhere");
        yield return new TestCaseData(
            "base-argument-effect",
            "class Two { public Two(int a, int b) { } } class Uses : Two { public Uses() : base(Statics.Prop, 1) { } } static readonly Uses R = new Uses();",
            InitializationEffect.Effectful
        ).SetName("base-argument-effect");
        yield return new TestCaseData(
            "too-many-fields",
            "class Big { "
                + string.Concat(Enumerable.Range(0, 4200).Select(static index => $"public int F{index};"))
                + " } static readonly Big R = new Big();",
            InitializationEffect.FreshValues
        ).SetName("too-many-fields");
        yield return new TestCaseData(
            "too-many-value-fields",
            "class Big { "
                + string.Concat(Enumerable.Range(0, 4200).Select(static index => $"public int F{index};"))
                + " } static readonly System.Type R = typeof(Big);",
            InitializationEffect.Effectful
        ).SetName("too-many-value-fields");
        yield return new TestCaseData(
            "mismatched-chain",
            "static readonly Mismatched R = new Mismatched();",
            InitializationEffect.FreshValues
        ).SetName("mismatched-chain");
        yield return new TestCaseData(
            "mismatched-chain-effectful",
            "class MismatchedEffect : Base { public MismatchedEffect() : this(Statics.Prop) { } public MismatchedEffect(int v) : base(v) { } } static readonly MismatchedEffect R = new MismatchedEffect();",
            InitializationEffect.Effectful
        ).SetName("mismatched-chain-effectful");
    }
}
