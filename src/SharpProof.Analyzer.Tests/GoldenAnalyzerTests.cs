using System.Collections.Immutable;
using System.Globalization;
using NUnit.Framework;
using SharpProof.Dataflow;
using SharpProof.Ir;
using IrVarId = SharpProof.Ir.ScopedIrId<SharpProof.Ir.IrVariableTag>;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class GoldenAnalyzerTests
{
    public static IEnumerable<string> Cases()
    {
        return GoldenTest.Cases("analyzer");
    }

    [TestCaseSource(nameof(Cases))]
    public async Task DiagnosticsMatchGolden(string caseName)
    {
        ArgumentNullException.ThrowIfNull(caseName);

        var fixture = await GoldenTest.LoadAsync("analyzer", caseName, TestContext.CurrentContext.CancellationToken);
        if (fixture.Source.StartsWith("// golden-scenario: core-advisory\n", StringComparison.Ordinal))
        {
            await GoldenTest.CompareAsync(fixture, await FormatCoreAdvisoryAsync(fixture.Source), TestContext.CurrentContext.CancellationToken);
            return;
        }
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(fixture.Source, "contracts", ["SP0027"], filePath: caseName + ".cs");
        await GoldenTest.CompareAsync(fixture, FormatDiagnostics(diagnostics), TestContext.CurrentContext.CancellationToken);
    }

    private static async Task<string> FormatCoreAdvisoryAsync(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var compilation = AnalyzerTestHost.CreateCompilation(source, []);
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var rows = ImmutableArray.CreateBuilder<string>();
        foreach (
            var syntax in (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
                .DescendantNodes()
                .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>()
                .OrderBy(static method => method.Identifier.ValueText, StringComparer.Ordinal)
        )
        {
            var context = new SharpProof.Frontend.TotalLoweringContext(
                new IrFactory(),
                (Microsoft.CodeAnalysis.IMethodSymbol)Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetDeclaredSymbol(model, syntax)!
            );
            var graph = Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph.Create(syntax, model)!;
            var lowering = SharpProof.Frontend.RoslynProgramLowering.LowerCandidate(graph, context);
            Assert.That(lowering.IsExact, Is.True);
            Assert.That(lowering.Program.Blocks.Count(block => block.Terminator is IrExceptionalExitInstruction), Is.EqualTo(1));
            var variables = context
                .Parameters.SelectMany(parameter => ImmutableArray.Create(parameter.Entry, parameter.Current, parameter.PreState))
                .Concat(
                    lowering
                        .Program.Blocks.SelectMany(block => block.Instructions)
                        .OfType<IrAssignInstruction>()
                        .Select(assign => assign.Target)
                )
                .Append(context.Result!.Value)
                .Distinct()
                .ToImmutableArray();
            var result = new CoreIrAdvisoryInterpreter(lowering.Program, variables).Run(
                ImmutableDictionary<IrVarId, IntervalValue>.Empty.Add(context.Parameters[0].Entry, IntervalValue.Range(-2, 2))
            );
            var returns = result.Accepted
                ? lowering.Program.Blocks.Where(block =>
                    block.Terminator is IrReturnInstruction && result.RequireOutput(block.Id.Value).Reachable
                )
                : [];
            var bounds = returns.Aggregate(IntervalValue.Bottom, (combined, block) =>
                IntervalDomain.Instance.Join(combined, result.RequireOutput(block.Id.Value).Values[context.Result.Value])
            );
            var gaps = result.Gaps.IsEmpty ? "none" : string.Join(",", result.Gaps);
            rows.Add(
                $"{syntax.Identifier.ValueText} accepted={(result.Accepted ? "true" : "false")} gaps={gaps} return=[{bounds.LowerBound},{bounds.UpperBound}]"
            );
        }
        return string.Join('\n', rows.ToImmutable());
    }

    internal static string FormatDiagnostics(IEnumerable<Microsoft.CodeAnalysis.Diagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        var rows = diagnostics
            .Select(diagnostic =>
            {
                ArgumentNullException.ThrowIfNull(diagnostic);
                var location = diagnostic.Location.GetMappedLineSpan();
                return $"{diagnostic.Id} {diagnostic.Severity} {location.Path}:"
                    + $"{location.StartLinePosition.Line + 1}:{location.StartLinePosition.Character + 1}-"
                    + $"{location.EndLinePosition.Line + 1}:{location.EndLinePosition.Character + 1} "
                    + diagnostic.GetMessage(CultureInfo.InvariantCulture);
            })
            .Order(StringComparer.Ordinal);
        return string.Join('\n', rows);
    }
}
