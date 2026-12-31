namespace SharpProof.Analyzer;

/// <summary>
/// Opt-in complexity report. Enabled only when the MSBuild property
/// SharpProofComplexityReportFile (surfaced as
/// build_property.SharpProofComplexityReportFile, or the global analyzer
/// config sharpproof_complexity_report_file) names an output file. When the
/// option is absent nothing is registered, nothing is allocated for
/// collection, and no diagnostics or verdicts change.
/// Spend values are the analyzer's own lowering counters
/// (LoweringWorkBudget.Spend / TotalRegionWork.Spend), attributed to the
/// source line most recently spanned while lowering each method.
/// </summary>
internal static class ComplexityReport
{
    internal const string PathOption = "build_property.SharpProofComplexityReportFile";
    internal const string ConfigOption = "sharpproof_complexity_report_file";

    private sealed record LineSpend(int Line, long Spent, string Source);

    private sealed record MethodSpend(
        string File, int Line, string Method, string ContainingType, string Status,
        ImmutableArray<LineSpend> Lines)
    {
        internal long Total => Lines.Sum(static line => line.Spent);
    }

    internal static void Register(CompilationStartAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Compilation is null, nameof(context), "Value must be initialized.");
        string? path;
        try
        {
            var options = context.Options.AnalyzerConfigOptionsProvider.GlobalOptions;
            path = null;
            if (options.TryGetValue(PathOption, out var configured) && !string.IsNullOrWhiteSpace(configured))
            { path = configured.Trim(); }
            else if (options.TryGetValue(ConfigOption, out configured) && !string.IsNullOrWhiteSpace(configured))
            { path = configured.Trim(); }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // A throwing options provider must not change default analysis;
            // CompilerConfiguration reports such providers itself.
            return;
        }
        if (path == null)
        { return; }

        var gate = new object();
        var methods = new List<MethodSpend>();
        context.RegisterSyntaxNodeAction(
            syntaxContext =>
            {
                var spend = AnalyzeMethod(syntaxContext);
                if (spend != null)
                {
                    lock (gate)
                    { methods.Add(spend); }
                }
            },
            SyntaxKind.MethodDeclaration,
            SyntaxKind.ConstructorDeclaration,
            SyntaxKind.GetAccessorDeclaration,
            SyntaxKind.SetAccessorDeclaration,
            SyntaxKind.InitAccessorDeclaration,
            SyntaxKind.LocalFunctionStatement);
        context.RegisterCompilationEndAction(compilationContext =>
        {
            List<MethodSpend> snapshot;
            lock (gate)
            { snapshot = [.. methods]; }
            try
            {
                AtomicFile.WriteUtf8(path, ComplexityReportHtml.Write(snapshot.Select(static method => new ComplexityReportHtml.Method(
                    method.File, method.Line, method.Method, method.ContainingType, method.Status,
                    method.Lines.Select(static line => new ComplexityReportHtml.Line(line.Line, line.Spent, line.Source)).ToImmutableArray())).ToImmutableArray()));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // The Tool surfaces a missing report file as an error; an
                // analyzer exception here would add a diagnostic the user
                // did not ask for.
            }
        });
    }

    private static MethodSpend? AnalyzeMethod(SyntaxNodeAnalysisContext context)
    {
        var node = context.Node;
        if (context.SemanticModel.GetDeclaredSymbol(node, context.CancellationToken) is not IMethodSymbol method ||
            context.Compilation is not CSharpCompilation compilation)
        { return null; }
        if (AnalyzerGeneratedCodePolicy.IsGenerated(method, node.SyntaxTree, context.Compilation, context.CancellationToken))
        { return null; }
        var span = node.GetLocation().GetLineSpan();
        var file = node.SyntaxTree.FilePath ?? string.Empty;
        var collector = new LoweringWorkCollector(
            file, span.StartLinePosition.Line + 1,
            method.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            method.ContainingType?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? string.Empty);
        string status;
        try
        {
            using (collector.Activate())
            {
                var (body, gap) = AdvisoryLowering.Lower(compilation, method, node, context.CancellationToken);
                status = body != null ? "exact" : "incomplete:" + (gap ?? "unknown");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            status = "error:" + exception.GetType().Name;
        }
        var text = node.SyntaxTree.GetText(context.CancellationToken);
        var lines = collector.SnapshotLines()
            .Select(entry =>
            {
                var source = string.Empty;
                if (string.Equals(entry.File, file, StringComparison.Ordinal) &&
                    entry.Line >= 1 && entry.Line <= text.Lines.Count)
                { source = text.Lines[entry.Line - 1].ToString(); }
                return new LineSpend(entry.Line, entry.Spent, source);
            })
            .OrderBy(static line => line.Line)
            .ToImmutableArray();
        return new(file, span.StartLinePosition.Line + 1, collector.Method, collector.ContainingType, status, lines);
    }
}

internal static class ComplexityReportHtml
{
    internal readonly record struct Line(int Number, long Spent, string Source);

