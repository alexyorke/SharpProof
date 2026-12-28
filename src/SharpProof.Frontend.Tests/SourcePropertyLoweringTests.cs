using System.Numerics;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// Source property getters and setters on beforefieldinit types, explicit
// static constructors, generic types, positional records, and sealed overrides.
[TestFixture]
public sealed class SourcePropertyLoweringTests
{
    private const string BeforeFieldInitDeclarations = """
        public static class Side { public static int Hits; public static int Touch() { Hits++; return 1; } }

        public class InitClass
        {
            private static readonly int s_token = Side.Touch();
            private int _count;
            private int _other;
            public int Auto { get; set; }
            public int Count { get => _count; set => _count = value; }
            public bool IsEmpty => _count == 0;
            public bool ViaHelper => ReadHelper() == 0;
            private int ReadHelper() => _count;
            public int ReadAuto => Auto;
            public int ReadsStaticField => s_token;
            public int ReadsStaticProp => StaticProp;
            public static int StaticProp => s_token;
            public static int StaticAuto { get; } = Side.Touch();
            public int ReadsStaticAuto => StaticAuto;
            public int CallsStaticMethod => StaticHelper();
            private static int StaticHelper() => s_token;
            public int ReadsNestedStatic => ViaStaticHelper();
            private int ViaStaticHelper() => s_token;
            public int Deep0 => Deep1;
            public int Deep1 => Deep2;
            public int Deep2 => Deep3;
            public int Deep3 => Deep4;
            public int Deep4 => Deep5;
            public int Deep5 => _count;
            public int Cyclic => Cyclic;
            public int WithWrite { get { Auto = 1; _other++; return _other; } }
            public int CompoundAuto { get { Auto += 1; return Auto; } }
            public int StaticEventRef { get { var h = Changed; return h == null ? 0 : 1; } }
            public static event System.Action? Changed;
            public int CreatesInitClass => new InitClass()._count;
            public int StaticMethodGroup { get { System.Func<int> f = StaticHelper; return f(); } }
            public int UsesBinaryOp => (this + this)._count;
            public static InitClass operator +(InitClass a, InitClass b) => a;
            public int UsesUnaryOp => (+this)._count;
            public static InitClass operator +(InitClass a) => a;
            public int UsesConversion => (int)this;
            public static explicit operator int(InitClass a) => a._count;
            public int UsesLambda { get { System.Func<int> f = () => _count; return f(); } }
            public int UsesLocalFn { get { int Local() => _count; return Local(); } }
            public int UsesCollectionExpr { get { int[] xs = [1, 2]; return xs.Length; } }
            public int UsesDynamic { get { dynamic d = this; return (int)d.Count; } }
            public int CallsExtern => Native();
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)]
            private extern int Native();
            public int UsesUnmodeledBody => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
            public int UnmodeledHelperProp => UnmodeledHelper();
            private int UnmodeledHelper() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
            public virtual int VirtProp => _count;
            public int ReadsVirtProp => VirtProp;
            public int CallsVirtMethod => GetHashCode();
            public int CallsSafeStatic => SafeClass.Pure();
            public int SetterWithUnmodeledBody { get => _count; set { _count = value; System.GC.KeepAlive(this); } }
        }

        public static class SafeClass
        {
            public static int Pure() => 42;
        }

        public readonly struct ModeledInitStruct
        {
            public static ModeledInitStruct Empty { get; } = new(Side.Touch());
            public int Value { get; }
            public bool IsZero => Value == 0;
            public bool IsNonZero => !IsZero;
            public ModeledInitStruct(int value) { Value = value; }
        }

        public struct MutableModeledInitStruct
        {
            public static MutableModeledInitStruct Default { get; } = new(Side.Touch());
            public int Value { get; set; }
            public MutableModeledInitStruct(int value) { Value = value; }
        }

        public interface IInner { int Count { get; } int Read(); }

        public readonly struct GenericInitStruct<T>
        {
            public static GenericInitStruct<T> Empty { get; } = new(null, Side.Touch());
            private readonly IInner? _inner;
            private readonly int _len;
            public GenericInitStruct(IInner? inner, int len) { _inner = inner; _len = len; }
            public int Count => _inner?.Count ?? _len;
            public int ReadInner => _inner?.Read() ?? _len;
            public bool IsEmpty => _len == 0;
            public int ReadsStatic => Empty._len;
        }

        public class ExplicitInitClass
        {
            static ExplicitInitClass() { Side.Touch(); }
            public static int Value { get; set; }
            public static int ReadOnlyValue { get; }
        }

        public readonly struct ExplicitInitGenericStruct<T>
        {
            static ExplicitInitGenericStruct() { Side.Touch(); }
            public int Value { get; }
            public int Computed => Value + 1;
        }

        public class GenericBox<T>
        {
            private T _item = default!;
            public T[] Items { get { System.GC.KeepAlive(this); return System.Array.Empty<T>(); } }
            public T Item { get => _item; set { _item = value; System.GC.KeepAlive(this); } }
        }

        public record PositionalRecord(long Version, int Count);

        public class BaseProp
        {
            protected int _x;
            public virtual int X { get => _x; set => _x = value; }
        }

        public sealed class SealedProp : BaseProp
        {
            public sealed override int X { get => _x + 1; set => _x = value * 2; }
            public void SetViaBase(int v) { base.X = v; }
        }
        """;

