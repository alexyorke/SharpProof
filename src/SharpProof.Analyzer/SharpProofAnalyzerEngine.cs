using System.Reflection.Metadata;

namespace SharpProof.Analyzer;

internal sealed partial class SharpProofAnalyzerEngine
{
    private const int ActivationCancellationCheckInterval = 256;
    private static readonly ImmutableHashSet<string> s_attributeNames = AttributeNames();
    private static readonly string s_contractMethodInitials = new(
        ContractApiMetadata.ContractMethodCandidateNames
            .Select(static name => name[0])
            .Distinct()
            .ToArray());
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MetadataReader, System.Runtime.CompilerServices.StrongBox<bool>>
        s_moduleClosedPreconditions = new();
    private readonly IAnalyzerSessionFactory _sessionFactory;

    internal SharpProofAnalyzerEngine()
        : this(DefaultAnalyzerSessionFactory.Instance)
    {
    }

    internal SharpProofAnalyzerEngine(IAnalyzerSessionFactory sessionFactory)
    {
        _sessionFactory = ArgumentNullGuard.NotNull(
            sessionFactory, nameof(sessionFactory));
    }

    internal static ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [
            .. GeneratedDiagnosticDescriptors.SupportedDiagnostics,
            NullObligationDiagnostics.Rule,
            NullObligationDiagnostics.BoundsRule,
            ExternalCallDiagnostics.Rule,
            VisualBasicDiagnostics.Rule,
            ValueTaskDiagnostics.Rule,
            ResourceLifetimeDiagnostics.Rule,
            ResultDiagnostics.Rule,
            ContinuationDiagnostics.Rule,
            FloatingPointDiagnostics.Rule,
            SharedAccessDiagnostics.Rule,
            EnumSwitchDiagnostics.Rule,
            UnionDiagnostics.Rule,
            DomainCaseDiagnostics.Rule,
            DbContextDiagnostics.Rule,
            OwnershipDiagnostics.Rule,
            DecimalScaleDiagnostics.Rule,
            .. ContractForDiagnosticDescriptors.SupportedDiagnostics,
            .. DocumentedValidationDiagnosticDescriptors.SupportedDiagnostics
        ];

    internal void RegisterActions(AnalysisContext context)
    {
        context = ArgumentNullGuard.NotNull(context, nameof(context));

        context.RegisterCompilationStartAction(InitializeCompilation);
    }

