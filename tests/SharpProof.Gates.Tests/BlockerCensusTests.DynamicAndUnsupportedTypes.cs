using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [Test]
    public void DynamicSignaturesFieldsTuplesAndArrayParametersLowerAcrossDeclarations()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        const string source = """
            using System;
            using System.Collections;
            using System.Collections.Generic;

            public class BaseItem { }
            public sealed class DerivedItem : BaseItem { }
            public readonly struct Box { public static implicit operator Box(int x) => default; }

            public sealed class DynamicAndArraySubject
            {
                public const dynamic ConstantDynamic = null;
                public static dynamic StaticDynamic;
                public static int[][]? StaticRows;
                private dynamic? _item;
                private int[][]? _rows;
                private readonly int[][]? _fixedRows;

                public dynamic? AutoDynamic { get; set; }
                public int[][]? AutoRows { get; set; }
                public dynamic? ExprDynamic => _item;

                public DynamicAndArraySubject(dynamic? item, int[][]? rows)
                {
                    _item = item;
                    _fixedRows = rows;
                    _rows = rows;
                }

                public dynamic? Echo(dynamic? value) => value;
                public void ReassignDynamic(dynamic? value, object? other) { value = other; _ = value; }
                public dynamic BoxDouble(double value) => value;
                public dynamic BoxNullable(int? value) => value;
                public bool IsNullDynamic(dynamic? value) => value is null;
                public dynamic? CoalesceDynamic(dynamic? a, dynamic? b) => a ?? b;
                public void UpdateDynamicFields(bool flag, object? a, object? b)
                {
                    _item = flag ? a : b;
                    _item ??= a;
                    StaticDynamic = a;
                }
                public dynamic? ReadStaticDynamic() => StaticDynamic ?? ConstantDynamic;
                public void CallSourceDynamic(string text) { AcceptDynamic(text); _ = ProduceDynamic(); }
                public static void AcceptDynamic(dynamic value) { }
                public static dynamic? ProduceDynamic() => StaticDynamic;

                public int[][]? ReadRows() => _rows ?? _fixedRows ?? StaticRows;
                public void WriteRows(int[][]? rows, int n)
                {
                    _rows = rows;
                    AutoRows = new int[n][];
                    StaticRows = rows;
                }

                public (long, object?) ConvertTupleLiteral(int a, string? s) => (a, s);
                public (double, int?) ConvertTupleValue((int, int) pair) => pair;
                public (Box, int) ConvertUserTuple((int, int) pair) => pair;
                public (object, int) BoxTupleLiteral(int a, int b) => (a, b);
                public ValueTuple<long, object?> ConvertValueTuple(int a, string? s) => (a, s);
                public (long, object?)? ConvertNullableTuple(int a, string? s) => (a, s);
                public ((long, object?), double) ConvertNestedTuple(int a, string? s, int b) => ((a, s), b);
                public (byte, int) NarrowTuple((int, int) pair) => ((byte, int))pair;
                public dynamic? ReadTupleDynamic((int, dynamic?) pair) => pair.Item2;
                public int[][]? ReadTupleRows((int, int[][]?) pair) => pair.Item2;

                public object[] CovariantStrings(string[] items) => items;
                public BaseItem[] CovariantDerived(DerivedItem[] items) => items;
                public object[] DynamicArrayAsObjects(dynamic[] items) => items;
                public object[][] CovariantJagged(string[][] items) => items;
                public Array MatrixAsArray(int[,] grid) => grid;
                public int CountMatrix(int[,] grid) { int n = 0; foreach (var _ in grid) n++; return n; }
                public IEnumerable<int[]> JaggedAsEnumerable(int[][] rows) => rows;
                public ReadOnlySpan<int[]> JaggedAsSpan(int[][] rows) => rows;
                public ReadOnlyMemory<int[]> JaggedAsMemory(int[][] rows) => rows;

                public static Func<dynamic?, dynamic?> DynamicLambda() => x => x;
                public static Func<int[], IEnumerable<int>> ArrayParamLambda() => arr => arr;
                public static Func<string[], object[]> CovariantArrayParamLambda() => arr => arr;
                public static Action<int[]> ForeachArrayParamLambda() => arr => { foreach (var x in arr) GC.KeepAlive(x); };
            }
            """;

        var compilation = CSharpCompilation.Create(
            "dynamic_and_unsupported_types_census",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), cancellationToken: token)],
            TrustedPlatformAssemblyPaths.Get().Select(static path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );

        Assert.That(compilation.GetDiagnostics(token).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);

        var methods = compilation.SyntaxTrees[0].GetRoot(token).DescendantNodes().OfType<MethodDeclarationSyntax>().ToArray();
        Assert.That(methods, Is.Not.Empty);
        foreach (var method in methods)
        {
            var labels = BlockerCensus.Blockers(compilation, method, token);
            Assert.That(labels, Is.EqualTo(ExactRow), $"{method.Identifier.ValueText}: {string.Join(", ", labels)}");
        }

        var entries = BlockerCensus.NonMethodEntries(compilation, token);
        Assert.That(entries.Where(static entry => entry.Kind == "constructor"), Is.Not.Empty);
        Assert.That(entries.Where(static entry => entry.Kind == "accessor"), Is.Not.Empty);
        Assert.That(entries.Where(static entry => entry.Kind == "expression property"), Is.Not.Empty);
        Assert.That(entries.Where(static entry => entry.Kind == "lambda"), Is.Not.Empty);
        foreach (var (kind, labels) in entries)
        {
            Assert.That(labels, Is.EqualTo(ExactRow), $"{kind}: {string.Join(", ", labels)}");
        }
    }

    [TestCase("public sealed class C { public volatile dynamic V; public void M(object o) { V = o; } }")]
    [TestCase("public readonly struct Box { static Box() { System.Console.WriteLine(1); } public static implicit operator Box(int x) => default; } public static class C { public static (Box, int) M((int, int) p) => p; }")]
    public void UnsupportedDynamicAndUserTupleControlsRemainRefused(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var token = TestContext.CurrentContext.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "dynamic_and_unsupported_types_controls",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), cancellationToken: token)],
            TrustedPlatformAssemblyPaths.Get().Select(static path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        Assert.That(compilation.GetDiagnostics(token).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        var method = compilation.SyntaxTrees[0].GetRoot(token).DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, method, token);

        Assert.That(labels, Is.Not.EqualTo(ExactRow), string.Join(", ", labels));
    }
}
