using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class InterlockedAndUnsafeLoweringTests
{
    [TestCase("int Target(int x) => System.Threading.Interlocked.Increment(ref x);", true)]
    [TestCase("int Target(int x) => System.Threading.Interlocked.Decrement(ref x);", true)]
    [TestCase("int Target(int x, int d) => System.Threading.Interlocked.Add(ref x, d);", true)]
    [TestCase("long Target(long x) => System.Threading.Interlocked.Read(ref x);", true)]
    [TestCase("int Target(int x, int v) => System.Threading.Interlocked.Exchange(ref x, v);", true)]
    [TestCase("int Target(int x, int v, int c) => System.Threading.Interlocked.CompareExchange(ref x, v, c);", true)]
    [TestCase("int Target(int[] a, int i) => System.Threading.Interlocked.Increment(ref a[i]);", true)]
    [TestCase("long Target(long[] a, nint i) => System.Threading.Interlocked.Add(ref a[i], 1L);", true)]
    [TestCase("int Target(int[,] m, int r, int c) => System.Threading.Interlocked.Increment(ref m[r, c]);", true)]
    [TestCase("int Target(System.Span<int> s, int i) => System.Threading.Interlocked.Increment(ref s[i]);", true)]
    [TestCase("int Target(Box b) => System.Threading.Interlocked.Increment(ref b.Count);", true)]
    [TestCase("int Target(Box b) => System.Threading.Interlocked.Exchange(ref b.VolatileCount, 1);", true)]
    [TestCase("int Target(Box b) => System.Threading.Interlocked.Increment(ref b.Nested.Count);", true)]
    [TestCase("int Target(Entry[] entries, int i) => System.Threading.Interlocked.Increment(ref entries[i].Count);", true)]
    [TestCase("int Target(Entry entry) => System.Threading.Interlocked.Increment(ref entry.Count);", true)]
    [TestCase("System.Action Target(Box b, System.Action next) => System.Threading.Interlocked.Exchange(ref b.Handler, next);", true)]
    [TestCase("bool Target(Box b) { var handler = b.Handler; return System.Threading.Interlocked.CompareExchange(ref b.Handler, null, handler) != handler; }", true)]
    [TestCase("T Target<T>(T[] a, int i, T v) where T : class => System.Threading.Interlocked.CompareExchange(ref a[i], v, null);", true)]
    [TestCase("T Target<T>(GenericBox<T> b, T v) where T : class => System.Threading.Interlocked.Exchange(ref b.Value, v);", true)]
    [TestCase("int Target(Derived d) => d.BumpBase();", true)]
    [TestCase("int Target(Box b) => System.Threading.Interlocked.CompareExchange(ref System.Runtime.CompilerServices.Unsafe.As<Mode, int>(ref b.CurrentMode), 1, 0);", true)]
    [TestCase("int Target() => System.Threading.Interlocked.Increment(ref PlainStatic.Count);", true)]
    [TestCase("int Target() => System.Threading.Interlocked.Increment(ref VolatileStatic.Count);", true)]
    [TestCase("int Target() => System.Threading.Interlocked.Increment(ref PerThreadStatic.Count);", false)]
    [TestCase("int Target() => System.Threading.Interlocked.Increment(ref InitializedStatic.Count);", false)]
    [TestCase("int Target() => System.Threading.Interlocked.Increment(ref FieldInitStatic.Count);", false)]
    public void InterlockedRefLocationsValidateStorageAndEmitOpaqueAllEffects(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member,
            """
            public enum Mode { Off = 0, On = 1 }
            public struct Entry { public int Count; }
            public class Base { protected int BaseCount; }
            public class Derived : Base { public int BumpBase() => System.Threading.Interlocked.Increment(ref BaseCount); }
            public class Box { public int Count; public volatile int VolatileCount; public Box Nested; public System.Action Handler; public Mode CurrentMode; }
            public class GenericBox<T> where T : class { public T Value; }
            public static class PlainStatic { public static int Count; }
            public static class VolatileStatic { public static volatile int Count; }
            public static class PerThreadStatic { [System.ThreadStatic] public static int Count; }
            public static class InitializedStatic { public static int Count; static InitializedStatic() { System.Console.WriteLine(); } }
            public static class FieldInitStatic { public static int Count = System.Environment.TickCount; }
            """
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var calls = lowered
                .Program.Blocks.SelectMany(static block => block.Instructions)
                .OfType<IrCallInstruction>()
                .Where(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All)
                .ToArray();
            Assert.That(calls, Is.Not.Empty);
            Assert.That(calls.All(call => !IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation)), Is.True);
        }
    }

    [TestCase("int Target(float f) => System.Runtime.CompilerServices.Unsafe.As<float, int>(ref f);")]
    [TestCase("void Target(byte[] b, int v) { System.Runtime.CompilerServices.Unsafe.As<byte, int>(ref b[0]) = v; }")]
    [TestCase("void Target(int[] a, int i) { System.Runtime.CompilerServices.Unsafe.Add(ref a[0], i)++; }")]
    [TestCase("void Target(int[] a, int i, int d) { System.Runtime.CompilerServices.Unsafe.Add(ref a[0], i) += d; }")]
    [TestCase("int Target(in int x) => System.Runtime.CompilerServices.Unsafe.AsRef(in x);")]
    [TestCase("void Target(ReadOnlyBox b, int v) { System.Runtime.CompilerServices.Unsafe.AsRef(in b.Value) = v; }")]
    [TestCase("int Target(int[] a, int i) => System.Runtime.CompilerServices.Unsafe.Add(ref a[0], i);")]
    [TestCase("int Target(int[] a, nint offset) => System.Runtime.CompilerServices.Unsafe.AddByteOffset(ref a[0], offset);")]
    [TestCase("int Target(int[] a, int i) => System.Runtime.CompilerServices.Unsafe.Subtract(ref a[i], 1);")]
    [TestCase("int Target(int[] a, nint offset) => System.Runtime.CompilerServices.Unsafe.SubtractByteOffset(ref a[0], offset);")]
    [TestCase("int Target<T>() => System.Runtime.CompilerServices.Unsafe.SizeOf<T>();")]
    [TestCase("bool Target<T>(ref T x) => System.Runtime.CompilerServices.Unsafe.IsNullRef(ref x);")]
    [TestCase("bool Target(ref int a, ref int b) => System.Runtime.CompilerServices.Unsafe.AreSame(ref a, ref b);")]
    [TestCase("bool Target(int x) => System.Runtime.CompilerServices.Unsafe.AreSame(ref x, ref x);")]
    [TestCase("bool Target(ref int a, ref int b) => System.Runtime.CompilerServices.Unsafe.IsAddressGreaterThan(ref a, ref b);")]
    [TestCase("bool Target(ref int a, ref int b) => System.Runtime.CompilerServices.Unsafe.IsAddressLessThan(ref a, ref b);")]
    [TestCase("nint Target(ref int a, ref int b) => System.Runtime.CompilerServices.Unsafe.ByteOffset(ref a, ref b);")]
    [TestCase("int Target() { System.Runtime.CompilerServices.Unsafe.SkipInit(out int x); return x; }")]
    [TestCase("void Target(int[] a) { System.Runtime.CompilerServices.Unsafe.SkipInit(out a[0]); }")]
    [TestCase("void Target() { System.Runtime.CompilerServices.Unsafe.SkipInit(out int _); }")]
    [TestCase("int Target(byte[] b) => System.Runtime.CompilerServices.Unsafe.ReadUnaligned<int>(ref b[0]);")]
    [TestCase("void Target(byte[] b, int v) { System.Runtime.CompilerServices.Unsafe.WriteUnaligned(ref b[0], v); }")]
    [TestCase("int Target(System.ReadOnlySpan<byte> s) => System.Runtime.CompilerServices.Unsafe.ReadUnaligned<int>(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(s));")]
    [TestCase("void Target(System.Span<byte> s, int offset, int v) { System.Runtime.CompilerServices.Unsafe.WriteUnaligned(ref System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(s), offset), v); }")]
    [TestCase("int Target(int[] a, int i) => System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(a), i);")]
    [TestCase("void Target(byte[] d, byte[] s, uint n) { System.Runtime.CompilerServices.Unsafe.CopyBlock(ref d[0], ref s[0], n); }")]
    [TestCase("void Target(byte[] d, byte[] s, uint n) { System.Runtime.CompilerServices.Unsafe.CopyBlockUnaligned(ref d[0], ref s[0], n); }")]
    [TestCase("void Target(byte[] d, byte v, uint n) { System.Runtime.CompilerServices.Unsafe.InitBlock(ref d[0], v, n); }")]
    [TestCase("void Target(byte[] d, byte v, uint n) { System.Runtime.CompilerServices.Unsafe.InitBlockUnaligned(ref d[0], v, n); }")]
    [TestCase("int Target(object o) => System.Runtime.CompilerServices.Unsafe.Unbox<int>(o);")]
    [TestCase("void Target(object o, int v) { System.Runtime.CompilerServices.Unsafe.Unbox<int>(o) = v; }")]
    [TestCase("bool Target(ref int x) => System.Runtime.CompilerServices.Unsafe.AreSame(ref x, ref System.Runtime.CompilerServices.Unsafe.NullRef<int>());")]
    [TestCase("int Target(float f) => System.Runtime.CompilerServices.Unsafe.BitCast<float, int>(f);")]
    [TestCase("string Target(object o) => System.Runtime.CompilerServices.Unsafe.As<string>(o);")]
    [TestCase("bool Target(System.Collections.Generic.Dictionary<int, int> d, int k) => System.Runtime.CompilerServices.Unsafe.IsNullRef(ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrNullRef(d, k));")]
    [TestCase("void Target(System.Collections.Generic.Dictionary<int, int> d, int k) { System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrNullRef(d, k) = 5; }")]
    [TestCase("void Target(System.Collections.Generic.Dictionary<int, int> d, int k) { System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(d, k, out _)++; }")]
    [TestCase("void Target(System.Span<int> s) { System.Runtime.InteropServices.MemoryMarshal.GetReference(s) = 5; }")]
    [TestCase("void Target(int[] a) { System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(a) = 3; }")]
    [TestCase("byte Target(System.ReadOnlySpan<byte> s) => System.Runtime.InteropServices.MemoryMarshal.GetReference(s);")]
    [TestCase("int Target(System.Collections.Generic.Dictionary<string, int> d, string k) => System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrNullRef(d, k);")]
    [TestCase("int Target(int[] a, int i) => System.Threading.Volatile.Read(ref a[i]);")]
    [TestCase("void Target(System.Span<int> s, int i, int v) { System.Threading.Volatile.Write(ref s[i], v); }")]
    public void UnsafeStaticCallsLowerWithOpaqueAllEffects(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member,
            "public sealed class ReadOnlyBox { public readonly int Value; public ReadOnlyBox(int value) { Value = value; } }"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var calls = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrCallInstruction>()
            .Where(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All)
            .ToArray();

        Assert.That(calls, Is.Not.Empty);
    }

    [TestCase("public static unsafe int Target(int* p) => System.Threading.Interlocked.Increment(ref *p);")]
    [TestCase("public static unsafe int Target(int* p, int i) => System.Threading.Interlocked.Increment(ref p[i]);")]
    [TestCase("public static unsafe void Target(int* p, int v) { System.Threading.Volatile.Write(ref *p, v); }")]
    [TestCase("public static unsafe int Target(Point* p) => System.Threading.Interlocked.Increment(ref p->X);")]
    [TestCase("public static unsafe int Target(NestedPoint* p) => System.Threading.Interlocked.Increment(ref p->Inner.X);")]
    [TestCase("public static unsafe int Target(int x) { System.Threading.Interlocked.Increment(ref *&x); return x; }")]
    public void UnsafePointerRefArgumentsLowerWithOpaqueAllEffects(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        const string types = """
            public struct Point { public int X; }
            public struct NestedPoint { public Point Inner; }
            """;
        var lowered = LowerUnsafeMember(types + "\npublic static class C { " + member + " }");

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrCallInstruction>()
            .Where(call => IrOpaqueCallSite.Effects(lowered.Program.Factory, call.Operation) == IrOpaqueCallEffects.All)
            .ToArray();
        Assert.That(calls, Is.Not.Empty);
    }

    [TestCase("public static int Target(RefBox b) => System.Threading.Interlocked.Increment(ref b.RefItem);")]
    [TestCase("public static int Target(RefBox b, int i) => System.Threading.Interlocked.Increment(ref b[i]);")]
    public void RefReturnPropertyRefArgumentsStayRefused(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        const string types = """
            public sealed class RefBox
            {
                private int _x;
                public ref int RefItem => ref _x;
                public ref int this[int i] => ref _x;
            }
            """;
        var lowered = LowerUnsafeMember(types + "\npublic static class C { " + member + " }");

        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase("var data = new int[1]; System.Threading.Interlocked.Add(location1: ref data[2], value: 1 / x);")]
    [TestCase("var data = new int[1]; System.Threading.Interlocked.Add(value: 1 / x, location1: ref data[2]);")]
    [TestCase("Box box = null; System.Threading.Interlocked.Add(location1: ref box.Value, value: 1 / x);")]
    [TestCase("Box box = null; System.Threading.Interlocked.Add(value: 1 / x, location1: ref box.Value);")]
    [TestCase("var data = new byte[1]; System.Runtime.CompilerServices.Unsafe.WriteUnaligned(destination: ref data[2], value: 1 / x);")]
    [TestCase("var data = new byte[1]; System.Runtime.CompilerServices.Unsafe.WriteUnaligned(value: 1 / x, destination: ref data[2]);")]
    public void InterlockedAndUnsafeAddressFaultsPreserveSourceArgumentOrder(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { try { "
                + body
                + " } catch (System.NullReferenceException) { return 1; } catch (System.IndexOutOfRangeException) { return 2; } "
                + "catch (System.DivideByZeroException) { return 3; } return 0; } public class Box { public int Value; }"
        );
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = true };
        var lowering = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var input = context.Parameters.Single().Entry;
        var replay = new IrProgramInterpreter(subject.Factory).Execute(
            lowering.Program,
            System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.Add(input, subject.Value(input, 0))
        );

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger((int)subject.Invoke([0])!)));
    }

    [Test]
    public void ShadowCallSkeletonRefusesInterlockedAndUnsafeCalls()
    {
        using var interlocked = TypedProgramSubject.Create("int Target(int x) => System.Threading.Interlocked.Increment(ref x);");
        using var unsafeCall = TypedProgramSubject.Create("int Target(float f) => System.Runtime.CompilerServices.Unsafe.As<float, int>(ref f);");

        Assert.That(interlocked.LowerShadowSourceCalls().IsExact, Is.False);
        Assert.That(unsafeCall.LowerShadowSourceCalls().IsExact, Is.False);
    }

    [Test]
    public void SpoofedSourceUnsafeClassIsNotTreatedAsFrameworkUnsafe()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        const string source = """
            namespace System.Runtime.CompilerServices
            {
                public static class Unsafe
                {
                    public static ref TTo As<TFrom, TTo>(ref TFrom source) => throw new System.NotSupportedException();
                }
            }
            public static class Subject
            {
                public static int Target(float f) => System.Runtime.CompilerServices.Unsafe.As<float, int>(ref f);
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "SpoofedUnsafe",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var syntax = tree.GetRoot(token).DescendantNodes().OfType<MethodDeclarationSyntax>().Last();
        var model = compilation.GetSemanticModel(tree);
        var method = model.GetDeclaredSymbol(syntax, token)!;
        var context = new TotalLoweringContext(new IrFactory(), method)
        {
            AdmitsReferenceParameters = true,
            AdmitsUnknownInitializerCalls = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(syntax, model, token)!,
            context,
            static _ => true,
            null,
            token,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.IsOpaqueCall(context.Factory, call.Operation), Is.True);
        Assert.That(IrOpaqueCallSite.Effects(context.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(IrOpaqueCallSite.IsInductiveRootCall(context.Factory, call.Operation), Is.False);
        Assert.That(instructions.OfType<IrThrowInstruction>().Any(static item => item.ExceptionKind == IrExceptionKind.Unknown), Is.True);
    }

    [TestCase("public static unsafe void Target(int x) { _ = ExternalRefLib.Native.ExportPtr(ref x); }", true)]
    [TestCase("public static unsafe void Target(int x) { ExternalRefLib.Native.ExportOutPtr(ref x, out _); }", true)]
    [TestCase("public static unsafe int Target(int x) => System.Threading.Interlocked.Increment(ref ExternalRefLib.Native.PickAndExport(ref x, out _));", true)]
    [TestCase("public static int Target(int x) => ExternalRefLib.Native.Mutate(ref x);", false)]
    [TestCase("public static int Target(int x) { ref int r = ref ExternalRefLib.Native.Pick(ref x, ref x); return r; }", true)]
    public void ExternalMetadataRefCallsTrackAddressEscapesBySignature(string member, bool escapes)
    {
        var (lowered, context, symbol) = LowerAgainstExternalRefLib(member);
        var x = symbol.Parameters[0];

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(context.HasEscapedAddresses, Is.EqualTo(escapes));
        Assert.That(context.HasForgottenCell(x), Is.EqualTo(escapes));
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var calls = instructions.OfType<IrCallInstruction>().ToArray();
        Assert.That(calls, Is.Not.Empty);
        Assert.That(IrOpaqueCallSite.Effects(context.Factory, calls[0].Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(instructions.OfType<IrThrowInstruction>().Any(static item => item.ExceptionKind == IrExceptionKind.Unknown), Is.True);
    }

    [Test]
    public void ExternalMutableRefAssignmentForgetsExposedLocalsAndNestedCallLowers()
    {
        var (mutated, mutatedContext, _) = LowerAgainstExternalRefLib(
            "public static int Target(int x, int y) { ExternalRefLib.Native.Pick(ref x, ref y) = 42; return x + y; }"
        );
        Assert.That(mutated.IsExact, Is.True, mutated.Classification.Abstention.ToString());
        var xVar = mutatedContext.Parameters[0].Current;
        var yVar = mutatedContext.Parameters[1].Current;
        var written = mutated.Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrAssignInstruction>()
            .Select(static assign => assign.Target)
            .ToHashSet();
        Assert.That(written, Does.Contain(xVar));
        Assert.That(written, Does.Contain(yVar));
        Assert.That(
            mutated.Program.Blocks.SelectMany(static block => block.Instructions)
                .OfType<IrCallInstruction>()
                .Select(call => IrOpaqueCallSite.Effects(mutatedContext.Factory, call.Operation)),
            Is.All.EqualTo(IrOpaqueCallEffects.All)
        );
        Assert.That(
            mutated.Program.Blocks.SelectMany(static block => block.Instructions)
                .OfType<IrThrowInstruction>()
                .Any(static item => item.ExceptionKind == IrExceptionKind.Unknown),
            Is.True
        );

        var (nested, nestedContext, _) = LowerAgainstExternalRefLib(
            "public static int Target(int[] a, int i) => System.Threading.Interlocked.Increment(ref ExternalRefLib.Native.Pick(ref a[i], ref a[0]));"
        );
        Assert.That(nested.IsExact, Is.True, nested.Classification.Abstention.ToString());
        Assert.That(nestedContext.HasEscapedAddresses, Is.False);
    }

    [TestCase("public static int Target(ExternalRefLib.Box box, int x) => box.Mutate(ref x);", false)]
    [TestCase("public static int Target(ExternalRefLib.Box box, int i) => box.GetRef(i);", false)]
    [TestCase("public static int Target(ExternalRefLib.Box box, int i) { box.GetRef(i) = 42; return i; }", false)]
    [TestCase("public static int Target(ExternalRefLib.Box box, int i) => System.Threading.Interlocked.Increment(ref box.GetRef(i));", false)]
    [TestCase("public static unsafe void Target(ExternalRefLib.Box box, int x) { _ = box.ExportPtr(ref x); }", true)]
    [TestCase("public static int Target(ExternalRefLib.Box box, int x) { ref int r = ref box.Pick(ref x); return r; }", true)]
    [TestCase("public static int Target(ExternalRefLib.Slot slot, int x) { slot.Bump(ref x); return slot.Value + x; }", false)]
    [TestCase("public static int Target(ExternalRefLib.Slot slot) { slot.GetRef() = 7; return slot.Value; }", false)]
    public void ExternalInstanceMetadataRefCallsLowerWithOpaqueAllEffectsAndEscapeTracking(string member, bool escapes)
    {
        var (lowered, context, symbol) = LowerAgainstExternalRefLib(member);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(context.HasEscapedAddresses, Is.EqualTo(escapes));
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var calls = instructions.OfType<IrCallInstruction>().ToArray();
        Assert.That(calls, Is.Not.Empty);
        Assert.That(IrOpaqueCallSite.Effects(context.Factory, calls[0].Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(instructions.OfType<IrThrowInstruction>().Any(static item => item.ExceptionKind == IrExceptionKind.Unknown), Is.True);
        if (symbol.Parameters[0].Type.IsValueType)
        {
            var slotVar = context.Parameters[0].Current;
            Assert.That(instructions.OfType<IrAssignInstruction>().Select(static assign => assign.Target), Does.Contain(slotVar));
        }
        if (escapes)
        {
            Assert.That(context.HasForgottenCell(symbol.Parameters[1]), Is.True);
        }
    }

    [Test]
    public void ExternalInstanceMetadataRefCallPreservesReceiverNullCheckOrder()
    {
        var (nullFirst, nullContext, _) = LowerAgainstExternalRefLib(
            "public static int Target(int x) { ExternalRefLib.Box box = null; try { return box.Mutate(ref x, 1 / x); } catch (System.DivideByZeroException) { return 3; } catch (System.NullReferenceException) { return 1; } }"
        );
        Assert.That(nullFirst.IsExact, Is.True, nullFirst.Classification.Abstention.ToString());
        var input = nullContext.Parameters.Single().Entry;
        var zero = new IrInterpreter(nullContext.Factory).Evaluate(nullContext.Factory.Integer(0)).Value!;
        var replay = new IrProgramInterpreter(nullContext.Factory).Execute(
            nullFirst.Program,
            System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.Add(input, zero)
        );
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(3)));

        var (sharpProofRejected, _, _) = LowerAgainstExternalRefLib(
            "public static void Target(SharpProof.InternalBox box, int x) { box.Touch(ref x); }"
        );
        Assert.That(sharpProofRejected.IsExact, Is.False);
    }

    [Test]
    public void SharpProofApiMetadataRefCallStaysRejected()
    {
        var (lowered, _, _) = LowerAgainstExternalRefLib(
            "public static void Target(int x) { SharpProof.InternalMarker.Touch(ref x); }"
        );
        Assert.That(lowered.IsExact, Is.False);
    }

    private static (FrontendProgramLoweringResult Lowered, TotalLoweringContext Context, IMethodSymbol Symbol)
        LowerAgainstExternalRefLib(string member)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        const string libSource = """
            namespace ExternalRefLib
            {
                public static unsafe class Native
                {
                    public static int* ExportPtr(ref int x) => null;
                    public static void ExportOutPtr(ref int x, out int* p) { p = null; }
                    public static ref int PickAndExport(ref int x, out int* p) { p = null; return ref x; }
                    public static ref int Pick(ref int a, ref int b) => ref a;
                    public static int Mutate(ref int x) => x;
                }
                public sealed unsafe class Box
                {
                    private int _value;
                    public int Mutate(ref int x) => x;
                    public int Mutate(ref int x, int y) => x + y;
                    public ref int GetRef(int i) => ref _value;
                    public ref int Pick(ref int x) => ref x;
                    public int* ExportPtr(ref int x) => null;
                }
                public struct Slot
                {
                    private static int s_scratch;
                    public int Value;
                    public void Bump(ref int x) { Value += x; }
                    public ref int GetRef() => ref s_scratch;
                }
            }
            namespace SharpProof
            {
                public static class InternalMarker
                {
                    public static void Touch(ref int x) { }
                }
                public sealed class InternalBox
                {
                    public void Touch(ref int x) { }
                }
            }
            """;
        var libCompilation = CSharpCompilation.Create(
            "ExternalRefLib",
            [CSharpSyntaxTree.ParseText(libSource, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: token)],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
        CompilationAssert.NoErrors(libCompilation);
        using var stream = new System.IO.MemoryStream();
        CompilationAssert.EmitSucceeded(libCompilation.Emit(stream, cancellationToken: token));
        var libRef = MetadataReference.CreateFromImage(stream.ToArray());

        var tree = CSharpSyntaxTree.ParseText(
            "public static class Subject { " + member + " }",
            new CSharpParseOptions(LanguageVersion.Preview),
            cancellationToken: token
        );
        var compilation = CSharpCompilation.Create(
            "ExternalRefConsumer",
            [tree],
            [.. TestMetadataReferences.Platform, libRef],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
        CompilationAssert.NoErrors(compilation);
        var syntax = tree.GetRoot(token).DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var model = compilation.GetSemanticModel(tree);
        var symbol = model.GetDeclaredSymbol(syntax, token)!;
        var context = new TotalLoweringContext(new IrFactory(), symbol)
        {
            Compilation = compilation,
            AdmitsReferenceParameters = true,
            AdmitsOutParameters = true,
            AdmitsUnknownInitializerCalls = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(syntax, model, token)!,
            context,
            static _ => true,
            null,
            token,
            opaqueCalls: true
        );
        return (lowered, context, symbol);
    }

    private static FrontendProgramLoweringResult LowerUnsafeMember(string source)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "InterlockedPointerSubject",
            [tree],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var declaration = tree
            .GetRoot(token)
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Target");
        var symbol = (IMethodSymbol)model.GetDeclaredSymbol(declaration, token)!;
        var graph = ControlFlowGraph.Create(declaration, model, token)!;
        var context = new TotalLoweringContext(new IrFactory(singleThreaded: true), symbol)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsOutParameters = true,
            AdmitsReferenceParameters = true,
        };
        context.ModelReceiver();
        return RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static frame =>
            {
                frame.SourceCallPreconditions = [];
                return true;
            },
            resolveIl: null,
            token,
            opaqueCalls: true
        );
    }

    private static FrontendProgramLoweringResult LowerClaim(TypedProgramSubject subject)
    {
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsReferenceParameters = true,
            AdmitsOutParameters = true,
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
}