    private void InitializeCompilation(CompilationStartAnalysisContext context)
    {
        var configuration = CompilerConfiguration.FromOptions(context.Options);
        if (context.Compilation.Language == LanguageNames.VisualBasic)
        {
            if (configuration.Profile != SharpProofProfile.Off)
            {
                context.RegisterOperationBlockAction(VisualBasicDiagnostics.Analyze);
                if (configuration.Profile == SharpProofProfile.Strict)
                {
                    VisualBasicDiagnostics.Register(context);
                    context.RegisterOperationBlockAction(ValueTaskDiagnostics.Analyze);
                    context.RegisterOperationBlockAction(ResourceLifetimeDiagnostics.Analyze);
                    ResultDiagnostics.Register(context);
                    ContinuationDiagnostics.Register(context);
                    FloatingPointDiagnostics.Register(context);
                    SharedAccessDiagnostics.Register(context);
                    EnumSwitchDiagnostics.Register(context);
                    UnionDiagnostics.Register(context);
                    DbContextDiagnostics.Register(context);
                    OwnershipDiagnostics.Register(context);
                    DecimalScaleDiagnostics.Register(context);
                    context.RegisterOperationBlockAction(RoutineArrayAnalysis.Analyze);
                    ExternalCallDiagnostics.Register(context, _sessionFactory.Create(context.Compilation, configuration, context.CancellationToken));
                }
            }
            return;
        }
        var configurationDiagnostics = GetConfigurationDiagnostics(
            context.Compilation,
            context.Options,
            configuration,
            context.CancellationToken);
        if (configuration.Profile == SharpProofProfile.Off)
        {
            if (!configurationDiagnostics.IsEmpty)
            {
                context.RegisterCompilationEndAction(
                    CreateConfigurationReporter(
                        configurationDiagnostics));
            }

            return;
        }

        // Reconcile companions even when another configuration diagnostic
        // causes ordinary analysis to stop.  Configuration errors must not
        // hide independent malformed companion declarations.
        // IDEs request document semantic diagnostics independently of compilation
        // end analysis. Match the whole compilation once, then report each result
        // from the semantic callback for the document that owns its location.
        var companionDiagnostics = new Lazy<ImmutableArray<Diagnostic>>(
            () => GetContractForDiagnostics(context.Compilation, context.CancellationToken),
            System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);
        context.RegisterSemanticModelAction(semanticContext =>
        {
            semanticContext.CancellationToken.ThrowIfCancellationRequested();
            foreach (var diagnostic in companionDiagnostics.Value)
            {
                if (diagnostic.Location.SourceTree == semanticContext.SemanticModel.SyntaxTree)
                {
                    semanticContext.ReportDiagnostic(diagnostic);
                }
            }
        });

        // A contract API that is referenced but unreadable disables every
        // contract silently, which is indistinguishable from "nothing to
        // report". Surface it instead.
        if (SharpProof.Frontend.ContractApiIdentityResolver
                .ForCompilation(context.Compilation)
                .UnreadableContractApiReason is { } unreadableContractApi)
        {
            context.RegisterCompilationEndAction(
                compilationContext =>
                {
                    compilationContext = RepositoryParameterGuard.ValidateInitialized(compilationContext, compilationContext.Compilation is null, nameof(compilationContext), "Value must be initialized.");
                    compilationContext = RepositoryParameterGuard.ValidateInitialized(compilationContext, (compilationContext.Compilation is null), nameof(compilationContext), "Value must be initialized.");
                    compilationContext.ReportDiagnostic(
                                       Diagnostic.Create(
                                           GeneratedDiagnosticDescriptors.ContractApiUnverifiableRule,
                                           Location.None,
                                           unreadableContractApi));
                });
        }

        if (ContractRuntimePolicy.IsReservedSymbolDefined(
                context.Compilation,
                context.CancellationToken))
        {
            context.RegisterCompilationEndAction(
                CreateConfigurationReporter(
                    configurationDiagnostics.Add(
                        CreateInvalidConfigurationDiagnostic(
                            ContractRuntimePolicy.InvalidConfiguration()))));
            return;
        }

        if (!configurationDiagnostics.IsEmpty)
        {
            context.RegisterCompilationEndAction(
                CreateConfigurationReporter(
                    configurationDiagnostics));
            return;
        }

        ResourceBoundsDiagnostics.Register(context);
        if (configuration.Profile == SharpProofProfile.Strict)
        {
            NullObligationDiagnostics.Register(context);
            ResultDiagnostics.Register(context);
            ContinuationDiagnostics.Register(context);
            FloatingPointDiagnostics.Register(context);
            SharedAccessDiagnostics.Register(context);
            EnumSwitchDiagnostics.Register(context);
            UnionDiagnostics.Register(context);
            DomainCaseDiagnostics.Register(context);
            DbContextDiagnostics.Register(context);
            OwnershipDiagnostics.Register(context);
            DecimalScaleDiagnostics.Register(context);
            context.RegisterOperationBlockAction(RoutineArrayAnalysis.Analyze);
        }

        // Documentation checks report diagnostics and prove nothing, so they run in
        // every profile that enables contracts. They do not wait for the advisory
        // profile's SharpProof attribute gate, and they never need the verifier.
        if (configuration.ContractsEnabled)
        {
            context.RegisterCompilationEndAction(
                compilationContext => DocumentedValidationAnalyzer.Validate(
                    compilationContext,
                    () => _sessionFactory.Create(
                        compilationContext.Compilation,
                        configuration,
                        compilationContext.CancellationToken)));
        }

        var activation = configuration.Profile == SharpProofProfile.Advisory
            ? GetAdvisoryActivation(
                context.Compilation,
                context.CancellationToken)
            : AdvisoryActivation.Full;
        var analysisEnabled = activation.Any &
            (configuration.ContractsEnabled |
             activation.RequiresFullOperationAnalysis);
        if (!analysisEnabled)
        {
            return;
        }

        var session = _sessionFactory.Create(
            context.Compilation,
            configuration,
            context.CancellationToken);
        if (configuration.Profile == SharpProofProfile.Strict)
        {
            ExternalCallDiagnostics.Register(context, session);
        }
        if (activation.RequiresSymbolAnalysis)
        {
            context.RegisterSyntaxNodeAction(
                syntaxContext =>
                    AnalyzerFeaturePipeline.ValidateNestedCallableDeclaration(
                        syntaxContext,
                        session),
                SyntaxKind.LocalFunctionStatement,
                SyntaxKind.SimpleLambdaExpression,
                SyntaxKind.ParenthesizedLambdaExpression);
            context.RegisterSymbolAction(
                symbolContext => AnalyzerFeaturePipeline.ValidateMethodAttributes(
                    symbolContext,
                    session),
                SymbolKind.Method);
            context.RegisterSymbolAction(
                symbolContext =>
                    SharpProofControlAttributePolicy.ValidateDeclaredScope(
                        symbolContext.Symbol,
                        session,
                        symbolContext.ReportDiagnostic,
                        symbolContext.CancellationToken),
                SymbolKind.NamedType);
            context.RegisterCompilationEndAction(
                compilationContext =>
                    SharpProofControlAttributePolicy.ValidateDeclaredScope(
                        compilationContext.Compilation.Assembly,
                        session,
                        compilationContext.ReportDiagnostic,
                        compilationContext.CancellationToken));
            context.RegisterCompilationEndAction(
                compilationContext =>
                    {
                        compilationContext = RepositoryParameterGuard.ValidateInitialized(compilationContext, compilationContext.Compilation is null, nameof(compilationContext), "Value must be initialized.");
                        compilationContext = RepositoryParameterGuard.ValidateInitialized(compilationContext, (compilationContext.Compilation is null), nameof(compilationContext), "Value must be initialized.");
                        AnalyzerFeaturePipeline.ReconcileSelectedSemicolonAccessors(
                                               compilationContext,
                                               session);
                    });
        }
        if (activation.RequiresOperationAnalysis)
        {
            if (configuration.ContractsEnabled || activation.RequiresFullOperationAnalysis)
            {
                context.RegisterSyntaxNodeAction(
                    syntaxContext =>
                        {
                            syntaxContext = RepositoryParameterGuard.ValidateInitialized(syntaxContext, syntaxContext.Node is null, nameof(syntaxContext), "Value must be initialized.");
                            syntaxContext = RepositoryParameterGuard.ValidateInitialized(syntaxContext, (syntaxContext.Node is null), nameof(syntaxContext), "Value must be initialized.");
                            AnalyzerFeaturePipeline.AnalyzePrimaryConstructor(
                                                       syntaxContext,
                                                       session);
                        },
                    SyntaxKind.ClassDeclaration,
                    SyntaxKind.StructDeclaration,
                    SyntaxKind.RecordDeclaration,
                    SyntaxKind.RecordStructDeclaration);
                context.RegisterSyntaxNodeAction(
                    syntaxContext =>
                        {
                            syntaxContext = RepositoryParameterGuard.ValidateInitialized(syntaxContext, syntaxContext.Node is null, nameof(syntaxContext), "Value must be initialized.");
                            syntaxContext = RepositoryParameterGuard.ValidateInitialized(syntaxContext, (syntaxContext.Node is null), nameof(syntaxContext), "Value must be initialized.");
                            AnalyzerFeaturePipeline.AnalyzeMemberInitializer(
                                                       syntaxContext,
                                                       session);
                        },
                    SyntaxKind.EqualsValueClause);
            }
            if (activation.RequiresFullOperationAnalysis)
            {
                context.RegisterSyntaxNodeAction(
                    syntaxContext =>
                        {
                            syntaxContext = RepositoryParameterGuard.ValidateInitialized(syntaxContext, syntaxContext.Node is null, nameof(syntaxContext), "Value must be initialized.");
                            syntaxContext = RepositoryParameterGuard.ValidateInitialized(syntaxContext, (syntaxContext.Node is null), nameof(syntaxContext), "Value must be initialized.");
                            AnalyzerFeaturePipeline.AnalyzeLambdaEffects(
                                                       syntaxContext,
                                                       session);
                        },
                    SyntaxKind.SimpleLambdaExpression,
                    SyntaxKind.ParenthesizedLambdaExpression,
                    SyntaxKind.AnonymousMethodExpression,
                    SyntaxKind.LocalFunctionStatement);
                context.RegisterOperationBlockAction(operationContext =>
                    {
                        RepositoryParameterGuard.RequireInitialized((operationContext.Equals(default(OperationBlockAnalysisContext))), nameof(operationContext), "Value must be initialized.");
                        if (configuration.Profile == SharpProofProfile.Strict)
                        {
                            ValueTaskDiagnostics.Analyze(operationContext);
                            ResourceLifetimeDiagnostics.Analyze(operationContext);
                        }
                        AnalyzerFeaturePipeline.AnalyzeOperationBlock(
                        operationContext,
                        session);
                    });
            }
            else
            {
                context.RegisterOperationBlockAction(operationContext =>
                    {
                        RepositoryParameterGuard.RequireInitialized((operationContext.Equals(default(OperationBlockAnalysisContext))), nameof(operationContext), "Value must be initialized.");
                        AnalyzerFeaturePipeline.AnalyzeUnselectedOperationBlock(
                        operationContext,
                        session);
                    });
            }
        }
    }

