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

    // A compilation that no analyzer driver is attached to hands out a new model on every request,
    // and a new model binds the members it is asked about again. The models of one compilation are
    // kept for as long as the compilation lives, as the driver's caching provider keeps them.
    private static readonly ConditionalWeakTable<
        Compilation,
        ConditionalWeakTable<SyntaxTree, SemanticModel>> ModelCache = new();

    // The models without nullable analysis, by the model they stand in for.
    private static readonly ConditionalWeakTable<SemanticModel, SemanticModel> UnannotatedModels = new();

    // A callee's graph is immutable compiler input. Its binding depends on
    // the semantic model, even when two compilations share the syntax tree.
    // Root bodies that are never called need no entry here.
    private static readonly ConditionalWeakTable<SemanticModel, ConditionalWeakTable<SyntaxNode, ControlFlowGraph>>
        CalleeGraphs = new();

    internal static ControlFlowGraph? GetCalleeGraph(Compilation compilation, SyntaxNode declaration,
        CancellationToken cancellationToken)
    {
        compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        declaration = ArgumentNullGuard.NotNull(declaration, nameof(declaration));
        cancellationToken.ThrowIfCancellationRequested();
        var model = GetGraphModel(GetSemanticModel(compilation, declaration.SyntaxTree), declaration, cancellationToken);
        var graphs = CalleeGraphs.GetValue(model, static _ => new());
        if (graphs.TryGetValue(declaration, out var known))
        { return known; }
        // Construct outside the table lock. A failure or cancellation must
        // leave another request free to try with its own token.
        var graph = ControlFlowGraph.Create(declaration, model, cancellationToken);
        return graph == null ? null : graphs.GetValue(declaration, _ => graph);
    }

    // Roslyn's ControlFlowGraph builds `lock` on a System.Threading.Lock as `using (value.EnterScope())` only if
    // the type that declares Lock.Scope equals the locked value's type with nullability compared. Nullable analysis
    // annotates the value, so the graph then holds an invalid operation in place of the whole statement. A model
    // without nullable analysis binds the same symbols and operations; it only leaves out flow annotations. The
    // whole member is checked: the graph of a nested function is part of the graph around it.
    internal static SemanticModel GetGraphModel(SemanticModel model, SyntaxNode declaration,
        CancellationToken cancellationToken)
    {
        model = ArgumentNullGuard.NotNull(model, nameof(model));
        declaration = ArgumentNullGuard.NotNull(declaration, nameof(declaration));
        var member = declaration.AncestorsAndSelf().OfType<MemberDeclarationSyntax>().FirstOrDefault() ?? declaration;
        if (!member.DescendantNodes().OfType<LockStatementSyntax>().Any(statement =>
                model.GetTypeInfo(statement.Expression, cancellationToken).Type is
                {
                    Name: "Lock",
                    ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
                }))
        { return model; }
#pragma warning disable RS0030, RSEXPERIMENTAL001 // Audited compiler-host boundary; the option only turns an analysis off.
        return UnannotatedModels.GetValue(model, static annotated =>
            annotated.Compilation.GetSemanticModel(annotated.SyntaxTree, SemanticModelOptions.DisableNullableAnalysis));
#pragma warning restore RS0030, RSEXPERIMENTAL001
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
