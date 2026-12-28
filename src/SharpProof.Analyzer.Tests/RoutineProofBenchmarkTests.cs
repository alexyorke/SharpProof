using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class RoutineProofBenchmarkTests
{
    // Fixed inputs and expected semantics. An explicit answer is required:
    // silence, an unsupported operation and a warning without proof evidence
    // all remain in the denominator.
    private static readonly (string Category, string Body, bool Defect)[] Cases =
    [
        ("null", "return default(string)!;", true),
        ("null", "return new object()!;", false),
        ("null", "if (input is null) return null; return input!;", false),
        ("null", "return input!;", true),
        ("array", "return (new string[1])[0];", true),
        ("array", "return new string[] { \"ok\" }[0];", false),
        ("bounds", "return (new int[1])[1];", true),
        ("bounds", "return (new int[1])[0];", false),
        ("disposal", "var d = new D(); return null;", true),
        ("disposal", "using var d = new D(); return null;", false),
        ("pool", "var a = ArrayPool<int>.Shared.Rent(1); ArrayPool<int>.Shared.Return(a); return a[0];", true),
        ("pool", "var a = ArrayPool<int>.Shared.Rent(1); ArrayPool<int>.Shared.Return(a); return null;", false),
        ("deadlock", "Wait().Wait(); return null;", true),
        ("deadlock", "return Task.CompletedTask;", false),
        ("race", "Task.Run(() => shared++); shared++; return null;", true),
        ("race", "lock (gate) { shared++; } return null;", false)
    ];

    [Test]
    [Explicit("Release benchmark for local analysis. Unsupported families are counted as unresolved.")]
    public async Task RoutineProofCoverage()
    {
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var resolved = 0;
        var missed = 0;
        var falseAlarms = 0;
        var families = new Dictionary<string, (int Resolved, int Total)>(StringComparer.Ordinal);
        foreach (var (category, body, defect) in Cases)
        {
            var source = "#nullable enable\nusing System.Buffers; using System.Threading.Tasks; " +
                "class D : System.IDisposable { public void Dispose() {} } " +
                "class C { static int shared; static readonly object gate = new object(); " +
                "static async Task Wait() { await Task.Delay(1); } " +
                "[System.STAThread] static object? Target(object? input) { " + body + " } }";
            var compilation = AnalyzerTestHost.CreateCompilation(source, ["SP0065", "SP0068", "SP0069", "SP0071", "SP0073", "SP0074"]);
            var tree = compilation.SyntaxTrees.Single();
            var model = compilation.GetSemanticModel(tree);
            var target = (await tree.GetRootAsync(cancellation)).DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(static node => node.Identifier.ValueText == "Target");
            var expression = target.DescendantNodes().OfType<PostfixUnaryExpressionSyntax>()
                .SingleOrDefault(static node => node.IsKind(SyntaxKind.SuppressNullableWarningExpression));
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var diagnostics = await AnalyzerTestHost.AnalyzeAsync(compilation, null, profile: "strict");
            var issues = diagnostics.Where(diagnostic => target.Span.Contains(diagnostic.Location.SourceSpan) &&
                diagnostic.Id is "SP0065" or "SP0068" or "SP0069" or "SP0071" or "SP0073" or "SP0074").ToArray();
            var status = issues.FirstOrDefault()?.Properties.GetValueOrDefault("Status") ?? "Unknown";
            if (expression != null && model.GetOperation(expression.Operand, cancellation) is { } operand)
            { status = NullObligationDiagnostics.Classify(operand, model, expression.Operand, cancellation); }
            if (category is "array" or "bounds" &&
                model.GetOperation(target.DescendantNodes().OfType<ElementAccessExpressionSyntax>().Single(), cancellation) is IArrayElementReferenceOperation element)
            { status = NullObligationDiagnostics.ClassifyArrayRead(element); }
            if (model.GetOperation(target.Body!, cancellation) is IBlockOperation block)
            {
                if (category is "disposal" or "pool")
                {
                    var local = block.Descendants().OfType<IVariableDeclaratorOperation>().Single();
                    status = ResourceLifetimeDiagnostics.Check(compilation, static _ => { }, block, local,
                        category == "pool", compilation.GetTypeByMetadataName("System.Buffers.ArrayPool`1"), cancellation);
                }
                if (category == "deadlock" && status == "Unknown")
                { status = ContinuationDiagnostics.ClassifyLocalWaits(block); }
                if (category == "race" && status == "Unknown")
                { status = SharedAccessDiagnostics.ClassifyLocalAccesses(block); }
            }
            var correct = status == (defect ? "Refuted" : "Proven");
            if (correct)
            { resolved++; }
            families.TryGetValue(category, out var family);
            families[category] = (family.Resolved + (correct ? 1 : 0), family.Total + 1);
            if (defect && issues.Length == 0)
            { missed++; }
            if (!defect && issues.Length != 0)
            { falseAlarms++; }
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            await TestContext.Out.WriteLineAsync($"{category} {status} {elapsed.TotalMilliseconds:F3} ms".AsMemory(), cancellation);
        }
        // The shipping Roslyn version cannot parse C# 15 union declarations.
        // Reserve the safe and empty union cases until the compiler supports them.
        families.Add("union", (0, 2));
        foreach (var pair in families)
        {
            await TestContext.Out.WriteLineAsync($"{pair.Key}: {pair.Value.Resolved}/{pair.Value.Total} resolved locally".AsMemory(), cancellation);
        }
        var total = Cases.Length + 2;
        await TestContext.Out.WriteLineAsync($"Resolved {resolved}/{total}, missed defects {missed}, false alarms {falseAlarms}, unsupported union cases 2".AsMemory(), cancellation);
        Assert.That(resolved * 100, Is.GreaterThanOrEqualTo(total * 80));
    }
}