    private static ImmutableArray<Diagnostic> GetContractForDiagnostics(
        Compilation compilation, CancellationToken cancellationToken)
    {
        compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        var candidates = ContractForValidationEngine.FindCandidates(
            compilation,
            static _ => true,
            cancellationToken);
        return ContractForValidationEngine.Validate(compilation, candidates, cancellationToken);
    }

    private static AdvisoryActivation GetAdvisoryActivation(
        Compilation compilation,
        CancellationToken cancellationToken)
    {
        var hasContractApiCandidate = false;
        ImmutableHashSet<string>? aliases = null;
        foreach (var tree in PotentiallyActivatedTrees(
                     compilation,
                     cancellationToken))
        {
            SemanticModel? semanticModel = null;
            foreach (var node in tree.GetRoot(cancellationToken)
                         .DescendantNodes())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (node is AttributeSyntax attribute &&
                    !IsAssemblyOrModuleAttribute(attribute))
                {
                    if (s_attributeNames.Contains(attribute.Name.GetLastToken().ValueText))
                    {
                        return AdvisoryActivation.Full;
                    }

                    // Binding the name is needed only when some using
                    // directive could make it an alias.
                    if (attribute.Name is IdentifierNameSyntax name &&
                        MayNameAlias(
                            aliases ??= AliasNames(compilation, cancellationToken),
                            name))
                    {
                        semanticModel ??=
                            SharpProof.Frontend.Host.CompilationModelProvider
                                .GetSemanticModel(compilation, tree);
                        if (IsSharpProofAttributeAlias(
                                semanticModel,
                                name,
                                cancellationToken))
                        {
                            return AdvisoryActivation.Full;
                        }
                    }
                }

                // Member access and conditional access both visit the member's
                // simple name as a child. Only the first match is needed.
                if (!hasContractApiCandidate && node is SimpleNameSyntax simple &&
                    ContractApiMetadata.IsContractMethodCandidateName(simple.Identifier.ValueText))
                {
                    hasContractApiCandidate = true;
                }
            }
        }

