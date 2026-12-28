using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// Regression tests for generic-inlining FieldStore / NarrowPatternValue crashes
// and expression lowering coverage for nullables, runtime casts/patterns,
// type parameters, sizeof, UTF-8 literals, ranges, record `with`, and conversions.
[TestFixture]
public sealed class W4CrashesAndExpressionLoweringTests
{
    private const string ModeledStructDecl =
        "public readonly struct Pair { public readonly int A; public Pair(int a) { A = a; } } "
        + "public readonly struct EqPair { public readonly int A; public EqPair(int a) { A = a; } public static bool operator ==(EqPair x, EqPair y) => x.A == y.A; public static bool operator !=(EqPair x, EqPair y) => x.A != y.A; public override bool Equals(object? o) => o is EqPair p && p.A == A; public override int GetHashCode() => A; }";

    private const string GenericCrashTypes = """
        public interface IFilterDefinition<T> { }
        public sealed class FilterContext<T> { public IFilterDefinition<T>? FilterDefinition { get; set; } }
        public sealed class DataGrid<T> { public System.Collections.Generic.List<IFilterDefinition<T>> FilterDefinitions { get; } = new(); }
        public sealed class Column<T> { public FilterContext<T> FilterContext { get; } = new(); }
        public sealed class HeaderCell<T>
        {
            public DataGrid<T> DataGrid { get; set; } = new();
            public Column<T> Column { get; set; } = new();
            public void ApplyAdd()
            {
                if (Column.FilterContext.FilterDefinition is { } def)
                { DataGrid.FilterDefinitions.Add(def); }
            }
            public void ApplyInsert()
            {
                if (Column.FilterContext.FilterDefinition is { } def)
                { DataGrid.FilterDefinitions.Insert(0, def); }
            }
            public IFilterDefinition<T>? ApplyIndexSet()
            {
                if (Column.FilterContext.FilterDefinition is { } def)
                { return DataGrid.FilterDefinitions[0] = def; }
                return null;
            }
        }
        public sealed class TreeRowContext<T> { public int Tag; }
        public sealed class TreeViewItem<T>
        {
            public TreeRowContext<T>? CurrentItemContext { get; set; }
            public TreeView<T>? TreeView { get; set; }
            public int OnItemClicked() => TreeView != null ? TreeView.OnItemClick(this) : 0;
        }
        public sealed class TreeView<T>
        {
            public int OnItemClick(TreeViewItem<T> clickedItem) =>
                clickedItem.CurrentItemContext is { } clickedRow ? clickedRow.Tag : -1;
        }
        """;

