namespace SharpProof.Analyzer;

// The semantic model a documentation check reads a tree with. A tree the compilation
// shares with another compilation in its reference closure cannot be bound from this
// compilation, and the host refuses it. Such a tree is left out of the documentation
// check instead of failing the analysis of the whole compilation.
internal static class AnalyzedTrees
{
    internal static bool TryGetSemanticModel(Compilation compilation, SyntaxTree tree, out SemanticModel? model)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        tree = RepositoryParameterGuard.NotNull(tree, nameof(tree));
        try
        {
            model = SharpProof.Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, tree);
            return true;
        }
        catch (ArgumentException)
        {
            model = null;
            return false;
        }
    }
}