        if (hasContractApiCandidate)
        {
            return new(
                RequiresSymbolAnalysis: false,
                RequiresOperationAnalysis: true,
                RequiresFullOperationAnalysis: true);
        }

        var hasSharpProofAssemblyAttribute =
            compilation.Assembly.GetAttributes().Any(
            static attribute =>
                IsSharpProofAttributesNamespace(
                    attribute.AttributeClass?.ContainingNamespace));
        return hasSharpProofAssemblyAttribute
            ? AdvisoryActivation.Full
            : MayContainExternalClosedPreconditions(
                    compilation,
                    cancellationToken)
                ? AdvisoryActivation.Lightweight
                : AdvisoryActivation.None;
    }

    private static IEnumerable<SyntaxTree> PotentiallyActivatedTrees(
        Compilation compilation,
        CancellationToken cancellationToken)
    {
        foreach (var tree in compilation.SyntaxTrees)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (MayContainAdvisoryActivationSyntax(
                    tree.GetText(cancellationToken),
                    cancellationToken))
            {
                yield return tree;
            }
        }
    }

    private static bool MayContainAdvisoryActivationSyntax(
        SourceText text,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        for (var index = 0; index < text.Length; index++)
        {
            if (index % ActivationCancellationCheckInterval == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var character = text[index];
            if (character == '[' ||
                character > 127 && char.GetUnicodeCategory(character) == System.Globalization.UnicodeCategory.Format ||
                (character == '\\' &&
                 index + 1 < text.Length &&
                 text[index + 1] is 'u' or 'U'))
            {
                // C# decodes escapes and drops formatting characters from
                // Identifier.ValueText. Leave those spellings to the syntax scan.
                return true;
            }
            // Most source characters cannot start a contract method name.
            if (s_contractMethodInitials.IndexOf(character) < 0)
            {
                continue;
            }

            foreach (var candidate in
                     ContractApiMetadata.ContractMethodCandidateNames)
            {
                if (candidate[0] != character ||
                    candidate.Length > text.Length - index)
                {
                    continue;
                }

                var matches = true;
                for (var offset = 1; offset < candidate.Length; offset++)
                {
                    if (text[index + offset] == candidate[offset])
                    {
                        continue;
                    }

                    matches = false;
                    break;
                }

                if (matches)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool MayContainExternalClosedPreconditions(
        Compilation compilation,
        CancellationToken cancellationToken)
    {
        if (compilation.GetTypeByMetadataName(
                ContractApiMetadata.Contract) == null)
        {
            return false;
        }

        var closedContractAttributes = GetClosedContractAttributes(compilation);

        foreach (var reference in compilation.References)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reference is PortableExecutableReference portable)
            {
                if (PortableReferenceContainsClosedPrecondition(portable))
                {
                    return true;
                }

                continue;
            }

            if (reference is CompilationReference)
            {
                // Contract.Requires is Conditional and is omitted from a
                // compiled reference. Treat source-only clauses the same as
                // the emitted assembly so IDE and build diagnostics agree.
                var symbol = compilation.GetAssemblyOrModuleSymbol(reference);
                if (symbol == null)
                {
                    return true;
                }

                if (symbol is IAssemblySymbol assembly &&
                    NamespaceContainsClosedPrecondition(
                        assembly.GlobalNamespace,
                        closedContractAttributes,
                        cancellationToken))
                {
                    return true;
                }

                continue;
            }

        }

        return false;
    }

    private static ImmutableArray<INamedTypeSymbol>
        GetClosedContractAttributes(
        Compilation compilation)
    {
        return ImmutableArray.Create(
                compilation.GetTypeByMetadataName(
                    ContractApiMetadata.NonNull),
                compilation.GetTypeByMetadataName(
                    ContractApiMetadata.Positive),
                compilation.GetTypeByMetadataName(
                    ContractApiMetadata.InRange))
            .Where(static symbol => symbol != null)
            .Select(static symbol => symbol!)
            .ToImmutableArray();
    }

    internal static bool PortableReferenceContainsClosedPrecondition(
        PortableExecutableReference reference)
    {
        reference = RepositoryParameterGuard.NotNull(reference, nameof(reference));
        try
        {
            var metadata = reference.GetMetadata();
            // The pinned compiler returns only sealed AssemblyMetadata or ModuleMetadata copies.
            return metadata is AssemblyMetadata assembly
                ? assembly.GetModules().Any(static module =>
                    ModuleContainsClosedPrecondition(module.GetMetadataReader()))
                : ModuleContainsClosedPrecondition(((ModuleMetadata)metadata).GetMetadataReader());
        }
        catch (Exception exception) when (exception is ArgumentException or BadImageFormatException or
            IOException or InvalidOperationException)
        {
            return true;
        }
    }

    private static bool ModuleContainsClosedPrecondition(
        MetadataReader reader)
    {
        return s_moduleClosedPreconditions.GetValue(reader, static current =>
        {
            // The constructor identifies the attribute type within this module.
            // Its arguments and the parameter it annotates do not affect admission.
            HashSet<EntityHandle>? constructors = null;
            foreach (var handle in current.CustomAttributes)
            {
                var attribute = current.GetCustomAttribute(handle);
                if (attribute.Parent.Kind == HandleKind.Parameter &&
                    (constructors ??= new HashSet<EntityHandle>()).Add(attribute.Constructor) &&
                    IsClosedContractAttribute(current, attribute))
                {
                    return new(true);
                }
            }

            return new(false);
        }).Value;
    }

    private static bool IsClosedContractAttribute(
        MetadataReader reader,
        CustomAttribute attribute)
    {
        return ApiSpecResolver.TryGetAttributeTypeName(
                reader,
                attribute,
                out var namespaceHandle,
                out var nameHandle) &&
            ContractApiMetadata.IsClosedAttributeTypeName(
                reader.GetString(namespaceHandle),
                reader.GetString(nameHandle));
    }

    private static bool NamespaceContainsClosedPrecondition(
        INamespaceSymbol @namespace,
        ImmutableArray<INamedTypeSymbol> closedContractAttributes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var type in @namespace.GetTypeMembers())
        {
            if (TypeContainsClosedPrecondition(
                    type,
                    closedContractAttributes,
                    cancellationToken))
            {
                return true;
            }
        }

        foreach (var child in @namespace.GetNamespaceMembers())
        {
            if (NamespaceContainsClosedPrecondition(
                    child,
                    closedContractAttributes,
                    cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TypeContainsClosedPrecondition(
        INamedTypeSymbol type,
        ImmutableArray<INamedTypeSymbol> closedContractAttributes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
        {
            if (ContainsClosedContractAttribute(
                    method.GetReturnTypeAttributes(),
                    closedContractAttributes) ||
                method.Parameters.Any(parameter =>
                    ContainsClosedContractAttribute(
                        parameter.GetAttributes(),
                        closedContractAttributes)))
            {
                return true;
            }
        }

        return type.GetTypeMembers().Any(nested =>
            TypeContainsClosedPrecondition(
                nested,
                closedContractAttributes,
                cancellationToken));
    }

    private static bool ContainsClosedContractAttribute(
        ImmutableArray<AttributeData> attributes,
        ImmutableArray<INamedTypeSymbol> closedContractAttributes)
    {
        return attributes.Any(attribute =>
            closedContractAttributes.Any(expected =>
                expected is null ? throw new System.ArgumentNullException(nameof(expected)) : (SymbolEqualityComparer.Default.Equals(
                    attribute.AttributeClass?.OriginalDefinition,
                    expected.OriginalDefinition))));
    }

    // Decomposed deliberately: ToDisplayString and other string-based symbol
    // identity are banned in this layer (RS0030), so the namespace
    // is matched structurally rather than compared against
    // ContractApiMetadata.AttributesNamespace as a string.
    private static bool IsSharpProofAttributesNamespace(
        INamespaceSymbol? @namespace)
    {
        return @namespace is
        {
            Name: "Attributes",
            ContainingNamespace:
            {
                Name: "SharpProof",
                ContainingNamespace:
                {
                    IsGlobalNamespace: true
                }
            }
        };
    }

    private static bool IsAssemblyOrModuleAttribute(
        AttributeSyntax attribute)
    {
        var target = (attribute.Parent as AttributeListSyntax)?
            .Target?.Identifier.Kind() ?? SyntaxKind.None;
        return target is
            SyntaxKind.AssemblyKeyword or
            SyntaxKind.ModuleKeyword;
    }

    // Compute the two legal spellings once, including for compilations
    // with thousands of unrelated attributes.
    private static ImmutableHashSet<string> AttributeNames()
    {
        var names = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        foreach (var descriptor in ContractApiMetadata.Attributes)
        {
            var name = descriptor.TypeName;
            names.Add(name);
            if (name.EndsWith("Attribute", StringComparison.Ordinal))
            {
                names.Add(name.Substring(0, name.Length - "Attribute".Length));
            }
        }
        return names.ToImmutable();
    }

    // Every alias any tree of the compilation declares. Only using directives
    // declare aliases, and they sit in compilation units and namespaces.
    private static ImmutableHashSet<string> AliasNames(
        Compilation compilation,
        CancellationToken cancellationToken)
    {
        var names = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        foreach (var tree in compilation.SyntaxTrees)
        {
            foreach (var node in tree.GetRoot(cancellationToken).DescendantNodes(
                         static node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (node is UsingDirectiveSyntax { Alias: { } alias })
                {
                    names.Add(alias.Name.Identifier.ValueText);
                }
            }
        }

        return names.ToImmutable();
    }

    // An attribute name binds to an alias spelled as written or with the
    // Attribute suffix.
    private static bool MayNameAlias(
        ImmutableHashSet<string> aliases,
        IdentifierNameSyntax name)
    {
        var text = name.Identifier.ValueText;
        return !aliases.IsEmpty && (aliases.Contains(text) ||
            aliases.Contains(text + "Attribute"));
    }

    private static bool IsSharpProofAttributeAlias(
        SemanticModel semanticModel,
        IdentifierNameSyntax name,
        CancellationToken cancellationToken)
    {
        if (semanticModel.GetAliasInfo(name, cancellationToken)?.Target is
            not INamedTypeSymbol attributeType ||
            !IsSharpProofAttributesNamespace(
                attributeType.ContainingNamespace))
        {
            return false;
        }

        return ContractApiMetadata.Attributes.Any(descriptor =>
            string.Equals(
                attributeType.MetadataName,
                descriptor.TypeName,
                StringComparison.Ordinal));
    }

    internal static ImmutableArray<Diagnostic> GetConfigurationDiagnostics(
        Compilation compilation,
        AnalyzerOptions analyzerOptions,
        CompilerConfiguration configuration,
        CancellationToken cancellationToken)
    {
        analyzerOptions = RepositoryParameterGuard.NotNull(analyzerOptions, nameof(analyzerOptions));
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        configuration = RepositoryParameterGuard.NotNull(configuration, nameof(configuration));
        return [.. CompilerConfigurationValidation.GetIssues(compilation, analyzerOptions, configuration, cancellationToken)
            .Select(static issue => CreateInvalidConfigurationDiagnostic(issue.Value, issue.Location))];
    }

    private static Action<CompilationAnalysisContext>
        CreateConfigurationReporter(
        ImmutableArray<Diagnostic> diagnostics)
    {

        RepositoryParameterGuard.ThrowIfInvalid(diagnostics.IsDefault, nameof(diagnostics));
        return context =>
        {
            context = RepositoryParameterGuard.ValidateInitialized(context, context.Compilation is null, nameof(context), "Value must be initialized.");

            foreach (var diagnostic in diagnostics)
            {
                context.ReportDiagnostic(diagnostic);
            }
        };
    }

    private static Diagnostic CreateInvalidConfigurationDiagnostic(
        InvalidCompilerConfigurationValue invalidValue,
        Location? location = null)
    {
        invalidValue = RepositoryParameterGuard.ValidateInitialized(invalidValue, invalidValue.Key is null || invalidValue.Value is null || invalidValue.Reason is null, nameof(invalidValue), "Value must be initialized.");

        return Diagnostic.Create(
            GeneratedDiagnosticDescriptors.InvalidAnalyzerConfigurationRule,
            location ?? Location.None,
            invalidValue.Key,
            invalidValue.Value,
            invalidValue.Reason);
    }

    private readonly partial record struct AdvisoryActivation
    {
        internal static AdvisoryActivation Full { get; } =
            new(
                RequiresSymbolAnalysis: true,
                RequiresOperationAnalysis: true,
                RequiresFullOperationAnalysis: true);
        internal static AdvisoryActivation Lightweight { get; } =
            new(
                RequiresSymbolAnalysis: false,
                RequiresOperationAnalysis: true,
                RequiresFullOperationAnalysis: false);
        internal static AdvisoryActivation None => default;

        internal bool Any =>
            RequiresSymbolAnalysis || RequiresOperationAnalysis;
    }
}