    [TestCase("int Target(InitClass c) => c.IsEmpty ? 1 : 0;", true)]
    [TestCase("int Target(InitClass c) => c.ViaHelper ? 1 : 0;", true)]
    [TestCase("int Target(InitClass c) => c.ReadAuto;", true)]
    [TestCase("int Target(InitClass c) { c.Count = 7; return c.Count; }", true)]
    [TestCase("int Target(InitClass c) => c.UsesUnmodeledBody;", true)]
    [TestCase("int Target(InitClass c) => c.UnmodeledHelperProp;", true)]
    [TestCase("int Target(InitClass c) => c.ReadsVirtProp;", true)]
    [TestCase("int Target(InitClass c) => c.CallsVirtMethod;", true)]
    [TestCase("int Target(InitClass c) => c.CallsSafeStatic;", true)]
    [TestCase("void Target(InitClass c) { c.SetterWithUnmodeledBody = 5; }", true)]
    [TestCase("int Target(InitClass c) => c.WithWrite;", true)]
    [TestCase("int Target(InitClass c) => c.CompoundAuto;", true)]
    [TestCase("int Target(ModeledInitStruct s) => s.Value;", true)]
    [TestCase("int Target(ModeledInitStruct s) => s.IsZero ? 1 : 0;", true)]
    [TestCase("int Target(ModeledInitStruct s) => s.IsNonZero ? 1 : 0;", true)]
    [TestCase("int Target(MutableModeledInitStruct s) { s.Value = 3; return s.Value; }", true)]
    [TestCase("int Target(GenericInitStruct<int> s) => s.Count + s.ReadInner + (s.IsEmpty ? 1 : 0);", true)]
    [TestCase("int Target() => ExplicitInitClass.Value + ExplicitInitClass.ReadOnlyValue;", true)]
    [TestCase("void Target(int x) { ExplicitInitClass.Value = x; }", true)]
    [TestCase("int Target(ExplicitInitGenericStruct<int> s) => s.Value + s.Computed;", true)]
    [TestCase("int[] Target(GenericBox<int> b) => b.Items;", true)]
    [TestCase("void Target(GenericBox<int> b) { b.Item = 5; }", true)]
    [TestCase("PositionalRecord Target(PositionalRecord r) => r with { Version = r.Version + 1 };", true)]
    [TestCase("int Target(SealedProp s) { s.X = 4; return s.X; }", true)]
    [TestCase("int Target(SealedProp s) { s.SetViaBase(4); return s.X; }", true)]
    // BeforeFieldInit properties that touch static state or disallowed shapes must stay refused.
    [TestCase("int Target(InitClass c) => c.ReadsStaticField;", false)]
    [TestCase("int Target(InitClass c) => c.ReadsStaticProp;", false)]
    [TestCase("int Target(InitClass c) => c.ReadsStaticAuto;", false)]
    [TestCase("int Target(InitClass c) => c.CallsStaticMethod;", false)]
    [TestCase("int Target(InitClass c) => c.ReadsNestedStatic;", false)]
    [TestCase("int Target(GenericInitStruct<int> s) => s.ReadsStatic;", false)]
    public void SourcePropertyAdmissionMatchesSoundnessRules(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, BeforeFieldInitDeclarations);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    // Exercise the unexpanded beforefieldinit static-free scan directly with refusesExpansion: true
    // so every operation kind and boundary (depth, cycle, extern, cache, writes, operators) is verified.
    [TestCase("int Target(InitClass c) => c.IsEmpty ? 1 : 0;", true)]
    [TestCase("int Target(InitClass c) => (c.IsEmpty ? 1 : 0) + (c.IsEmpty ? 2 : 0);", true)]
    [TestCase("int Target(InitClass c) => c.ViaHelper ? 1 : 0;", true)]
    [TestCase("int Target(InitClass c) => c.ReadAuto;", true)]
    [TestCase("int Target(InitClass c) => c.WithWrite;", true)]
    [TestCase("int Target(InitClass c) => c.CompoundAuto;", true)]
    [TestCase("int Target(InitClass c) => c.ReadsVirtProp;", true)]
    [TestCase("int Target(InitClass c) => c.CallsVirtMethod;", true)]
    [TestCase("int Target(InitClass c) => c.CallsSafeStatic;", true)]
    [TestCase("int Target(InitClass c) => c.ReadsStaticField;", false)]
    [TestCase("int Target(InitClass c) => c.ReadsStaticProp;", false)]
    [TestCase("int Target(InitClass c) => c.CallsStaticMethod;", false)]
    [TestCase("int Target(InitClass c) => c.StaticEventRef;", false)]
    [TestCase("int Target(InitClass c) => c.CreatesInitClass;", false)]
    [TestCase("int Target(InitClass c) => c.StaticMethodGroup;", false)]
    [TestCase("int Target(InitClass c) => c.UsesBinaryOp;", false)]
    [TestCase("int Target(InitClass c) => c.UsesUnaryOp;", false)]
    [TestCase("int Target(InitClass c) => c.UsesConversion;", false)]
    [TestCase("int Target(InitClass c) => c.UsesLambda;", false)]
    [TestCase("int Target(InitClass c) => c.UsesLocalFn;", false)]
    [TestCase("int Target(InitClass c) => c.UsesCollectionExpr;", false)]
    [TestCase("int Target(InitClass c) => c.UsesDynamic;", false)]
    [TestCase("int Target(InitClass c) => c.CallsExtern;", false)]
    [TestCase("int Target(InitClass c) => c.Deep0;", false)]
    [TestCase("int Target(InitClass c) => c.Cyclic;", false)]
    public void UnexpandedBeforeFieldInitScanRejectsAllStaticAccessShapes(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, BeforeFieldInitDeclarations);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        var session = TotalSourceCallSession.CreatePrepared(
            subject.Compilation,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true,
            refusesExpansion: true,
            unknownInitializerCalls: true
        );
        var lowered = new RoslynTotalProgramLowerer(context, TestContext.CurrentContext.CancellationToken, session).Lower(subject.Graph);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void SealedAndBasePropertySettersExecuteExactlyLikeCompiledCode()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target() { var s = new SealedProp(); s.X = 5; int a = s.X; s.SetViaBase(3); return a * 10 + s.X; }",
            BeforeFieldInitDeclarations
        );
        var expected = subject.Invoke([]);
        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var execution = subject.Execute(lowering, []);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(
            execution.ReturnValue!.IntegerNumericValue,
            Is.EqualTo(new BigInteger(System.Convert.ToInt32(expected, System.Globalization.CultureInfo.InvariantCulture)))
        );
    }

    private const string HeapStructDeclarations = """
        public struct Counter
        {
            public int Count;
            public int Next { get { Count++; return Count; } }
            public int Twice { get => Count * 2; }
        }

        public struct Named
        {
            public static readonly Named Empty = new Named();
            private string _value;
            public string Value { get { return _value != null ? _value : ""; } }
        }

        public struct Outer { public Counter Inner; }

        public class Holder
        {
            public Counter Counter;
            public Named Name = Named.Empty;
            public Outer Outer;
            public static Counter Shared;
            public string Title => Name.Value;
        }
        """;

    // A getter that is not readonly, on a struct a field or an element holds,
    // runs as an unknown call: an inlined body could not write `this` back.
    [TestCase("int Target(Holder h) => h.Counter.Next;", true)]
    [TestCase("int Target(Holder h) => h.Counter.Twice;", true)]
    [TestCase("string Target(Holder h) => h.Name.Value;", true)]
    [TestCase("int Target(Holder h) => h.Outer.Inner.Next;", true)]
    [TestCase("int Target() => Holder.Shared.Next;", true)]
    [TestCase("int Target(Counter[] all) => all[0].Next;", true)]
    public void MutatingGetterOnAStoredStructRunsAsAnUnknownCall(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, HeapStructDeclarations);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        var session = TotalSourceCallSession.CreatePrepared(
            subject.Compilation,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true,
            unknownInitializerCalls: true
        );
        var lowered = new RoslynTotalProgramLowerer(context, TestContext.CurrentContext.CancellationToken, session).Lower(subject.Graph);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }
}