    internal readonly record struct Method(
        string File, int Line, string Name, string ContainingType, string Status, ImmutableArray<Line> Lines)
    {
        internal long Total => Lines.Sum(static line => line.Spent);
    }

    internal static string Write(ImmutableArray<Method> methods)
    {
        RepositoryParameterGuard.ThrowIfMissing(methods.IsDefault, nameof(methods));
        var ordered = methods
            .OrderBy(static method => method.File, StringComparer.Ordinal)
            .ThenBy(static method => method.ContainingType, StringComparer.Ordinal)
            .ThenBy(static method => method.Line)
            .ThenBy(static method => method.Name, StringComparer.Ordinal)
            .ToImmutableArray();
        var maxLine = ordered.SelectMany(static method => method.Lines).Select(static line => line.Spent).DefaultIfEmpty(0).Max();
        var total = ordered.Sum(static method => method.Total);
        var builder = new System.Text.StringBuilder();
        builder.Append("<!DOCTYPE html>\n<html lang=\"en\"><head><meta charset=\"utf-8\">");
        builder.Append("<title>SharpProof complexity report</title><style>");
        builder.Append("body{font-family:system-ui,sans-serif;margin:2rem}table{border-collapse:collapse;margin:.5rem 0 1rem}");
        builder.Append("th,td{border:1px solid #ccc;padding:.15rem .5rem;text-align:left}td.num{text-align:right;font-variant-numeric:tabular-nums}");
        builder.Append("pre{margin:0;font:inherit;white-space:pre-wrap}.budget{background:#eee;height:1rem;max-width:40rem;margin:.25rem 0}");
        builder.Append(".bar{background:#4a7ebb;height:100%}.bar.over{background:#c0392b}summary{cursor:pointer}details{margin:.25rem 0}");
        builder.Append("</style></head><body>");
        builder.Append("<h1>SharpProof complexity report</h1>");
        builder.Append(FormattableString.Invariant(
            $"<p>Total lowering work: <strong>{total}</strong> across {ordered.Length} methods; budget per method: {LoweringWorkCollector.Budget}.</p>"));
        foreach (var file in ordered.GroupBy(static method => method.File, StringComparer.Ordinal))
        {
            builder.Append("<details open><summary>").Append(Escape(file.Key))
                .Append(FormattableString.Invariant($" ({file.Sum(static method => method.Total)})</summary>"));
            foreach (var type in file.GroupBy(static method => method.ContainingType, StringComparer.Ordinal))
            {
                builder.Append("<details open><summary>").Append(Escape(type.Key.Length == 0 ? "(global)" : type.Key))
                    .Append(FormattableString.Invariant($" ({type.Sum(static method => method.Total)})</summary>"));
                foreach (var method in type)
                {
                    var percent = LoweringWorkCollector.Budget == 0 ? 0d : 100d * method.Total / LoweringWorkCollector.Budget;
                    builder.Append("<details><summary>").Append(Escape(method.Name))
                        .Append(FormattableString.Invariant($" (line {method.Line}) — {method.Total} / {LoweringWorkCollector.Budget} ({percent:F1}%) [{method.Status}]</summary>"));
                    builder.Append("<div class=\"budget\"><div class=\"bar").Append(method.Total > LoweringWorkCollector.Budget ? " over" : string.Empty)
                        .Append(FormattableString.Invariant($"\" style=\"width:{Math.Min(100d, percent):F1}%\"></div></div>"));
                    builder.Append("<table><tr><th>Line</th><th>Work</th><th>Source</th></tr>");
                    foreach (var line in method.Lines)
                    {
                        builder.Append("<tr style=\"background:").Append(Heat(line.Spent, maxLine)).Append("\"><td class=\"num\">")
                            .Append(line.Number.ToString(CultureInfo.InvariantCulture)).Append("</td><td class=\"num\">")
                            .Append(line.Spent.ToString(CultureInfo.InvariantCulture)).Append("</td><td><pre>")
                            .Append(Escape(line.Source)).Append("</pre></td></tr>");
                    }
                    builder.Append("</table></details>");
                }
                builder.Append("</details>");
            }
            builder.Append("</details>");
        }
        builder.Append("<p>Work is the lowering budget spend (LoweringWorkBudget / TotalRegionWork) attributed to the most recent source span; every lowering pass is counted. This report is opt-in and does not change any diagnostic or verdict.</p>");
        builder.Append("</body></html>\n");
        return builder.ToString();
    }

    private static string Heat(long spent, long max)
    {
        if (max <= 0 || spent <= 0)
        { return "#ffffff"; }
        var ratio = (double)spent / max;
        var red = (int)Math.Round(255 + (215 - 255) * ratio);
        var green = (int)Math.Round(255 + (48 - 255) * ratio);
        var blue = (int)Math.Round(255 + (39 - 255) * ratio);
        return FormattableString.Invariant($"#{red:x2}{green:x2}{blue:x2}");
    }

    private static string Escape(string value)
    {
        return value.Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;");
    }
}
