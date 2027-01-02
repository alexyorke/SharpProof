using System.Collections.Immutable;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class BeforeFieldInitAndExplicitInitializerTests
{
    private const string SharedDeclarations = """
        public static class Side
        {
            public static int Hits;
            public static int Touch() { Hits++; return 1; }
        }

        public sealed class QueryBox
        {
            public QueryBox Where(System.Func<int, bool> predicate) => this;
            public QueryBox Select(System.Func<int, int> selector) => this;
        }

        public class BeforeInitBase
        {
            private static readonly int s_base = Side.Touch();
            public virtual int BaseProp => 1;
            public virtual int BaseStaticProp => s_base;
            public virtual int BaseVirt(ref int x) { x++; return x; }
        }

        public interface IRefReader
        {
            int Read(ref int x);
        }

        public class OuterWithInit
        {
            private static readonly int s_outer;
            static OuterWithInit() { s_outer = Side.Touch(); }
            public interface INestedRef { int Read(ref int x); }
            public delegate int NestedRefDel(ref int x);
            public virtual int VirtRef(ref int x) { x += s_outer; return x; }
        }

        public struct CompoundOpStruct
        {
            private static readonly int s_token = Side.Touch();
            public int Value;
            public static CompoundOpStruct operator +(CompoundOpStruct a, int b) => new() { Value = a.Value + b };
            public static CompoundOpStruct operator ++(CompoundOpStruct a) => new() { Value = a.Value + 1 };
        }

        public struct SafeEnumStruct
        {
            public int Current => 1;
            public bool MoveNext() => false;
            public SafeEnumStruct GetEnumerator() => this;
            public void Dispose() { }
        }

        public struct UnsafeEnumStruct
        {
            private static readonly int s_token = Side.Touch();
            public int Current => s_token;
            public bool MoveNext() => false;
            public UnsafeEnumStruct GetEnumerator() => this;
            public void Dispose() { }
        }

        public struct SafeAwaiter : System.Runtime.CompilerServices.INotifyCompletion
        {
            public bool IsCompleted => true;
            public int GetResult() => 1;
            public void OnCompleted(System.Action continuation) { }
            public SafeAwaiter GetAwaiter() => this;
        }

        public struct UnsafeAwaiter : System.Runtime.CompilerServices.INotifyCompletion
        {
            private static readonly int s_token = Side.Touch();
            public bool IsCompleted => s_token > 0;
            public int GetResult() => 1;
            public void OnCompleted(System.Action continuation) { }
            public UnsafeAwaiter GetAwaiter() => this;
        }

        public struct SafeDisposable : System.IDisposable
        {
            public void Dispose() { }
        }

        public struct UnsafeDisposable : System.IDisposable
        {
            private static readonly int s_token = Side.Touch();
            public void Dispose() { _ = s_token; }
        }

        public class SafeDeconstructable
        {
            public void Deconstruct(out int a, out int b) { a = 1; b = 2; }
        }

        public class UnsafeDeconstructable
        {
            private static readonly int s_token = Side.Touch();
            public void Deconstruct(out int a, out int b) { a = s_token; b = 2; }
        }

        public class SafeIndexerHost
        {
            public int Length => 3;
            public int this[int i] { get => i; set { } }
            public SafeIndexerHost Slice(int start, int length) => this;
        }

        public class UnsafeIndexerHost
        {
            private static readonly int s_token = Side.Touch();
            public int Length => s_token;
            public int this[int i] { get => i + s_token; set { _ = s_token; } }
            public UnsafeIndexerHost Slice(int start, int length) { _ = s_token; return this; }
        }

        public partial class BeforeInitClass : BeforeInitBase
        {
            private static readonly int s_token = Side.Touch();
            private int _count;
            private string? _text;
            private int _refSlot;
            public ref int RefProp => ref _refSlot;
            public string? NullableProp { get => _text; set { _text = value; } }
            public string? UnsafeSetterProp { get => _text; set { _text = value; _ = s_token; } }
            public event System.Action? FieldEvent;
            public event System.Action? CustomSafeEvent { add { _count++; } remove { _count--; } }
            public event System.Action? CustomUnsafeEvent { add { _ = s_token; } remove { _ = s_token; } }

            public int PlainMethod(int x) => _count + x;
            public int UnmodeledMethod() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
            public int CallsStaticField() => s_token;
            public int CallsBasePropSafe() => base.BaseProp;
            public int CallsBasePropUnsafe() => base.BaseStaticProp;
            public int CallsMethodGroupSafe() { System.Func<int> f = UnmodeledMethod; return f(); }
            public int CallsMethodGroupUnsafe() { System.Func<int> f = CallsStaticField; return f(); }
            public int UsesCompoundOperator(CompoundOpStruct s) { s += 1; return s.Value; }
            public int UsesIncrementOperator(CompoundOpStruct s) { s++; return s.Value; }
            public int UsesCoalesceSafe() { NullableProp ??= "x"; return 1; }
            public int UsesCoalesceUnsafe() { UnsafeSetterProp ??= "x"; return 1; }
            public int UsesRefPropWrite() { RefProp = 5; return _refSlot; }
            public int UsesFieldEvent(System.Action h) { FieldEvent += h; return 1; }
            public int UsesCustomSafeEvent(System.Action h) { CustomSafeEvent += h; return 1; }
            public int UsesCustomUnsafeEvent(System.Action h) { CustomUnsafeEvent += h; return 1; }
            public int UsesForEachSafe(SafeEnumStruct e) { int n = 0; foreach (var x in e) { n += x; } return n; }
            public int UsesForEachUnsafe(UnsafeEnumStruct e) { int n = 0; foreach (var x in e) { n += x; } return n; }
            public int UsesForEachArray(int[] a) { int n = 0; foreach (var x in a) { n += x; } return n; }
            public async System.Threading.Tasks.Task<int> UsesAwaitSafe(SafeAwaiter a) => await a;
            public async System.Threading.Tasks.Task<int> UsesAwaitUnsafe(UnsafeAwaiter a) => await a;
            public async System.Threading.Tasks.Task<int> DetachedSafeAsync() { await System.Threading.Tasks.Task.Yield(); return _count; }
            public async System.Threading.Tasks.Task<int> DetachedUnsafeAsync() { await System.Threading.Tasks.Task.Yield(); return s_token; }
            public int UsesUsingSafe(SafeDisposable d) { using (d) { return 1; } }
            public int UsesUsingUnsafe(UnsafeDisposable d) { using (d) { return 1; } }
            public int UsesUsingDeclSafe() { using var d = new SafeDisposable(); return 1; }
            public int UsesUsingDeclUnsafe(UnsafeDisposable d) { using var copy = d; return 1; }
            public int UsesUsingClass(System.IDisposable d) { using (d) { return 1; } }
            public int UsesPatternDeconstructSafe(SafeDeconstructable d) => d is (1, 2) ? 1 : 0;
            public int UsesPatternDeconstructUnsafe(UnsafeDeconstructable d) => d is (1, 2) ? 1 : 0;
            public int UsesTupleDeconstruct() { var (a, b) = (1, 2); return a + b; }
            public int UsesCustomDeconstruct(SafeDeconstructable d) { var (a, b) = d; return a + b; }
            public int UsesImplicitIndexerSafe(SafeIndexerHost h, string s, int[] a) => h[^1] + h[0..1].Length + s[0..1].Length + a[^1] + a[0..1].Length;
            public int UsesImplicitIndexerUnsafe(UnsafeIndexerHost h) => h[^1];
            public int UsesNewTypeParam<T>() where T : new() { var x = new T(); return x == null ? 0 : 1; }
            public int UsesQuery(QueryBox a) { var q = from x in a where x > 0 select x; return q == null ? 0 : 1; }
            public partial int PartialMethod(int x);
            public partial int PartialMethod(int x) => _count + x;
            public extern int ExternProp { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)] get; }
            public int CallsExternProp => ExternProp;
        }

        public readonly struct BeforeInitStruct
        {
            public static readonly int s_token = Side.Touch();
            public readonly int Value;
            public BeforeInitStruct(int value) { Value = value; }
            public int Compute(int x) => Value + x;
            public int UnmodeledCompute() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
            public int ReadStatic() => s_token;
            public int ReadValue() => Value + s_token;
            public int ReadMore(int x) => s_token + x;
            public int Maybe(bool flag) => flag ? s_token : 0;
            public int Computed() { Side.Touch(); return s_token; }
        }

        public struct UnmodeledBeforeInitStruct
        {
            public static readonly int s_token = Side.Touch();
            public string Text;
            public int Compute() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
            public int ReadStatic() => s_token;
        }

        public ref struct BeforeInitRefStruct
        {
            public static readonly int s_token = Side.Touch();
            public int Value;
            public int Compute() => Value + 1;
            public int ReadStatic() => s_token;
        }

        public class ExplicitInitType
        {
            static ExplicitInitType() { Side.Touch(); }
            public static int Counter;
            public static string? Text;
            public static volatile int VolatileFlag;
            public static event System.Action? OnTick;
            public static int ReadRef(ref int x) { x += 1; return x; }
            public static int ReadIn(in int x) => x;
            public static T[] MakeArray<T>(T x) => new[] { x };
            public static ref int RefReturn() => ref Counter;
            public static async System.Threading.Tasks.Task RunAsync() { await System.Threading.Tasks.Task.Yield(); }
            public static async System.Threading.Tasks.Task<int> RunValueAsync() { await System.Threading.Tasks.Task.Yield(); return 7; }
            public static async System.Threading.Tasks.ValueTask<int> RunValueTaskAsync() { await System.Threading.Tasks.Task.Yield(); return 9; }
            public static int Positive(int x) { SharpProof.Attributes.Contract.Requires(x > 0); return x; }
            public ExplicitInitType() { }
            public ExplicitInitType(int x) { Counter = x; }
            public ExplicitInitType(in int x, bool flag) { Counter = flag ? x : 0; }
            public ExplicitInitType(int x, string requiresTag) { SharpProof.Attributes.Contract.Requires(x > 0); }
        }

        public class ExplicitDerivedFromBeforeInit : BeforeInitBase
        {
            static ExplicitDerivedFromBeforeInit() { Side.Touch(); }
            public ExplicitDerivedFromBeforeInit() { }
        }

        public class SameVirtRef
        {
            private static readonly int s_token = Side.Touch();
            public virtual int Virt(ref int x) { x += s_token; return x; }
            public int CallWithStatic(int x) { _ = s_token; return Virt(ref x); }
        }

        public sealed class SafeBeforeInitBuilder
        {
            private static readonly int s_token = Side.Touch();
            public int Value { get; }
            public SafeBeforeInitBuilder(int value) { Value = value; }
            public SafeBeforeInitBuilder WithValue(int value) => value == Value ? this : new SafeBeforeInitBuilder(value);
        }

        public struct ExplicitInitStruct
        {
            static ExplicitInitStruct() { Side.Touch(); }
            public int Value;
            public ExplicitInitStruct(int v) { Value = v; }
            public int Compute() => Value + 1;
        }
        """;

    [Test]
    public void RuntimeControlBeforeFieldInitInstanceMethodsDoNotRunStaticConstructor()
    {
        const string source = """
            public static class Tracker { public static int ClassInit; public static int StructInit; }
            public class BeforeClass
            {
                private static readonly int s_token = Record();
                private static int Record() { Tracker.ClassInit++; return 42; }
                private readonly int _v;
                public BeforeClass(int v) { _v = v; }
                public int InstanceOnly(int x) => _v + x;
                public int TouchesStatic() => s_token;
            }
            public readonly struct BeforeStruct
            {
                private static readonly int s_token = Record();
                private static int Record() { Tracker.StructInit++; return 99; }
                private readonly int _v;
                public BeforeStruct(int v) { _v = v; }
                public int InstanceOnly(int x) => _v + x;
                public int TouchesStatic() => s_token;
            }
            public static class Runner
            {
                public static int RunInstanceOnly()
                {
                    var c = new BeforeClass(3);
                    var s = new BeforeStruct(4);
                    return c.InstanceOnly(1) + s.InstanceOnly(2);
                }
                public static int RunStaticAccess()
                {
                    var c = new BeforeClass(3);
                    var s = new BeforeStruct(4);
                    return c.TouchesStatic() + s.TouchesStatic();
                }
            }
            """;
        var token = TestContext.CurrentContext.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "BeforeFieldInitControl",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), cancellationToken: token)],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream, cancellationToken: token);

        Assert.That(emit.Success, Is.True, string.Join("\n", emit.Diagnostics));
        stream.Position = 0;
        var context = new AssemblyLoadContext("BeforeFieldInitControl", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(stream);
            var runner = assembly.GetType("Runner")!;
            var tracker = assembly.GetType("Tracker")!;
            Assert.That(runner.GetMethod("RunInstanceOnly")!.Invoke(null, null), Is.EqualTo(10));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tracker.GetField("ClassInit")!.GetValue(null), Is.Zero);
                Assert.That(tracker.GetField("StructInit")!.GetValue(null), Is.Zero);
            }
            Assert.That(runner.GetMethod("RunStaticAccess")!.Invoke(null, null), Is.EqualTo(141));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tracker.GetField("ClassInit")!.GetValue(null), Is.EqualTo(1));
                Assert.That(tracker.GetField("StructInit")!.GetValue(null), Is.EqualTo(1));
            }
        }
        finally
        {
            context.Unload();
        }
    }

    [TestCase("SafeBeforeInitBuilder Target(int[] a, SafeBeforeInitBuilder s, int x) { int n = a[0]; return s.WithValue(x + n); }", true)]
    [TestCase("int Target(BeforeInitClass c, int x) => c.PlainMethod(x);", true)]
    [TestCase("int Target(BeforeInitClass c) => c.UnmodeledMethod();", true)]
    [TestCase("int Target(BeforeInitClass c, int x) => c.PartialMethod(x);", true)]
    [TestCase("int Target(BeforeInitClass c) => c.CallsStaticField();", true)]
    [TestCase("int Target(BeforeInitClass c, int[] a) { int n = a[0]; return n + c.CallsStaticField(); }", true)]
    [TestCase("int Target(BeforeInitStruct s, int x) => s.Compute(x);", true)]
    [TestCase("int Target(BeforeInitStruct s) => s.UnmodeledCompute();", true)]
    [TestCase("int Target(BeforeInitStruct s) => s.ReadStatic();", true)]
    [TestCase("int Target(BeforeInitStruct s, int[] a) { int n = a[0]; return n + s.ReadStatic(); }", true)]
    [TestCase("int Target(BeforeInitStruct s, int[] a) { int n = a[0]; return n + s.ReadValue(); }", true)]
    [TestCase("int Target(BeforeInitStruct s, int[] a) { int n = a[0]; return n + s.ReadMore(n); }", true)]
    [TestCase("int Target(BeforeInitStruct s) { var copy = s; System.Console.WriteLine(); return copy.ReadStatic(); }", true)]
    [TestCase("int Target(BeforeInitStruct s, int[] a) => a[0] + s.ReadStatic() + s.ReadMore(1);", true)]
    [TestCase("int Target(BeforeInitStruct s, bool flag) { System.Console.WriteLine(); return flag ? s.ReadStatic() : 0; }", false)]
    [TestCase("int Target(BeforeInitStruct s, bool flag) { System.Console.WriteLine(); return s.Maybe(flag); }", false)]
    [TestCase("int Target(BeforeInitStruct s) { System.Console.WriteLine(); return s.Computed(); }", false)]
    [TestCase("int Target(BeforeInitStruct s) { try { System.Console.WriteLine(); return s.ReadStatic(); } catch { return 0; } }", false)]
    [TestCase("int Target(BeforeInitStruct s, int[] a) { System.Console.WriteLine(); return s.ReadMore(a[0]); }", false)]
    [TestCase("int Target(ref BeforeInitStruct s) { System.Console.WriteLine(); return s.ReadStatic(); }", false)]
    [TestCase("int Target(UnmodeledBeforeInitStruct s) => s.Compute();", true)]
    [TestCase("int Target(UnmodeledBeforeInitStruct s) => s.ReadStatic();", true)]
    [TestCase("int Target(UnmodeledBeforeInitStruct s, int[] a) { int n = a[0]; return n + s.ReadStatic(); }", true)]
    [TestCase("int Target(ref BeforeInitRefStruct s) => s.Compute();", true)]
    [TestCase("int Target(ref BeforeInitRefStruct s) => s.ReadStatic();", false)]
    [TestCase("System.Threading.Tasks.Task<int> Target(BeforeInitClass c) => c.DetachedSafeAsync();", true)]
    [TestCase("System.Threading.Tasks.Task<int> Target(BeforeInitClass c) => c.DetachedUnsafeAsync();", false)]
    [TestCase(
        "async System.Threading.Tasks.Task<int> Target(BeforeInitClass c) { try { return await c.DetachedSafeAsync(); } catch (System.Exception e) when (e != null) { return 0; } }",
        true
    )]
    [TestCase(
        "async System.Threading.Tasks.Task<int> Target(BeforeInitClass c) { try { return await c.DetachedUnsafeAsync(); } catch (System.Exception e) when (e != null) { return 0; } }",
        false
    )]
    [TestCase("int Target(OuterWithInit o, int x) => o.VirtRef(ref x);", true)]
    [TestCase("int Target(OuterWithInit.INestedRef r, int x) => r.Read(ref x);", true)]
    [TestCase("int Target(OuterWithInit.NestedRefDel d, int x) => d(ref x);", true)]
    [TestCase("int Target(BeforeInitBase b, int x) => b.BaseVirt(ref x);", false)]
    [TestCase("int Target(int x) => new SameVirtRef().CallWithStatic(x);", false)]
    public void BeforeFieldInitInstanceMethodsAndDispatchedRefsFollowSoundnessRules(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        var subject = LoweringOnlySubject.Create(member, SharedDeclarations);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
            AdmitsAsync = subject.Context.Target.IsAsync,
        };
        var lowered = LowerWithTaggedPreconditions(subject, context);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    // Callees tagged by name or parameter carry a precondition; every other callee is prepared as is.
    private static FrontendProgramLoweringResult LowerWithTaggedPreconditions(LoweringOnlySubject subject, TotalLoweringContext context)
    {
        return RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static callee =>
            {
                if (callee.Target.Name == "Positive" || callee.Target.Parameters.Any(static p => p.Name == "requiresTag"))
                {
                    callee.SourceCallPreconditions =
                    [
                        new(callee.Factory.Boolean(true), callee.Factory.Boolean(true), callee.Factory.CreateOperation("requires")),
                    ];
                }
                return true;
            },
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
    }

    [TestCase("int Target(Reader a, Reader b) => a.Read() + b.ReadMore(1);", true)]
    [TestCase("int Target(Reader a) => Reader.First + a.ReadMore(1);", true)]
    [TestCase("int Target(Reader a) => Reader.ReadStatic() + a.ReadMore(1);", true)]
    [TestCase("int Target(Reader a) => a.Read() + Reader.ReadStatic();", true)]
    [TestCase("int Target(Reader a) => a.ReadMore(1) + a.ReadMore(2);", true)]
    [TestCase("int Target(Reader a, Reader b) => b.ReadMore(a.Read());", true)]
    [TestCase("int Target(Reader a, bool choose) => (choose ? a.Read() : a.Select(false)) + a.ReadMore(1);", true)]
    [TestCase("int Target(Reader a, bool choose) => (choose ? a.Read() : 0) + a.ReadMore(1);", false)]
    [TestCase("int Target(Reader a, bool choose) => choose ? a.Read() : a.Select(false);", true)]
    [TestCase("int Target(Reader a) { int n = a.Read(); return a.ReadMore(n); }", true)]
    [TestCase("int Target(Reader a, int[] data) { _ = a.Read(); return a.ReadMore(data[0]); }", true)]
    [TestCase("int Target(Reader a, bool choose) => a.Select(choose) + a.ReadMore(1);", true)]
    [TestCase("int Target(Reader a, bool choose) => a.Maybe(choose) + a.ReadMore(1);", true)]
    [TestCase("int Target(Reader a, bool choose) { if (choose) _ = a.Read(); return a.ReadMore(1); }", false)]
    [TestCase("int Target(Reader a) { try { _ = a.Read(); } catch { } return a.ReadMore(1); }", false)]
    [TestCase("int Target(Reader a, int[] data) => a.ReadMore(data[0]);", false)]
    [TestCase("int Target(Reader a, int[] data) { _ = data[0]; return a.Read(); }", true)]
    [TestCase("int Target(Reader a) => a.VirtualRead() + a.ReadMore(1);", true)]
    [TestCase("int Target(Reader a) { Reader.Log(a.Read()); return a.ReadMore(1); }", false)]
    [TestCase("int Target(Reader a, Reader b) => a.Read<int>() + b.ReadMore<string>(1);", true)]
    [TestCase("int Target(Reader a) => a.ReadMore<int>(1) + a.ReadMore<string>(2);", true)]
    [TestCase("int Target(Reader<int> a, Reader<int> b) => a.Read<string>() + b.Read<object>();", true)]
    [TestCase("int Target(Reader<int> a, bool flag) => (flag ? a.Read<int>() : a.Read<string>()) + a.Read<object>();", true)]
    [TestCase("int Target(Reader<int> a, Reader<string> b) => a.Read<int>() + b.Read<int>();", false)]
    [TestCase("int Target(Reader<int> a) => a.ReadOther<string>() + a.Read<int>();", true)]
    [TestCase("int Target(Reader a, bool flag) => a.Maybe<int>(flag) + a.ReadMore<string>(1);", true)]
    [TestCase("int Target(Reader a, int[] data) => a.ReadMore<int>(data[0]) + a.Read<string>();", false)]
    public void InstanceStorageReadEstablishesInitializationForLaterCalls(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);
        const string declarations = """
            public class Reader
            {
                public static readonly int First = System.Console.Read();
                private static readonly int Second = System.Console.Read();
                public static int ReadStatic() => First;
                public int Read() => First;
                public int ReadMore(int x) => First + x;
                public int Read<T>() => First;
                public int ReadMore<T>(int x) => First + x;
                public int Maybe<T>(bool choose) => choose ? First : 0;
                public int Select(bool choose) => choose ? First : Second;
                public int Maybe(bool choose) => choose ? First : 0;
                public virtual int VirtualRead() => First;
                [System.Diagnostics.Conditional("ENABLE_LOG")]
                public static void Log(int value) { }
            }

            public class Reader<T>
            {
                public static readonly int First = System.Console.Read();
                public int Read<U>() => First;
                public int ReadOther<U>() => Reader<U>.First;
            }
            """;

        var subject = LoweringOnlySubject.Create(member, declarations, admitsUnknownCalls: true, combineTrees: true);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
            var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
            Assert.That(calls, Is.Not.Empty);
            Assert.That(calls.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
        }
    }

    [TestCase("int Target(int? value) { if (value.HasValue) return Local(value.Value); return Lookup.Read(); }", true)]
    [TestCase("int Target(System.DateTime? input) { if (input.HasValue) return Local(input.Value); return Lookup.Get().Read(); }", true)]
    [TestCase("int Target(int? value) => value.HasValue ? value.Value : Lookup.Read();", false)]
    [TestCase("int Target(int? value) => value.HasValue ? Lookup.Read() : 0;", false)]
    [TestCase("int Target(int? value, int[] data) { _ = data[0]; if (value.HasValue) return Local(value.Value); return Lookup.Read(); }", false)]
    [TestCase("int Target(int? value, int[] data) { if (value.HasValue) return Local(data[0]); return Lookup.Read(); }", false)]
    [TestCase("int Target(int?[] values) { if (values[0].HasValue) return Local(values[0].Value); return Lookup.Read(); }", false)]
    [TestCase("int Target(Box box) { if (box.Value.HasValue) return Local(box.Value.Value); return Lookup.Read(); }", false)]
    [TestCase("int Target(Fake value) { if (value.HasValue) return Local(1); return Lookup.Read(); }", false)]
    [TestCase("int Target(int? value) { if ((value).HasValue) return Local((value).Value); return Lookup.Read(); }", true)]
    [TestCase("int Target(int? value) { if (((value)).HasValue) return Local(value.Value); return Lookup.Read(); }", true)]
    [TestCase("int Target(int x) { if (((int?)x).HasValue) return Local(((int?)x).Value); return Lookup.Read(); }", true)]
    [TestCase("int Target(int first, int second) { if (((int?)first).HasValue) return Local(((int?)second).Value); return Lookup.Read(); }", false)]
    [TestCase("int Target(int x) { int? copy = x; if (((int?)copy).HasValue) return Local(((int?)copy).Value); return Lookup.Read(); }", false)]
    [TestCase("int Target(int? first, int? second) { if ((first).HasValue) return Local((second).Value); return Lookup.Read(); }", false)]
    [TestCase("int Target(int? value) { int? copy = value; if ((copy).HasValue) return Local((copy).Value); return Lookup.Read(); }", true)]
    [TestCase("int Target(int? value) { if (value.HasValue) _ = Lookup.Read(); return Lookup.Read(); }", false)]
    [TestCase("int Target(int? value) { try { return value.HasValue ? 0 : Lookup.Read(); } catch { return 0; } }", true)]
    [TestCase("int Target(int? value, int[] data) => value.HasValue ? 0 : Lookup.With(data[0]);", false)]
    // A local assigned exactly once from the by-value nullable parameter
    // carries that entry input: its HasValue guard covers the initializer
    // like the parameter's own. A reassignment or a computed sibling
    // argument keeps the refusal.
    [TestCase("int Target(int? value) { var v = value; if (v.HasValue) return Local(v.Value); return Lookup.Read(); }", true)]
    [TestCase("int Target(int? value) { var v = value; if (v.HasValue) return Local(value.Value); return Lookup.Read(); }", true)]
    [TestCase("int Target(int? value) { var v = value; if (v.HasValue) return LocalNullable(v); return Lookup.Read(); }", true)]
    [TestCase("int Target(int? value) { var v = value; if (((int?)v).HasValue) return Local(((int?)v).Value); return Lookup.Read(); }", true)]
    [TestCase("int Target(int? value, int? other) { var v = value; if (v.HasValue) return Local(other.Value); return Lookup.Read(); }", false)]
    [TestCase("int Target(int? value) { var v = value; value = null; if (v.HasValue) return Local(value.Value); return Lookup.Read(); }", false)]
    [TestCase("int Target(int? value) { var v = value; Clear(ref v); if (v.HasValue) return Local(value.Value); return Lookup.Read(); }", false)]
    [TestCase("int Target(int? value) { var v = value; v = 0; if (v.HasValue) return Local(v.Value); return Lookup.Read(); }", false)]
    [TestCase("int Target(int? value) { var v = value; if (v.HasValue) return Local(v.Value + 1); return Lookup.Read(); }", false)]
    public void StaticCallsAfterNullableGuardsRetainInitializerEffects(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);
        const string declarations = """
            public class Box { public int? Value; }
            public class Fake { public bool HasValue => System.Console.Read() > 0; }
            public interface IReader { int Read(); }
            public class Reader : IReader { public int Read() => 0; }
            public static class Lookup
            {
                private static readonly int Seed = System.Console.Read();
                public static int Read() => Seed;
                public static int With(int x) => Seed + x;
                public static IReader Get() => Seed == 0 ? null : new Reader();
            }
            """;

        var subject = LoweringOnlySubject.Create(
            member + " static int Local(int x) => x; static int Local(System.DateTime x) => 1;" +
                " static int LocalNullable(int? x) => x ?? 0; static void Clear(ref int? x) => x = 0;",
            declarations, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
            var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
            var initializer = calls.FirstOrDefault(instruction =>
                subject.Factory.GetString(subject.Factory.GetMemberInfo(instruction.Member).Name).Contains("Lookup", StringComparison.Ordinal) &&
                subject.Factory.GetOperationInfo(instruction.Operation).SourceSpan is { } span &&
                (subject.Source.Substring(span.Start, span.Length).EndsWith(".HasValue", StringComparison.Ordinal) ||
                    subject.Source.Substring(span.Start, span.Length) == "Seed" ||
                    subject.Source.Substring(span.Start, span.Length) == "Lookup.Read()"));
            Assert.That(initializer, Is.Not.Null, string.Join(" ; ", calls.Select(call =>
                subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) + "|" +
                (subject.Factory.GetOperationInfo(call.Operation).SourceSpan is { } s ? subject.Source.Substring(s.Start, s.Length) : "?"))));
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, initializer!.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            var selectedCalls = calls.Where(instruction => subject.Factory.GetOperationInfo(instruction.Operation).SourceSpan is { } span &&
                subject.Source.Substring(span.Start, span.Length) is "Lookup.Read()" or "Lookup.Get()").ToArray();
            Assert.That(selectedCalls, Is.Not.Empty);
            Assert.That(selectedCalls.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
        }
    }

    [TestCase("int Target(Parser p) { System.ArgumentNullException.ThrowIfNull(p); return p.Value; }", true)]
    [TestCase("int Target(Parser p) { System.ArgumentNullException.ThrowIfNull(p); return p.Cached.GetHashCode(); }", true)]
    [TestCase("int Target(Parser p, string text) { System.ArgumentNullException.ThrowIfNull(text); System.ArgumentNullException.ThrowIfNull(p); return p.Cached.GetHashCode(); }", true)]
    [TestCase("int Target(Parser p) => p is null ? 0 : p.Value;", true)]
    [TestCase("int Target(Parser p, bool flag) => flag ? p.Value : 0;", true)]
    [TestCase("int Target(Parser p, bool flag) { if (flag) _ = p.Value; return p.Value; }", false)]
    [TestCase("int Target(Parser p, int[] a) { int x = a[0]; System.ArgumentNullException.ThrowIfNull(p); return p.Value + x; }", false)]
    [TestCase("int Target(Parser p) { try { System.ArgumentNullException.ThrowIfNull(p); return p.Value; } catch { return 0; } }", false)]
    [TestCase("int Target(Parser[] p, bool flag) => flag ? p[0].Value : 0;", false)]
    [TestCase("int Target(Parser p, bool flag) { if (flag) _ = p.VirtualValue; return p.Value; }", false)]
    public void InstancePropertyReadsAfterArgumentGuardsPreserveTheInitializerBoundary(string member, bool admitted)
    {
        const string declarations = """
            public class Parser
            {
                private static readonly int Token = System.Console.Read();
                private object cache;
                public int Value => Token;
                public virtual int VirtualValue => Token;
                public object Cached => Ensure(ref cache, () => new object());
                private object Ensure(ref object field, System.Func<object> factory)
                {
                    lock (this) { return field ??= factory(); }
                }
            }
            """;
        var subject = LoweringOnlySubject.Create(member, declarations, admitsUnknownCalls: true, combineTrees: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (!admitted)
        { return; }
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>()
            .Any(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
        Assert.That(instructions.OfType<IrThrowInstruction>().Any(thrown => thrown.ExceptionKind == IrExceptionKind.Unknown), Is.True);
    }

    [TestCase("public readonly struct Key", "public readonly int Value;", "left.Value == right.Value", "public static Key Default { get; } = new Key();", true)]
    [TestCase("public readonly struct Key", "public readonly int Value;", "left.Value == right.Value && System.Console.Read() > 0", "public static Key Default { get; } = new Key();", false)]
    [TestCase("public struct Key", "public int Value;", "left.Value == right.Value", "public static Key Default { get; } = new Key();", false)]
    [TestCase("public readonly struct Key", "public readonly int Value;", "left.Value == right.Value", "public static Key Default { get; set; }", false)]
    public void OnlyValueComparisonsCanGuardAnInstanceGetter(string type, string field, string comparison, string property, bool admitted)
    {
        var declarations = $$"""
            {{type}}
            {
                {{field}}
                public static bool operator ==(Key left, Key right) => {{comparison}};
                public static bool operator !=(Key left, Key right) => !(left == right);
            }
            public sealed class Cache
            {
                private static readonly int Token = System.Console.Read();
                public int Value => Token;
            }
            """;
        var member = "int Target(Cache cache, Key key) { System.ArgumentNullException.ThrowIfNull(cache); "
            + "return key == Default ? cache.Value : 0; } " + property;
        var subject = LoweringOnlySubject.Create(member, declarations, admitsUnknownCalls: true, combineTrees: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.EqualTo(admitted));
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.EqualTo(!admitted));
    }

    [TestCase("int Target<T>(Allocator<T> source, long address) => source == null ? 0 : source.GetRecordSize(address).Item2;")]
    [TestCase("int Target<T>(Allocator<T> source, long address) { if (source == null) return 0; return source.GetRecordSize(address).Item2; }")]
    public void GuardedVirtualRecordSizeRetainsInitializerEffects(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        const string declarations = """
            public struct Record<T> { public T Value; }
            public abstract class BaseAllocator<T> { public abstract (int, int) GetRecordSize(long address); }
            public sealed class Allocator<T> : BaseAllocator<T>
            {
                private static readonly int recordSize = System.Runtime.CompilerServices.Unsafe.SizeOf<Record<T>>();
                public override (int, int) GetRecordSize(long address) => (recordSize, recordSize);
            }
            """;
        var subject = LoweringOnlySubject.Create(member, declarations, admitsUnknownCalls: true, combineTrees: true);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
    }

    [TestCase("int Target(Reader source, int index) { if (source == null) return 0; return source.Read(index); }", true)]
    [TestCase("int Target(Reader source, int index) => source == null ? 0 : source.Read(index);", true)]
    [TestCase("int Target(SealedReader source, int index) => source == null ? 0 : source.Read(index);", true)]
    [TestCase("int Target(OpenReader source, int index) => source == null ? 0 : source.Read(index);", false)]
    [TestCase("int Target(Reader source, int[] data) => source == null ? 0 : source.Read(data[0]);", false)]
    [TestCase("int Target(Reader source, int index) { System.Console.WriteLine(index); return source == null ? 0 : source.Read(index); }", false)]
    [TestCase("int Target(Reader source, int index) { try { return source == null ? 0 : source.Read(index); } catch { return 0; } }", false)]
    public void GuardedVirtualCallsRequireAnExactReceiver(string member, bool guarded)
    {
        ArgumentNullException.ThrowIfNull(member);
        const string declarations = """
            public abstract class BaseReader { public abstract int Read(int index); }
            public sealed class Reader : BaseReader
            {
                private static readonly int Seed = System.Console.Read();
                public override int Read(int index) { System.Console.WriteLine(index); return Seed + index; }
            }
            public class SealedReader : BaseReader
            {
                private static readonly int Seed = System.Console.Read();
                public sealed override int Read(int index) { System.Console.WriteLine(index); return Seed + index; }
            }
            public class OpenReader : BaseReader
            {
                private static readonly int Seed = System.Console.Read();
                public override int Read(int index) { System.Console.WriteLine(index); return Seed + index; }
            }
            """;

        var subject = LoweringOnlySubject.Create(member, declarations, admitsUnknownCalls: true, combineTrees: true);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.EqualTo(guarded));
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.EqualTo(!guarded));
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
            .Single(instruction => subject.Factory.GetOperationInfo(instruction.Operation).SourceSpan is { } span &&
                subject.Source.Substring(span.Start, span.Length).StartsWith("source.Read(", StringComparison.Ordinal));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("int Target(Zone zone, int value) { Guard.Check(zone, nameof(zone)); return zone.Strict(value); }", true)]
    [TestCase("int Target(Zone zone, int value) { Guard.Check(zone, nameof(zone)); return zone.Lenient(value); }", true)]
    [TestCase("int Target(Zone zone, int value) { System.ArgumentNullException.ThrowIfNull(zone); return zone.Strict(value); }", true)]
    [TestCase("int Target(Zone zone, int value) => zone == null ? 0 : zone.Strict(value);", true)]
    [TestCase("int Target(Zone zone, int value) => zone?.Guarded(value) ?? 0;", true)]
    [TestCase("int Target(Zone zone, int value) => zone?.Guarded(value) ?? zone.Guarded(value);", false)]
    [TestCase("int Target(Zone zone, int[] values) => zone?.Guarded(values[0]) ?? 0;", false)]
    [TestCase("int Target(Zone[] zones, int value) => zones[0]?.Guarded(value) ?? 0;", false)]
    [TestCase("int Target(Zone zone, int value) { Guard.Touch(zone); return zone?.Guarded(value) ?? 0; }", false)]
    [TestCase("int Target(Zone zone, int value) { try { return zone?.Guarded(value) ?? 0; } catch { return 0; } }", false)]
    [TestCase("int Target(Zone zone, int[] values) { Guard.Check(zone, nameof(zone)); return zone.Strict(values[0]); }", false)]
    [TestCase("int Target(Zone zone, int[] values) { int n = values[0]; Guard.Check(zone, nameof(zone)); return zone.Strict(n); }", false)]
    [TestCase("int Target(Zone zone, int value) { Guard.Touch(zone); return zone.Strict(value); }", false)]
    [TestCase("int Target(Zone zone, int value) { if (zone != null) _ = zone.Strict(value); return zone.Lenient(value); }", false)]
    [TestCase("int Target(Zone zone, int value) { try { Guard.Check(zone, nameof(zone)); return zone.Strict(value); } catch { return 0; } }", false)]
    public void InstanceCallsAfterEntryGuardsRetainInitializerEffects(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);
        const string declarations = """
            public static class Guard
            {
                public static T Check<T>(T value, string name) where T : class
                {
                    if (value is null) throw new System.ArgumentNullException(name);
                    return value;
                }
                public static void Touch(Zone zone) { System.Console.WriteLine(zone); }
            }
            public static class Resolvers
            {
                public static System.Func<int, int> Strict { get; } = Create();
                public static System.Func<int, int> Lenient { get; } = Create();
                private static System.Func<int, int> Create()
                {
                    int offset = System.Console.Read();
                    return value => value + offset;
                }
            }
            public class Zone
            {
                private static readonly int Seed = System.Console.Read();
                public int Strict(int value) => Resolve(value, Resolvers.Strict);
                public int Lenient(int value) => Resolve(value, Resolvers.Lenient);
                public int Guarded(int value) => value < 0 ? throw new System.ArgumentOutOfRangeException() : Resolve(value, Resolvers.Strict);
                private int Resolve(int value, System.Func<int, int> resolver) => resolver(value);
            }
            """;

        var subject = LoweringOnlySubject.Create(member, declarations, admitsUnknownCalls: true, combineTrees: true);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
            var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions)
                .OfType<IrCallInstruction>()
                .Single(instruction => subject.Factory.GetOperationInfo(instruction.Operation).SourceSpan is { } span &&
                    subject.Source.Substring(span.Start, span.Length) is "zone.Strict(value)" or "zone.Lenient(value)" or ".Guarded(value)");
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrThrowInstruction>()
                .Any(static instruction => instruction.ExceptionKind == IrExceptionKind.Unknown), Is.True);
        }
    }

    [TestCase("int Target(object source, bool choose) { Guard.Check(source); var pattern = Pattern.Shared; if (choose) pattern = pattern.WithTemplate(1); return pattern.Read(); }", true)]
    [TestCase("int Target(object source, bool choose) { Guard.Check(source); var pattern = Pattern.Shared; if (choose) pattern = pattern.WithTemplate(Pattern.Default); return pattern.Read(); }", true)]
    [TestCase("int Target(bool choose) { var pattern = Pattern.Shared; if (choose) pattern = pattern.WithTemplate(1); return pattern.Read(); }", true)]
    [TestCase("int Target(Pattern pattern, bool choose) { if (choose) _ = Pattern.Shared; return pattern.WithTemplate(1).Read(); }", false)]
    [TestCase("int Target(object source, Pattern pattern) { Guard.Check(source); _ = Pattern.Independent; return pattern.WithTemplate(1).Read(); }", false)]
    [TestCase("int Target(object source, Pattern pattern) { Guard.Check(source); _ = Pattern.Optional; return pattern.WithTemplate(1).Read(); }", false)]
    [TestCase("int Target(object source, Pattern pattern) { Guard.Check(source); _ = Pattern.Mutable; return pattern.WithTemplate(1).Read(); }", false)]
    [TestCase("int Target(Pattern pattern, int[] data) { int x = data[0]; _ = Pattern.Shared; return pattern.WithTemplate(x).Read(); }", false)]
    [TestCase("int Target(Pattern pattern) { try { _ = Pattern.Shared; } catch { } return pattern.WithTemplate(1).Read(); }", false)]
    public void CachedPatternCanEstablishTheOuterTypeInitializer(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);
        const string declarations = """
            public static class Guard
            {
                public static T Check<T>(T value) where T : class
                {
                    if (value is null) throw new System.ArgumentNullException(nameof(value));
                    return value;
                }
            }
            public sealed class Pattern
            {
                public static int Default { get; } = System.Console.Read();
                public static Pattern Shared => Cache.Shared;
                public static Pattern Independent => IndependentCache.Value;
                public static Pattern Optional => OptionalCache.Value;
                public static Pattern Mutable => MutableCache.Value;
                private static class Cache
                {
                    public static Pattern Shared { get; } = Make("shared");
                }
                private static class IndependentCache
                {
                    public static Pattern Value { get; } = new Pattern(1);
                }
                private static class OptionalCache
                {
                    public static Pattern Value { get; } = Maybe("optional");
                }
                private static class MutableCache
                {
                    public static Pattern Value { get; set; } = Make("mutable");
                }
                private static Pattern Make(string text) => Create(text, Default);
                private static Pattern Maybe(string text) => System.Console.Read() == 0 ? new Pattern(1) : Create(text, Default);
                private static Pattern Create(string text, int value) => new Pattern(value == Default ? 1 : value);
                private readonly int _value;
                private Pattern(int value) { _value = value; }
                public Pattern WithTemplate(int value) => Create("other", value);
                public int Read() => _value;
            }
            """;

        var subject = LoweringOnlySubject.Create(member, declarations, admitsUnknownCalls: true, combineTrees: true);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
        }
    }

    [TestCase("var result = Lookup.Read(Key(text), culture); return result;", true)]
    [TestCase("var result = Lookup.Read(Key(text), culture); if (result == 0) throw new System.ArgumentException(text); return result;", true)]
    [TestCase("return Lookup.Read(Key(text), culture);", true)]
    [TestCase("return Lookup.Read(Key(text, count), culture);", true)]
    [TestCase("return Lookup.Read(other.Key(text), culture);", false)]
    [TestCase("return Lookup.Read(Key(text), mutable);", false)]
    [TestCase("return Lookup.Read(Key(text), other.culture);", false)]
    [TestCase("return Lookup.Read(Key(text), input[0]);", false)]
    [TestCase("return Lookup.Read(Key(input[0]), culture);", false)]
    [TestCase("return Lookup.Read(Plain(text), culture);", false)]
    [TestCase("_ = input[0]; return Lookup.Read(Key(text), culture);", false)]
    [TestCase("try { return Lookup.Read(Key(text), culture); } catch { return 0; }", true)]
    [TestCase("if (count == 0) return 0; return Lookup.Read(Key(text), culture);", false)]
    public async Task StaticLookupAfterVirtualDispatchPreservesInitializerAndCallOrder(string body, bool admitted)
    {
        var source = $$"""
            public static class Lookup
            {
                private static readonly int seed = System.Console.Read();
                public static int Read(string key, string culture) => seed + key.Length;
            }
            public class Reader
            {
                private readonly string culture = "default";
                private string mutable = "current";
                protected virtual string Key(string text) => text;
                protected virtual string Key(string text, int count) => text;
                private string Plain(string text) => text;
                public int Target(string text, int count, string[] input, Reader other) { {{body}} }
            }
            """;
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create("VirtualArgument", [tree], TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(token)).DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>()
            .Single(static method => method.Identifier.ValueText == "Target");
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax, token)!)
        {
            AdmitsUnknownInitializerCalls = true,
        };
        context.ModelReceiver();
        var graph = Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph.Create(syntax, model, token)!;
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
            var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
            var names = calls.Select(call => context.Factory.GetString(context.Factory.GetMemberInfo(call.Member).Name)).ToArray();
            Assert.That(names.Length, Is.AnyOf(3, 2));
            if (names.Length == 3)
            {
                Assert.That(names[0], Does.Contain("Lookup"));
                Assert.That(names[1], Does.Contain("Key"));
                Assert.That(names[2], Does.Contain("Read"));
            }
            else
            {
                // The initializer is taken at the storage access inside the
                // expanded call, after the virtual argument evaluation.
                Assert.That(names[0], Does.Contain("Key"));
                Assert.That(names[1], Does.Contain("Lookup"));
            }
            Assert.That(calls.All(call => IrOpaqueCallSite.Effects(context.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
        }
    }

    [TestCase("if (string.IsNullOrEmpty(text)) text = fallback; return Lookup.Resolve(text);", true)]
    [TestCase("if (text is null) text = fallback; return Lookup.Resolve(text);", true)]
    [TestCase("if (text is null) return 0; return Lookup.Resolve(text);", false)]
    [TestCase("if (text is null) return Lookup.Resolve(text); return 0;", false)]
    [TestCase("if (string.IsNullOrEmpty(text)) text = mutable; return Lookup.Resolve(text);", false)]
    [TestCase("if (string.IsNullOrEmpty(text)) text = other.fallback; return Lookup.Resolve(text);", false)]
    [TestCase("if (IsNullOrEmpty(text)) text = fallback; return Lookup.Resolve(text);", false)]
    [TestCase("if (string.IsNullOrEmpty(text)) mutable = fallback; return Lookup.Resolve(text);", false)]
    [TestCase("if (string.IsNullOrEmpty(text)) text = fallback; try { return Lookup.Resolve(text); } catch { return 0; }", true)]
    public async Task GuardedStaticCallsKeepInitializerEffectsAfterSelectingAnEntryValue(string body, bool admitted)
    {
        var source = $$"""
            public static class Lookup
            {
                private static readonly int seed = System.Console.Read();
                public static int Resolve(string text) => text is null ? throw new System.ArgumentNullException() : seed;
            }
            public sealed class Reader
            {
                private readonly string fallback = "default";
                private string mutable = "";
                private static bool IsNullOrEmpty(string text) { System.Console.WriteLine(); return text == null; }
                public int Target(string text, Reader other) { {{body}} }
            }
            """;
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create("GuardedStaticCall", [tree], TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(token)).DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>()
            .Single(static method => method.Identifier.ValueText == "Target");
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax, token)!)
        {
            AdmitsUnknownInitializerCalls = true,
        };
        context.ModelReceiver();
        var graph = Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph.Create(syntax, model, token)!;
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
            var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
            var call = instructions.OfType<IrCallInstruction>()
                .Single(instruction => context.Factory.GetOperationInfo(instruction.Operation).SourceSpan is { } span &&
                    source.Substring(span.Start, span.Length) == "Lookup.Resolve(text)");
            Assert.That(IrOpaqueCallSite.Effects(context.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(instructions.OfType<IrThrowInstruction>().Any(thrown => thrown.ExceptionKind == IrExceptionKind.Unknown), Is.True);
        }
    }

    private const string StaticDeclarations = """
        public static class Side { public static int Hits; public static int Touch() { Hits++; return 1; } }

        public static class StaticHelpers
        {
            private static readonly int s_token = Side.Touch();
            public static int Mutable = Side.Touch();
            public static int Auto { get; set; }
            public static int Plain(int x) => x;
            public static void ThrowIfNull(object value) { if (value == null) { throw new System.ArgumentNullException(nameof(value)); } }
            public static int Guarded(int x) { SharpProof.Attributes.Contract.Requires(x > 0); return x; }
            public static int Extension(this string value) => value.Length;
            public static int Count(params int[] values) => values.Length;
            public static int ReadsField() => s_token;
            public static int ReadsField<T>() => s_token;
            public static int Add(int left, int right) => left + right;
            public static int Sum<T>(int value) => Add(value, s_token);
            public static int Choose<T>(int value, bool flag) => flag ? Add(value, s_token) : Add(value, Mutable);
            public static int ObserveFirst<T>() => Add(System.Console.Read(), s_token);
            public static int Resolve(System.Globalization.CultureInfo culture) => s_token;
            public static int WritesField() { Mutable = 2; return 1; }
            public static int ReadsAuto() => Auto;
            public static int CallsSameType(int x) => Plain(x);
            public static int CallsAcrossTypes(int x) => NestedHelpers.Second(x);
            public static int CallsViaFieldReader() => ReadsField();
            public static int CallsExplicit() => ExplicitHelpers.Read();
            public static int Repeats(int x) => x == 0 ? x : Repeats(x - 1);
            public static int ReadsProperty => 1;
            public static int ReadsStorage => s_token + 1;
            public static int FreeGetter { get { return 42; } }
        }

        public static class NestedHelpers
        {
            private static readonly int s_token = Side.Touch();
            public static int Value = Side.Touch();
            public static int Second(int x) => StaticHelpers.Plain(x);
        }

        public static class Generic<T>
        {
            public static int Value = Side.Touch();
            public static int Read() => Value;
            public static int Read<U>() => Value;
            public static int MaybeRead<U>(bool flag) => flag ? Value : 0;
            public static int Checked<U>(int value)
            {
                if (value < 0) throw new System.ArgumentOutOfRangeException(nameof(value));
                return Value;
            }
            public static int Conditional<U>(int value) => value >= 0 ? Value : throw new System.ArgumentOutOfRangeException();
            public static int EarlyReturn<U>(int value) { if (value < 0) return 0; return Value; }
            public static int ObservingGuard<U>() => System.Console.Read() < 0 ? throw new System.ArgumentOutOfRangeException() : Value;
            public static int ObservingThrow<U>(int value) => value < 0 ? throw new System.ArgumentNullException(System.Console.ReadLine()) : Value;
            public static int ReadOther<U>() => Generic<U>.Value;
        }

        public sealed partial class Factory
        {
            private static readonly int s_token = Side.Touch();
            public int Number;
            public static Factory Create(int x) => new Factory { Number = x };
            public static Factory ReadStatic() => new Factory { Number = s_token };
        }

        public sealed partial class Factory { public string Text; }

        public sealed partial class Initializer
        {
            private static readonly int s_token = Side.Touch();
            public static Initializer Create() => new Initializer();
        }
        public sealed partial class Initializer { public int Number = s_token; }

        public sealed class ExplicitConstruction
        {
            private static readonly int s_token = Side.Touch();
            private ExplicitConstruction() { System.Console.WriteLine(s_token); }
            public static ExplicitConstruction Create() => new ExplicitConstruction();
        }

        public sealed class SafeExplicitConstruction
        {
            private static readonly int s_token = Side.Touch();
            public int Value { get; }
            public SafeExplicitConstruction(int value) { Value = value; }
            public SafeExplicitConstruction WithValue(int value) => value == Value ? this : new SafeExplicitConstruction(value);
            public static SafeExplicitConstruction Create(int value) => new SafeExplicitConstruction(value);
        }

        public static class ExplicitHelpers
        {
            static ExplicitHelpers() { Side.Touch(); }
            public static int Read() => 4;
        }

        public class Enclosing
        {
            static Enclosing() { Side.Touch(); }
            public static class Nested
            {
                private static readonly int s_token = Side.Touch();
                public static int Plain(int x) => x;
            }
        }
        """;

    [TestCase("int Target() => StaticHelpers.ReadsField() + StaticHelpers.ReadsField();")]
    [TestCase("int Target(int[] a) { int first = StaticHelpers.ReadsField(); return a[0] + StaticHelpers.ReadsField() + first; }")]
    [TestCase("int Target(bool flag) { int first = StaticHelpers.Mutable; return flag ? StaticHelpers.ReadsField() : first; }")]
    [TestCase("int Target() { int first = StaticHelpers.Mutable; try { return StaticHelpers.ReadsField(); } catch { return first; } }")]
    [TestCase("int Target() => StaticHelpers.ReadsField<int>() + StaticHelpers.ReadsField<string>();")]
    [TestCase("int Target() => Generic<int>.Read<string>() + Generic<int>.Read<object>();")]
    [TestCase("int Target(int value) => Generic<int>.Checked<string>(value) + Generic<int>.Checked<int>(value);", 2, 2)]
    [TestCase("int Target(int value) => Generic<int>.Conditional<string>(value) + Generic<int>.Read<int>();", 2, 1)]
    [TestCase("int Target(int[] a) { int first = Generic<int>.Read<string>(); return a[0] + Generic<int>.Read<int>() + first; }")]
    [TestCase("int Target(bool flag) => (flag ? Generic<int>.Read<int>() : Generic<int>.Read<string>()) + Generic<int>.Read<object>();", 3)]
    [TestCase("int Target(int n) => StaticHelpers.Sum<int>(n) + StaticHelpers.ReadsField<string>();")]
    [TestCase("int Target(int n, bool flag) => StaticHelpers.Choose<int>(n, flag) + StaticHelpers.ReadsField<string>();", 3)]
    public void ALeadingStorageReadCoversLaterStaticCalls(string member, int expectedReads = 2, int expectedGuardThrows = 0)
    {
        ArgumentNullException.ThrowIfNull(member);

        var subject = LoweringOnlySubject.Create(member, StaticDeclarations);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = true };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph, context, static _ => true, null, TestContext.CurrentContext.CancellationToken, opaqueCalls: true
        );
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var calls = instructions.OfType<IrCallInstruction>().ToArray();
        var reads = instructions.OfType<IrHavocInstruction>()
            .Where(read => IrOperationSites.ReadsStaticField(subject.Factory, read.Operation)).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
            // Each guard can initialize the framework exception on its throw path.
            Assert.That(calls, Has.Length.EqualTo(1 + expectedGuardThrows));
            Assert.That(instructions.OfType<IrThrowInstruction>()
                .Count(static instruction => instruction.ExceptionKind == IrExceptionKind.Explicit), Is.EqualTo(expectedGuardThrows));
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, calls[0].Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(reads, Has.Length.EqualTo(expectedReads));
            Assert.That(reads.All(read => read.Id.Value > calls[0].Id.Value), Is.True);
        }
    }

    [TestCase("int Target(bool flag) { if (flag) _ = StaticHelpers.Mutable; return StaticHelpers.ReadsField(); }", false)]
    [TestCase("int Target() { try { _ = StaticHelpers.Mutable; } catch { } return StaticHelpers.ReadsField(); }", false)]
    [TestCase("int Target(int[] a) { _ = a[0]; _ = StaticHelpers.Mutable; return StaticHelpers.ReadsField(); }", true)]
    [TestCase("int Target() { _ = NestedHelpers.Value; return StaticHelpers.ReadsField(); }", true)]
    [TestCase("int Target() { _ = StaticHelpers.Plain(1); return StaticHelpers.ReadsField(); }", true)]
    [TestCase("int Target() { _ = Generic<int>.Value; return Generic<string>.Read(); }", false)]
    [TestCase("int Target() => Generic<int>.Read<int>() + Generic<int>.Read<string>();", true)]
    [TestCase("int Target() => Generic<int>.Read<int>() + Generic<string>.Read<int>();", false)]
    [TestCase("int Target(bool flag) => (flag ? Generic<int>.Read<int>() : Generic<string>.Read<int>()) + Generic<int>.Read<int>();", false)]
    [TestCase("int Target(bool flag) => Generic<int>.MaybeRead<int>(flag) + Generic<int>.Read<string>();", true)]
    [TestCase("int Target(int value) => Generic<int>.EarlyReturn<string>(value) + Generic<int>.Read<int>();", true)]
    [TestCase("int Target() => Generic<int>.ObservingGuard<string>() + Generic<int>.Read<int>();", true)]
    [TestCase("int Target(int value) => Generic<int>.ObservingThrow<string>(value) + Generic<int>.Read<int>();", true)]
    [TestCase("int Target(int value) => Generic<int>.Checked<string>(value) + Generic<string>.Read<int>();", false)]
    [TestCase("int Target() => Generic<int>.ReadOther<string>() + Generic<int>.Read<string>();", true)]
    [TestCase("int Target() => StaticHelpers.ObserveFirst<int>() + StaticHelpers.ReadsField<string>();", true)]
    [TestCase("int Target(int[] a) => a[0] + Generic<int>.Read<string>();", true)]
    [TestCase("int Target() { _ = Generic<int>.Value; return Generic<int>.Read(); }", true)]
    [TestCase("int Target(int x) => StaticHelpers.Plain(x);", true)]
    [TestCase("void Target(object o) => StaticHelpers.ThrowIfNull(o);", true)]
    [TestCase("int Target(int x) => StaticHelpers.Guarded(x);", true)]
    [TestCase("int Target(string s) => s.Extension();", true)]
    [TestCase("int Target(int x) => StaticHelpers.Count(x, 2);", true)]
    [TestCase("int Target() => StaticHelpers.ReadsField();", true)]
    [TestCase("int Target(System.IFormatProvider p) => StaticHelpers.Resolve(p as System.Globalization.CultureInfo);", true)]
    [TestCase("int Target(System.IFormatProvider p) => StaticHelpers.Resolve((System.Globalization.CultureInfo)p);", false)]
    [TestCase("int Target(System.IFormatProvider[] a) => StaticHelpers.Resolve(a[0] as System.Globalization.CultureInfo);", true)]
    [TestCase("int Target(int[] a) { int n = a[0]; return n + StaticHelpers.WritesField(); }", true)]
    [TestCase("int Target(int[] a) { int n = a[0]; return n + StaticHelpers.ReadsAuto(); }", true)]
    [TestCase("int Target() => StaticHelpers.WritesField();", true)]
    [TestCase("int Target() => StaticHelpers.ReadsAuto();", true)]
    [TestCase("int Target() => StaticHelpers.Auto;", true)]
    [TestCase("int Target() => StaticHelpers.ReadsProperty;", true)]
    [TestCase("int Target() => StaticHelpers.FreeGetter;", true)]
    [TestCase("int Target() => StaticHelpers.ReadsStorage;", true)]
    [TestCase("int Target() { System.Console.WriteLine(); return StaticHelpers.ReadsStorage; }", true)]
    [TestCase("int Target(int x) => StaticHelpers.CallsSameType(x);", true)]
    [TestCase("int Target(int x) => StaticHelpers.CallsAcrossTypes(x);", true)]
    [TestCase("Factory Target(int x) => Factory.Create(x);", true)]
    [TestCase("Factory Target(int[] a) { _ = a[0]; return Factory.ReadStatic(); }", true)]
    [TestCase("Initializer Target(int[] a) { _ = a[0]; return Initializer.Create(); }", true)]
    [TestCase("ExplicitConstruction Target(int[] a) { _ = a[0]; return ExplicitConstruction.Create(); }", true)]
    [TestCase("SafeExplicitConstruction Target(int[] a, int x) { int n = a[0]; return SafeExplicitConstruction.Create(x + n); }", true)]
    [TestCase("int Target(int[] a) { int n = a[0]; return n + StaticHelpers.CallsViaFieldReader(); }", true)]
    [TestCase("int Target(int[] a) { int n = a[0]; return n + StaticHelpers.CallsExplicit(); }", true)]
    [TestCase("int Target(int[] a, int x) { int n = a[0]; return n + StaticHelpers.Repeats(x); }", true)]
    [TestCase("int Target() => StaticHelpers.CallsViaFieldReader();", true)]
    [TestCase("int Target() => StaticHelpers.CallsExplicit();", true)]
    [TestCase("int Target(int x) => StaticHelpers.Repeats(x);", true)]
    [TestCase("int Target(int x) { int y = StaticHelpers.WritesField(); if (y < 0) throw new System.InvalidOperationException(); return y + x; }", true)]
    [TestCase("int Target(int x) => Enclosing.Nested.Plain(x);", false)]
    public void BeforeFieldInitStaticMethodsLowerWhenTheyReachNoStaticState(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        foreach (var admitUnknownInitializers in new[] { true, false })
        {
            var subject = LoweringOnlySubject.Create(member, StaticDeclarations);
            var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
            {
                AdmitsUnknownInitializerCalls = admitUnknownInitializers,
            };
            var lowered = RoslynProgramLowering.LowerCandidate(
                subject.Graph,
                context,
                static _ => true,
                null,
                TestContext.CurrentContext.CancellationToken,
                opaqueCalls: true
            );
            Assert.That(lowered.IsExact, Is.EqualTo(admitted && admitUnknownInitializers), lowered.Classification.Abstention.ToString());
            if (lowered.IsExact)
            {
                Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
            }
        }
    }

    [TestCase("new Item()", true)]
    [TestCase("new Item(5)", true)]
    [TestCase("new Item(true)", false)]
    [TestCase("new Child()", false)]
    [TestCase("new Item { Value = 2 }", true, 1)]
    [TestCase("new Item(System.Environment.TickCount)", false)]
    [TestCase("System.Environment.TickCount == 0 ? null : new Item()", false)]
    public void ConstructionWithAnImplicitTypeInitializerKeepsItsEffects(string expression, bool admitted, int expectedStores = 0)
    {
        ArgumentNullException.ThrowIfNull(expression);
        const string declarations = """
            public class Item
            {
                static readonly int Start = System.Console.Read();
                public int Value;
                public Item() { Value = Start; }
                public Item(int value) { Value = value; }
                public Item(bool requiresTag) { }
            }
            public sealed class Child : Item
            {
                static readonly int Other = System.Console.Read();
                public Child() { }
            }
            """;
        foreach (var permit in new[] { false, true })
        {
            var subject = LoweringOnlySubject.Create($"object Target() => {expression};", declarations);
            var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = permit };
            var lowered = LowerWithTaggedPreconditions(subject, context);
            Assert.That(lowered.IsExact, Is.EqualTo(permit && admitted), lowered.Classification.Abstention.ToString());
            if (lowered.IsExact)
            {
                Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
                Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
                var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
                Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
                var stores = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrWriteInstruction>().ToArray();
                Assert.That(stores, Has.Length.EqualTo(expectedStores));
                foreach (var write in stores)
                {
                    Assert.That(write.IsFieldStore, Is.True);
                    Assert.That(write.Id.Value, Is.GreaterThan(call.Id.Value));
                }
            }
        }
    }

    [TestCase("object Target(bool flag) => flag ? new Plain(7) : null;", new[] { "new Plain(7)", "Value = value" })]
    [TestCase("object Target(int x) { System.Console.WriteLine(); return new Plain(x); }", new[] { "new Plain(x)", "Value = value" })]
    [TestCase("object Target(int x) { var first = new Plain(x); return new Plain(x + 1); }", new[] { "new Plain(x + 1)", "Value = value" })]
    [TestCase("object Target(bool flag) => flag ? new Plain(7) { Value = 8 } : null;", new[] { "new Plain(7)", "Value = value", "Value = 8" })]
    [TestCase("object Target(bool flag) => flag ? new Implicit() : null;", new string[0])]
    public void NonLeadingConstructionWithoutStaticReadsKeepsUnknownInitialization(string member, string[] expectedSites)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(expectedSites);
        const string declarations = """
            public class Plain
            {
                static readonly int Seed = System.Console.Read();
                public int Value;
                public Plain(int value) { Value = value; }
            }
            public class Implicit
            {
                static readonly int Seed = System.Console.Read();
            }
            """;
        var subject = LoweringOnlySubject.Create(member, declarations, admitsUnknownCalls: true, combineTrees: true);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        Assert.That(result.SourceInitializationEffectsComplete, Is.False);
        Assert.That(result.HasUncheckedStaticInitializer, Is.True);
        var stores = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrWriteInstruction>()
            .Where(static write => write.IsFieldStore).OrderBy(static write => write.Id.Value).ToArray();
        Assert.That(
            stores.Select(write => subject.Factory.GetOperationInfo(write.Operation).SourceSpan!.Start),
            Is.EqualTo(expectedSites.Select(site => subject.Source.IndexOf(site, StringComparison.Ordinal)))
        );
        if (stores.Length != 0)
        {
            Assert.That(stores[0].Value, Is.EqualTo(subject.Factory.Integer(0)));
            Assert.That(stores.All(write => write.Field == stores[0].Field), Is.True);
        }

        var disabled = LoweringOnlySubject.Create(member, declarations);
        Assert.That(disabled.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("var item = new Row(7); return item.Number;", 7)]
    [TestCase("var item = new Packet(7); return item.Number + item.Offset;", 39)]
    public void StaticFreeConstructionUsesTheSelectedConstructorAndItsInitializers(string body, int expected)
    {
        ArgumentNullException.ThrowIfNull(body);
        const string types = """
            public class Base { }
            public sealed class Row : Base
            {
                static readonly int Signal = System.Environment.ProcessorCount;
                public readonly int Number;
                public Row(int number) { Number = number; }
            }
            public sealed class Packet
            {
                static readonly int Signal = System.Environment.ProcessorCount;
                public readonly int Offset = 4 * 8;
                public readonly int Number;
                public Packet(int number) { Number = number; }
            }
            """;
        using var subject = TypedProgramSubject.Create(
            "int Target(int divisor) { _ = 10 / divisor; " + body + " }",
            types, admitsUnknownCalls: true
        );
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        Assert.That(result.HasUncheckedStaticInitializer, Is.True);
        Assert.That(result.SourceInitializationEffectsComplete, Is.False);
        Assert.That(result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);

        Assert.That(subject.Invoke([2]), Is.EqualTo(expected));
        var replay = subject.Execute(result, [2]);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(expected));
        Assert.That(subject.Invoke([0]), Is.TypeOf<DivideByZeroException>());
        var fault = subject.Execute(result, [0]);
        Assert.That(fault.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(fault.Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));
        Assert.That(fault.ConsumedApproximation, Is.False);
    }

    [TestCase("public int Value = Seed;")]
    [TestCase("public int Value = Seed; public Item() { }")]
    [TestCase("public int Value = GetSeed(); public Item() { } static int GetSeed() => Seed;")]
    [TestCase("public int Value; public Item() { Value = Seed; }")]
    [TestCase("public int Value; public Item() { Value = GetSeed(); } static int GetSeed() => Seed;")]
    [TestCase("public int Value; public Item() { Value = Read(); } public virtual int Read() => Seed;")]
    public void NonLeadingConstructionCannotSkipStaticReads(string members)
    {
        ArgumentNullException.ThrowIfNull(members);
        var type = "public class Item { static readonly int Seed = System.Console.Read(); " + members + " }";
        var subject = LoweringOnlySubject.Create("object Target(bool flag) => flag ? new Item() : null;", type, admitsUnknownCalls: true);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void StaticFactoryAllocatesAndInitializesWithoutAStaticRead()
    {
        var subject = LoweringOnlySubject.Create("Factory Target(int x) => Factory.Create(x);", StaticDeclarations);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = true };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph, context, static _ => true, null, TestContext.CurrentContext.CancellationToken, opaqueCalls: true
        );
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrWriteInstruction>().Any(static write => write.Region == IrWriteRegion.Field), Is.True);
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
    }

    [Test]
    public void RuntimeControlBeforeFieldInitStaticMethodsDoNotRunStaticConstructor()
    {
        const string source = """
            public static class Tracker { public static int Init; }
            public static class Before
            {
                private static readonly int s_token = Record();
                private static int Record() { Tracker.Init++; return 42; }
                public static int StaticFree(int x) => x + 1;
                public static int TouchesStatic() => s_token;
            }
            public static class Runner
            {
                public static int RunStaticFree() => Before.StaticFree(1);
                public static int RunStaticAccess() => Before.TouchesStatic();
            }
            """;
        var token = TestContext.CurrentContext.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "BeforeFieldInitStaticControl",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), cancellationToken: token)],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream, cancellationToken: token);

        Assert.That(emit.Success, Is.True, string.Join("\n", emit.Diagnostics));
        stream.Position = 0;
        var context = new AssemblyLoadContext("BeforeFieldInitStaticControl", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(stream);
            var runner = assembly.GetType("Runner")!;
            var tracker = assembly.GetType("Tracker")!;
            Assert.That(runner.GetMethod("RunStaticFree")!.Invoke(null, null), Is.EqualTo(2));
            Assert.That(tracker.GetField("Init")!.GetValue(null), Is.Zero);
            Assert.That(runner.GetMethod("RunStaticAccess")!.Invoke(null, null), Is.EqualTo(42));
            Assert.That(tracker.GetField("Init")!.GetValue(null), Is.EqualTo(1));
        }
        finally
        {
            context.Unload();
        }
    }

    [Test]
    public async Task SameTypeVirtualRefCallOnInitializedTypeLowersDirectly()
    {
        const string source = """
            public class SameVirt
            {
                private static readonly int s_token = System.Environment.ProcessorCount;
                public virtual int Virt(ref int x) { x += s_token; return x; }
                public int Target(ref int x) => Virt(ref x);
            }
            """;
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "SameVirtRefTest",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var syntax = (await tree.GetRootAsync(token))
            .DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>()
            .Single(static m => m.Identifier.ValueText == "Target");
        var model = compilation.GetSemanticModel(tree);
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, (IMethodSymbol)model.GetDeclaredSymbol(syntax, token)!)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        context.ModelReceiver();
        var graph = Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph.Create(syntax, model, token)!;
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ExplicitStaticFieldLikeEventReadFromNestedTypeFollowsUnknownInitializerAdmission(bool admitUnknownInitializers)
    {
        const string source = """
            public class ExplicitEventHost
            {
                static ExplicitEventHost() { System.Console.WriteLine(); }
                public static event System.Action? OnTick;

                public static class Nested
                {
                    public static System.Action? Target() => ExplicitEventHost.OnTick;
                }
            }
            """;
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "ExplicitEventRead",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var syntax = (await tree.GetRootAsync(token))
            .DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>()
            .Single(static m => m.Identifier.ValueText == "Target");
        var model = compilation.GetSemanticModel(tree);
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, (IMethodSymbol)model.GetDeclaredSymbol(syntax, token)!)
        {
            AdmitsUnknownInitializerCalls = admitUnknownInitializers,
        };
        var graph = Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph.Create(syntax, model, token)!;
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.EqualTo(admitUnknownInitializers), lowered.Classification.Abstention.ToString());
        if (admitUnknownInitializers)
        {
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
        }
    }

    [TestCase("int Target(int[] arr, BeforeInitClass c, int x) { int n = arr[0]; return n + c.PlainMethod(x); }", true)]
    [TestCase("int Target(int[] arr, BeforeInitClass c, int x) { int n = arr[0]; return n + c.PartialMethod(x); }", true)]
    [TestCase("int Target(int[] arr, BeforeInitClass c) { int n = arr[0]; return n + c.CallsBasePropSafe(); }", true)]
    [TestCase("int Target(int[] arr, BeforeInitClass c) { int n = arr[0]; return n + c.CallsBasePropUnsafe(); }", false)]
    [TestCase("int Target(int[] arr, BeforeInitClass c) { int n = arr[0]; return n + c.CallsMethodGroupSafe(); }", true)]
    [TestCase("int Target(int[] arr, BeforeInitClass c) { int n = arr[0]; return n + c.CallsMethodGroupUnsafe(); }", false)]
    [TestCase("int Target(int[] arr, BeforeInitClass c, CompoundOpStruct s) { int n = arr[0]; return n + c.UsesCompoundOperator(s); }", true)]
    [TestCase("int Target(int[] arr, BeforeInitClass c, CompoundOpStruct s) { int n = arr[0]; return n + c.UsesIncrementOperator(s); }", true)]
    [TestCase("int Target(int[] arr, BeforeInitClass c) { int n = arr[0]; return n + c.UsesCoalesceSafe(); }", true)]
    [TestCase("int Target(int[] arr, BeforeInitClass c) { int n = arr[0]; return n + c.UsesCoalesceUnsafe(); }", false)]
    [TestCase("int Target(int[] arr, BeforeInitClass c) { int n = arr[0]; return n + c.UsesRefPropWrite(); }", true)]
    [TestCase("int Target(int[] arr, BeforeInitClass c, System.Action h) { int n = arr[0]; return n + c.UsesFieldEvent(h); }", true)]
    [TestCase("int Target(int[] arr, BeforeInitClass c, System.Action h) { int n = arr[0]; return n + c.UsesCustomSafeEvent(h); }", true)]
    [TestCase("int Target(int[] arr, BeforeInitClass c, System.Action h) { int n = arr[0]; return n + c.UsesCustomUnsafeEvent(h); }", false)]
    [TestCase("int Target(int[] arr, BeforeInitClass c, SafeEnumStruct e) { int n = arr[0]; return n + c.UsesForEachSafe(e); }", true)]
    [TestCase("int Target(int[] arr, BeforeInitClass c, UnsafeEnumStruct e) { int n = arr[0]; return n + c.UsesForEachUnsafe(e); }", false)]
    [TestCase("int Target(int[] arr, BeforeInitClass c, int[] a) { int n = arr[0]; return n + c.UsesForEachArray(a); }", true)]
    [TestCase("System.Threading.Tasks.Task<int> Target(int[] arr, BeforeInitClass c, SafeAwaiter a) { _ = arr[0]; return c.UsesAwaitSafe(a); }", true)]
    [TestCase("System.Threading.Tasks.Task<int> Target(int[] arr, BeforeInitClass c, UnsafeAwaiter a) { _ = arr[0]; return c.UsesAwaitUnsafe(a); }", false)]
    [TestCase("int Target(int[] arr, BeforeInitClass c, SafeDisposable d) { int n = arr[0]; return n + c.UsesUsingSafe(d); }", true)]
    [TestCase("int Target(int[] arr, BeforeInitClass c, UnsafeDisposable d) { int n = arr[0]; return n + c.UsesUsingUnsafe(d); }", false)]
    [TestCase("int Target(int[] arr, BeforeInitClass c) { int n = arr[0]; return n + c.UsesUsingDeclSafe(); }", true)]
    [TestCase("int Target(int[] arr, BeforeInitClass c, UnsafeDisposable d) { int n = arr[0]; return n + c.UsesUsingDeclUnsafe(d); }", false)]
    [TestCase("int Target(int[] arr, BeforeInitClass c, System.IDisposable d) { int n = arr[0]; return n + c.UsesUsingClass(d); }", true)]
    [TestCase("int Target(int[] arr, BeforeInitClass c, SafeDeconstructable d) { int n = arr[0]; return n + c.UsesPatternDeconstructSafe(d); }", true)]
    [TestCase("int Target(int[] arr, BeforeInitClass c, UnsafeDeconstructable d) { int n = arr[0]; return n + c.UsesPatternDeconstructUnsafe(d); }", false)]
    [TestCase("int Target(int[] arr, BeforeInitClass c) { int n = arr[0]; return n + c.UsesTupleDeconstruct(); }", true)]
    [TestCase("int Target(int[] arr, BeforeInitClass c, SafeDeconstructable d) { int n = arr[0]; return n + c.UsesCustomDeconstruct(d); }", false)]
    [TestCase("int Target(int[] arr, BeforeInitClass c, SafeIndexerHost h, string s, int[] a) { int n = arr[0]; return n + c.UsesImplicitIndexerSafe(h, s, a); }", true)]
    [TestCase("int Target(int[] arr, BeforeInitClass c, UnsafeIndexerHost h) { int n = arr[0]; return n + c.UsesImplicitIndexerUnsafe(h); }", false)]
    [TestCase("int Target(int[] arr, BeforeInitClass c) { int n = arr[0]; return n + c.UsesNewTypeParam<object>(); }", false)]
    [TestCase("int Target(int[] arr, BeforeInitClass c, QueryBox a) { int n = arr[0]; return n + c.UsesQuery(a); }", false)]
    [TestCase("int Target(int[] arr, BeforeInitClass c) { int n = arr[0]; return n + c.CallsExternProp; }", false)]
    public void HardenedBeforeFieldInitScanChecksEveryImplicitOperation(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        var subject = LoweringOnlySubject.Create(member, SharedDeclarations);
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

    [TestCase("int Target(int x) => ExplicitInitType.ReadRef(ref x);", true)]
    [TestCase("int Target(int x) => ExplicitInitType.ReadIn(in x);", true)]
    [TestCase("int[] Target(int x) => ExplicitInitType.MakeArray(x);", true)]
    [TestCase("int Target() { var v = ExplicitInitType.RefReturn(); return v; }", true)]
    [TestCase("async System.Threading.Tasks.Task Target() { await ExplicitInitType.RunAsync(); }", true)]
    [TestCase("async System.Threading.Tasks.Task<int> Target() => await ExplicitInitType.RunValueAsync();", true)]
    [TestCase("async System.Threading.Tasks.Task<int> Target() => await ExplicitInitType.RunValueTaskAsync();", true)]
    [TestCase("ExplicitInitType Target() => new ExplicitInitType();", true)]
    [TestCase("ExplicitInitType Target(int x) => new ExplicitInitType(x);", true)]
    [TestCase("ExplicitInitType Target(int x) => new ExplicitInitType(in x, true);", true)]
    [TestCase("ExplicitInitStruct Target(int x) => new ExplicitInitStruct(x);", true)]
    [TestCase("int Target(ExplicitInitStruct s) => s.Compute();", true)]
    [TestCase("void Target(int x) { ExplicitInitType.Counter = x; }", true)]
    [TestCase("void Target(bool f, string a, string b) { ExplicitInitType.Text = f ? a : b; }", true)]
    [TestCase("string Target(string fallback) => ExplicitInitType.Text ??= fallback;", true)]
    [TestCase("int Target() => ExplicitInitType.Counter++;", true)]
    [TestCase("int Target(int x) { ExplicitInitType.Counter += x; return ExplicitInitType.Counter; }", true)]
    [TestCase("int Target() => ExplicitInitType.VolatileFlag;", true)]
    [TestCase("void Target(System.Action h) { ExplicitInitType.OnTick += h; }", true)]
    [TestCase("int Target() => ExplicitInitType.Positive(1);", false)]
    [TestCase("ExplicitInitType Target() => new ExplicitInitType(1, \"req\");", false)]
    [TestCase("ExplicitDerivedFromBeforeInit Target() => new ExplicitDerivedFromBeforeInit();", false)]
    public void ExplicitStaticConstructorCallsConstructionsAndFieldAccessesFollowSoundnessRules(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        var subject = LoweringOnlySubject.Create(member, SharedDeclarations);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
            AdmitsAsync = subject.Context.Target.IsAsync,
        };
        var lowered = LowerWithTaggedPreconditions(subject, context);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
        }
    }

    [TestCase("void Target(int x) { ExplicitInitType.Counter = x; }")]
    [TestCase("void Target(bool f, string a, string b) { ExplicitInitType.Text = f ? a : b; }")]
    [TestCase("string Target(string fallback) => ExplicitInitType.Text ??= fallback;")]
    [TestCase("int Target() => ExplicitInitType.Counter++;")]
    [TestCase("int Target() => ExplicitInitType.VolatileFlag;")]
    [TestCase("void Target(System.Action h) { ExplicitInitType.OnTick += h; }")]
    public void ExplicitStaticFieldWritesAndEventsStayRefusedWithoutUnknownInitializerAdmission(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var subject = LoweringOnlySubject.Create(member, SharedDeclarations);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = false };
        var lowered = LowerWithTaggedPreconditions(subject, context);

        Assert.That(lowered.IsExact, Is.False);
    }

    [Test]
    public void NetStandard20HashSetCollectionExpressionChecksForEnsureCapacityExtensions()
    {
        var nugetRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        var netstandard20 = Path.Combine(nugetRoot, "netstandard.library", "2.0.3", "build", "netstandard2.0", "ref", "netstandard.dll");

        Assert.That(File.Exists(netstandard20), Is.True, netstandard20);

        var references = ImmutableArray.Create<MetadataReference>(MetadataReference.CreateFromFile(netstandard20));
        var token = TestContext.CurrentContext.CancellationToken;
        var parse = new CSharpParseOptions(LanguageVersion.CSharp12);

        const string safeSource = """
            public static class Subject
            {
                private static readonly System.Collections.Generic.HashSet<string> Values = ["a", "b"];
            }
            """;
        var safeComp = CSharpCompilation.Create(
            "Ns20Safe",
            [CSharpSyntaxTree.ParseText(safeSource, parse, cancellationToken: token)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        Assert.That(
            TypeInitialization.Classify(safeComp, safeComp.GetTypeByMetadataName("Subject")!, token),
            Is.EqualTo(InitializationEffect.FreshValues)
        );

        const string unsafeExtSource = """
            public static class HashSetExt
            {
                public static int EnsureCapacity(this System.Collections.Generic.HashSet<string> set, int capacity) => throw new System.Exception();
            }
            public static class Subject
            {
                private static readonly System.Collections.Generic.HashSet<string> Values = ["a", "b"];
            }
            """;
        var unsafeComp = CSharpCompilation.Create(
            "Ns20Unsafe",
            [CSharpSyntaxTree.ParseText(unsafeExtSource, parse, cancellationToken: token)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        Assert.That(
            TypeInitialization.Classify(unsafeComp, unsafeComp.GetTypeByMetadataName("Subject")!, token),
            Is.EqualTo(InitializationEffect.Effectful)
        );
    }

    [TestCase("private static readonly System.Threading.Tasks.Task T = System.Threading.Tasks.Task.Delay(1);", "Effectful")]
    [TestCase("private static readonly System.Threading.Tasks.Task T = System.Threading.Tasks.Task.Delay(-1);", "Effectful")]
    [TestCase(
        "private static int ms = 0; private static readonly System.Threading.Tasks.Task T = System.Threading.Tasks.Task.Delay(ms);",
        "Effectful"
    )]
    [TestCase("private static readonly bool Same = typeof(System.Uri) == typeof(int);", "Effectful")]
    [TestCase("private static readonly bool Same = typeof(object).IsAssignableFrom(typeof(System.Uri));", "Effectful")]
    [TestCase(
        "private static readonly bool IsRef = System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<System.Uri>();",
        "Effectful"
    )]
    [TestCase("private static readonly System.Numerics.BigInteger TooBig = System.Numerics.BigInteger.One << 9000;", "Effectful")]
    [TestCase("private static readonly System.Numerics.BigInteger NegShift = System.Numerics.BigInteger.One << -1;", "FreshValues")]
    [TestCase("private static readonly char BadIdx; static C() { string s = \"a\"; BadIdx = s[5]; }", "Effectful")]
    [TestCase("private static readonly char NegIdx; static C() { string s = \"a\"; NegIdx = s[-1]; }", "Effectful")]
    [TestCase("private static readonly char NullIdx; static C() { string s = null; NullIdx = s[0]; }", "Effectful")]
    [TestCase("private static readonly int NullLen; static C() { string s = null; NullLen = s.Length; }", "Effectful")]
    [TestCase(
        "private static readonly bool SameStr; static C() { string a = \"x\"; string b = \"x\"; SameStr = (object)a == (object)b; }",
        "Effectful"
    )]
    [TestCase("private static readonly bool NullCmp; static C() { string a = \"x\"; NullCmp = a != null; }", "None")]
    [TestCase("private static readonly int[] Arr; static C() { Arr = new[] { System.Environment.ProcessorCount }; }", "Effectful")]
    [TestCase(
        "private static readonly DerivedRec D = new(); private abstract record BaseRec { ~BaseRec() { } } private sealed record DerivedRec : BaseRec;",
        "Effectful"
    )]
    [TestCase(
        "private static readonly DerivedDtor D = new(); private abstract record BaseRec; private sealed record DerivedDtor : BaseRec { ~DerivedDtor() { } }",
        "Effectful"
    )]
    [TestCase(
        "private static readonly DerivedPrimary D = new(); private record BasePrimary(int X) { protected BasePrimary() : this(0) { } } private sealed record DerivedPrimary : BasePrimary;",
        "Effectful"
    )]
    [TestCase(
        "private static readonly BasePriv.NestedRec D = new(); private record BasePriv { private BasePriv() { } public sealed record NestedRec : BasePriv; }",
        "Effectful"
    )]
    [TestCase(
        "private static readonly DerivedRec D = new(); private record BaseRec { private BaseRec() { } protected BaseRec(int x) { } } private sealed record DerivedRec : BaseRec { public DerivedRec() : base(1) { } }",
        "FreshValues"
    )]
    [TestCase(
        "private static readonly DerivedOpt D = new(); private record BaseOpt { public BaseOpt() { } public BaseOpt(int x = 1) { } } private sealed record DerivedOpt : BaseOpt;",
        "Effectful"
    )]
    [TestCase(
        "private static readonly DerivedCls D = new(); private class BaseCls { public static readonly int Bad = System.Environment.ProcessorCount; } private sealed class DerivedCls : BaseCls { public DerivedCls() { int x = 1; } }",
        "Effectful"
    )]
    [TestCase(
        "private static readonly DerivedImp D = new(); private class BaseImp { public int X = 2; } private sealed class DerivedImp : BaseImp { public int Y = 3; }",
        "FreshValues"
    )]
    [TestCase(
        "private static readonly DerivedImpBad D = new(); private class BaseImpBad { public static readonly int Bad = System.Environment.ProcessorCount; } private sealed class DerivedImpBad : BaseImpBad { public int Y = 3; }",
        "Effectful"
    )]
    [TestCase(
        "private static readonly DerivedClosed D = new(); private class BaseClosed { public int X; public BaseClosed(int x) { X = x; } } private sealed class DerivedClosed : BaseClosed { public int Y; public DerivedClosed() : base(1) { Y = X + 1; } }",
        "FreshValues"
    )]
    [TestCase(
        "private static readonly Options Default = new Options { Count = 3, Label = \"ok\" }; private sealed class Options { public int Count; public string Label { get; set; } }",
        "FreshValues"
    )]
    [TestCase(
        "private static readonly Options Default = new Options { Count = System.Environment.ProcessorCount }; private sealed class Options { public int Count; }",
        "Effectful"
    )]
    [TestCase(
        "private static readonly Options Default = new Options { Count = 3 }; private class Options { public virtual int Count { get; set; } }",
        "Effectful"
    )]
    [TestCase(
        "private static readonly Options Default = new Options { Count = 3 }; private sealed class Options { private int _c; public int Count { get => _c; set { System.Console.WriteLine(); _c = value; } } }",
        "Effectful"
    )]
    [TestCase(
        "private static readonly int Seed = 5; private static int Alias => Seed; private static readonly int Copy = Alias;",
        "None"
    )]
    public void NewInitializerRulesAndClosedEvaluatorEdgeCases(string members, string expectedName)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(expectedName);

        var expected = Enum.Parse<InitializationEffect>(expectedName);
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(
            "public static class C { " + members + " }",
            new CSharpParseOptions(LanguageVersion.CSharp12),
            cancellationToken: token
        );
        var compilation = CSharpCompilation.Create(
            "NewInitEdge",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var errors = compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();

        Assert.That(errors, Is.Empty, string.Join("\n", errors.Select(static e => e.ToString())));
        Assert.That(TypeInitialization.Classify(compilation, compilation.GetTypeByMetadataName("C")!, token), Is.EqualTo(expected));
    }

    [TestCase(
        "public class OptBase { public OptBase() { } public OptBase(int x = 1) { } } public sealed class DerivedOpt : OptBase { } public static class C { private static readonly DerivedOpt D; static C() { D = new DerivedOpt(); } }",
        "Effectful"
    )]
    [TestCase(
        "public class BadBase { public static readonly int Bad = System.Environment.ProcessorCount; } public sealed class DerivedBad : BadBase { } public static class C { private static readonly DerivedBad D; static C() { D = new DerivedBad(); } }",
        "Effectful"
    )]
    [TestCase(
        "public class GoodBase { public int X = 2; } public sealed class DerivedGood : GoodBase { public int Y = 3; } public static class C { private static readonly DerivedGood D; static C() { int k = \"ab\".Length; D = new DerivedGood(); } }",
        "FreshValues"
    )]
    public void ClosedEvaluatorImplicitBaseConstructorHandlesSourceBaseChains(string source, string expectedName)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(expectedName);

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "ClosedImplicitBase",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var errors = compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();

        Assert.That(errors, Is.Empty, string.Join("\n", errors.Select(static e => e.ToString())));
        Assert.That(
            TypeInitialization.Classify(compilation, compilation.GetTypeByMetadataName("C")!, token),
            Is.EqualTo(Enum.Parse<InitializationEffect>(expectedName))
        );
    }

    [TestCase("System.Threading.Tasks.Task Target(UncheckedAsync target) => target.UnsafeAsync();", false)]
    [TestCase("System.Threading.Tasks.Task Target(UncheckedAsync target) => target.SafeAsync();", true)]
    [TestCase(
        "async System.Threading.Tasks.Task Target(UncheckedAsync target) { try { await target.UnsafeAsync(); } catch (System.Exception ex) when (ex != null) { } }",
        false
    )]
    [TestCase(
        "async System.Threading.Tasks.Task Target(UncheckedAsync target) { try { await target.SafeAsync(); } catch (System.Exception ex) when (ex != null) { } }",
        true
    )]
    [TestCase("void Target(UncheckedAsync target) => target.UnsafeParams(new object(), new object());", false)]
    [TestCase("void Target(UncheckedAsync target) => target.SafeParams(new object(), new object());", true)]
    public void BeforeFieldInitDetachedOrFilterAwaitedUnsafeCallDoesNotCorruptBlock(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        const string declarations = """
            public sealed class UncheckedAsync
            {
                private static readonly int Boot = System.Environment.ProcessorCount;

                public async System.Threading.Tasks.Task UnsafeAsync()
                {
                    await System.Threading.Tasks.Task.Yield();
                    _ = Boot;
                }

                public async System.Threading.Tasks.Task SafeAsync()
                {
                    await System.Threading.Tasks.Task.Yield();
                }

                public void UnsafeParams(params object[] values)
                {
                    _ = Boot;
                    _ = values;
                }

                public void SafeParams(params object[] values)
                {
                    _ = values;
                }
            }
            """;

        var subject = LoweringOnlySubject.Create(member, declarations);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsAsync = subject.Context.Target.IsAsync,
        };
        var lowered = LowerWithTaggedPreconditions(subject, context);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [TestCase("int Target(int divisor) { _ = 10 / divisor; return GetterHost.SafeDerived.Value; }", true)]
    [TestCase("int Target(int divisor) { _ = 10 / divisor; return GetterHost.SafeFromImplicitBase.Value; }", true)]
    [TestCase("int Target(int divisor) { _ = 10 / divisor; return GetterHost.UnsafeDerived.Value; }", false)]
    [TestCase("int Target(int divisor) { _ = 10 / divisor; return GetterHost.UnsafeFromImplicitBase.Value; }", false)]
    [TestCase("int Target(int divisor) { _ = 10 / divisor; return new OwnHelperInit(7).Offset; }", true)]
    [TestCase("int Target(int divisor) { _ = 10 / divisor; return new OwnPropertyInit(7).Offset; }", true)]
    [TestCase("int Target(int divisor) { _ = 10 / divisor; return new OwnEmptyListInit().Items.Count; }", true)]
    [TestCase("int Target(int divisor) { _ = 10 / divisor; return new UnsafeOwnHelperInit(7).Offset; }", false)]
    [TestCase("int Target(int divisor) { _ = 10 / divisor; return new UnsafeEventInit().Tag; }", false)]
    [TestCase("int Target(int divisor) { _ = 10 / divisor; return new UnsafeOtherStaticInit().Tag; }", false)]
    [TestCase("int Target(int divisor) { _ = 10 / divisor; return new UnsafeCustomCollectionInit().Tag; }", false)]
    [TestCase("int Target(int divisor) { _ = 10 / divisor; return new UnsafeNonEmptyCollectionInit().Tag; }", false)]
    public void UnifiedStaticFreeConstructorChecksAdmitSafeShapesAndRejectStaticAccess(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        const string declarations = """
            public static class ExternalExplicit
            {
                public static int Value;
                static ExternalExplicit() { Value = Side.Touch(); }
            }

            public class PlainBase { }

            public sealed class SafeDerived : PlainBase
            {
                private static readonly int s_token = Side.Touch();
                public readonly int Value;
                public SafeDerived(int value) { Value = value; }
            }

            public sealed class UnsafeDerived : PlainBase
            {
                private static readonly int s_token = Side.Touch();
                public readonly int Value;
                public UnsafeDerived(int value) { Value = value + s_token; }
            }

            public class SafeImplicitBase
            {
                private static readonly int s_base = Side.Touch();
                public readonly int Offset = 10;
            }

            public sealed class SafeFromImplicitBase : SafeImplicitBase
            {
                private static readonly int s_token = Side.Touch();
                public readonly int Value;
                public SafeFromImplicitBase(int value) { Value = value; }
            }

            public class UnsafeImplicitBase
            {
                private static readonly int s_base = Side.Touch();
                public readonly int Offset = s_base;
            }

            public sealed class UnsafeFromImplicitBase : UnsafeImplicitBase
            {
                private static readonly int s_token = Side.Touch();
                public readonly int Value;
                public UnsafeFromImplicitBase(int value) { Value = value; }
            }

            public sealed class GetterHost
            {
                private static readonly int s_token = Side.Touch();
                public static SafeDerived SafeDerived => new SafeDerived(7);
                public static SafeFromImplicitBase SafeFromImplicitBase => new SafeFromImplicitBase(7);
                public static UnsafeDerived UnsafeDerived => new UnsafeDerived(7);
                public static UnsafeFromImplicitBase UnsafeFromImplicitBase => new UnsafeFromImplicitBase(7);
            }

            public sealed class OwnHelperInit
            {
                private static readonly int s_token = Side.Touch();
                public readonly int Offset = ComputeOffset();
                public readonly int Number;
                private static int ComputeOffset() => 4 * 8;
                public OwnHelperInit(int number) { Number = number; }
            }

            public sealed class OwnPropertyInit
            {
                private static readonly int s_token = Side.Touch();
                public readonly int Offset = DefaultOffset;
                public readonly int Number;
                private static int DefaultOffset => 32;
                public OwnPropertyInit(int number) { Number = number; }
            }

            public sealed class OwnEmptyListInit
            {
                private static readonly int s_token = Side.Touch();
                public System.Collections.Generic.List<int> Items = [];
            }

            public sealed class UnsafeOwnHelperInit
            {
                private static readonly int s_token = Side.Touch();
                public readonly int Offset = ComputeOffset();
                public readonly int Number;
                private static int ComputeOffset() => s_token;
                public UnsafeOwnHelperInit(int number) { Number = number; }
            }

            public sealed class UnsafeEventInit
            {
                private static readonly int s_token = Side.Touch();
                public int Tag = 1;
                public event System.Action? Changed = GetHandler();
                private static System.Action GetHandler() { _ = s_token; return static () => { }; }
            }

            public sealed class UnsafeOtherStaticInit
            {
                private static readonly int s_token = Side.Touch();
                public int Tag = ExternalExplicit.Value;
            }

            public sealed class ExplicitList : System.Collections.Generic.List<int>
            {
                static ExplicitList() { Side.Touch(); }
            }

            public sealed class UnsafeCustomCollectionInit
            {
                private static readonly int s_token = Side.Touch();
                public int Tag = 1;
                public ExplicitList Items = [];
            }

            public sealed class UnsafeNonEmptyCollectionInit
            {
                private static readonly int s_token = Side.Touch();
                public int Tag = 1;
                public System.Collections.Generic.List<int> Items = [1, 2];
            }
            """;

        var subject = LoweringOnlySubject.Create(member, SharedDeclarations + "\n" + declarations, admitsUnknownCalls: true);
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
            refusesExpansion: member.Contains("GetterHost.", StringComparison.Ordinal),
            unknownInitializerCalls: true
        );
        var lowered = new RoslynTotalProgramLowerer(context, TestContext.CurrentContext.CancellationToken, session).Lower(subject.Graph);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [TestCase("int Target(int divisor) { _ = 10 / divisor; return new ChainedThisSafe().Value; }", true)]
    [TestCase("int Target(int divisor) { _ = 10 / divisor; return new DerivedBaseArgSafe().Value; }", true)]
    [TestCase("int Target(int divisor) { _ = 10 / divisor; return new SafeRecord().Value; }", true)]
    [TestCase("int Target(int divisor) { _ = 10 / divisor; return new ChainedThisStaticRead().Value; }", false)]
    [TestCase("int Target(int divisor) { _ = 10 / divisor; return new DerivedBaseArgVirtualRead().Value; }", false)]
    [TestCase("int Target(int divisor) { _ = 10 / divisor; return new UnsafeRecord().Value; }", false)]
    public void StaticFreeConstructorChainAndRecordChecksFollowSoundnessRules(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        const string declarations = """
            public sealed class ChainedThisSafe
            {
                private static readonly int s_token = Side.Touch();
                public readonly int Value;
                public ChainedThisSafe() : this(7) { }
                public ChainedThisSafe(int value) { Value = value; }
            }

            public sealed class ChainedThisStaticRead
            {
                private static readonly int s_token = Side.Touch();
                public readonly int Value;
                public ChainedThisStaticRead() : this(7) { }
                public ChainedThisStaticRead(int value) { Value = value + s_token; }
            }

            public class ArgBaseSafe
            {
                public readonly int Value;
                public ArgBaseSafe(int value) { Value = value; }
            }

            public sealed class DerivedBaseArgSafe : ArgBaseSafe
            {
                private static readonly int s_token = Side.Touch();
                public DerivedBaseArgSafe() : base(7) { }
            }

            public class ArgBaseVirtual
            {
                public int Value;
                public ArgBaseVirtual(int value) { Value = Read(value); }
                public virtual int Read(int value) => value;
            }

            public sealed class DerivedBaseArgVirtualRead : ArgBaseVirtual
            {
                private static readonly int s_token = Side.Touch();
                public DerivedBaseArgVirtualRead() : base(7) { }
                public override int Read(int value) => value + s_token;
            }

            public sealed record SafeRecord
            {
                private static readonly int s_token = Side.Touch();
                public int Value;
                public SafeRecord() { Value = 7; }
            }

            public sealed record UnsafeRecord
            {
                private static readonly int s_token = Side.Touch();
                public int Value;
                public UnsafeRecord() { Value = s_token; }
            }
            """;

        var subject = LoweringOnlySubject.Create(member, SharedDeclarations + "\n" + declarations, admitsUnknownCalls: true);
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

    private const string OperatorDeclarations = """
        public readonly struct SafeOpValue
        {
            private static readonly int s_token = Side.Touch();
            public readonly int Value;
            public SafeOpValue(int value) { Value = value; }
            public static SafeOpValue operator +(SafeOpValue left, SafeOpValue right) => new(left.Value + right.Value);
            public static SafeOpValue operator -(SafeOpValue operand) => new(-operand.Value);
            public static implicit operator int(SafeOpValue value) => value.Value;
        }

        public readonly struct StaticReadOpValue
        {
            private static readonly int s_token = Side.Touch();
            public readonly int Value;
            public StaticReadOpValue(int value) { Value = value; }
            public static StaticReadOpValue operator +(StaticReadOpValue left, StaticReadOpValue right) => new(left.Value + right.Value + s_token);
            public static StaticReadOpValue operator -(StaticReadOpValue operand) => new(-operand.Value + s_token);
            public static implicit operator int(StaticReadOpValue value) => value.Value + s_token;
        }

        public readonly struct ExplicitCctorOpValue
        {
            static ExplicitCctorOpValue() { Side.Touch(); }
            public readonly int Value;
            public ExplicitCctorOpValue(int value) { Value = value; }
            public static ExplicitCctorOpValue operator +(ExplicitCctorOpValue left, ExplicitCctorOpValue right) => new(left.Value + right.Value);
            public static ExplicitCctorOpValue operator -(ExplicitCctorOpValue operand) => new(-operand.Value);
            public static implicit operator int(ExplicitCctorOpValue value) => value.Value;
        }

        public static class OpCaller
        {
            private static readonly int s_token = Side.Touch();
            public static int AddSafe(SafeOpValue a, SafeOpValue b) => (a + b).Value;
            public static int NegateSafe(SafeOpValue a) => (-a).Value;
            public static int ConvertSafe(SafeOpValue a) => a;
            public static int AddStaticRead(StaticReadOpValue a, StaticReadOpValue b) => (a + b).Value;
            public static int NegateStaticRead(StaticReadOpValue a) => (-a).Value;
            public static int ConvertStaticRead(StaticReadOpValue a) => a;
            public static int AddExplicit(ExplicitCctorOpValue a, ExplicitCctorOpValue b) => (a + b).Value;
            public static int NegateExplicit(ExplicitCctorOpValue a) => (-a).Value;
            public static int ConvertExplicit(ExplicitCctorOpValue a) => a;
        }
        """;

    [TestCase("int Target(int[] a, bool f, SafeOpValue x, SafeOpValue y) => a[0] + (f ? OpCaller.AddSafe(x, y) : 0);", true)]
    [TestCase("int Target(int[] a, bool f, SafeOpValue x) => a[0] + (f ? OpCaller.NegateSafe(x) : 0);", true)]
    [TestCase("int Target(int[] a, bool f, SafeOpValue x) => a[0] + (f ? OpCaller.ConvertSafe(x) : 0);", true)]
    [TestCase("int Target(int[] a, bool f, StaticReadOpValue x, StaticReadOpValue y) => a[0] + (f ? OpCaller.AddStaticRead(x, y) : 0);", false)]
    [TestCase("int Target(int[] a, bool f, StaticReadOpValue x) => a[0] + (f ? OpCaller.NegateStaticRead(x) : 0);", false)]
    [TestCase("int Target(int[] a, bool f, StaticReadOpValue x) => a[0] + (f ? OpCaller.ConvertStaticRead(x) : 0);", false)]
    [TestCase("int Target(int[] a, bool f, ExplicitCctorOpValue x, ExplicitCctorOpValue y) => a[0] + (f ? OpCaller.AddExplicit(x, y) : 0);", false)]
    [TestCase("int Target(int[] a, bool f, ExplicitCctorOpValue x) => a[0] + (f ? OpCaller.NegateExplicit(x) : 0);", false)]
    [TestCase("int Target(int[] a, bool f, ExplicitCctorOpValue x) => a[0] + (f ? OpCaller.ConvertExplicit(x) : 0);", false)]
    public void BeforeFieldInitStaticCallsWithOperatorsAndConversionsFollowStaticAccessRules(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        var subject = LoweringOnlySubject.Create(member, SharedDeclarations + "\n" + OperatorDeclarations, admitsUnknownCalls: true);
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
        if (lowered.IsExact)
        {
            Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
        }
    }

    [TestCase("int Target(int[] a, SafeOpValue x, SafeOpValue y) => a[0] + (x + y).Value;", true)]
    [TestCase("int Target(int[] a, SafeOpValue x) => a[0] + (-x).Value;", true)]
    [TestCase("int Target(int[] a, SafeOpValue x) => a[0] + (int)x;", true)]
    [TestCase("int Target(int[] a, StaticReadOpValue x, StaticReadOpValue y) => a[0] + (x + y).Value;", false)]
    [TestCase("int Target(int[] a, StaticReadOpValue x) => a[0] + (-x).Value;", false)]
    [TestCase("int Target(int[] a, StaticReadOpValue x) => a[0] + (int)x;", false)]
    public void DirectBeforeFieldInitOperatorCallsFollowStaticAccessRules(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        var subject = LoweringOnlySubject.Create(member, SharedDeclarations + "\n" + OperatorDeclarations, admitsUnknownCalls: true);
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
        if (lowered.IsExact)
        {
            Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
        }
    }
}
