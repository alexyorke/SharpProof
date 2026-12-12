using System.Runtime.CompilerServices;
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

    // A compilation that no analyzer driver is attached to hands out a new model on every request,
    // and a new model binds the members it is asked about again. The models of one compilation are
    // kept for as long as the compilation lives, as the driver's caching provider keeps them.
    private static readonly ConditionalWeakTable<
        Compilation,
        ConditionalWeakTable<SyntaxTree, SemanticModel>> ModelCache = new();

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

#pragma warning disable RS0030 // Audited compiler-host boundary; all consumers route through this method.
        var created = owner.GetSemanticModel(tree, ignoreAccessibility: false);
#pragma warning restore RS0030
        return models.GetValue(tree, _ => created);
    }

    private static Compilation? FindOwningCompilation(
        Compilation root,
        SyntaxTree tree)
    {
        var index = OwnershipCache.GetValue(
            root,
            static compilation => TreeOwnershipIndex.Create(compilation));
        if (index.IsAmbiguous(tree))
        {
            throw new ArgumentException(
                "SyntaxTree is part of multiple compilations in the " +
                "source compilation reference closure.",
                nameof(tree));
        }

        return index.TryGetOwner(tree, out var owner)
            ? owner
            : null;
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

        internal bool IsAmbiguous(SyntaxTree tree)
        {
            tree = RepositoryParameterGuard.NotNull(tree, nameof(tree));
            return _owners.TryGetValue(tree, out var owner) &&
                owner == null;
        }

        internal bool TryGetOwner(
            SyntaxTree tree,
            out Compilation? owner)
        {
            if (!_owners.TryGetValue(tree, out owner) || owner == null)
            {
                owner = null;
                return false;
            }

            return true;
        }
    }

}
