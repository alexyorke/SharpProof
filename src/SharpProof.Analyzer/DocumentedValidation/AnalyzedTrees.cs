namespace SharpProof.Analyzer;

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
