using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class PointerReadAndWorkBudgetLoweringTests
{
    private const string UnsafeFixtures = """
        public unsafe struct Packet
        {
            public fixed byte Bytes[16];
            public fixed int Ints[4];
            public fixed long Longs[2];
            public fixed double Doubles[4];
            public fixed float Singles[4];
            public fixed char Chars[8];
            public fixed ushort UShorts[4];
            public fixed uint UInts[4];
            public fixed ulong ULongs[2];
            public fixed short Shorts[4];
            public fixed sbyte SBytes[8];
            public fixed bool Bools[4];
            public byte ReadSelf(int i) => Bytes[i];
            public int ReadSelfConst() => Ints[2];
        }
        public struct Point
        {
            public int X;
            public int Y;
            public void Inc() { X++; }
            public readonly int Sum() => X + Y;
        }
        public struct NestedPoint
        {
            public Point Inner;
        }
        public unsafe sealed class Holder
        {
            public Packet Header;
            public byte* BytesPtr;
            public int* IntsPtr;
            public static int* StaticPtr;
        }
        """;

    [TestCase("public static unsafe byte Target(Packet p) => p.Bytes[0];")]
    [TestCase("public static unsafe byte Target(Packet p, int i) => p.Bytes[i];")]
    [TestCase("public static unsafe int Target(Packet p, uint i) => p.Ints[i];")]
    [TestCase("public static unsafe long Target(Packet p, int i) => p.Longs[i];")]
    [TestCase("public static unsafe double Target(Packet p, int i) => p.Doubles[i];")]
    [TestCase("public static unsafe float Target(Packet p, int i) => p.Singles[i];")]
    [TestCase("public static unsafe char Target(Packet p, int i) => p.Chars[i];")]
    [TestCase("public static unsafe ushort Target(Packet p, int i) => p.UShorts[i];")]
    [TestCase("public static unsafe uint Target(Packet p, int i) => p.UInts[i];")]
    [TestCase("public static unsafe ulong Target(Packet p, int i) => p.ULongs[i];")]
    [TestCase("public static unsafe short Target(Packet p, int i) => p.Shorts[i];")]
    [TestCase("public static unsafe sbyte Target(Packet p, int i) => p.SBytes[i];")]
    [TestCase("public static unsafe bool Target(Packet p, int i) => p.Bools[i];")]
    [TestCase("public static unsafe byte Target(Packet p, nint i) => p.Bytes[i];")]
    [TestCase("public static unsafe byte Target(Holder h, int i) => h.Header.Bytes[i];")]
    [TestCase("public static unsafe void Target(Packet p, byte v) { p.Bytes[0] = v; }")]
    [TestCase("public static unsafe void Target(Holder h, byte v) { h.Header.Bytes[15] = v; }")]
    [TestCase("public static unsafe int Target(nint addr) => *(int*)addr;")]
    [TestCase("public static unsafe long Target(nint addr) => *(long*)addr;")]
    [TestCase("public static unsafe byte Target(nint addr) => *(byte*)addr;")]
    [TestCase("public static unsafe double Target(nint addr) => *(double*)addr;")]
    [TestCase("public static unsafe float Target(nint addr) => *(float*)addr;")]
    [TestCase("public static unsafe Point Target(nint addr) => *(Point*)addr;")]
    [TestCase("public static unsafe T Target<T>(nint addr) where T : unmanaged => *(T*)addr;")]
    [TestCase("public static unsafe int Target(nint addr, int i) => ((int*)addr)[i];")]
    [TestCase("public static unsafe T Target<T>(nint addr, int i) where T : unmanaged => ((T*)addr)[i];")]
    [TestCase("public static unsafe int Target(nint addr, int offset) => *((int*)addr + offset);")]
    [TestCase("public static unsafe int Target(nint addr, int offset) => *(offset + (int*)addr);")]
    [TestCase("public static unsafe int Target(nint addr, int offset) => *((int*)addr - offset);")]
    [TestCase("public static unsafe int Target(nint addr) => checked(*(int*)(long)addr);")]
    [TestCase("public static unsafe int Target(int* p) => *p;")]
    [TestCase("public static unsafe int Target(int* p, int i) => p[i];")]
    [TestCase("public static unsafe int Target(int** rows, int i) => *rows[i];")]
    [TestCase("public static unsafe int Target(int* p) => *Select(p); static unsafe int* Select(int* p) => p;")]
    [TestCase("public static unsafe int Target(int* p, int i) => Select(p)[i]; static unsafe int* Select(int* p) => p;")]
    [TestCase("public static unsafe int Target(int* p, int* q) => *(p = q);")]
    [TestCase("public static unsafe void Target(int* p, int* q) { *(p = q) = 3; }")]
    [TestCase("public static unsafe void Target(int** rows, int i, int value) { *rows[i] = value; }")]
    [TestCase("public static unsafe void Target(int* p) { *Select(p) = 1; } static unsafe int* Select(int* p) => p;")]
    [TestCase("public static unsafe int Target(Point* p) => p->X;")]
    [TestCase("public static unsafe int Target(int* p) { int* local = p; return *local; }")]
    [TestCase("public static unsafe int Target(int x) => *&x;")]
    [TestCase("public static unsafe int* Target(int x) => &x;")]
    [TestCase("public static unsafe int Target(Point s) => (&s)->X;")]
    [TestCase("public static unsafe byte Target(Holder h, int i) => h.BytesPtr[i];")]
    [TestCase("public static unsafe int Target(Holder h) => *h.IntsPtr;")]
    [TestCase("public static unsafe int Target() => *Holder.StaticPtr;")]
    [TestCase("public static unsafe int Target(nint addr) => ((Point*)addr)->X;")]
    [TestCase("public static unsafe int Target(nint addr) => ((Point*)addr)->Sum();")]
    [TestCase("public static unsafe int Target() => *(int*)null;")]
    [TestCase("public static unsafe void Target(nint addr) { *(int*)addr = 1; }")]
    [TestCase("public static unsafe void Target(nint addr, int i) { ((int*)addr)[i] = 1; }")]
    [TestCase("public static unsafe void Target(nint addr) { ((Point*)addr)->X = 1; }")]
    [TestCase("public static unsafe void Target(int* p) { *p = 1; }")]
    [TestCase("public static unsafe void Target(int* p, int i, int v) { p[i] = v; }")]
    [TestCase("public static unsafe void Target(Point* p) { p->X = 1; }")]
    [TestCase("public static unsafe void Target(Point* p) { (*p).X = 1; }")]
    [TestCase("public static unsafe void Target(NestedPoint* p) { p->Inner.X = 1; }")]
    [TestCase("public static unsafe void Target(NestedPoint* p) { (*p).Inner.X = 1; }")]
    [TestCase("public static unsafe void Target(NestedPoint* p, int i) { p[i].Inner.X = 1; }")]
    [TestCase("public static unsafe void Target(nint addr) { ((NestedPoint*)addr)->Inner.X = 1; }")]
    [TestCase("public static unsafe void Target(int x) { *&x = 1; }")]
    [TestCase("public static unsafe void Target(Packet p, int i) { p.Bytes[i] = 1; }")]
    [TestCase("public static unsafe void Target(int* p) { *p += 1; }")]
    [TestCase("public static unsafe void Target(int* p) { (*p)++; }")]
    [TestCase("public static unsafe int Target(int* p) => (*p)++;")]
    [TestCase("public static unsafe int Target(int* p) => ++(*p);")]
    [TestCase("public static unsafe void Target(int* p, int i) { p[i] += 1; }")]
    [TestCase("public static unsafe void Target(Point* p) { p->X += 1; }")]
    [TestCase("public static unsafe void Target(NestedPoint* p) { p->Inner.X += 1; }")]
    [TestCase("public static unsafe void Target(int** rows, int i) { *rows[i] += 1; }")]
    [TestCase("public static unsafe void Target(nint addr, int i) { ((int*)addr)[i] += 1; }")]
    [TestCase("public static unsafe void Target(int x) { *&x += 1; }")]
    [TestCase("public static unsafe void Target(int* p) { checked { (*p)++; } }")]
    [TestCase("public static unsafe void Target(int* p) { *p += ReadDelta(); } static int ReadDelta() => 2;")]
    [TestCase("public static unsafe void Target(int n) { System.ReadOnlySpan<byte> s = stackalloc byte[n]; }")]
    [TestCase("public static unsafe void Target() { System.Span<byte> s = stackalloc byte[3] { 1, 2, 3 }; }")]
    [TestCase("public static unsafe void Target<T>(int n) where T : unmanaged { System.Span<T> s = stackalloc T[n]; }")]
    public void PointerReadsAndFixedBuffersLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = LowerUnsafe(UnsafeFixtures + "\npublic static class C { " + member + " }", "Target");

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        Assert.That(result.ConstructionLimitExceeded, Is.False);
    }

    [TestCase("public static unsafe void Target(Packet p, int i) { p.Bytes[i] = 1; }", nameof(IrWriteRegion.Local))]
    [TestCase("public static unsafe void Target(Packet p, ulong i) { p.Ints[i] = 1; }", nameof(IrWriteRegion.Local))]
    [TestCase("public static unsafe void Target(Holder h, uint i) { h.Header.Bytes[i] = 1; }", nameof(IrWriteRegion.Field))]
    public void DynamicFixedBufferStoresGuardTheTrackedWrite(string member, string region)
    {
        var result = LowerUnsafe(UnsafeFixtures + "\npublic static class C { " + member + " }", "Target");

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrWriteInstruction>().Any(write =>
            write.Region.ToString() == region && (write.Region == IrWriteRegion.Local || write.Target != null)), Is.True);
        Assert.That(instructions.OfType<IrCallInstruction>().Any(call =>
            IrOpaqueCallSite.Effects(result.Program.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
    }

    [TestCase("public static unsafe void Target(Packet p) { p.Bytes[16] = 1; }")]
    [TestCase("public static unsafe void Target(Packet p) { p.Bytes[-1] = 1; }")]
    [TestCase("public static unsafe void Target(NestedPoint* p) { ref int r = ref p->Inner.X; r = 1; }")]
    [TestCase("public static unsafe void Target(Packet p, int i) { p.Bytes[i] += 1; }")]
    [TestCase("public static unsafe void Target(nint addr) { ((Point*)addr)->Inc(); }")]
    [TestCase("public static unsafe void Target(Packet p) { Take(ref p.Bytes[0]); } static void Take(ref byte b) { b = 1; }")]
    [TestCase("public static unsafe void Target(nint addr) { ref int r = ref ((int*)addr)[0]; r = 1; }")]
    [TestCase("public static unsafe int Target(int x) => __refvalue(__makeref(x), int);")]
    public void UnsafePointerWritesAndAddressEscapesStayUnsupported(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = LowerUnsafe(UnsafeFixtures + "\npublic static class C { " + member + " }", "Target");

        Assert.That(result.IsExact, Is.False);
    }

    [TestCase("public static unsafe void Target(int* p) { *p += 1; }")]
    [TestCase("public static unsafe void Target(int* p) { (*p)++; }")]
    [TestCase("public static unsafe void Target(int* p, int i) { p[i] += 1; }")]
    [TestCase("public static unsafe void Target(Point* p) { p->X += 1; }")]
    [TestCase("public static unsafe void Target(NestedPoint* p) { p->Inner.X += 1; }")]
    [TestCase("public static unsafe void Target(int x) { *&x += 1; }")]
    public void PointerCompoundAndIncrementEmitReadAndFullWriteEffects(string member)
    {
        var result = LowerUnsafe(UnsafeFixtures + "\npublic static class C { " + member + " }", "Target");

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var calls = result.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        Assert.That(calls.Any(call =>
            IrOpaqueCallSite.Effects(result.Program.Factory, call.Operation) ==
                (IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.ReadsAmbient | IrOpaqueCallEffects.Throws)), Is.True);
        Assert.That(calls.Any(call =>
            IrOpaqueCallSite.Effects(result.Program.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
    }

    [Test]
    public void CheckedPointerIncrementEmitsOverflowFault()
    {
        var result = LowerUnsafe("public static class C { public static unsafe int Target(int* p) { checked { return ++(*p); } } }", "Target");

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var throws = result.Program.Blocks.Select(block => block.Terminator).OfType<IrThrowInstruction>().ToArray();
        Assert.That(throws.Any(thrown => thrown.ExceptionKind == IrExceptionKind.Overflow), Is.True);
    }

    [Test]
    public void PointerCompoundOnEscapedLocalInvalidatesLocal()
    {
        var source = "public static class C { public static unsafe int Target() { int x = 0; *&x += 1; return x; } }";
        var result = LowerUnsafe(source, "Target");

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var calls = result.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        Assert.That(calls.Any(call =>
            IrOpaqueCallSite.Effects(result.Program.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
    }

    [Test]
    public void FixedBufferReadOnSelfStructLowersExactly()
    {
        var readVar = LowerUnsafe(UnsafeFixtures, "ReadSelf");
        var readConst = LowerUnsafe(UnsafeFixtures, "ReadSelfConst");

        Assert.That(readVar.IsExact, Is.True, readVar.Classification.Abstention.ToString());
        Assert.That(readConst.IsExact, Is.True, readConst.Classification.Abstention.ToString());
    }

    [Test]
    public void CallingManyLargeNonIteratorHelpersStaysWithinWorkBudget()
    {
        var helperBody = string.Concat(Enumerable.Repeat("x = x + 1; ", 300));
        var helpers = string.Concat(
            Enumerable.Range(0, 16).Select(i => $"public static int H{i}(int x) {{ {helperBody} return x; }}\n")
        );
        var calls = string.Concat(Enumerable.Range(0, 16).Select(i => $"sum += H{i}(sum);\n"));
        var source = $$"""
            public static class C
            {
                {{helpers}}
                public static int Target(int x)
                {
                    int sum = x;
                    {{calls}}
                    return sum;
                }
            }
            """;

        var result = LowerUnsafe(source, "Target");

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        Assert.That(result.ConstructionLimitExceeded, Is.False);
    }

    [Test]
    public void CallingMethodOnClassWithManyNonStaticMembersStaysWithinWorkBudget()
    {
        var members = string.Concat(Enumerable.Range(0, 500).Select(i => $"public int M{i}() => {i};\n"));
        var source = $$"""
            public sealed class LargeService
            {
                {{members}}
            }
            public static class C
            {
                public static int Target(LargeService s)
                {
                    int acc = 0;
                    acc += s.M0();
                    acc += s.M1();
                    acc += s.M2();
                    acc += s.M3();
                    acc += s.M4();
                    acc += s.M5();
                    return acc;
                }
            }
            """;

        var result = LowerUnsafe(source, "Target");

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        Assert.That(result.ConstructionLimitExceeded, Is.False);
    }

    [Test]
    public void RepeatedCallsToOversizedCalleeMemoizeWithinSessionAndStayInBudget()
    {
        var hugeBody = string.Concat(Enumerable.Repeat("x = x + 1; ", 1400));
        var calls = string.Concat(Enumerable.Repeat("sum += Huge(sum);\n", 15));
        var source = $$"""
            public static class C
            {
                public static int Huge(int x)
                {
                    {{hugeBody}}
                    return x;
                }
                public static int Target(int x)
                {
                    int sum = x;
                    {{calls}}
                    return sum;
                }
            }
            """;

        var result = LowerUnsafe(source, "Target");

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        Assert.That(result.ConstructionLimitExceeded, Is.False);
    }

    [Test]
    public void CompactOpaqueCallsAndLiteralArgumentsFitMoreCallsWithinInstructionLimit()
    {
        var statements = string.Concat(
            Enumerable.Range(0, 350).Select(i => $"builder.Append(\"item-{i}\", {i});\n")
        );
        var source = $$"""
            public interface IWriter
            {
                void Append(string key, int value);
            }
            public static class C
            {
                public static void Target(IWriter builder)
                {
                    {{statements}}
                }
            }
            """;

        var result = LowerUnsafe(source, "Target");

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        Assert.That(result.ConstructionLimitExceeded, Is.False);
    }

    [Test]
    public void CompactNonVoidOpaqueCallsFitWithinInstructionLimit()
    {
        var statements = string.Concat(
            Enumerable.Range(0, 260).Select(i => $"acc += reader.Read(\"k{i}\");\n")
        );
        var source = $$"""
            public interface IReader
            {
                int Read(string key);
            }
            public static class C
            {
                public static int Target(IReader reader)
                {
                    int acc = 0;
                    {{statements}}
                    return acc;
                }
            }
            """;

        var result = LowerUnsafe(source, "Target");

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        Assert.That(result.ConstructionLimitExceeded, Is.False);
    }

    [Test]
    public void GenuineOverBudgetBodyStillTriggersConstructionLimitExceeded()
    {
        var statements = string.Concat(Enumerable.Repeat("x = x + 1;\n", 1500));
        var source = $$"""
            public static class C
            {
                public static int Target(int x)
                {
                    {{statements}}
                    return x;
                }
            }
            """;

        var result = LowerUnsafe(source, "Target");

        Assert.That(result.IsExact, Is.False);
        Assert.That(result.ConstructionLimitExceeded, Is.True);
    }

    private static FrontendProgramLoweringResult LowerUnsafe(string source, string methodName)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "PointerReadBudgetSubject",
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
            .Single(method => method.Identifier.ValueText == methodName);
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
}
