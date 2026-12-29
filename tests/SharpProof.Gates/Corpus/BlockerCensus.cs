using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using SharpProof.Frontend;
using SharpProof.Frontend.Host;
using SharpProof.Ir;

namespace SharpProof.Gates.Corpus;

internal static class BlockerCensus
{
    internal const string Exact = "(lowers exactly)";
    private const string WorkBudget = "(lowering work budget exhausted)";
    private const string ByReference = "(by-reference signature; effect sites not tabulated)";

    private const string NotExact = "(does not lower exactly)";

    private static readonly ConditionalWeakTable<Compilation, DocumentMaps> Documents = new();

    private sealed class DocumentMaps
    {
        internal DocumentMaps(Compilation compilation)
        {
            ArgumentNullException.ThrowIfNull(compilation);
            Paths = compilation.SyntaxTrees.Select(static (tree, ordinal) => (tree, ordinal))
                .ToImmutableDictionary(static item => item.tree, static item => item.ordinal.ToString(CultureInfo.InvariantCulture));
            Trees = Paths.ToImmutableDictionary(static item => item.Value, static item => item.Key, StringComparer.Ordinal);
        }

        internal ImmutableDictionary<SyntaxTree, string> Paths { get; }

        internal ImmutableDictionary<string, SyntaxTree> Trees { get; }

        internal ConcurrentDictionary<SyntaxNode, ImmutableHashSet<TextSpan>> TreeConstructions { get; } = new();
    }
    private const string NoSite = "(no purity-relevant effect site)";

    internal static string Run(OpenSourceCorpusDocument document, CancellationToken cancellationToken, bool effects = false)
    {
        ArgumentNullException.ThrowIfNull(document);
        var sources = document.Sources.Select(static source => source.Id).ToImmutableArray();
        var any = new SortedDictionary<string, int[]>(StringComparer.Ordinal);
        var sole = new SortedDictionary<string, int[]>(StringComparer.Ordinal);
        var totals = new int[sources.Length];
        var roots = new SortedDictionary<string, int[]>(StringComparer.Ordinal);
        var entryTotals = new int[sources.Length];
        var entryKinds = new SortedDictionary<string, int[]>(StringComparer.Ordinal);
        var entryAny = new SortedDictionary<string, int[]>(StringComparer.Ordinal);
        var entrySole = new SortedDictionary<string, int[]>(StringComparer.Ordinal);
        for (var index = 0; index < sources.Length; index++)
        {
            var whole = NativeEffectOracleGate.ExpandToWholeSource(document, sources[index], cancellationToken);
            foreach (var batch in whole.Methods.Chunk(250))
            {
                var compilation = OpenSourceCorpusRunner.PrepareExceptionProbe(
                    whole with { Methods = [.. batch] }, cancellationToken, purity: true);
                var memo = new Dictionary<SyntaxNode, string>();
                foreach (var declaration in compilation.SyntaxTrees
                             .SelectMany(tree => tree.GetRoot(cancellationToken).DescendantNodes().OfType<MethodDeclarationSyntax>())
                             .Where(static declaration => OpenSourceCorpusRunner.CorpusMethodId(declaration) != null))
                {
                    totals[index]++;
                    var blockers = Blockers(compilation, declaration, cancellationToken);
                    if (effects)
                    {
                        blockers = blockers is not [Exact] ? [NotExact]
                            : declaration.ParameterList.Parameters.Any(static parameter => parameter.Modifiers.Any(static modifier =>
                                modifier.IsKind(SyntaxKind.RefKeyword) || modifier.IsKind(SyntaxKind.OutKeyword) || modifier.IsKind(SyntaxKind.InKeyword)))
                                ? [ByReference] : EffectSites(compilation, declaration, cancellationToken);
                    }
                    foreach (var blocker in blockers)
                    {
                        Count(any, blocker, sources.Length)[index]++;
                    }
                    if (blockers.Length == 1)
                    {
                        Count(sole, blockers[0], sources.Length)[index]++;
                        if (!effects && IsSourceCall(blockers[0]))
                        {
                            Count(roots, RootCause(compilation, declaration, memo, [], cancellationToken), sources.Length)[index]++;
                        }
                    }
                }
            }
            if (!effects)
            {
                var entries = NonMethodEntries(OpenSourceCorpusRunner.PrepareUninstrumented(whole, cancellationToken), cancellationToken);
                foreach (var (kind, labels) in entries)
                {
                    entryTotals[index]++;
                    Count(entryKinds, kind, sources.Length)[index]++;
                    foreach (var label in labels)
                    {
                        Count(entryAny, label, sources.Length)[index]++;
                    }
                    if (labels.Length == 1)
                    {
                        Count(entrySole, labels[0], sources.Length)[index]++;
                    }
                }
            }
        }
        return Render(sources, totals, any, sole, effects) + (effects ? "" : RenderRoots(sources, roots) +
            RenderEntries(sources, entryTotals, entryKinds, entryAny, entrySole));
    }

    internal static ImmutableArray<(string Kind, ImmutableArray<string> Labels)> NonMethodEntries(
        CSharpCompilation compilation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        var entries = ImmutableArray.CreateBuilder<(string Kind, ImmutableArray<string> Labels)>();
        foreach (var tree in compilation.SyntaxTrees)
        {
            foreach (var node in tree.GetRoot(cancellationToken).DescendantNodes())
            {
                if (NonCallableKind(node) is { } kind)
                {
                    entries.Add((kind, Blockers(compilation, node, cancellationToken)));
                }
            }
        }
        return entries.ToImmutable();
    }

    internal static string? NonCallableKind(SyntaxNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return node switch
        {
            ConstructorDeclarationSyntax => "constructor",
            DestructorDeclarationSyntax => "destructor",
            OperatorDeclarationSyntax => "operator",
            ConversionOperatorDeclarationSyntax => "conversion",
            AccessorDeclarationSyntax => "accessor",
            ArrowExpressionClauseSyntax { Parent: PropertyDeclarationSyntax } => "expression property",
            ArrowExpressionClauseSyntax { Parent: IndexerDeclarationSyntax } => "expression indexer",
            LocalFunctionStatementSyntax => "local function",
            LambdaExpressionSyntax => "lambda",
            AnonymousMethodExpressionSyntax => "anonymous method",
            _ => null,
        };
    }

