using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class RefPointerArrayDynamicLocalLoweringTests
{
    private const string SupportingTypes = """
        using System;
        using System.Collections.Generic;
        using System.Runtime.InteropServices;

        public struct Point
        {
            public int X;
            public int Y;
            public Point(int x, int y) { X = x; Y = y; }
            public readonly int Sum() => X + Y;
            public void Shift() { X++; }
        }

        public readonly struct ReadOnlyPoint
        {
            public readonly int X;
            public ReadOnlyPoint(int x) { X = x; }
            public int GetX() => X;
        }

        public unsafe class Holder
        {
            public int Count;
            public string? Name;
            public Point Location;
            public int* Pointer;
            public delegate*<int> Callback;
            public static int SharedCount;
            public virtual ref int GetRef(int index) => ref Count;
            public virtual ref readonly int ReadOnlyRef => ref Count;
        }

        public interface IRefStore
        {
            ref int Slot(int index);
            ref Point PointSlot(int index);
            ref readonly string NameSlot { get; }
        }
        """;

    [TestCase("string Target(string[] items, int i) { if (i < 0) throw new ArgumentOutOfRangeException(); ref string r = ref items[i]; r = \"ok\"; return r; }")]
    [TestCase("int Target(string[] items, int i) { ref readonly string r = ref items[i]; return r == null ? 0 : r.Length; }")]
    [TestCase("string Target(string[] items, int i) { ref string r = ref items[i]; r ??= \"fallback\"; return r; }")]
    [TestCase("double Target(double[] values, int i) { ref double r = ref values[i]; r += 1.5; return r; }")]
    [TestCase("int Target(int[,] grid, int r, int c) { try { ref int cell = ref grid[r, c]; cell = 5; return cell; } catch { return -1; } }")]
    [TestCase("int Target(Point[] points, int i) { ref readonly Point p = ref points[i]; return p.X + p.Sum(); }")]
    [TestCase("void Target(Point[] points, int i) { if (i < 0) throw new ArgumentException(); ref Point p = ref points[i]; p.X = 7; p.Y++; }")]
    [TestCase("int Target(ReadOnlyPoint[] points, int i) { ref readonly var p = ref points[i]; return p.GetX(); }")]
    [TestCase("T Target<T>(T[] items, int i) { ref T r = ref items[i]; return r; }")]
    [TestCase("int Target(int[][] jagged, int i) { ref int[] row = ref jagged[i]; return row == null ? 0 : row.Length; }")]
    [TestCase("int Target(int[][][] cube, int i) { try { ref int[][] plane = ref cube[i]; return plane == null ? 0 : plane.Length; } catch { return 0; } }")]
    [TestCase("object Target(dynamic[] values, int i) { ref dynamic r = ref values[i]; r = null; return r; }")]
    [TestCase("int Target(Holder box) { if (box == null) throw new ArgumentNullException(); ref int r = ref box.Count; r += 2; r++; return r; }")]
    [TestCase("int Target(Holder box, bool flag) { ref int r = ref box.Count; r = flag ? 1 : 2; return r; }")]
    [TestCase("string Target(Holder box) { ref string? r = ref box.Name; r ??= \"x\"; return r; }")]
    [TestCase("void Target(Holder box) { ref Point p = ref box.Location; p.X = 4; p.Y += 1; }")]
    [TestCase("int Target() { try { ref int r = ref Holder.SharedCount; r++; return r; } catch { return 0; } }")]
    [TestCase("int Target(Span<int> span, int i) { if (i < 0) throw new ArgumentOutOfRangeException(); ref int r = ref span[i]; r += 3; return r; }")]
    [TestCase("byte Target(ReadOnlySpan<byte> span, int i) { try { ref readonly byte b = ref span[i]; return b; } catch { return 0; } }")]
    [TestCase("void Target(Span<Point> span, int i) { ref Point p = ref span[i]; p.X = 9; p.Y++; }")]
    [TestCase("int Target(Dictionary<string, int> map, string key) { ref int r = ref CollectionsMarshal.GetValueRefOrNullRef(map, key); r = 5; return r; }")]
    [TestCase("int Target(Dictionary<string, int> map, string key) { ref int r = ref CollectionsMarshal.GetValueRefOrAddDefault(map, key, out bool exists); if (!exists) r = 1; return r; }")]
    [TestCase("byte Target(ReadOnlySpan<byte> span) { ref byte r = ref MemoryMarshal.GetReference(span); return r; }")]
    [TestCase("int Target(int[] items) { ref int r = ref MemoryMarshal.GetArrayDataReference(items); r = 3; return r; }")]
    [TestCase("int Target(IRefStore store, int i) { try { ref int r = ref store.Slot(i); r++; return r; } catch { return 0; } }")]
    [TestCase("void Target(IRefStore store, int i) { ref Point p = ref store.PointSlot(i); p.X = 3; }")]
    [TestCase("int Target(IRefStore store) { ref readonly string s = ref store.NameSlot; return s == null ? 0 : s.Length; }")]
    [TestCase("int Target(Holder box, int i) { ref int r = ref box.GetRef(i); r = 4; return r; }")]
    [TestCase("int Target(Holder box) { ref readonly int r = ref box.ReadOnlyRef; return r; }")]
    [TestCase("int Target(int value) { try { int local = value; ref int r = ref local; r += 5; return local; } catch { return 0; } }")]
    [TestCase("int Target(int value, bool flag) { ref int r = ref value; r = flag ? 10 : 20; return value; }")]
    [TestCase("int Target() { Point p = new Point(1, 2); ref Point r = ref p; r.X = 5; r.Y++; return p.X + p.Y; }")]
    [TestCase("void Target(ref int value) { ref int r = ref value; r = 7; }")]
    [TestCase("int Target(in int value) { ref readonly int r = ref value; return r + 1; }")]
    [TestCase("int Target(Holder[] boxes, int i) { ref Holder b = ref boxes[i]; b.Count = 5; return b.Count; }")]
    [TestCase("int Target(int[] items) { ref int r = ref items[0]; r = ref items[1]; return r; }")]
    [TestCase("int Target(int[] items) { ref int r = ref items[0]; ref int s = ref r; return s; }")]
    [TestCase("int Target(int[] items) { ref readonly int r = ref items[0]; r = ref items[1]; return r; }")]
    [TestCase("int Target(int[] items, bool flag) { ref int r = ref items[0]; r = ref items[1]; r = flag ? 1 : 2; return r; }")]
    [TestCase("int Target(Span<int> span) { ref int r = ref span[0]; r = ref span[1]; r++; return r; }")]
    [TestCase("void Target(int value, ref int output) { ref int r = ref value; r = ref output; r = 7; }")]
    [TestCase("int Target(Holder box, int value) { ref int r = ref value; r = ref box.Count; r++; return r; }")]
    [TestCase("int Target(Point a, Point b) { ref Point p = ref a; p = ref b; p.X = 5; return b.X; }")]
    [TestCase("int Target(int x, int y) { ref int r = ref x; r = ref y; try { r++; return r; } finally { y++; } }")]
    [TestCase("int Target(int x, int y) { ref int r = ref x; try { r = ref y; } catch { return -1; } return r; }")]
    [TestCase("int Target(int x, int y) { ref int r = ref x; try { r = ref y; } finally { x++; } return r; }")]
    [TestCase(
        "int Target(int[] items, int i) { ref int r = ref items[0]; r = ref items[i]; try { i = 0; return r; } finally { items[0]++; } }"
    )]
    [TestCase(
        "int Target(int x, int y, bool flag) { ref int r = ref x; try { r = ref y; try { if (flag) r++; return r; } finally { x++; } } catch { return -1; } }"
    )]
    public void RefLocalsLowerAcrossTargetsAndControlFlow(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var lowered = LowerUnsafeMember(member);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("void Target(ref int value) { ref int r = ref value; r = 7; }")]
    [TestCase("void Target(ref int value) { ref int r = ref value; ref int second = ref r; second++; }")]
    public void RefLocalAliasingWritableRefParameterEmitsParameterWrite(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var lowered = LowerUnsafeMember(member);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var writes = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrWriteInstruction>();
        Assert.That(writes.Any(static write => write.Region == IrWriteRegion.Parameter), Is.True);
    }

    [TestCase("int Target(int[] items, bool flag) { ref int r = ref items[0]; if (flag) r = ref items[1]; return r; }")]
    [TestCase("int Target(int[] items, int n) { ref int r = ref items[0]; while (n-- > 0) r = ref items[1]; return r; }")]
    [TestCase("int Target(int[] items) { ref int r = ref items[0]; try { r = ref items[1]; } catch { return r; } return r; }")]
    [TestCase(
        "int Target(int x, int y, bool flag) { ref int r = ref x; r = ref y; try { x++; } finally { if (flag) r = ref x; } return r; }"
    )]
    [TestCase(
        "int Target(int x, int y, bool flag) { ref int r = ref x; try { throw null!; } catch { do { if (r == x) return 1; r = ref y; } while (flag); return 0; } }"
    )]
    [TestCase(
        "int Target(int x, int y, bool flag) { ref int r = ref x; try { return 0; } finally { do { if (r != x) x++; r = ref y; } while (flag); } }"
    )]
    [TestCase("int Target(int[] items, bool flag) { ref int r = ref items[0]; if (flag) r = ref items[1]; ref int s = ref r; return s; }")]
    [TestCase("void Target(Point[] points) { ref Point p = ref points[0]; p.Shift(); }")]
    [TestCase("int Target(int x) { Func<int> f = () => x; ref int r = ref x; r = 1; return f(); }")]
    public void UnsupportedRefLocalPatternsRemainClosed(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var lowered = LowerUnsafeMember(member);

        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase("int Target(int* value) { if (value is null) throw new ArgumentNullException(); return value is not null ? 1 : 0; }")]
    [TestCase("bool Target(int* value) => value is null;")]
    [TestCase("bool Target(int* value) => value is not null;")]
    [TestCase("bool Target(delegate*<int> fn) => fn is null;")]
    [TestCase("bool Target(delegate*<int> fn) => fn is not null;")]
    [TestCase("int* Target(int* a, int* b, bool flag) { try { int* p = flag ? a : b; if (p is null) throw new InvalidOperationException(); return p; } catch { return null; } }")]
    [TestCase("int* Target(int*[] values, int i) { ref int* p = ref values[i]; p = null; return p; }")]
    [TestCase("int* Target(int* value) { int* local = value; ref int* p = ref local; p = default; return local; }")]
    [TestCase("int* Target(Holder box) { ref int* p = ref box.Pointer; p = null; return p; }")]
    [TestCase("delegate*<int> Target(Holder box) { ref delegate*<int> fn = ref box.Callback; fn = null; return fn; }")]
    [TestCase("int Target(int n) { try { int*[,] grid = new int*[2, 2]; return grid is null ? 0 : 1; } catch { return 0; } }")]
    public void PointerLocalsAndRefAliasesLowerInRegionsAndPatterns(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var lowered = LowerUnsafeMember(member);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("int Target(int n) { try { int[][,] grids = new int[n][,]; return grids is null ? 0 : grids.Length; } catch { return -1; } }")]
    [TestCase("int Target() { try { int[,][] table = default; return table is null ? 0 : 1; } catch { return -1; } }")]
    [TestCase("int Target() { try { int[][] rows = default; return rows is null ? 0 : rows.Length; } catch { return -1; } }")]
    [TestCase("int Target(int n, int m) { try { dynamic[,] grid = new dynamic[n, m]; return grid is null ? 0 : 1; } catch { return -1; } }")]
    [TestCase("int Target(int n) { try { int[][,] grids = new int[n][,]; if (n > 0) grids[0] = new int[1, 1]; return grids.Length; } catch { return -1; } }")]
    [TestCase("async System.Threading.Tasks.Task<int[][]> Target(int n) { if (n < 0) throw new ArgumentOutOfRangeException(); int[][] rows = new int[n][]; await System.Threading.Tasks.Task.Yield(); return rows; }")]
    [TestCase("async System.Threading.Tasks.Task<int[][]> Target() { int[][] rows = default; await System.Threading.Tasks.Task.Yield(); return rows; }")]
    public void MixedAndAsyncArrayLocalsLowerInRegions(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var lowered = LowerUnsafeMember(member, admitsAsync: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("object Target() { dynamic d = default; return d; }")]
    [TestCase("bool Target(dynamic value) => value is null;")]
    [TestCase("bool Target(dynamic value) => value is not null;")]
    [TestCase("object Target(object a, object b, bool flag) { dynamic d = flag ? a : b; return d; }")]
    [TestCase("object Target(object a, object b) { dynamic d = a ?? b; return d; }")]
    [TestCase("object Target(object a, object b) { dynamic d = a; d ??= b; return d; }")]
    [TestCase("object Target() { dynamic d = DateTime.UtcNow; return d; }")]
    [TestCase("object Target(double x) { dynamic d = x; return d; }")]
    [TestCase("object Target(Point p) { dynamic d = p; return d; }")]
    [TestCase("object Target(dynamic[] items, int i, object fallback) { try { dynamic item = items[i]; items[i] = item ?? fallback; return items[i]; } catch { return null; } }")]
    [TestCase("void Target(dynamic[] items, int i, object a, object b, bool flag) { items[i] = flag ? a : b; }")]
    [TestCase("object Target(dynamic[] items, int i, object fallback) { return items[i] ??= fallback; }")]
    public void DynamicLocalsCapturesBoxingAndElementsLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var lowered = LowerUnsafeMember(member);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    private static FrontendProgramLoweringResult LowerUnsafeMember(string member, bool admitsAsync = false)
    {
        var modifier = admitsAsync ? "" : "unsafe ";
        var source = SupportingTypes + "\npublic static " + modifier + "class Subject { public static " + member + " }";
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), "locals-subject.cs");
        var compilation = CSharpCompilation.Create(
            "LocalsSubject",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var methodSyntax = tree
            .GetRoot(TestContext.CurrentContext.CancellationToken)
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static syntax => syntax.Identifier.ValueText == "Target");
        var symbol = model.GetDeclaredSymbol(methodSyntax, TestContext.CurrentContext.CancellationToken)!;
        var graph = ControlFlowGraph.Create(methodSyntax, model, TestContext.CurrentContext.CancellationToken)!;
        var context = new TotalLoweringContext(new IrFactory(), symbol)
        {
            Compilation = compilation,
            AdmitsAsync = admitsAsync,
            AdmitsOutParameters = true,
            AdmitsReferenceParameters = true,
            AdmitsUnknownInitializerCalls = true,
        };
        return RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            static _ => null,
            opaqueCalls: true
        );
    }
}
