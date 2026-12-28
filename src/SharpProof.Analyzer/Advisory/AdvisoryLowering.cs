namespace SharpProof.Analyzer;

// A callable's Total program as the advisory passes see it, with the source
// trees its operation spans name.
internal sealed record AdvisoryLoweredBody(FrontendProgramLoweringResult Lowering, ImmutableArray<BoundTotalContractClause> Clauses,
    ImmutableDictionary<string, SyntaxTree> Trees)
{
    internal IrProgram Program => Lowering.Program;

    internal Location? Locate(OperationId site)
    {
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        var factory = Program.Factory;
        return factory.GetOperationInfo(site).SourceSpan is { } span && span.Document is { } document &&
            Trees.TryGetValue(document, out var tree) && span.Start + span.Length <= tree.Length
            ? Location.Create(tree, new TextSpan(span.Start, span.Length))
            : null;
    }
    public FrontendProgramLoweringResult Lowering { get; init; } = Lowering ?? throw new System.ArgumentNullException(nameof(Lowering));
    public ImmutableDictionary<string, SyntaxTree> Trees { get; init; } = Trees ?? throw new System.ArgumentNullException(nameof(Trees));
    public ImmutableArray<BoundTotalContractClause> Clauses { get; init; } = Clauses.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Clauses)) : Clauses;
}

internal static class AdvisoryLowering
{
    // Each tree's document path is its ordinal in the compilation; every
    // callable of a compilation shares the two maps.
    private sealed class Documents
    {
        internal Documents(CSharpCompilation compilation)
        {
            compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
            var documents = compilation.SyntaxTrees.Select((tree, ordinal) => tree is null ? throw new System.ArgumentNullException(nameof(tree)) : ((Tree: tree, Path: ordinal.ToString(CultureInfo.InvariantCulture))))
                .ToImmutableArray();
            Paths = ImmutableDictionaryCapture.Create(documents, item => item.Tree, item => item.Path);
            Trees = documents.ToImmutableDictionary(item => item.Path, item => item.Tree, StringComparer.Ordinal);
        }

        internal ImmutableDictionary<SyntaxTree, string> Paths { get; }
        internal ImmutableDictionary<string, SyntaxTree> Trees { get; }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CSharpCompilation, Documents> DocumentMaps = new();

    // Lowers the body the worker would verify, or names why it cannot. A
    // caller that needs only the body may stop lowering at its first
    // abstention; the gap it then names can differ from the full lowering.
    internal static (AdvisoryLoweredBody? Body, string? Gap) Lower(CSharpCompilation compilation, IMethodSymbol method,
        SyntaxNode declaration, CancellationToken cancellationToken, bool stopAtFirstAbstention = false)
    {
        compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        method = ArgumentNullGuard.NotNull(method, nameof(method));
        declaration = ArgumentNullGuard.NotNull(declaration, nameof(declaration));
        cancellationToken.ThrowIfCancellationRequested();
        var documents = DocumentMaps.GetValue(compilation, static value => new Documents(value));
        if (!documents.Paths.ContainsKey(declaration.SyntaxTree))
        { return (null, "SourceOwnership"); }
        // An anonymous function carries only effect claims, which this pass
        // checks; the worker does not verify it.
        var anonymous = declaration is AnonymousFunctionExpressionSyntax;
        if (!SourceBodyGraphs.IsBodyDeclaration(declaration) && !anonymous)
        { return (null, "UnsupportedCallable"); }
        var paths = documents.Paths;
        var context = new TotalLoweringContext(new IrFactory(singleThreaded: true), method,
            tree => paths.TryGetValue(tree, out var path) ? path : throw new InvalidOperationException("The syntax tree is not part of the compilation."))
        {
            AdmitsAnonymousFunction = anonymous,
            AdmitsAsync = anonymous
        };
        // Instance initializers and source base calls run on the object being constructed.
        if (method is { MethodKind: MethodKind.Constructor, ContainingType.TypeKind: TypeKind.Class } &&
            !CSharpOperationSemantics.IsPlainConstructor(method, cancellationToken))
        { context.ModelReceiver(); }
        var model = Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, declaration.SyntaxTree);
        if (method.ReturnsByRefReadonly)
        { context.ProjectReadOnlyFieldAddress(declaration, model, cancellationToken); }
        FrontendProgramLoweringResult? lowering;
        ImmutableArray<BoundTotalContractClause> clauses = [];
        if (TotalBodyLowering.AutoAccessor(declaration) is { } autoAccessor)
        { lowering = RoslynProgramLowering.LowerAutoAccessor(context, autoAccessor); }
        else
        {
            // A this(...) call runs on the receiver of the delegating constructor.
            if (declaration is ConstructorDeclarationSyntax && CSharpOperationSemantics.ChainsToThis(method, cancellationToken))
            { context.ModelReceiver(); }
            var binding = new TotalContractBinder(compilation, context.Factory).BindTotal(context,
                cancellationToken: cancellationToken);
            if (!binding.IsSuccess)
            { return (null, "ContractBinding:" + binding.Failure); }
            clauses = binding.Clauses;
            // Nothing checks a delegate invocation against a precondition, so
            // an anonymous function's clauses are not assumed.
            if ((anonymous || context.ProjectsReadOnlyFieldAddress) && !clauses.IsEmpty)
            { return (null, "UnsupportedCallable"); }
            var graph = SourceBodyGraphs.CreateGraph(declaration, method, model, cancellationToken, anonymousContext: context);
            lowering = graph == null ? null : TotalBodyLowering.Lower(compilation, graph, context, cancellationToken, opaqueCalls: true, stopAtFirstAbstention: stopAtFirstAbstention);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (lowering == null)
        { return (null, "UnsupportedCallable"); }
        if (!lowering.IsExact)
        { return (null, "Lowering:" + lowering.Classification.Abstention); }
        context.Factory.EnableThreadSafety();
        return (new(lowering, clauses, documents.Trees), null);
    }
}
