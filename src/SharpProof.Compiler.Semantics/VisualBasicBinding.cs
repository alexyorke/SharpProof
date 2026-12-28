using System.Collections.Immutable;
using System.Globalization;
using VB = Microsoft.CodeAnalysis.VisualBasic;

namespace SharpProof.Compiler.Semantics;

// Only enter these methods for Visual Basic. Keep all signatures language
// neutral so C# hosts can load the shared analyzers without the VB compiler.
internal static class VisualBasicBinding
{
    internal const int CommentKind = (int)VB.SyntaxKind.CommentTrivia;

    internal static Location? StrictViolation(SyntaxTree tree, CompilationOptions options, CancellationToken cancellationToken)
    {
        tree = ArgumentNullGuard.NotNull(tree, nameof(tree));
        options = ArgumentNullGuard.NotNull(options, nameof(options));
        var unit = (VB.Syntax.CompilationUnitSyntax)tree.GetRoot(cancellationToken);
        var directive = unit.Options.FirstOrDefault(static option =>
            option.NameKeyword.RawKind == (int)VB.SyntaxKind.StrictKeyword);
        var enabled = directive is null ? ((VB.VisualBasicCompilationOptions)options).OptionStrict == VB.OptionStrict.On :
            directive.ValueKeyword.RawKind == (int)VB.SyntaxKind.OnKeyword;
        return enabled ? null : directive?.GetLocation() ?? unit.GetFirstToken().GetLocation();
    }

    internal static bool IsOperationRoot(SyntaxNode node)
    {
        node = ArgumentNullGuard.NotNull(node, nameof(node));
        return node is VB.Syntax.MethodBlockBaseSyntax or
            VB.Syntax.EqualsValueSyntax or VB.Syntax.AsNewClauseSyntax;
    }

    internal static (string RootNamespace, string Strict, bool Explicit, bool Infer, bool CompareText) Settings(CompilationOptions options)
    {
        options = ArgumentNullGuard.NotNull(options, nameof(options));
        var vb = (VB.VisualBasicCompilationOptions)options;
        return (vb.RootNamespace, vb.OptionStrict.ToString(), vb.OptionExplicit, vb.OptionInfer, vb.OptionCompareText);
    }

    internal static ImmutableArray<string> Imports(CompilationOptions options)
    {
        options = ArgumentNullGuard.NotNull(options, nameof(options));
        return [.. ((VB.VisualBasicCompilationOptions)options).GlobalImports.Select(static item => item.Name)];
    }

    internal static string Version(ParseOptions options)
    {
        options = ArgumentNullGuard.NotNull(options, nameof(options));
        return ((VB.VisualBasicParseOptions)options).LanguageVersion.ToString();
    }

    internal static ImmutableArray<string> Constants(ParseOptions options)
    {
        options = ArgumentNullGuard.NotNull(options, nameof(options));
        var parse = (VB.VisualBasicParseOptions)options;
        return [.. parse.PreprocessorSymbols.OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair => pair.Key + ":" + pair.Value?.GetType().Name + "=" + Convert.ToString(pair.Value, CultureInfo.InvariantCulture))];
    }
}