    // P0 Crash 1: inlined generic callee stores a field-read value of caller's
    // generic type parameter into a List<IFilterDefinition<T>> slot.
    [TestCase("void Target<T>(HeaderCell<T> cell) { cell.ApplyAdd(); }")]
    [TestCase("void Target<T>(HeaderCell<T> cell) { cell.ApplyInsert(); }")]
    [TestCase("IFilterDefinition<T>? Target<T>(HeaderCell<T> cell) => cell.ApplyIndexSet();")]
    // P0 Crash 2: inlined generic callee narrows `is { }` on a field whose bound
    // IR type uses the caller's generic type parameter while the pattern symbol
    // matches the callee's generic type parameter.
    [TestCase("int Target<T>(TreeViewItem<T> item) => item.OnItemClicked();")]
    public void InlinedGenericListStoreAndPatternNarrowingDoNotCrash(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, GenericCrashTypes, admitsUnknownCalls: true);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    // Modeled struct nullable equality with null and negated declaration patterns replay identically to the CLR.
    [TestCase(
        "int Target(int x) { Pair? p = x > 0 ? new Pair(x) : null; return (p == null ? 1 : 0) + (null == p ? 2 : 0) + (p != null ? 4 : 0) + (null != p ? 8 : 0); }"
    )]
    [TestCase(
        "int Target(int x) { EqPair? p = x > 0 ? new EqPair(x) : null; return (p == null ? 1 : 0) + (null == p ? 2 : 0) + (p != null ? 4 : 0) + (null != p ? 8 : 0); }"
    )]
    [TestCase("int Target(int x) { int? n = x > 0 ? x : null; if (n is not { } v) return -1; return v + 10; }")]
    [TestCase("int Target(int x) { int? n = x > 0 ? x : null; if (n is not int v) return -2; return v * 2; }")]
    [TestCase("int Target(int x) { System.DayOfWeek? d = x >= 0 ? (System.DayOfWeek)x : null; int? n = (int?)d; return n ?? -1; }")]
    [TestCase(
        "int Target(int x) { int? n = x >= 0 ? x : null; System.DayOfWeek? d = (System.DayOfWeek?)n; return d.HasValue ? (int)d.Value : -1; }"
    )]
    [TestCase("int Target(int x) { System.DayOfWeek d = (System.DayOfWeek)x; int? n = (int?)d; return n ?? -1; }")]
    [TestCase(
        "int Target(int x) { object o = x > 0 ? (object)true : x < 0 ? (object)false : null; return o is true ? 1 : o is not false ? 2 : 3; }"
    )]
    [TestCase("int Target(int x) { object o = x > 0 ? (object)x : null; return o is 1 ? 10 : o is null or 3 ? 30 : 40; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? (object)(byte)0 : (object)0; return o is 0 ? 1 : 0; }")]
    [TestCase(
        "int Target(int x) { object o = x > 0 ? (object)System.DayOfWeek.Monday : (object)1; return o is System.DayOfWeek.Monday ? 1 : 0; }"
    )]
    [TestCase("int Target(int x) => sizeof(int) + sizeof(long) + sizeof(bool) + sizeof(System.DayOfWeek) + x;")]
    [TestCase(
        "int Target(int x) { object o = x > 0 ? (object)new System.Action(Box.StaticRun) : x < 0 ? new object() : null; var a = (System.Action)o; return a == null ? 0 : 1; } public sealed class Box { public static void StaticRun() { } }"
    )]
    public void ExactLoweringsAgreeWithClr(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, ModeledStructDecl, admitsUnknownCalls: true);
        var lowering = LowerClaim(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        foreach (var input in new[] { -2, 0, 1, 3 })
        {
            var expected = subject.Invoke([input]);
            var actual = subject.Execute(lowering, [input]);
            if (expected is Exception)
            {
                Assert.That(actual.Status, Is.EqualTo(IrProgramExecutionStatus.Exception), $"input={input}");
            }
            else
            {
                Assert.That(actual.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), $"input={input}");
                Assert.That(
                    actual.ReturnValue?.IntegerData.SignedValue,
                    Is.EqualTo(Convert.ToInt64(expected, System.Globalization.CultureInfo.InvariantCulture)),
                    $"input={input}"
                );
            }
        }
    }

    // Nullable operations, conversions, patterns, lifted floating/decimal/metadata operators.
    [TestCase("int Target(int x) { System.DayOfWeek? d = x > 0 ? (System.DayOfWeek)x : null; return (int)d; }")]
    [TestCase("int Target(int x) { int? n = x > 0 ? x : null; return (int)(System.DayOfWeek)n; }")]
    [TestCase(
        "int Target(int x) { object o = x > 0 ? (object)new int[2] : x < 0 ? new object() : null; var a = (int[])o; return a == null ? 0 : 1; }"
    )]
    [TestCase("bool Target(System.Guid? g) => g == null || null == g || g != null || null != g;")]
    [TestCase("bool Target(System.Threading.CancellationToken? ct) => ct == null || ct != null;")]
    [TestCase("bool Target() => (System.DateTime?)null == null && !((System.DateTime?)null != null);")]
    [TestCase("bool Target(System.Guid? a, System.Guid? b) => a == b || a != b;")]
    [TestCase("bool Target(System.DateTime? a, System.DateTime? b) => a > b || a <= b;")]
    [TestCase("System.TimeSpan? Target(System.DateTime? a, System.DateTime? b) => a - b;")]
    [TestCase("System.TimeSpan? Target(System.TimeSpan? t) => -t;")]
    [TestCase("double? Target(double? a, double? b) => (-a + +b) * (a / b) % a;")]
    [TestCase("bool Target(float? a, float? b) => a == b || a != b || a < b || a <= b || a > b || a >= b;")]
    [TestCase("decimal? Target(decimal? a, decimal? b) => (-a + +b) * (a - b) / b % a;")]
    [TestCase("bool Target(decimal? a, int b) => a == b || a <= 0 || a > 1;")]
    [TestCase("System.DateTime? Target(bool c, System.DateTime d) => c ? d : null;")]
    [TestCase("System.DateTime? Target(System.DateTime d) => (System.DateTime?)d;")]
    [TestCase("System.DateTime Target(System.DateTime? d) => (System.DateTime)d;")]
    [TestCase("double Target(int? n) => (double)n;")]
    [TestCase("decimal? Target(int n, int? m, double? d) => (decimal?)n + (decimal?)m + (decimal?)d;")]
    [TestCase("double? Target(decimal? m, System.DayOfWeek? d) => (double?)m + (double?)d;")]
    [TestCase("int? Target(double d, double? dn, decimal? m) => (int?)d + (int?)dn + (int?)m;")]
    [TestCase("int Target(double? d, decimal? m) => checked((int)d) + unchecked((int)m);")]
    [TestCase("int Target(System.DateTime? d) { if (d is not { } v) return 0; return v.Year; }")]
    [TestCase("int Target(System.DateTime? d) { if (d is not System.DateTime v) return 0; return v.Year; }")]
    [TestCase("System.DateTime? Target(object o) => o as System.DateTime?;")]
    // Runtime casts, arrays, delegates, boxing, object constant patterns.
    [TestCase("int Target(object o) => o is byte[] b ? b.Length : -1;")]
    [TestCase("int Target(object[] a) => a is string[] s ? s.Length : -1;")]
    [TestCase("int Target(object o) => o is int[,] m ? 1 : 0;")]
    [TestCase("int Target(object o) { var a = o as int[]; return a != null ? a.Length : -1; }")]
    [TestCase("int Target(object[] o) { var a = o as string[]; return a != null ? a.Length : -1; }")]
    [TestCase("int Target(object o) { var a = o as int[,]; return a != null ? 1 : -1; }")]
    [TestCase("int Target(object o) { var a = o as System.Action; return a != null ? 1 : -1; }")]
    [TestCase("int Target(object[] o) => ((string[])o).Length;")]
    [TestCase("int Target<T>(object o) => ((T[])o).Length;")]
    [TestCase("int Target(System.Delegate d) { var a = (System.Action)d; return a == null ? 0 : 1; }")]
    [TestCase("int Target(object o) { var a = (int[,])o; return a == null ? 0 : 1; }")]
    [TestCase("int Target(object[] a) => ((System.Collections.Generic.IList<string>)a).Count;")]
    [TestCase("bool Target(object o) => o is 0.5 || o is 1.0m || o is not \"a\" && o is not true;")]
    [TestCase("bool Target(object o) => o is int or \"none\" or null;")]
    [TestCase("object Target(System.Guid g, System.DateTime? d) => g.Equals(d) ? (object)g : (object)(System.DateTime?)null;")]
    [TestCase("System.ValueType Target(System.DateTime d) => d;")]
    [TestCase("System.IComparable Target(int? n) => n;")]
    // Type parameters: as, is, type patterns with declarations, new T().
    [TestCase("T? Target<T>(Box b) where T : class => b as T; public class Box { }")]
    [TestCase("T? Target<T>(int[] a) where T : class => a as T;")]
    [TestCase("int[]? Target<T>(T v) where T : class => v as int[];")]
    [TestCase("int[] Target<T>(T v) where T : class => (int[])(object)v;")]
    [TestCase("bool Target<T>(object o) => o is T;")]
    [TestCase("bool Target<T>(object o) where T : struct => o is T;")]
    [TestCase("bool Target<T>(object o) => !(o is T);")]
    [TestCase("bool Target<T>(object o) => o is T or string;")]
    [TestCase("bool Target<T>(object o) where T : struct => o is not (T or null);")]
    [TestCase("bool Target<T>(object o) where T : class => o is T and not string;")]
    [TestCase("bool Target<T>(T value) => value is string or int;")]
    [TestCase("bool Target<T>(T value) => value is not (string or null);")]
    [TestCase("bool Target<T>(T value) where T : struct => value is int or long;")]
    [TestCase("bool Target<T>(T value) => value is not string and System.IDisposable;")]
    // Refit FormValueMultimap.Create and MudBlazor MudInput.ShowClearButton.
    [TestCase("bool Target<TSource>(TSource source) => source is null or System.Collections.IDictionary;")]
    [TestCase("bool Target<T>(T readValue) => readValue is not string and not null;")]
    [TestCase("bool Target<T, U>(T value) => value is U or null;")]
    [TestCase("bool Target<T>(T value) where T : class => value is string or T;")]
    [TestCase("bool Target<T>(nint x) => (x > 0 ? (object)null : null) is T;")]
    [TestCase("bool Target<T>(nint x) => (x > 0 ? (object)null : null) is T or string;")]
    [TestCase("int Target<T>(T value) => value is System.IDisposable d ? 1 : 0;")]
    // Refit GeneratedRequestRunner.CreateJsonLinesBodyContent.
    [TestCase(
        "System.Collections.IEnumerable Target<TBody>(TBody body) => body is System.Collections.IEnumerable enumerable and not string ? enumerable : null;"
    )]
    [TestCase("object Target<T>(T value) => value is object o and not string ? o : null;")]
    [TestCase("bool Target<T>(T value) where T : struct => value is object o and not string && o != null;")]
    [TestCase("bool Target<T>(T[] values, int index) => values[index++] is object o and not string && o != null;")]
    [TestCase("int Target<T>(T value) => value is not System.IDisposable d ? 0 : 1;")]
    [TestCase("int Target<T>(T value) => value is string s ? s.Length : 0;")]
    [TestCase("int Target<T>(T value) => value is int[] a ? a.Length : 0;")]
    [TestCase("int Target<T>(T value) => value is int n ? n : 0;")]
    [TestCase("int Target<T>(T value) => value is { } v ? 1 : 0;")]
    [TestCase("int Target<T>(T value) => value is not { } v ? 0 : 1;")]
    [TestCase("bool Target<T>(T value) => value is not string || value is { };")]
    [TestCase("T Target<T>() where T : new() => new T();")]
    [TestCase("T Target<T>() where T : class, new() => new T();")]
    // Standalone expressions: UTF-8 string, Range, ^n, array range slice,
    // opaque conditional/switch/tuple conversions, sealed record `with`, source conversions.
    [TestCase("System.ReadOnlySpan<byte> Target() => \"OpusHead\"u8;")]
    [TestCase("System.Range Target(int a, int b) => a..b;")]
    [TestCase("System.Range Target(int a) => ..^a;")]
    [TestCase("System.Range Target() => ..;")]
    [TestCase("System.Index Target(int n) => ^n;")]
    [TestCase("int Target(int[] a, int i, int j) => a[i..j].Length + a[..i].Length + a[i..].Length + a[^1..].Length + a[..].Length;")]
    [TestCase("int Target(int[] a, System.Range r) => a[r].Length;")]
    [TestCase("int Target(System.DateTime[] a, int i) => a[i..].Length;")]
    [TestCase("(int X, string Y) Target(bool c) => c ? (1, \"a\") : (2, \"b\");")]
    [TestCase("System.DateTime Target(int x, System.DateTime a, System.DateTime b) => x switch { 1 => a, _ => b };")]
    [TestCase("SealedRec Target(SealedRec r) => r with { A = r.A + 1 }; public sealed record SealedRec(int A, string B);")]
    [TestCase(
        "SealedDerived Target(SealedDerived r) => r with { A = 2 }; public record BaseRec(int A); public sealed record SealedDerived(int A, int B) : BaseRec(A);"
    )]
    [TestCase(
        "CustomCopyRec Target(CustomCopyRec r) => r with { A = 2 }; public sealed record CustomCopyRec(int A) { private CustomCopyRec(CustomCopyRec other) { A = other.A; } }"
    )]
    [TestCase(
        "int Target(int x) { Thickness t = x; return (int)t; } public readonly struct Thickness { public readonly int V; public Thickness(int v) { V = v; } public static implicit operator Thickness(int v) => new(v); public static explicit operator int(Thickness t) => t.V; }"
    )]
    public void ExpressionLoweringsSucceed(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsUnknownCalls: true);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("\"\"u8", 0)]
    [TestCase("\"OpusHead\"u8", 8)]
    [TestCase("\"PRODUCT_DEFINITION_WITH_ASSOCIATED_DOCUMENTS\"u8", 44)]
    [TestCase("\"lua/a.lua\\0\"u8", 10)]
    [TestCase("\"a\\0é\\U0001F600\"u8", 8)]
    public void Utf8LiteralLengthCountsBytesWithoutATerminator(string literal, int expected)
    {
        ArgumentNullException.ThrowIfNull(literal);

        using var subject = TypedProgramSubject.Create("int Target() => " + literal + ".Length;");
        var lowered = LowerClaim(subject, opaqueCalls: false);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var replay = subject.Execute(lowered, []);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(expected));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(
            lowered
                .Program.Blocks.SelectMany(static block => block.Instructions)
                .Any(static instruction => instruction is IrCallInstruction or IrAllocationInstruction),
            Is.False
        );
    }

    [TestCase("\"\"u8", true)]
    [TestCase("\"\\0\"u8", false)]
    public void Utf8LiteralIsEmptyUsesTheEncodedLength(string literal, bool empty)
    {
        ArgumentNullException.ThrowIfNull(literal);

        using var subject = TypedProgramSubject.Create("bool Target() => " + literal + ".IsEmpty;");
        var lowered = LowerClaim(subject, opaqueCalls: false);

        Assert.That(lowered.IsExact, Is.True);
        Assert.That(subject.Execute(lowered, []).ReturnValue!.Boolean, Is.EqualTo(empty));
    }

    [TestCase("i", -1, -1)]
    [TestCase("i", int.MinValue, -1)]
    [TestCase("i", 0, 97)]
    [TestCase("i", 1, 0)]
    [TestCase("i", 2, 195)]
    [TestCase("i", 3, 169)]
    [TestCase("i", 4, -1)]
    [TestCase("i", int.MaxValue, -1)]
    [TestCase("2", 0, 195)]
    public void Utf8LiteralIndexerChecksTheByteOffset(string index, int input, int expected)
    {
        ArgumentNullException.ThrowIfNull(index);

        using var subject = TypedProgramSubject.Create("int Target(int i) => \"a\\0é\"u8[" + index + "];");
        var lowered = LowerClaim(subject, opaqueCalls: false);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var replay = subject.Execute(lowered, [input]);

        Assert.That(replay.Status, Is.EqualTo(expected < 0 ? IrProgramExecutionStatus.Exception : IrProgramExecutionStatus.Returned));
        if (expected < 0)
        {
            Assert.That(replay.Exception!.Kind, Is.EqualTo(IrExceptionKind.IndexOutOfRange));
        }
        else
        {
            Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(expected));
            Assert.That(subject.Invoke([input]), Is.EqualTo(expected));
        }

        Assert.That(replay.ConsumedApproximation, Is.False);
    }

    [Test]
    public void Utf8LiteralIndexerEvaluatesItsOffsetOnce()
    {
        using var subject = TypedProgramSubject.Create("int Target(int i) => \"abcd\"u8[i++] + i;");
        var lowered = LowerClaim(subject, opaqueCalls: false);

        Assert.That(lowered.IsExact, Is.True);

        var replay = subject.Execute(lowered, [1]);

        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(subject.Invoke([1])));
    }

    [TestCase('a')]
    [TestCase('é')]
    public void LargeUtf8LiteralIndexerKeepsTheOpaqueGetter(char character)
    {
        var literal = new string(character, character == 'a' ? 129 : 65);
        using var subject = TypedProgramSubject.Create("int Target(int i) => \"" + literal + "\"u8[i];");
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True);
        Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Not.Empty);
    }

    [Test]
    public void Utf8LiteralReadRequiresTheBoundFrameworkType()
    {
        using var subject = TypedProgramSubject.Create("int Target() => \"abc\"u8.Length;");
        var read = subject.Graph.Blocks.Single(static block => block.BranchValue != null).BranchValue!;
        var builder = new IrProgramBuilder(subject.Factory);
        var lowerer = new RoslynTotalExpressionLowerer(subject.Context, builder);

        Assert.That(lowerer.LowerBodyValue(read, builder.CreateBlock()).Classification.IsExact, Is.False);
    }

    [Test]
    public void Utf8LiteralIndexerPropagatesAnUnsupportedOffset()
    {
        using var subject = TypedProgramSubject.Create("int Target() => \"abc\"u8[System.Environment.TickCount];");

        Assert.That(LowerClaim(subject, opaqueCalls: false).IsExact, Is.False);
    }

    // Non-constant sizes in unsafe code lower under opaque calls and refuse without them.
    [TestCase("T")]
    [TestCase("nint")]
    [TestCase("void*")]
    [TestCase("delegate*<void>")]
    public async Task UnsafeNonConstantSizeOfLowersWithOpaqueCalls(string operand)
    {
        ArgumentNullException.ThrowIfNull(operand);

        var comp = TestCompilation.Create(
            "UnsafeSizeOf",
            $$"""
            public static class Host
            {
                public static unsafe int Target<T>() where T : unmanaged => sizeof({{operand}});
            }
            """,
            allowUnsafe: true
        );
        var tree = comp.SyntaxTrees.Single();
        var model = comp.GetSemanticModel(tree);
        var methodSyntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var symbol = model.GetDeclaredSymbol(methodSyntax)!;
        var graph = Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph.Create(methodSyntax, model)!;

        var opaqueContext = new TotalLoweringContext(new IrFactory(), symbol) { Compilation = comp, AdmitsReferenceParameters = true };

        Assert.That(
            RoslynProgramLowering
                .LowerCandidate(
                    graph,
                    opaqueContext,
                    static _ => true,
                    null,
                    TestContext.CurrentContext.CancellationToken,
                    static _ => null,
                    opaqueCalls: true
                )
                .IsExact,
            Is.True
        );

        var pureContext = new TotalLoweringContext(new IrFactory(), symbol) { Compilation = comp, AdmitsReferenceParameters = true };

        Assert.That(
            RoslynProgramLowering
                .LowerCandidate(
                    graph,
                    pureContext,
                    static _ => true,
                    null,
                    TestContext.CurrentContext.CancellationToken,
                    static _ => null,
                    opaqueCalls: false
                )
                .IsExact,
            Is.False
        );
    }

    [TestCase(SpecialType.System_Boolean, 1)]
    [TestCase(SpecialType.System_Byte, 1)]
    [TestCase(SpecialType.System_Char, 2)]
    [TestCase(SpecialType.System_Int32, 4)]
    [TestCase(SpecialType.System_UInt64, 8)]
    [TestCase(SpecialType.System_Single, 4)]
    [TestCase(SpecialType.System_Double, 8)]
    [TestCase(SpecialType.System_Decimal, 16)]
    public async Task SpecializedSizeOfUsesTheClosedTypeWidth(SpecialType type, int bytes)
    {
        var compilation = TestCompilation.Create(
            "SpecializedSizeOf",
            "public static class Host { public static unsafe int Target<T>() where T : unmanaged => sizeof(T); }",
            allowUnsafe: true
        );
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var symbol = model.GetDeclaredSymbol(method)!;
        var context = new TotalLoweringContext(new IrFactory(), symbol) { Compilation = compilation };
        context.BindRuntimeTypeArgument(symbol.TypeParameters.Single(), compilation.GetSpecialType(type));
        var graph = Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph.Create(method, model)!;
        var lowering = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            static _ => null,
            opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.True);

        var result = new IrProgramInterpreter(context.Factory).Execute(lowering.Program);

        Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(result.ReturnValue!.Integer, Is.EqualTo(bytes));
    }

    // Metadata user-defined conversion with an implicit widening before the
    // operator (`int -> long -> Money`) and wrapping after (`Money -> Money?`).
    [Test]
    public async Task MetadataConversionWithSurroundingStandardConversionLowers()
    {
        var externalComp = TestCompilation.Create(
            "ExternalLib",
            """
            namespace ExternalLib
            {
                public readonly struct Money
                {
                    public readonly long Sats;
                    public Money(long sats) { Sats = sats; }
                    public static implicit operator Money(long sats) => new(sats);
                    public static explicit operator int(Money m) => (int)m.Sats;
                }
            }
            """,
            includeSharpProofReference: false
        );
        using var stream = new System.IO.MemoryStream();
        var emit = externalComp.Emit(stream);

        Assert.That(emit.Success, Is.True);
        stream.Position = 0;
        var metadataRef = MetadataReference.CreateFromStream(stream);

        var tree = CSharpSyntaxTree.ParseText(
            """
            public static class Host
            {
                public static ExternalLib.Money Target(int x) => x;
                public static ExternalLib.Money? TargetNullable(int x) => x;
                public static byte TargetNarrow(ExternalLib.Money m) => (byte)m;
            }
            """
        );
        var comp = CSharpCompilation.Create(
            "Consumer",
            [tree],
            [.. externalComp.References, metadataRef],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        Assert.That(comp.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var model = comp.GetSemanticModel(tree);
        foreach (
            var methodSyntax in (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
                .DescendantNodes()
                .OfType<MethodDeclarationSyntax>()
        )
        {
            var symbol = model.GetDeclaredSymbol(methodSyntax)!;
            var graph = Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph.Create(methodSyntax, model)!;
            var factory = new IrFactory();
            var context = new TotalLoweringContext(factory, symbol) { Compilation = comp, AdmitsReferenceParameters = true };
            var lowered = RoslynProgramLowering.LowerCandidate(
                graph,
                context,
                static _ => true,
                null,
                TestContext.CurrentContext.CancellationToken,
                static _ => null,
                opaqueCalls: true
            );
            Assert.That(lowered.IsExact, Is.True, methodSyntax.Identifier.ValueText + ": " + lowered.Classification.Abstention);
        }
    }

    // Array range slicing fault order matches RuntimeHelpers.GetSubArray:
    // negative written bound throws ArgumentOutOfRange before null throws ArgumentNullException.
    [Test]
    public void ArrayRangeSliceFaultOrderMatchesRuntime()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int mode, int start, int end) { int[] a = mode == 0 ? null : new int[3]; return a[start..end].Length; }",
            admitsUnknownCalls: true
        );
        var lowering = LowerClaim(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        // Negative bound on null throws ArgumentOutOfRangeException first.
        Assert.That(subject.Execute(lowering, [0, -1, 1]).Exception?.Kind, Is.EqualTo(IrExceptionKind.ArgumentOutOfRange));
        Assert.That(subject.Execute(lowering, [0, 0, -1]).Exception?.Kind, Is.EqualTo(IrExceptionKind.ArgumentOutOfRange));
        // Valid bounds on null throws ArgumentNullException (modeled as Unknown).
        Assert.That(subject.Execute(lowering, [0, 0, 1]).Exception?.Kind, Is.EqualTo(IrExceptionKind.Unknown));
        // Out-of-bounds on non-null throws ArgumentOutOfRangeException.
        Assert.That(subject.Execute(lowering, [1, 0, 5]).Exception?.Kind, Is.EqualTo(IrExceptionKind.ArgumentOutOfRange));
        Assert.That(subject.Execute(lowering, [1, 2, 1]).Exception?.Kind, Is.EqualTo(IrExceptionKind.ArgumentOutOfRange));
        // Valid slice reaches the allocation-may-happen / havoc approximation (no fault thrown).
        Assert.That(subject.Execute(lowering, [1, 1, 3]).Status, Is.Not.EqualTo(IrProgramExecutionStatus.Exception));
    }

    // `^n` throws ArgumentOutOfRangeException for negative n and does not fault for non-negative n.
    [Test]
    public void FromEndIndexThrowsOnNegativeOnly()
    {
        using var subject = TypedProgramSubject.Create("System.Index Target(int n) => ^n;", admitsUnknownCalls: true);
        var lowering = LowerClaim(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(subject.Execute(lowering, [-1]).Exception?.Kind, Is.EqualTo(IrExceptionKind.ArgumentOutOfRange));
        Assert.That(subject.Execute(lowering, [0]).Status, Is.Not.EqualTo(IrProgramExecutionStatus.Exception));
    }

    // Array downcast null passes through as null, wrong type throws InvalidCastException.
    [Test]
    public void ArrayDowncastNullAndInvalidCastMatchRuntime()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { object o = x > 0 ? (object)new int[2] : x < 0 ? new object() : null; var a = (int[])o; return a == null ? 0 : 1; }",
            admitsUnknownCalls: true
        );
        var lowering = LowerClaim(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(subject.Execute(lowering, [0]).ReturnValue?.IntegerData.SignedValue, Is.EqualTo(0));
        Assert.That(subject.Execute(lowering, [-1]).Exception?.Kind, Is.EqualTo(IrExceptionKind.InvalidCast));
        Assert.That(subject.Execute(lowering, [1]).Status, Is.Not.EqualTo(IrProgramExecutionStatus.Exception));
    }

    [Test]
    public void JaggedDowncastDistinguishesNullAndInvalidCast()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { object o = x == 0 ? null : new object(); return ((int[][])o).Length; }",
            admitsUnknownCalls: true
        );
        var lowering = LowerClaim(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(subject.Execute(lowering, [0]).Exception?.Kind, Is.EqualTo(IrExceptionKind.NullReference));
        Assert.That(subject.Execute(lowering, [1]).Exception?.Kind, Is.EqualTo(IrExceptionKind.InvalidCast));
    }

    [Test]
    public void SealedRecordCloneRefusesCopyConstructorWithPreconditions()
    {
        using var subject = TypedProgramSubject.Create(
            "SealedWithReq Target(SealedWithReq r) => r with { A = 1 }; public sealed record SealedWithReq(int A) { private SealedWithReq(SealedWithReq other) { A = other.A; } }",
            admitsUnknownCalls: true
        );
        // Simulate a copy constructor carrying a precondition (prepareCallee returns false).
        subject.Context.AdmitsReferenceParameters = true;
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            static frame => frame.Target.MethodKind != MethodKind.Constructor,
            null,
            TestContext.CurrentContext.CancellationToken,
            static _ => null,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.False);
    }

    // Soundness boundaries & error-propagation paths stay closed.
    [TestCase("bool Target(System.Guid? a, nint x) => a == ((int)x == 0 ? (System.Guid?)null : null);")]
    [TestCase("bool Target(System.Guid? a, object o) => a == ((System.Guid?[][])o)[0][0];")]
    [TestCase(
        "SrcOp? Target(SrcOp? a, SrcOp? b) => a + b; public readonly struct SrcOp { public static SrcOp operator +(SrcOp x, SrcOp y) => x; }"
    )]
    [TestCase("nint? Target(int? x) => x;")]
    [TestCase("double? Target(double? a, nint x) => a + (double)(int)x;")]
    [TestCase("double? Target(double? a, nint x) => (double)(int)x + a;")]
    [TestCase("int Target(nint x) => (int)(double?)(int)x;")]
    [TestCase("int Target(object o) => ((int[])((object[][])o)[0][0]).Length;")]
    [TestCase("System.Range Target(nint x) => ((int)x)..;")]
    [TestCase("System.Range Target(nint x) => ..((int)x);")]
    [TestCase("System.Index Target(nint x) => ^((int)x);")]
    [TestCase("int Target(int[] a, nint x) => a[((int)x)..].Length;")]
    [TestCase("int Target(int[] a, nint x) => a[..((int)x)].Length;")]
    [TestCase("int Target(object o) => (((int[][])o)[0])[0..1].Length;")]
    [TestCase("int Target(int[] a, object o) => a[((System.Range[][])o)[0][0]].Length;")]
    [TestCase("int Target<T>(object o) => (((T[][])o)[0][0]) is string s ? s.Length : 0;")]
    [TestCase("bool Target<T>(nint x) => (x + 1 > 0 ? (object)null : null) is T;")]
    [TestCase("bool Target<T>(nint x) => (x + 1 > 0 ? (object)null : null) is T or string;")]
    [TestCase("object Target<T>(T value) => value is object o and not string ? o : null;", false)]
    [TestCase("object Target<T>(T value) => value is object o and not System.Array ? o : null;")]
    [TestCase("object Target<T>(T value) => value is object o and { } ? o : null;")]
    [TestCase("bool Target<T>(object o) => o is T or string;", false)]
    [TestCase("bool Target<T>(T value) => value is int or string;", false)]
    [TestCase("bool Target<T>(object o) => o is T and { };")]
    [TestCase("bool Target<T>(object o) => o is T t and not null;")]
    [TestCase("bool Target<T>(dynamic o) => o is T or string;")]
    [TestCase("int Target(object o) => ((int[][])o).Length;", false)]
    [TestCase("int Target(object o) => ((int[][][])o).Length;")]
    [TestCase("int[] Target(object o) => o as int[];", false)]
    [TestCase("T Target<T>() where T : new() => new T();", false)]
    [TestCase("System.Range Target(int a, int b) => a..b;", false)]
    [TestCase("System.Index Target(int n) => ^n;", false)]
    [TestCase("System.ReadOnlySpan<byte> Target() => \"abc\"u8;", false)]
    public void RefusedAndErrorPropagatingShapesStayClosed(string member, bool opaqueCalls = true)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsUnknownCalls: true);

        Assert.That(LowerClaim(subject, opaqueCalls).IsExact, Is.False);
    }

    [TestCase("(int A, string B) Target() => (1, \"x\");")]
    [TestCase("(int A, string B) Target() => (X: 1, Y: \"x\");")]
    [TestCase("(int A, string B) Target((int, string) t) => t;")]
    public void TupleLiteralAndTupleRenameConversionsLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsUnknownCalls: true);
        var lowering = LowerClaim(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase(
        "async System.Threading.Tasks.Task Target(System.Func<decimal?, System.Threading.Tasks.Task> f, decimal? x) { await f(x++); }"
    )]
    [TestCase(
        "async System.Threading.Tasks.Task Target(System.Func<System.Index?, System.Threading.Tasks.Task> f, int? x) { await f(x); }"
    )]
    [TestCase(
        "async System.Threading.Tasks.Task<decimal?> Target(decimal? x) { return await System.Threading.Tasks.Task.FromResult(x++); }"
    )]
    [TestCase(
        "async System.Threading.Tasks.Task<System.Index?> Target(int? x) { return await System.Threading.Tasks.Task.FromResult<System.Index?>(x); }"
    )]
    public void AwaitedUnsupportedOperandsPropagateAbstention(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsUnknownCalls: true, admitsAsync: true);

        Assert.That(LowerClaim(subject).IsExact, Is.False);
    }

    private static FrontendProgramLoweringResult LowerClaim(TypedProgramSubject subject, bool opaqueCalls = true)
    {
        subject.Context.AdmitsReferenceParameters = true;
        return RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            static _ => null,
            opaqueCalls: opaqueCalls
        );
    }
}
