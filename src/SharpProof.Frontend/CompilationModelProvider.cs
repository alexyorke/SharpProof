using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpProof.Frontend;

namespace SharpProof.Frontend.Host;

/// <summary>
/// The single audited boundary for obtaining Roslyn semantic models.
/// </summary>
internal static class CompilationModelProvider
{
    private static readonly ConditionalWeakTable<
        Compilation,
        TreeOwnershipIndex> OwnershipCache = new();

    private static readonly ConditionalWeakTable<
        Compilation,
        ConditionalWeakTable<SyntaxTree, SemanticModel>> ModelCache = new();

    private static readonly ConditionalWeakTable<SemanticModel, SemanticModel> UnannotatedModels = new();

    private static readonly ConditionalWeakTable<SemanticModel, ConditionalWeakTable<SyntaxNode, ControlFlowGraph>>
        CalleeGraphs = new();

    internal static ControlFlowGraph? GetCalleeGraph(Compilation compilation, SyntaxNode declaration,
        CancellationToken cancellationToken)
    {
        compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        declaration = ArgumentNullGuard.NotNull(declaration, nameof(declaration));
        cancellationToken.ThrowIfCancellationRequested();
        var model = GetSemanticModel(compilation, declaration.SyntaxTree);
        var graphs = CalleeGraphs.GetValue(model, static _ => new());
        if (graphs.TryGetValue(declaration, out var known))
        { return known; }
        var (support, graphModel) = GetGraphModel(model, declaration, cancellationToken);
        if (support == CompilerSupport.Unsupported || graphModel == null)
        { return null; }
        var graph = ControlFlowGraph.Create(declaration, graphModel, cancellationToken);
        return graph == null ? null : Publish(graphs, declaration, graph);
    }

    internal static (CompilerSupport Support, SemanticModel? Model) GetGraphModel(SemanticModel model, SyntaxNode declaration,
        CancellationToken cancellationToken)
    {
        model = ArgumentNullGuard.NotNull(model, nameof(model));
        declaration = ArgumentNullGuard.NotNull(declaration, nameof(declaration));
        var member = declaration.FirstAncestorOrSelf<MemberDeclarationSyntax>() ?? declaration;
        if (!member.DescendantNodes().OfType<LockStatementSyntax>().Any(statement =>
                model.GetTypeInfo(statement.Expression, cancellationToken).Type is
                {
                    Name: "Lock",
                    ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
                }))
        { return (CompilerSupport.Supported, model); }
        if (UnannotatedModels.TryGetValue(model, out var known))
        { return (CompilerSupport.Supported, known); }
        var result = RoslynVersionCompatibility.GetLockModel(model);
        return result.Model == null ? result : (CompilerSupport.Supported, Publish(UnannotatedModels, model, result.Model));
    }

    /// <summary>
    /// Obtains a model from the explicitly selected root compilation. A tree
    /// shared with a source reference still has this root as its known owner.
    /// </summary>
    public static SemanticModel GetRootSemanticModel(
        Compilation compilation,
        SyntaxTree tree)
    {
        compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        tree = ArgumentNullGuard.NotNull(tree, nameof(tree));
        if (!compilation.ContainsSyntaxTree(tree))
        {
            throw new ArgumentException(
                "SyntaxTree is not part of the root compilation.",
                nameof(tree));
        }

        return CachedModel(compilation, tree);
    }

    public static SemanticModel GetSemanticModel(
        Compilation compilation,
        SyntaxTree tree)
    {
        compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        tree = ArgumentNullGuard.NotNull(tree, nameof(tree));

        var owner = FindOwningCompilation(compilation, tree);
        if (owner == null)
        {
            throw new ArgumentException(
                "SyntaxTree is not part of the compilation or any source " +
                "compilation reference.",
                nameof(tree));
        }

        return CachedModel(owner, tree);
    }

    private static SemanticModel CachedModel(
        Compilation owner,
        SyntaxTree tree)
    {
        var models = ModelCache.GetValue(
            owner,
            static _ => new ConditionalWeakTable<SyntaxTree, SemanticModel>());
        if (models.TryGetValue(tree, out var known))
        {
            return known;
        }

        var created = owner.GetSemanticModel(tree, ignoreAccessibility: false);
        return Publish(models, tree, created);
    }

    private static TValue Publish<TKey, TValue>(
        ConditionalWeakTable<TKey, TValue> cache, TKey key, TValue value)
        where TKey : class
        where TValue : class
    {
        return cache.GetValue(key, _ => value);
    }

    private static Compilation? FindOwningCompilation(
        Compilation root,
        SyntaxTree tree)
    {
        var index = OwnershipCache.GetValue(
            root,
            static compilation => TreeOwnershipIndex.Create(compilation));
        return index.FindOwner(tree);
    }

    private sealed class TreeOwnershipIndex
    {
        private readonly ImmutableDictionary<SyntaxTree, Compilation?> _owners;

        private TreeOwnershipIndex(
            ImmutableDictionary<SyntaxTree, Compilation?> owners)
        {
            owners = RepositoryParameterGuard.NotNull(owners, nameof(owners));
            _owners = owners;
        }

        internal static TreeOwnershipIndex Create(Compilation root)
        {
            root = RepositoryParameterGuard.NotNull(root, nameof(root));
            var owners = ImmutableDictionary.CreateBuilder<SyntaxTree, Compilation?>(
                ReferenceComparer<SyntaxTree>.Instance);
            var pending = ImmutableStack<Compilation>.Empty;
            var visited = ImmutableHashSet.CreateBuilder<Compilation>(
                ReferenceComparer<Compilation>.Instance);
            pending = pending.Push(root);
            while (!pending.IsEmpty)
            {
                var current = pending.Peek();
                pending = pending.Pop();
                if (!visited.Add(current))
                {
                    continue;
                }

                foreach (var tree in current.SyntaxTrees)
                {
                    if (!owners.TryGetValue(tree, out var owner))
                    {
                        owners.Add(tree, current);
                    }
                    else if (owner != null &&
                             !ReferenceEquals(owner, current))
                    {
                        owners[tree] = null;
                    }
                }

                foreach (var reference in current.References
                             .OfType<CompilationReference>())
                {
                    pending = pending.Push(reference.Compilation);
                }
            }

            return new TreeOwnershipIndex(owners.ToImmutable());
        }

        internal Compilation? FindOwner(SyntaxTree tree)
        {
            tree = RepositoryParameterGuard.NotNull(tree, nameof(tree));
            if (!_owners.TryGetValue(tree, out var owner))
            {
                return null;
            }
            return owner ?? throw new ArgumentException(
                "SyntaxTree is part of multiple compilations in the " +
                "source compilation reference closure.",
                nameof(tree));
        }
    }

}
