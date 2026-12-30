using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Gates;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [TestCase("public Expression<Func<int, bool>> M() => x => x > Count;", true)]
    [TestCase("public Expression<Func<int, bool>> M() => x => x > this.Threshold;", true)]
    [TestCase("public Expression<Func<int, Expression<Func<int, int>>>> M() => x => y => x + y + Count;", true)]
    [TestCase("public Expression<Func<int, int>> M() => x => x + Mutating;", false)]
    [TestCase("public Expression<Func<int, int>> M() => x => x + VolatileCount;", false)]
    [TestCase("public Expression<Func<int, int>> M(int n) { n++; return x => x + Count + n; }", false)]
    public void QuotedMemberReadsRequireSupportedStorageOnTheEnclosingReceiver(string member, bool exact)
    {
        ArgumentNullException.ThrowIfNull(member);
        var (compilation, declaration) = Compile(
            "using System; using System.Linq.Expressions; public class C { int Count; int Threshold { get; set; } " +
            "int Mutating => Count++; volatile int VolatileCount; " + member + " }"
        );
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        foreach (var lambda in declaration.DescendantNodes().OfType<LambdaExpressionSyntax>())
        {
            var labels = BlockerCensus.Blockers(compilation, lambda, token);
            Assert.That(labels.SequenceEqual(ExactRow), Is.EqualTo(exact), lambda + " " + string.Join(", ", labels));
        }
    }

    [TestCase("public static Expression<Func<int, Expression<Func<int, bool>>>> M() => x => y => y > x;")]
    [TestCase("public static Expression<Func<int, Expression<Func<int, int>>>> M(int bias) => x => y => x + y + bias;")]
    [TestCase("public static Expression<Func<int, Expression<Func<int, int>>>> M(int bias) => x => y => y + bias;")]
    [TestCase("public static Expression<Func<IQueryable<int>, int, bool>> M() => (rows, n) => rows.Any(value => value > n);")]
    [TestCase("public static Expression<Func<IQueryable<int>, int, bool>> M(int bias) => (rows, n) => rows.Any(value => value > n + bias);")]
    [TestCase(
        "static int Probe(int n) => n + 1; " +
        "public static Expression<Func<int, Expression<Func<int, int>>>> M() => x => y => Probe(x + y);"
    )]
    public void NestedQuotedLambdasRequireTheirEnclosingTreeConstruction(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var (compilation, declaration) = Compile("using System; using System.Linq; using System.Linq.Expressions; public static class C { " + member + " }");
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        var lambdas = declaration.DescendantNodes().OfType<LambdaExpressionSyntax>().ToArray();
        Assert.That(lambdas, Has.Length.EqualTo(2));
        foreach (var lambda in lambdas)
        {
            var labels = BlockerCensus.Blockers(compilation, lambda, token);
            Assert.That(labels, Is.EqualTo(ExactRow), lambda + " " + string.Join(", ", labels));
        }
    }

    [TestCase("public static Expression<Func<int, Expression<Func<int, int>>>> M(int n) { n++; return x => y => y + n; }")]
    [TestCase("public static Expression<Func<int, Expression<Func<int, int>>>> M() => x => y => Probe(x + y);")]
    [TestCase("public static Expression<Func<int, Expression<Func<int, int>>>> M() => x => Probe(x) > 0 ? (y => y) : (y => x);")]
    public void NestedQuotesRequireStableStorageAndASupportedProjection(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var (compilation, declaration) = Compile(
            "using System; using System.Linq.Expressions; public static class C { static int Probe(int x) => throw new InvalidOperationException(); " + member + " }"
        );
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        foreach (var lambda in declaration.DescendantNodes().OfType<LambdaExpressionSyntax>())
        {
            var labels = BlockerCensus.Blockers(compilation, lambda, token);
            Assert.That(labels, Is.Not.EqualTo(ExactRow), lambda.ToString());
        }
    }

    [TestCase("public static Expression<Func<(int Key, string Name), int>> M() => row => row.Key;", true)]
    [TestCase("public static Expression<Func<Row<int>, int>> M() => row => row.Value;", true)]
    [TestCase("public static Expression<Func<Row<int>, int>> M() => row => row.Count;", true)]
    [TestCase("public static Expression<Func<Row<int>, int>> M() => row => row.Alias;", true)]
    [TestCase("public static Expression<Func<Row<int>[], int>> M() => rows => rows[0].Value;", true)]
    [TestCase("public static Expression<Func<Row<int>, int>> M() => row => row.Mutating;", false)]
    [TestCase("public static Expression<Func<Row<int>, int>> M() => row => row.VolatileCount;", false)]
    public void QuotedStructProjectionsRequireSupportedMemberReads(string member, bool exact)
    {
        ArgumentNullException.ThrowIfNull(member);
        var (compilation, declaration) = Compile(
            "using System; using System.Linq.Expressions; public static class C { " +
            "public struct Row<T> { public T Value; public int Count { get; } public T Alias => Value; " +
            "public volatile int VolatileCount; public int Mutating => VolatileCount++; } " + member + " }"
        );
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        var lambda = declaration.DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, lambda, token);
        Assert.That(labels.SequenceEqual(ExactRow), Is.EqualTo(exact), string.Join(", ", labels));
    }

    [TestCase("public int this[int i] => Values[i];", true)]
    [TestCase("public int this[int i] { get => Values[i]; }", true)]
    [TestCase("public int this[int i] { get { if (i < 0) return 0; return Values[i]; } }", true)]
    [TestCase("public int this[int i] => Values[i]++;", false)]
    [TestCase("public virtual int this[int i] => Values[i];", false)]
    [TestCase("public int this[int i] => this[i];", false)]
    public void QuotedSourceIndexerReadsRequireSupportedGetterBodies(string member, bool exact)
    {
        ArgumentNullException.ThrowIfNull(member);
        var (compilation, declaration) = Compile(
            "using System; using System.Linq.Expressions; public static class C { " +
            "public class Row { public int[] Values; " + member + " } " +
            "public static Expression<Func<Row, int, int>> M(int offset) => (row, i) => row[i + offset]; }"
        );
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        var lambda = declaration.DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, lambda, token);
        Assert.That(labels.SequenceEqual(ExactRow), Is.EqualTo(exact), string.Join(", ", labels));
    }

    [TestCase("public static Expression<Func<Row, bool>> M() => row => row.NullableCount == null;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, bool>> M(int? n) => row => row.NullableCount == n;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, bool>> M() => row => row.Kind == Kind.Active;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, bool>> M() => row => row.Name == string.Empty;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, bool>> M() => row => row.Tag == Guid.Empty;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, bool>> M() => row => row.Created < DateTime.UtcNow;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, string>> M() => row => row.Name ?? \"\";", "(lowers exactly)")]
    [TestCase(
        "public static Expression<Func<Row, System.Collections.Generic.KeyValuePair<string, int>>> M() => row => new System.Collections.Generic.KeyValuePair<string, int>(row.Name, row.Count);",
        "(lowers exactly)"
    )]
    [TestCase("public static Expression<Func<Row, int>> M() => row => row.Items[0];", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, int>> M() => row => row.Scores[0];", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, int[]>> M() => row => new[] { row.Count, 1 };", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, bool>> M() => row => row.Tag == default;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, Type>> M() => row => typeof(Row);", "(lowers exactly)")]
    [TestCase("public static Expression<Func<object, bool>> M() => item => item is Row;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, bool>> M() => row => row.Name == nameof(Row);", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, decimal>> M() => row => -(decimal)row.Count;", "(lowers exactly)")]
    [TestCase("public static Expression<Action<System.Collections.Generic.List<int>>> M() => list => list.Clear();", "(lowers exactly)")]
    [TestCase("static int Read(Row r) => r.Count; public static Expression<Func<Row, int>> M() => row => Read(row);", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, int>> M() => row => row.Read();", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, int>> M() => row => row.Read() + row.Read();", "(lowers exactly)")]
    [TestCase(
        "static int Twice(int n) => n + n; static int Probe(int n) { var x = Twice(n); if (x < 0) return 0; return x; } " +
        "public static Expression<Func<int, int>> M() => x => Probe(x);", "(lowers exactly)"
    )]
    public void QuotedExpressionTreeExpandedBodiesLowerExactlyInCensus(string member, string expected)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(expected);

        var (compilation, declaration) = Compile(
            "using System; using System.Linq.Expressions; public enum Kind { None, Active } public static class C { "
                + "public sealed class Row { public string Name { get; set; } public int Count; public int? NullableCount; public Guid Tag; public DateTime Created; public Kind Kind; public System.Collections.Generic.List<int> Items; public int[] Scores; public Row Parent { get; set; } public int Mutating => Count++; public int Read() => Count; } "
                + member
                + " }"
        );
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var lambda = declaration.DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, lambda, token);
        Assert.That(labels, Is.EqualTo(new[] { expected }), string.Join(", ", labels));
    }

    [TestCase("value ?? this")]
    [TestCase("value != null ? value : this")]
    [TestCase("value ?? (value != null ? value : this)")]
    public void QuotedSourceCallsBindTheEnclosingInstanceAsAReceiverAlternative(string receiver)
    {
        ArgumentNullException.ThrowIfNull(receiver);
        var (compilation, declaration) = Compile(
            "using System; using System.Linq.Expressions; public class C { int count; int Read(int x) => x + count; " +
            "public Expression<Func<C, int>> M() => value => (" + receiver + ").Read(3); }"
        );
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        var lambda = declaration.DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, lambda, token);
        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(", ", labels));
    }

    [TestCase("x => Read(x)")]
    [TestCase("x => this.Read(x)")]
    public void QuotedSourceCallsCaptureTheEnclosingReceiver(string projection)
    {
        ArgumentNullException.ThrowIfNull(projection);
        var (compilation, declaration) = Compile(
            "using System; using System.Linq.Expressions; public class C { int count; int Read(int x) => x + count; " +
            "public Expression<Func<int, int>> M() => " + projection + "; }"
        );
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        var lambda = declaration.DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, lambda, token);
        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(", ", labels));
    }

    [TestCase("public Child Item = new Child();", "Item = { Count = x + offset }", true)]
    [TestCase("public Child Item { get; } = new Child();", "Item = { Count = x + offset }", true)]
    [TestCase("public Child Item = new Child();", "Item = { Count = x + offset, Another = x }", true)]
    [TestCase("public Child Item { get { calls++; return new Child(); } } int calls;", "Item = { Count = x + offset }", false)]
    public void QuotedNestedMemberInitializersRequireAnAdmittedReceiver(string member, string initializer, bool exact)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(initializer);
        var (compilation, declaration) = Compile(
            "using System; using System.Linq.Expressions; public static class C { " +
            "public sealed class Child { public int Count; public int Another; } " +
            "public sealed class Parent { " + member + " } " +
            "public static Expression<Func<int, Parent>> M(int offset) => x => new Parent { " + initializer + " }; }"
        );
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        var lambda = declaration.DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, lambda, token);
        Assert.That(labels.SequenceEqual(ExactRow), Is.EqualTo(exact), string.Join(", ", labels));
    }

    [TestCase("static int Read(dynamic value) => value is string s ? s.Length : -1; public static int M(object x) => Read(x);")]
    [TestCase("static int Read(dynamic value) => value is int n ? n : 0; public static int M(int x) => Read(x);")]
    [TestCase("static int Read(dynamic value) => value is System.Guid ? 1 : 0; public static int M(System.Guid g) => Read(g);")]
    [TestCase("static T Keep<T>(T value) => value; public static int[][,] M(int[][,] rows) => Keep(rows);")]
    [TestCase("static T Keep<T>(T value) => value; public static int[,][] M(int[,][] rows) => Keep(rows);")]
    [TestCase("static T[][,] Keep<T>(T[][,] value) => value; public static int[,] M(int[][,] rows) => Keep(rows)[0];")]
    [TestCase("static T[,][] Keep<T>(T[,][] value) => value; public static int[] M(int[,][] rows) => Keep(rows)[0, 0];")]
    [TestCase("static dynamic Wrap(object x) => x; public static object M(object x) => Wrap(x);")]
    [TestCase("static T[][] Copy<T>(T[][] rows) => rows; public static int[][] M(int[][] rows) => Copy(rows);")]
    [TestCase("static T[] Copy<T>(T[] rows) => rows; public static int[][] M(int[][] rows) => Copy<int[]>(rows);")]
    [TestCase("static T[][] Copy<T>(T[][] rows) => new T[][] { rows[0] }; public static int[] M(int[][] rows) => Copy(rows)[0];")]
    [TestCase("static T[][] Copy<T>(T[][] rows) => rows; public static double?[] M(double?[][] rows) => Copy(rows)[0];")]
    [TestCase("static int Count(int[][] rows) => rows == null ? 0 : rows.Length; public static int M() => Count(null);")]
    [TestCase("static int Count(int[][] rows = null) => rows == null ? 0 : rows.Length; public static int M() => Count();")]
    [TestCase("static int Count(int[][] rows) => rows.Length; public static int M() => Count(new int[3][]);")]
    [TestCase("static int Count(params int[][] rows) => rows.Length; public static int M(int[] a, int[] b) => Count(a, b);")]
    [TestCase("static int[][] Rows => new int[2][]; public static int M() => Rows.Length;")]
    [TestCase("static int Count(in int[][] rows) => rows.Length; public static int M(int[][] rows) => Count(in rows);")]
    [TestCase("static void Reset(ref int[][] rows) => rows = null; public static void M(int[][] rows) => Reset(ref rows);")]
    [TestCase("static void Create(out int[][] rows) => rows = new int[2][]; public static int M() { Create(out var rows); return rows.Length; }")]
    public void NonValueDomainSourceCallsLowerExactlyInCensus(string members)
    {
        ArgumentNullException.ThrowIfNull(members);
        var (compilation, declaration) = Compile("public static class C { " + members + " }");
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        var labels = BlockerCensus.Blockers(compilation, declaration, token);
        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [Test]
    public void PartialPropertyDefiningAccessorsAreNamedAsBodylessAndStructAsyncLambdasLower()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        const string source = """
            using System;
            using System.Threading.Tasks;
            public partial class Holder
            {
                public partial int Value { get; set; }
            }
            public partial class Holder
            {
                private int _value;
                public partial int Value { get => _value; set => _value = value; }
            }
            public struct Host
            {
                public void M()
                {
                    Func<Task<int>> f = async () => { await Task.Yield(); return 1; };
                    async Task<int> Local() { await Task.Yield(); return 2; }
                    _ = f;
                    _ = Local();
                }
            }
            """;
        var compilation = CSharpCompilation.Create(
            "callable-shape",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: token)],
            TrustedPlatformAssemblyPaths.Get().Select(static path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        var entries = BlockerCensus.NonMethodEntries(compilation, token);
        var accessors = entries.Where(static entry => entry.Kind == "accessor").ToArray();
        Assert.That(accessors, Has.Length.EqualTo(4));
        Assert.That(
            accessors.Count(static entry => entry.Labels.SequenceEqual(["ContractBinding: UnsupportedTarget: declaration has no body"])),
            Is.EqualTo(2)
        );
        Assert.That(accessors.Count(static entry => entry.Labels.SequenceEqual(ExactRow)), Is.EqualTo(2));
        Assert.That(entries.Single(static entry => entry.Kind == "lambda").Labels, Is.EqualTo(ExactRow));
        Assert.That(entries.Single(static entry => entry.Kind == "local function").Labels, Is.EqualTo(ExactRow));
    }
}