    internal static ImmutableArray<string> EffectSites(
        CSharpCompilation compilation, MethodDeclarationSyntax declaration, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        ArgumentNullException.ThrowIfNull(declaration);
        var model = CompilationModelProvider.GetSemanticModel(compilation, declaration.SyntaxTree);
        if (model.GetDeclaredSymbol(declaration, cancellationToken) is not { } method)
        {
            return [NotExact];
        }
        var analysis = SharpProof.Analyzer.AdvisoryEffectSites.Analyze(compilation, method, declaration, cancellationToken);
        if (analysis.Gap != null)
        {
            return ["Gap: " + analysis.Gap];
        }
        const IrOpaqueCallEffects Benign = IrOpaqueCallEffects.Throws | IrOpaqueCallEffects.Allocates | IrOpaqueCallEffects.Reads;
        var sites = analysis.Sites
            .Select(site => site.Kind switch
            {
                SharpProof.Analyzer.AdvisoryEffectSiteKind.Write when site.Region != IrWriteRegion.Local =>
                    "write " + site.Region + ": " + Construct(site.Location, compilation, cancellationToken),
                SharpProof.Analyzer.AdvisoryEffectSiteKind.Read when site.Static =>
                    "static read: " + Construct(site.Location, compilation, cancellationToken),
                SharpProof.Analyzer.AdvisoryEffectSiteKind.Lock => "lock",
                SharpProof.Analyzer.AdvisoryEffectSiteKind.Call when IrOpaqueCallSite.IsObservablyImpure(site.Effects) =>
                    "call (" + (site.Effects == IrOpaqueCallEffects.All ? "unknown effects" : (site.Effects & ~Benign).ToString()) + "): " +
                    Construct(site.Location, compilation, cancellationToken),
                _ => null
            })
            .Where(static label => label != null)
            .Select(static label => label!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();
        return sites.IsEmpty ? [NoSite] : sites;
    }

    private static string Construct(Location location, CSharpCompilation compilation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(compilation);
        if (location.SourceTree is not { } tree || !compilation.ContainsSyntaxTree(tree))
        {
            return "unlocated";
        }
        var node = tree.GetRoot(cancellationToken).FindNode(location.SourceSpan, getInnermostNodeForTie: true);
        var operation = CompilationModelProvider.GetSemanticModel(compilation, tree).GetOperation(node, cancellationToken);
        if (operation is IVariableDeclaratorOperation { Initializer: null } && node.Parent is ForEachStatementSyntax)
        {
            return "foreach enumerator";
        }
        if (operation is IVariableDeclaratorOperation && node is VariableDeclaratorSyntax declarator)
        {
            if (declarator.Parent?.Parent is UsingStatementSyntax)
            {
                return "using statement dispose";
            }
            if (declarator.Parent?.Parent is LocalDeclarationStatementSyntax declaration && declaration.UsingKeyword.IsKind(SyntaxKind.UsingKeyword))
            {
                return "using declaration dispose";
            }
        }
        return operation == null ? node.Kind().ToString() : Describe(operation, compilation, cancellationToken);
    }

    private static int[] Count(SortedDictionary<string, int[]> counts, string key, int width)
    {
        ArgumentNullException.ThrowIfNull(counts);
        ArgumentNullException.ThrowIfNull(key);
        if (!counts.TryGetValue(key, out var row))
        {
            row = new int[width];
            counts.Add(key, row);
        }
        return row;
    }

    private static bool CanLowerQuotedBody(CSharpCompilation compilation, SemanticModel model,
        AnonymousFunctionExpressionSyntax lambda, CancellationToken cancellationToken)
    {
        if (lambda.Parent == null || SourceBodyGraphs.IsInExpressionTree(lambda.Parent, model, cancellationToken) ||
            model.GetOperation(lambda, cancellationToken) is not IAnonymousFunctionOperation
            {
                Parent: IConversionOperation { Type: INamedTypeSymbol expression, OperatorMethod: null } conversion,
                Body.Operations: [IReturnOperation { ReturnedValue: { } value }]
            } function ||
            expression.Locations.Any(static location => location.IsInSource) ||
            !SymbolEqualityComparer.Default.Equals(expression.OriginalDefinition, compilation.GetTypeByMetadataName("System.Linq.Expressions.Expression`1")) ||
            expression.TypeArguments is not [INamedTypeSymbol { DelegateInvokeMethod: { } invoke }] ||
            invoke.RefKind != RefKind.None || !QuoteScalar(invoke.ReturnType) ||
            !SymbolEqualityComparer.Default.Equals(invoke.ReturnType, function.Symbol.ReturnType) ||
            invoke.Parameters.Length != function.Symbol.Parameters.Length)
        { return false; }
        for (var i = 0; i < invoke.Parameters.Length; i++)
        {
            var parameter = invoke.Parameters[i];
            var input = function.Symbol.Parameters[i];
            if (parameter.RefKind != RefKind.None || input.RefKind != RefKind.None || !QuoteScalar(parameter.Type) ||
                !SymbolEqualityComparer.Default.Equals(parameter.Type, input.Type))
            { return false; }
        }
        foreach (var operation in value.DescendantsAndSelf())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!QuoteScalar(operation.Type) || !IsQuotedOperation(operation, function.Symbol))
            { return false; }
        }
        return HasTreeConstruction(compilation, lambda, conversion.Syntax.Span, cancellationToken);
    }

    private static bool QuoteScalar(ITypeSymbol? type)
    {
        return type?.SpecialType is SpecialType.System_Boolean or SpecialType.System_Int32 or SpecialType.System_Int64;
    }

    private static bool IsQuotedOperation(IOperation operation, IMethodSymbol function)
    {
        return operation switch
        {
            ILiteralOperation { ConstantValue.HasValue: true } => true,
            IParameterReferenceOperation reference => SymbolEqualityComparer.Default.Equals(reference.Parameter.ContainingSymbol, function),
            IBinaryOperation { OperatorMethod: null, IsLifted: false } binary => CSharpOperationSemantics.TryGetBinary(binary.OperatorKind, out _),
            IUnaryOperation { OperatorMethod: null, IsLifted: false } unary => CSharpOperationSemantics.TryGetUnary(unary.OperatorKind, out _),
            _ => false
        };
    }

    private static bool HasTreeConstruction(CSharpCompilation compilation, AnonymousFunctionExpressionSyntax lambda,
        TextSpan conversion, CancellationToken cancellationToken)
    {
        var owner = lambda.Ancestors().FirstOrDefault(static node =>
            node is AnonymousFunctionExpressionSyntax || SourceBodyGraphs.IsBodyDeclaration(node));
        if (owner == null)
        { return false; }
        var documents = Documents.GetValue(compilation, static value => new DocumentMaps(value));
        var spans = documents.TreeConstructions.GetOrAdd(owner, declaration =>
        {
            var result = ImmutableHashSet.CreateBuilder<TextSpan>();
            Analyze(compilation, declaration, cancellationToken, program =>
            {
                var document = documents.Paths[declaration.SyntaxTree];
                var boundary = IrOpaqueCallSite.Describe(IrOpaqueCallEffects.All, "expression-tree");
                foreach (var call in program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var info = program.Factory.GetOperationInfo(call.Operation);
                    if (info.SourceSpan is { } span && span.Document == document &&
                        IrOperationSites.Describe(program.Factory, call.Operation) == boundary)
                    { result.Add(new TextSpan(span.Start, span.Length)); }
                }
            });
            return result.ToImmutable();
        });
        return spans.Contains(conversion);
    }

    internal static ImmutableArray<string> Blockers(
        CSharpCompilation compilation, SyntaxNode declaration, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        ArgumentNullException.ThrowIfNull(declaration);
        return Analyze(compilation, declaration, cancellationToken).Labels;
    }

    private static (ImmutableArray<string> Labels, ImmutableArray<IOperation> Sites) Analyze(
        CSharpCompilation compilation, SyntaxNode declaration, CancellationToken cancellationToken, Action<IrProgram>? onExact = null)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        ArgumentNullException.ThrowIfNull(declaration);
        var anonymous = declaration is AnonymousFunctionExpressionSyntax;
        var destructor = declaration is DestructorDeclarationSyntax;
        if (!anonymous && !destructor && !SourceBodyGraphs.IsBodyDeclaration(declaration))
        {
            return (["UnsupportedCallable"], []);
        }
        var model = CompilationModelProvider.GetSemanticModel(compilation, declaration.SyntaxTree);
        if (declaration is AnonymousFunctionExpressionSyntax lambda && SourceBodyGraphs.IsInExpressionTree(lambda, model, cancellationToken) &&
            !CanLowerQuotedBody(compilation, model, lambda, cancellationToken))
        {
            return (["UnsupportedCallable: expression tree"], []);
        }
        if (SourceBodyGraphs.BodySymbol(declaration, model, cancellationToken) is not { } method)
        {
            return (["UnsupportedCallable"], []);
        }
        if (destructor && HasUnmodeledBaseFinalizer(method, cancellationToken))
        {
            return (["UnsupportedCallable: base finalizer"], []);
        }
        var documents = Documents.GetValue(compilation, static value => new DocumentMaps(value));
        var paths = documents.Paths;
        var approximated = new List<IOperation>();
        FrontendProgramAbstention? beforeLimit = null;
        var context = new TotalLoweringContext(new IrFactory(singleThreaded: true), method, tree => paths[tree])
        {
            AdmitsAsync = true,
            AdmitsOutParameters = !anonymous,
            AdmitsReferenceParameters = !anonymous,
            AdmitsUnknownInitializerCalls = !anonymous,
            AdmitsAnonymousFunction = anonymous,
            AdmitsDestructor = destructor,
            ApproximationObserver = approximated.Add,
            FirstAbstentionObserver = abstention => beforeLimit ??= abstention
        };
        if (!anonymous)
        {
            context.ModelReceiver();
            context.ModelExtensionReceiver();
            if (method.ReturnsByRefReadonly)
            { context.ProjectReadOnlyFieldAddress(declaration, model, cancellationToken); }
        }
        var autoAccessor = TotalBodyLowering.AutoAccessor(declaration);
        if (autoAccessor == null)
        {
            var binding = new TotalContractBinder(compilation, context.Factory).BindTotal(context, cancellationToken: cancellationToken);
            if (!binding.IsSuccess)
            {
                return (["ContractBinding: " + binding.Failure +
                    (binding.Failure != ContractBindingFailure.UnsupportedTarget ? ""
                        : !context.HasScalarSignature ? ": " + SignatureBlocker(method, context)
                        : HasOnlyBodylessDeclarations(method) ? ": declaration has no body" : "")], []);
            }
            if (context.ProjectsReadOnlyFieldAddress && !binding.Clauses.IsEmpty)
            {
                return (["ContractBinding: UnsupportedTarget: ref return"], []);
            }
            if (anonymous && !binding.Clauses.IsEmpty)
            {
                return (["UnsupportedCallable: contract on an anonymous function"], []);
            }
        }
        FrontendProgramLoweringResult? lowering;
        if (autoAccessor != null)
        {
            lowering = RoslynProgramLowering.LowerAutoAccessor(context, autoAccessor);
        }
        else
        {
            var graph = method.MethodKind == MethodKind.StaticConstructor
                ? StaticConstructorGraph(declaration, method, model, cancellationToken)
                : SourceBodyGraphs.CreateGraph(declaration, method, model, cancellationToken, checkExpressionTree: !anonymous,
                    anonymousContext: context);
            if (graph == null && declaration is LocalFunctionStatementSyntax local)
            {
                graph = CapturedLocalGraph(local, method, model, context, cancellationToken);
            }
            lowering = graph == null
                ? null
                : TotalBodyLowering.Lower(compilation, graph, context, cancellationToken, opaqueCalls: true, stopAtFirstAbstention: false);
        }
        if (lowering == null)
        {
            return autoAccessor != null && (!context.HasScalarSignature || method.IsAbstract)
                ? (["ContractBinding: UnsupportedTarget: " + SignatureBlocker(method, context)], [])
                : ([RefusedBody(declaration, method, cancellationToken)], []);
        }
        if (lowering.IsExact)
        {
            onExact?.Invoke(lowering.Program);
            return ([Exact], []);
        }
        var abstentions = lowering.Abstentions;
        if (lowering.ConstructionLimitExceeded)
        { abstentions = beforeLimit is { } first ? [first] : []; }
        var trees = documents.Trees;
        var described = abstentions
            .Select(abstention => Describe(abstention, context.Factory, trees, approximated, compilation, cancellationToken))
            .Select(item => item.Label == nameof(FrontendAbstention.UnsupportedStatement) &&
                declaration.DescendantNodes().Any(static node => node is YieldStatementSyntax)
                ? (Label: item.Label + ": iterator", item.Site) : item)
            .ToImmutableArray();
        var labels = described.Select(static item => item.Label);
        if (lowering.ConstructionLimitExceeded)
        { labels = labels.Append(WorkBudget); }
        var blockers = labels
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();
        return blockers.IsEmpty
            ? (["Lowering: " + lowering.Classification.Abstention], [])
            : (blockers, [.. described.Where(static item => item.Site != null).Select(static item => item.Site!)]);
    }

    private static ControlFlowGraph? StaticConstructorGraph(SyntaxNode declaration, IMethodSymbol method,
        SemanticModel model, CancellationToken cancellationToken)
    {
        if (declaration is not ConstructorDeclarationSyntax { Initializer: null } constructor ||
            method.IsExtern || method.IsImplicitlyDeclared ||
            SourceBodyGraphs.StaticInitializerClauses(method.ContainingType, cancellationToken).IsDefault)
        { return null; }
        try
        {
            return ControlFlowGraph.Create(constructor, model, cancellationToken);
        }
        catch (ArgumentException)
        { return null; }
    }

    private static ControlFlowGraph? CapturedLocalGraph(LocalFunctionStatementSyntax local, IMethodSymbol method,
        SemanticModel model, TotalLoweringContext context, CancellationToken cancellationToken)
    {
        if (method.IsAsync || method.RefKind != RefKind.None || method.ContainingSymbol is not IMethodSymbol
            { MethodKind: MethodKind.Ordinary, IsAsync: false, DeclaringSyntaxReferences.Length: 1 } owner ||
            owner.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not MethodDeclarationSyntax declaration ||
            model.GetOperation(declaration, cancellationToken) is not { } body ||
            AnonymousFunctionCreation.FrameCapture(body, owner, null, cancellationToken) != null)
        {
            return null;
        }
        var captures = SourceBodyGraphs.SharedOwnerStorage(local, method, owner, model, cancellationToken);
        if (captures.IsDefaultOrEmpty || !captures.All(SourceBodyGraphs.IsScalarCapture))
        {
            return null;
        }
        var graph = SourceBodyGraphs.CreateGraph(local, method, model, cancellationToken, shareOwnerStorage: true);
        if (graph != null)
        {
            context.ModelCaptureInputs(owner, captures);
        }
        return graph;
    }

    private static string RefusedBody(SyntaxNode declaration, IMethodSymbol method, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(method);
        return declaration switch
        {
            AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax => "UnsupportedCallable: captures state or nests a function",
            ConstructorDeclarationSyntax constructor => "UnsupportedCallable: " + ConstructorBlocker(constructor, method, cancellationToken),
            _ => "UnsupportedCallable",
        };
    }

    private static bool HasUnmodeledBaseFinalizer(IMethodSymbol method, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(method);
        var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        for (var ancestor = method.ContainingType.BaseType; ancestor != null; ancestor = ancestor.BaseType)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ancestor.SpecialType == SpecialType.System_Object)
            { return !ancestor.DeclaringSyntaxReferences.IsEmpty; }
            if (ancestor.TypeKind != TypeKind.Class || !seen.Add(ancestor) ||
                ancestor.DeclaringSyntaxReferences.IsEmpty ||
                !SymbolEqualityComparer.Default.Equals(ancestor.ContainingAssembly, method.ContainingAssembly) ||
                ancestor.GetMembers().Any(static member => member is IMethodSymbol { MethodKind: MethodKind.Destructor } or
                    IMethodSymbol { Name: "Finalize", IsStatic: false, Parameters.IsEmpty: true }))
            { return true; }
        }
        return true;
    }

    private static string ConstructorBlocker(ConstructorDeclarationSyntax declaration, IMethodSymbol constructor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(constructor);
        var type = constructor.ContainingType;
        if (constructor.IsStatic)
        {
            return "static constructor";
        }
        if (type.IsRecord)
        {
            return "constructor of a record";
        }
        if (type.TypeKind == TypeKind.Struct && !CSharpOperationSemantics.IsModeledStruct(type))
        {
            return "constructor of an unmodeled struct";
        }
        if (type.DeclaringSyntaxReferences.Any(reference => reference.GetSyntax(cancellationToken) is TypeDeclarationSyntax { ParameterList: not null }))
        {
            return "constructor beside a primary constructor";
        }
        if (type.TypeKind == TypeKind.Class && type.BaseType?.SpecialType != SpecialType.System_Object)
        {
            return "constructor of a derived class";
        }
        return declaration.Initializer?.ThisOrBaseKeyword.IsKind(SyntaxKind.ThisKeyword) == true
            ? "constructor that calls this(...)"
            : "constructor of a type with member initializers";
    }

    private static string SignatureBlocker(IMethodSymbol method, TotalLoweringContext context)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(context);
        if (method.IsAbstract || method.IsExtern ||
            method.MethodKind == MethodKind.Ordinary && HasOnlyBodylessDeclarations(method))
        {
            return "declaration has no body";
        }
        if (method.IsAsync && !TotalLoweringContext.IsAdmittedAsync(method, allowRootBuilders: context.AdmitsAsync) && !TotalLoweringContext.IsAsyncIterator(method))
        {
            return method.ReturnsVoid ? "async void"
                : !TotalLoweringContext.IsTaskType(method.ReturnType) ? "async return of " + Kind(method.ReturnType)
                : !method.IsStatic && method.ContainingType.IsValueType ? "async struct member" : "async method builder";
        }
        if (method.ReturnsByRef || method.ReturnsByRefReadonly)
        {
            return "ref return";
        }
        foreach (var parameter in method.Parameters)
        {
            if (parameter.RefKind != RefKind.None && !CSharpOperationSemantics.IsScalar(parameter.Type) &&
                !CSharpOperationSemantics.IsReferenceDomain(parameter.Type) && parameter.Type is not ITypeParameterSymbol &&
                !context.IsCallerStorageReference(parameter))
            {
                return parameter.RefKind + " parameter of " + Kind(parameter.Type);
            }
            if (!CSharpOperationSemantics.IsValueDomain(parameter.Type))
            {
                return "parameter of " + Kind(parameter.Type);
            }
        }
        if (!method.ReturnsVoid && !CSharpOperationSemantics.IsValueDomain(method.ReturnType))
        {
            return "return of " + Kind(method.ReturnType);
        }
        if (method.IsAsync && TotalLoweringContext.ReturnedType(method) is { } result && !CSharpOperationSemantics.IsValueDomain(result))
        {
            return "async result of " + Kind(result);
        }

        return method.Parameters.Any(static parameter => parameter.RefKind != RefKind.None)
            ? "by-reference parameters in a combination not admitted" : "callable shape";
    }

    private static bool HasOnlyBodylessDeclarations(IMethodSymbol method)
    {
        ArgumentNullException.ThrowIfNull(method);
        var declarations = method.DeclaringSyntaxReferences
            .Select(static reference => reference.GetSyntax())
            .Where(static declaration => declaration is MethodDeclarationSyntax or AccessorDeclarationSyntax)
            .ToArray();
        return declarations.Length > 0 &&
            declarations.All(static declaration => declaration switch
            {
                MethodDeclarationSyntax { Body: null, ExpressionBody: null } => true,
                AccessorDeclarationSyntax { Body: null, ExpressionBody: null } => true,
                _ => false,
            });
    }

    private static string CalleeCause(
        CSharpCompilation compilation, IMethodSymbol callee, Dictionary<SyntaxNode, string> memo,
        HashSet<SyntaxNode> active, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        ArgumentNullException.ThrowIfNull(callee);
        for (var type = callee.ContainingType; type != null; type = type.ContainingType)
        {
            if (TypeInitialization.Classify(compilation, type, cancellationToken) == InitializationEffect.Effectful)
            {
                return "(callee type initializer)";
            }
        }
        return callee.DeclaringSyntaxReferences.Length == 1 &&
            callee.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is MethodDeclarationSyntax body &&
            compilation.ContainsSyntaxTree(body.SyntaxTree)
            ? RootCause(compilation, body, memo, active, cancellationToken)
            : "(callee has no source body)";
    }

    internal static string RootCause(CSharpCompilation compilation, MethodDeclarationSyntax declaration, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        ArgumentNullException.ThrowIfNull(declaration);
        return RootCause(compilation, declaration, [], [], cancellationToken);
    }

    private static string RootCause(
        CSharpCompilation compilation, MethodDeclarationSyntax declaration, Dictionary<SyntaxNode, string> memo,
        HashSet<SyntaxNode> active, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(memo);
        ArgumentNullException.ThrowIfNull(active);
        if (memo.TryGetValue(declaration, out var known))
        {
            return known;
        }
        if (active.Count >= 16 || !active.Add(declaration))
        {
            return "(recursive or deep source calls)";
        }
        var (labels, sites) = Analyze(compilation, declaration, cancellationToken);
        string cause;
        if (labels is [Exact])
        {
            cause = "(callee lowers exactly; the call is refused)";
        }
        else if (labels.Length == 1 && sites.OfType<IInvocationOperation>()
                     .Select(static call => call.TargetMethod.OriginalDefinition)
                     .Distinct(SymbolEqualityComparer.Default).Cast<IMethodSymbol>().ToImmutableArray() is { Length: > 0 } callees)
        {
            var causes = callees.Select(callee => CalleeCause(compilation, callee, memo, active, cancellationToken))
                .Distinct(StringComparer.Ordinal).ToImmutableArray();
            cause = causes.Length == 1 ? causes[0] : "(several root causes)";
        }
        else
        {
            cause = labels.Length == 1 ? labels[0] : "(several constructs)";
        }
        active.Remove(declaration);
        memo[declaration] = cause;
        return cause;
    }

    private static (string Label, IOperation? Site) Describe(
        FrontendProgramAbstention abstention, IrFactory factory, ImmutableDictionary<string, SyntaxTree> trees,
        List<IOperation> approximated, CSharpCompilation compilation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(trees);
        ArgumentNullException.ThrowIfNull(approximated);
        ArgumentNullException.ThrowIfNull(compilation);
        var reason = abstention.Reason.ToString();
        if (factory.GetOperationInfo(abstention.Operation).SourceSpan is not { } span ||
            !trees.TryGetValue(span.Document, out var tree))
        {
            if (IrOperationSites.IncompleteSite(factory, abstention.Operation) is { } site)
            {
                return (reason + ": " + site, null);
            }
            return (reason, null);
        }
        var node = tree.GetRoot(cancellationToken).FindNode(new TextSpan(span.Start, span.Length), getInnermostNodeForTie: true);
        node = Innermost(node, approximated);
        var operation = CompilationModelProvider.GetSemanticModel(compilation, tree).GetOperation(node, cancellationToken);
        if (operation is IVariableDeclaratorOperation &&
            approximated.FirstOrDefault(candidate => candidate is IConversionOperation &&
                candidate.Syntax.SyntaxTree == node.SyntaxTree && candidate.Syntax.Span == node.Span) is IConversionOperation conversion)
        {
            operation = conversion;
        }
        else if (operation is IVariableDeclaratorOperation { Initializer: null } && approximated.FirstOrDefault(candidate =>
                     candidate is IPropertyReferenceOperation && candidate.Syntax.SyntaxTree == node.SyntaxTree &&
                     candidate.Syntax.Span == node.Span) is { } current)
        {
            operation = current;
        }
        else if (operation is IVariableDeclaratorOperation { Initializer.Value: { } initial })
        {
            operation = initial;
        }
        return (reason + ": " + (operation == null ? node.Kind().ToString() : Describe(operation, compilation, cancellationToken)), operation);
    }

    private static SyntaxNode Innermost(SyntaxNode node, List<IOperation> approximated)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(approximated);
        var inside = approximated.Select(static operation => operation.Syntax)
            .Where(candidate => candidate.SyntaxTree == node.SyntaxTree &&
                node.Span.Contains(candidate.Span) && candidate.Span != node.Span)
            .ToImmutableArray();
        return inside.FirstOrDefault(candidate => !inside.Any(other =>
            candidate.Span.Contains(other.Span) && other.Span != candidate.Span)) ?? node;
    }

    internal static string Describe(IOperation operation, CSharpCompilation compilation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(compilation);
        return operation switch
        {
            IInvocationOperation invocation => "call " + Member(invocation.TargetMethod, compilation, CallerType(invocation)) +
                (SameType(invocation, invocation.TargetMethod.ContainingType) ? " [same-type]" : ""),
            IObjectCreationOperation { Constructor.ContainingType: { TypeKind: TypeKind.Struct, DeclaringSyntaxReferences.IsEmpty: false } structType } =>
                "new source struct " + structType.Name + (structType.IsReadOnly ? "" : " [mutable]") + (structType.IsGenericType ? " [generic]" : ""),
            IObjectCreationOperation creation => "new " + (creation.Constructor is { } constructor
                ? Owner(constructor.ContainingType, compilation) + ConstructionReason(creation, constructor, compilation, cancellationToken)
                : "unknown"),
            IPropertyReferenceOperation property => "property " + Owner(property.Property.ContainingType, compilation) +
                (property.Property.IsStatic ? " static" : "") + PropertyReason(property, compilation, cancellationToken),
            IFieldReferenceOperation field => "field " + Owner(field.Field.ContainingType, compilation) +
                (field.Field.IsStatic ? " static" : "") + FieldReason(field, compilation, cancellationToken),
            IConversionOperation { IsTryCast: true } tryCast => "as " + Kind(tryCast.Type),
            IConversionOperation { Operand.Type.IsReferenceType: true, Type.IsValueType: true } unboxing => "unboxing to " + Kind(unboxing.Type),
            IConversionOperation { Operand.Type.IsReferenceType: true, Type.IsReferenceType: true, Conversion.IsImplicit: false } downcast =>
                "downcast to " + Kind(downcast.Type),
            IConversionOperation { Type.SpecialType: SpecialType.System_Object, Operand.Type.TypeKind: TypeKind.Enum } => "enum boxing",
            IIsTypeOperation typeTest => "type test " + Kind(typeTest.TypeOperand),
            IIsPatternOperation { Pattern: IDeclarationPatternOperation or ITypePatternOperation or IRecursivePatternOperation } pattern
                when pattern.Value.Type is { IsReferenceType: true } or ITypeParameterSymbol =>
                "type pattern on " + Kind(pattern.Value.Type) + " [" + PatternShape(pattern.Pattern, matched: true) + "]",
            IConversionOperation conversion => "conversion to " + Kind(conversion.Type),
            IBinaryOperation { OperatorMethod: { } userOperator } binary when SymbolEqualityComparer.Default.Equals(userOperator.ContainingAssembly, compilation.Assembly) =>
                "binary " + binary.OperatorKind + " on " + Kind(binary.LeftOperand.Type) + " (" + userOperator.ContainingType.Name + ": " + Member(userOperator, compilation, CallerType(binary)) + ")",
            IBinaryOperation binary => "binary " + binary.OperatorKind + " on " + Kind(binary.LeftOperand.Type),
            IAssignmentOperation { Type: { } stored } assignment when assignment.Kind != OperationKind.DeconstructionAssignment =>
                assignment.Kind + " of " + Kind(stored) + " to " + StoreTarget(assignment.Target),
            IIncrementOrDecrementOperation { Type: { } stepped } step => step.Kind + " of " + Kind(stepped) + " to " + StoreTarget(step.Target),
            IDeconstructionAssignmentOperation deconstruction => deconstruction.Kind + " of " + Kind(deconstruction.Type) + " from " +
                DeconstructionSource(deconstruction.Value) + " to " + DeconstructionTargets(deconstruction.Target),
            IIsPatternOperation isPattern => isPattern.Kind + " of " + Kind(isPattern.Type) + " on " + Kind(isPattern.Value.Type) + " [" +
                PatternShape(isPattern.Pattern) + "]",
            IArrayCreationOperation { Type: IArrayTypeSymbol array } creation => creation.Kind + " of " + Kind(array) + " [" +
                (creation.Initializer == null ? "sized" : "initializer") + "," + Kind(array.ElementType) + " elements" +
                (array.Rank > 1 ? ",multi-dimensional" : "") + "]",
            ICollectionExpressionOperation collection => collection.Kind + " of " + Kind(collection.Type) + " [" +
                (collection.Elements.IsEmpty ? "empty" : collection.Elements.Any(static element => element is ISpreadOperation) ? "spread" : "elements") + "]",
            _ => operation.Kind + (operation.Type == null ? "" : " of " + Kind(operation.Type))
        };
    }

    private static string FieldReason(IFieldReferenceOperation reference, CSharpCompilation compilation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(compilation);
        var field = reference.Field;
        if (!SymbolEqualityComparer.Default.Equals(field.ContainingAssembly, compilation.Assembly))
        {
            return "";
        }
        if (IsLockedOn(reference) && IsFrameworkLock(field.Type))
        {
            return " [lock statement on System.Threading.Lock]";
        }
        var reason = field.IsVolatile ? "volatile"
            : field.GetAttributes().Any(static attribute => attribute.AttributeClass?.Name == "ThreadStaticAttribute") ? "thread static"
            : !CSharpOperationSemantics.HasIndependentFieldStorage(field) ? "overlapping storage"
            : !CSharpOperationSemantics.IsValueDomain(field.Type) ? "value of " + Kind(field.Type) + " not modeled"
            : field.IsStatic ? InitializerReason(reference, field.ContainingType, compilation, cancellationToken) : StructShape(field.ContainingType);
        return " [" + (reason ?? "no declaration reason") + "]";
    }

    private static string PropertyReason(IPropertyReferenceOperation reference, CSharpCompilation compilation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(compilation);
        var property = reference.Property;
        if (!SymbolEqualityComparer.Default.Equals(property.ContainingAssembly, compilation.Assembly) ||
            property.GetMethod is not { } getter)
        {
            return "";
        }
        var initializer = SymbolEqualityComparer.Default.Equals(CallerType(reference), property.ContainingType)
            ? null : InitializerReason(reference, property.ContainingType, compilation, cancellationToken);
        var reason = initializer
            ?? (property.ContainingType.TypeKind == TypeKind.Interface || property.IsVirtual || property.IsOverride || property.IsAbstract
                ? "dispatched" : null)
            ?? (getter.ReturnsByRef || getter.ReturnsByRefReadonly ? "ref return" : null)
            ?? (getter.PartialDefinitionPart != null || getter.PartialImplementationPart != null ? "partial" : null)
            ?? (!CSharpOperationSemantics.IsValueDomain(property.Type) ? "value of " + Kind(property.Type) + " not modeled" : null)
            ?? (property.IsIndexer ? "indexer" : null)
            ?? (getter.DeclaringSyntaxReferences.Length == 1 &&
                getter.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is AccessorDeclarationSyntax { Body: null, ExpressionBody: null }
                ? "auto-property not read as its field" : "getter body not expanded")
            + (!property.IsStatic && property.ContainingType.TypeKind == TypeKind.Struct
                ? ", " + (StructShape(property.ContainingType) ?? "modeled struct") +
                    (property.ContainingType.IsReadOnly || getter.IsReadOnly ? ", readonly getter" : ", mutable getter")
                : "");
        return " [" + reason + "]";
    }

    private static string ConstructionReason(IObjectCreationOperation creation, IMethodSymbol constructor, CSharpCompilation compilation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(creation);
        ArgumentNullException.ThrowIfNull(constructor);
        ArgumentNullException.ThrowIfNull(compilation);
        var type = constructor.ContainingType;
        if (!SymbolEqualityComparer.Default.Equals(constructor.ContainingAssembly, compilation.Assembly))
        {
            return "";
        }
        var reason = (SymbolEqualityComparer.Default.Equals(CallerType(creation), type) ? null : InitializerReason(creation, type, compilation, cancellationToken))
            ?? (creation.Arguments.Any(static argument => argument.ArgumentKind is ArgumentKind.ParamArray or ArgumentKind.ParamCollection)
                ? "params argument" : null)
            ?? (constructor.Parameters.Any(static parameter => parameter.RefKind != RefKind.None) ? "by-reference parameter" : null)
            ?? (constructor.Parameters.FirstOrDefault(static parameter => !CSharpOperationSemantics.IsValueDomain(parameter.Type)) is { } opaque
                ? "parameter of " + Kind(opaque.Type) + " not modeled" : null)
            ?? (creation.Initializer?.Initializers.Any(static initializer =>
                    initializer is not ISimpleAssignmentOperation { Target: IFieldReferenceOperation }) == true
                ? "object initializer beyond field stores" : null)
            ?? (type.IsRecord ? "record" : null)
            ?? (type.IsGenericType ? "generic class" : null)
            ?? (type.BaseType is { SpecialType: not SpecialType.System_Object } parent
                ? parent.DeclaringSyntaxReferences.IsEmpty ? "base class from another assembly" : "source base class" : null)
            ?? (constructor.IsImplicitlyDeclared ? "implicit constructor" : "constructor body or initializers not expanded");
        return " [" + reason + "]";
    }

    private static string? StructShape(INamedTypeSymbol type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return type.TypeKind != TypeKind.Struct ? null
            : type.IsRefLikeType ? "ref struct"
            : CSharpOperationSemantics.IsModeledStruct(type) ? null : "unmodeled struct";
    }

    private static string? InitializerReason(IOperation use, INamedTypeSymbol type, CSharpCompilation compilation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(use);
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(compilation);
        if (TypeInitialization.Classify(compilation, type, cancellationToken) != InitializationEffect.Effectful)
        {
            return null;
        }
        var written = false;
        for (var current = type; current != null; current = current.ContainingType)
        {
            written |= current.StaticConstructors.Any(static constructor => !constructor.IsImplicitlyDeclared);
        }
        return "type initializer: " + (written ? "static constructor" : "static member initializers") +
            (SymbolEqualityComparer.Default.Equals(CallerType(use), type) ? ", own type" : "");
    }

    private static bool IsLockedOn(IOperation operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        SyntaxNode node = operation.Syntax;
        while (node.Parent is ParenthesizedExpressionSyntax)
        {
            node = node.Parent;
        }
        return node.Parent is LockStatementSyntax statement && statement.Expression == node;
    }

    private static bool IsFrameworkLock(ITypeSymbol type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return type is { Name: "Lock", ContainingNamespace: { Name: "Threading", ContainingNamespace.Name: "System" } };
    }

    private static string PropertyShape(IPropertySymbol property)
    {
        ArgumentNullException.ThrowIfNull(property);
        var setter = property.SetMethod;
        var source = !property.DeclaringSyntaxReferences.IsEmpty;
        return (source ? " source" : " metadata") +
            (property.ContainingType.TypeKind == TypeKind.Struct ? " struct" : property.ContainingType.TypeKind == TypeKind.Interface ? " interface" : "") +
            (property.IsVirtual || property.IsOverride || property.IsAbstract ? " virtual" : "") +
            (source && setter is { DeclaringSyntaxReferences.Length: 1 } &&
                setter.DeclaringSyntaxReferences[0].GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax { Body: null, ExpressionBody: null }
                ? " auto" : source ? " explicit" : "") +
            (setter is { IsInitOnly: true } ? " init" : "") +
            (property.ExplicitInterfaceImplementations.IsEmpty ? "" : " explicit-interface");
    }

    private static string DeconstructionSource(IOperation value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Type switch
        {
            INamedTypeSymbol { IsTupleType: true, TupleElements.Length: > 7 } => "long tuple",
            INamedTypeSymbol { IsTupleType: true } => "tuple",
            { DeclaringSyntaxReferences.IsEmpty: false } => "source Deconstruct",
            var type => "metadata " + Kind(type)
        };
    }

    private static string DeconstructionTargets(IOperation target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var kinds = new SortedSet<string>(StringComparer.Ordinal);
        Collect(target);
        return string.Join(",", kinds);

        void Collect(IOperation operation)
        {
            switch (operation)
            {
                case IDeclarationExpressionOperation declaration:
                    Collect(declaration.Expression);
                    break;
                case ITupleOperation tuple:
                    foreach (var element in tuple.Elements)
                    { Collect(element); }
                    break;
                case IDiscardOperation:
                    _ = kinds.Add("discard");
                    break;
                default:
                    _ = kinds.Add(StoreTarget(operation));
                    break;
            }
        }
    }

    private static string PatternShape(IPatternOperation pattern, bool matched = false)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        var kinds = new SortedSet<string>(StringComparer.Ordinal);
        Collect(pattern);
        return string.Join(",", kinds);

        void AddMatched(ITypeSymbol? type)
        {
            if (!matched)
            { return; }
            var token = type switch
            {
                ITypeParameterSymbol => "to-type-parameter",
                IArrayTypeSymbol => "to-array",
                { SpecialType: SpecialType.System_String } => "to-string",
                { TypeKind: TypeKind.Dynamic } => "to-dynamic",
                { IsValueType: true } => "to-value-type",
                _ => null
            };
            if (token != null)
            { _ = kinds.Add(token); }
        }

        void Collect(IPatternOperation current)
        {
            switch (current)
            {
                case IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } }:
                    _ = kinds.Add("null");
                    break;
                case IConstantPatternOperation:
                    _ = kinds.Add("constant");
                    break;
                case IRelationalPatternOperation:
                    _ = kinds.Add("relational");
                    break;
                case IDeclarationPatternOperation { DeclaredSymbol: null } declared:
                    _ = kinds.Add("type");
                    AddMatched(declared.MatchedType);
                    break;
                case ITypePatternOperation typed:
                    _ = kinds.Add("type");
                    AddMatched(typed.MatchedType);
                    break;
                case IDeclarationPatternOperation declaration:
                    _ = kinds.Add("declaration");
                    AddMatched(declaration.MatchedType);
                    break;
                case IRecursivePatternOperation recursive:
                    _ = kinds.Add("recursive");
                    AddMatched(recursive.MatchedType);
                    foreach (var subpattern in recursive.PropertySubpatterns)
                    {
                        _ = kinds.Add("property");
                        Collect(subpattern.Pattern);
                    }
                    foreach (var subpattern in recursive.DeconstructionSubpatterns)
                    { Collect(subpattern); }
                    break;
                case INegatedPatternOperation negated:
                    _ = kinds.Add("not");
                    Collect(negated.Pattern);
                    break;
                case IBinaryPatternOperation binary:
                    _ = kinds.Add(binary.OperatorKind == BinaryOperatorKind.And ? "and" : "or");
                    Collect(binary.LeftPattern);
                    Collect(binary.RightPattern);
                    break;
                case IListPatternOperation list:
                    _ = kinds.Add("list");
                    foreach (var subpattern in list.Patterns)
                    { Collect(subpattern); }
                    break;
                case ISlicePatternOperation slice:
                    _ = kinds.Add("slice");
                    if (slice.Pattern != null)
                    { Collect(slice.Pattern); }
                    break;
                case IDiscardPatternOperation:
                    _ = kinds.Add("discard");
                    break;
                default:
                    _ = kinds.Add(current.Kind.ToString());
                    break;
            }
        }
    }

    private static string StoreTarget(IOperation target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target switch
        {
            IFieldReferenceOperation { Field.IsStatic: true } => "static field",
            IFieldReferenceOperation { Instance: IInstanceReferenceOperation } own =>
                own.Field.ContainingType.TypeKind == TypeKind.Struct ? "field of this struct" : "field of this",
            IFieldReferenceOperation field =>
                field.Field.ContainingType.TypeKind == TypeKind.Struct ? "field of a struct value" : "field of another object",
            IPropertyReferenceOperation { Property.IsStatic: true } => "static property",
            IPropertyReferenceOperation { Property.IsIndexer: true } => "indexer",
            IPropertyReferenceOperation property => "property" + PropertyShape(property.Property),
            IArrayElementReferenceOperation => "array element",
            ILocalReferenceOperation => "local",
            IParameterReferenceOperation => "parameter",
            _ => target.Kind.ToString()
        };
    }

    private static string Member(IMethodSymbol method, CSharpCompilation compilation, INamedTypeSymbol? callerType)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(compilation);
        var dispatch = method.ContainingType.TypeKind == TypeKind.Interface ? " interface"
            : method.IsVirtual || method.IsOverride || method.IsAbstract ? " virtual"
            : method.MethodKind == MethodKind.DelegateInvoke ? " delegate"
            : method.IsStatic ? " static" : " instance";
        var label = Owner(method.ContainingType, compilation) + dispatch +
            (method.Parameters.Any(static parameter => parameter.RefKind != RefKind.None) ? " ref/out" : "") +
            (method.IsGenericMethod ? " generic" : "");
        if (!SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, compilation.Assembly))
        {
            return label;
        }
        var declaration = method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
        return label +
            (method.ReducedFrom != null ? " [extension-form]" : "") +
            (method.Parameters.Any(static parameter => !CSharpOperationSemantics.IsValueDomain(parameter.Type)) ||
                !method.ReturnsVoid && !CSharpOperationSemantics.IsValueDomain(method.ReturnType) ? " [non-value-domain]" : "") +
            (!SymbolEqualityComparer.Default.Equals(callerType, method.ContainingType) && HasTypeInitializer(method.ContainingType)
                ? " [type-initializer]" : "") +
            (declaration != null && declaration.DescendantNodes().Any(static node => node is YieldStatementSyntax) ? " [iterator]" : "") +
            (declaration != null && declaration.DescendantNodes().Any(static node => node is ThrowStatementSyntax or ThrowExpressionSyntax) ? " [throws]" : "");
    }

    private static INamedTypeSymbol? CallerType(IOperation operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return operation.SemanticModel?.GetEnclosingSymbol(operation.Syntax.SpanStart)?.ContainingType;
    }

    private static bool SameType(IOperation operation, INamedTypeSymbol callee)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(callee);
        for (var current = CallerType(operation); current != null; current = current.ContainingType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, callee.OriginalDefinition))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasTypeInitializer(INamedTypeSymbol type)
    {
        ArgumentNullException.ThrowIfNull(type);
        for (var current = type; current != null; current = current.ContainingType)
        {
            if (DeclaresInitializer(current))
            {
                return true;
            }
        }
        return false;
    }

    private static bool DeclaresInitializer(INamedTypeSymbol type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return type.StaticConstructors.Any(static constructor => !constructor.IsImplicitlyDeclared) ||
            HasStaticMemberInitializer(type, default);
    }

    private static bool HasStaticMemberInitializer(INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        return type.GetMembers().Any(member =>
            member.IsStatic && member is IFieldSymbol { IsConst: false } or IPropertySymbol or IEventSymbol &&
            member.DeclaringSyntaxReferences.Any(reference => reference.GetSyntax(cancellationToken) is
                VariableDeclaratorSyntax { Initializer: not null } or PropertyDeclarationSyntax { Initializer: not null }));
    }

    private static string Owner(INamedTypeSymbol? type, CSharpCompilation compilation)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        if (type == null)
        {
            return "unknown";
        }
        return SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly)
            ? "source " + Kind(type)
            : type.ContainingNamespace + "." + type.Name;
    }

    private static string Kind(ITypeSymbol? type)
    {
        return type switch
        {
            null => "none",
            IPointerTypeSymbol => "pointer",
            IFunctionPointerTypeSymbol => "function pointer",
            IDynamicTypeSymbol => "dynamic",
            ITypeParameterSymbol => "type parameter",
            IArrayTypeSymbol => "array",
            { SpecialType: not SpecialType.None } => type.SpecialType.ToString(),
            INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } => "nullable",
            { TypeKind: TypeKind.Enum } => "enum",
            { TypeKind: TypeKind.Struct } => "struct",
            { TypeKind: TypeKind.Interface } => "interface",
            { TypeKind: TypeKind.Delegate } => "delegate",
            _ => "class"
        };
    }

    private static bool IsSourceCall(string blocker)
    {
        ArgumentNullException.ThrowIfNull(blocker);
        return blocker.Contains(": call source ", StringComparison.Ordinal);
    }

    private static string RenderRoots(ImmutableArray<string> sources, SortedDictionary<string, int[]> roots)
    {
        ArgumentNullException.ThrowIfNull(roots);
        var text = new StringBuilder("\n## Root causes of sole source-call blockers\n\n");
        text.Append("A method whose only blocker is a call into source code is charged to the first construct below that chain of calls.\n\n");
        text.Append("| Root cause | Methods | ").AppendJoin(" | ", sources.Select(static id => $"`{id}`")).Append(" |\n");
        text.Append("| --- | ---: |").Insert(text.Length, " ---: |", sources.Length).Append('\n');
        foreach (var row in roots.OrderByDescending(static row => row.Value.Sum()).ThenBy(static row => row.Key, StringComparer.Ordinal))
        {
            text.Append("| ").Append(row.Key.Replace("|", "\\|", StringComparison.Ordinal)).Append(" | ")
                .Append(row.Value.Sum().ToString(CultureInfo.InvariantCulture));
            foreach (var count in row.Value)
            {
                text.Append(" | ").Append(count.ToString(CultureInfo.InvariantCulture));
            }
            text.Append(" |\n");
        }
        return text.ToString();
    }

    private static string Render(
        ImmutableArray<string> sources, int[] totals, SortedDictionary<string, int[]> any, SortedDictionary<string, int[]> sole,
        bool effects)
    {
        ArgumentNullException.ThrowIfNull(totals);
        ArgumentNullException.ThrowIfNull(any);
        ArgumentNullException.ThrowIfNull(sole);
        var text = new StringBuilder();
        text.Append(effects
            ? "# Purity-relevant effect sites in bodies that lower exactly\n\n"
            : "# Lowering blockers across whole pinned sources\n\n");
        text.Append("Methods: ").Append(totals.Sum().ToString(CultureInfo.InvariantCulture)).Append(" (")
            .AppendJoin(", ", sources.Select((id, index) => $"{id} {totals[index]}")).Append(").\n\n");
        text.Append("Any counts methods that report the construct. Sole counts methods that report nothing else; it is an upper bound ");
        text.Append("on the gain from supporting the construct, because an abstaining operand hides blockers in sibling operands.\n\n");
        AppendTable(text, sources, any, sole);
        return text.ToString();
    }

    private static string RenderEntries(
        ImmutableArray<string> sources, int[] totals, SortedDictionary<string, int[]> kinds,
        SortedDictionary<string, int[]> any, SortedDictionary<string, int[]> sole)
    {
        ArgumentNullException.ThrowIfNull(totals);
        ArgumentNullException.ThrowIfNull(kinds);
        var text = new StringBuilder("\n## Non-method entries\n\n");
        text.Append("Entries: ").Append(totals.Sum().ToString(CultureInfo.InvariantCulture)).Append(" (")
            .AppendJoin(", ", sources.Select((id, index) => $"{id} {totals[index]}")).Append(").\n\n");
        text.Append("Constructors, accessors, operators, conversions, destructors, local functions, lambdas and anonymous methods, ");
        text.Append("classified by the same blocker logic as the methods above. Their rows do not change the method counts.\n\n");
        text.Append("| Kind | Entries |\n| --- | ---: |\n");
        foreach (var (kind, counts) in kinds.OrderByDescending(static row => row.Value.Sum()).ThenBy(static row => row.Key, StringComparer.Ordinal))
        {
            text.Append("| ").Append(kind).Append(" | ").Append(counts.Sum().ToString(CultureInfo.InvariantCulture)).Append(" |\n");
        }
        text.Append('\n');
        AppendTable(text, sources, any, sole);
        return text.ToString();
    }

    private static void AppendTable(StringBuilder text, ImmutableArray<string> sources,
        SortedDictionary<string, int[]> any, SortedDictionary<string, int[]> sole)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(any);
        ArgumentNullException.ThrowIfNull(sole);
        text.Append("| Construct | Sole | Any | ").AppendJoin(" | ", sources.Select(static id => $"`{id}` sole")).Append(" |\n");
        text.Append("| --- | ---: | ---: |").Insert(text.Length, " ---: |", sources.Length).Append('\n');
        foreach (var row in any
                     .OrderByDescending(row => sole.TryGetValue(row.Key, out var value) ? value.Sum() : 0)
                     .ThenByDescending(static row => row.Value.Sum())
                     .ThenBy(static row => row.Key, StringComparer.Ordinal))
        {
            var soleRow = sole.TryGetValue(row.Key, out var value) ? value : new int[sources.Length];
            text.Append("| ").Append(row.Key.Replace("|", "\\|", StringComparison.Ordinal)).Append(" | ")
                .Append(soleRow.Sum().ToString(CultureInfo.InvariantCulture)).Append(" | ")
                .Append(row.Value.Sum().ToString(CultureInfo.InvariantCulture));
            foreach (var count in soleRow)
            {
                text.Append(" | ").Append(count.ToString(CultureInfo.InvariantCulture));
            }
            text.Append(" |\n");
        }
    }
}
