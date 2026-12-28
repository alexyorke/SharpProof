using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace SharpProof.CodeFixes;

internal static class CodeFixCompilationValidation
{
    // A generated type or method can shadow an imported one without
    // introducing a compiler error. Only bind names the edit introduced.
    internal static async Task<bool> RebindsExistingCodeAsync(Document changed, SyntaxAnnotation marker, CancellationToken cancellationToken)
    {
        changed = changed ?? throw new ArgumentNullException(nameof(changed));
        marker = marker ?? throw new ArgumentNullException(nameof(marker));
        var model = (await changed.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false))!;
        var root = await model.SyntaxTree.GetRootAsync(cancellationToken).ConfigureAwait(false);
        var added = root.GetAnnotatedNodes(marker).Select(node => model.GetDeclaredSymbol(node, cancellationToken)!)
            .ToImmutableHashSet(SymbolEqualityComparer.Default);
        var names = added.Select(static symbol => symbol!.Name).ToImmutableHashSet(StringComparer.Ordinal);
        var generated = await changed.Project.GetSourceGeneratedDocumentsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var document in changed.Project.Documents.Concat(generated))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var treeRoot = (await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false))!;
            SemanticModel? owner = null;
            foreach (var name in treeRoot.DescendantNodes(node => !node.HasAnnotation(marker)).OfType<SimpleNameSyntax>())
            {
                if (!names.Contains(name.Identifier.ValueText))
                { continue; }
                owner ??= (await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false))!;
                var binding = owner.GetSymbolInfo(name, cancellationToken);
                if ((binding.Symbol is { } symbol && added.Contains(symbol.OriginalDefinition)) ||
                    (binding.CandidateReason == CandidateReason.LateBound &&
                     binding.CandidateSymbols.Any(candidate => added.Contains(candidate.OriginalDefinition))))
                { return true; }
            }
        }
        return false;
    }

    // Compare the complete compilation, including errors introduced in existing
    // documents by a newly generated declaration. Unrelated existing errors do
    // not prevent an otherwise safe edit.
    internal static async Task<bool> HasNewErrorsAsync(Project original, Project changed, CancellationToken cancellationToken)
    {
        original = original ?? throw new ArgumentNullException(nameof(original));
        changed = changed ?? throw new ArgumentNullException(nameof(changed));
        // These fixes apply to C# projects, which always have a compilation.
        var before = (await original.GetCompilationAsync(cancellationToken).ConfigureAwait(false))!;
        var after = (await changed.GetCompilationAsync(cancellationToken).ConfigureAwait(false))!;
        var changes = new Dictionary<DocumentId, ImmutableArray<TextChange>>();
        var existing = new Dictionary<(DocumentId? Document, string Path, string Id, string Message, TextSpan Span), int>();
        foreach (var diagnostic in before.GetDiagnostics(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (diagnostic.Severity != DiagnosticSeverity.Error)
            { continue; }
            var span = diagnostic.Location.SourceSpan;
            if (diagnostic.Location.SourceTree is { } tree && original.Solution.GetDocument(tree) is { } document)
            {
                if (changed.GetDocument(document.Id) is not { } updated)
                { continue; }
                if (!changes.TryGetValue(document.Id, out var edits))
                {
                    edits = (await updated.GetTextChangesAsync(document, cancellationToken).ConfigureAwait(false)).ToImmutableArray();
                    changes.Add(document.Id, edits);
                }
                if (!TryMap(span, edits, out span))
                { continue; }
            }
            var key = Identity(original, diagnostic, span);
            existing.TryGetValue(key, out var count);
            existing[key] = count + 1;
        }
        foreach (var diagnostic in after.GetDiagnostics(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (diagnostic.Severity != DiagnosticSeverity.Error)
            { continue; }
            var key = Identity(changed, diagnostic, diagnostic.Location.SourceSpan);
            if (!existing.TryGetValue(key, out var count) || count == 0)
            { return true; }
            existing[key] = count - 1;
        }
        return false;
    }

    private static (DocumentId? Document, string Path, string Id, string Message, TextSpan Span) Identity(
        Project project, Diagnostic diagnostic, TextSpan span)
    {
        project = project ?? throw new ArgumentNullException(nameof(project));
        diagnostic = diagnostic ?? throw new ArgumentNullException(nameof(diagnostic));
        var document = diagnostic.Location.SourceTree is { } tree ? project.Solution.GetDocument(tree)?.Id : null;
        return (document, diagnostic.Location.GetLineSpan().Path, diagnostic.Id,
            diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), span);
    }

    private static bool TryMap(TextSpan span,
        ImmutableArray<TextChange> changes, out TextSpan mapped)
    {
        var offset = 0;
        foreach (var change in changes)
        {
            if (change.Span.End <= span.Start)
            { offset += (change.NewText?.Length ?? 0) - change.Span.Length; }
            else if (change.Span.Start < span.End)
            { mapped = default; return false; }
        }
        mapped = new TextSpan(span.Start + offset, span.Length);
        return true;
    }
}
