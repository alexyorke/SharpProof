using System.Collections.Concurrent;

namespace SharpProof.Frontend;

internal sealed class TotalInputBinding(IrVarId entry, IrVarId current, IrVarId preState)
{
    public IrVarId Entry { get; } = (entry.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(entry)) : entry);
    public IrVarId Current { get; } = (current.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(current)) : current);
    public IrVarId PreState { get; } = (preState.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(preState)) : preState);
}

internal sealed class TotalParameterBinding(IParameterSymbol parameter, IrVarId entry, IrVarId current, IrVarId preState)
{
    public TotalInputBinding Input { get; } = new(
        entry.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(entry)) : entry,
        current.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(current)) : current,
        preState.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(preState)) : preState);
    public IrVarId Entry => Input.Entry;
    public IrVarId Current => Input.Current;
    public IrVarId PreState => Input.PreState;
    public IParameterSymbol Parameter { get; } = (parameter ?? throw new System.ArgumentNullException(nameof(parameter)));
}

internal enum TotalParameterState { Entry, Current, PreState }

internal readonly struct TotalSourcePrecondition(IrTerm value, IrTerm safe, OperationId clauseSite)
{
    internal IrTerm Value { get; } = (value ?? throw new System.ArgumentNullException(nameof(value)));
    internal IrTerm Safe { get; } = (safe ?? throw new System.ArgumentNullException(nameof(safe)));
    internal OperationId ClauseSite { get; } = (clauseSite.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(clauseSite)) : clauseSite);
}

internal sealed class TotalExportedPrecondition(IrTerm value, IrTerm safe, OperationId clauseSite, object origin, string evidenceDigest)
{
    internal IrTerm Value { get; } = (value ?? throw new System.ArgumentNullException(nameof(value)));
    internal IrTerm Safe { get; } = (safe ?? throw new System.ArgumentNullException(nameof(safe)));
    internal OperationId ClauseSite { get; } = (clauseSite.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(clauseSite)) : clauseSite);
    internal object Origin { get; } = (origin ?? throw new System.ArgumentNullException(nameof(origin)));
    internal string EvidenceDigest { get; } = (evidenceDigest ?? throw new System.ArgumentNullException(nameof(evidenceDigest)));
}

internal sealed class TotalShadowCallHop(string callerIdentity, string calleeIdentity, IrSourceSpan site)
{
    internal string CallerIdentity { get; } = (callerIdentity ?? throw new System.ArgumentNullException(nameof(callerIdentity)));
    internal string CalleeIdentity { get; } = (calleeIdentity ?? throw new System.ArgumentNullException(nameof(calleeIdentity)));
    internal IrSourceSpan Site { get; } = (site ?? throw new System.ArgumentNullException(nameof(site)));
}

internal readonly struct TotalCallPrecondition(string calleeIdentity, int clauseOrdinal, OperationId clauseSite, IrTerm value, IrTerm safe, TotalMetadataPrecondition? metadataClause = null, ImmutableArray<TotalShadowCallHop> ancestry = default,
    bool callerDeclared = false, TotalExportedPrecondition? exportedClause = null)
{
    internal bool CallerDeclared { get; } = callerDeclared;
    internal TotalExportedPrecondition? ExportedClause { get; } = exportedClause;
    internal string CalleeIdentity { get; } = (calleeIdentity ?? throw new System.ArgumentNullException(nameof(calleeIdentity)));
    internal int ClauseOrdinal { get; } = clauseOrdinal;
    internal OperationId ClauseSite { get; } = (clauseSite.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(clauseSite)) : clauseSite);
    internal IrTerm Value { get; } = (value ?? throw new System.ArgumentNullException(nameof(value)));
    internal IrTerm Safe { get; } = (safe ?? throw new System.ArgumentNullException(nameof(safe)));
    internal ImmutableArray<TotalShadowCallHop> Ancestry { get; } = ancestry.IsDefault ? [] : ancestry;
    internal TotalMetadataPrecondition? MetadataClause { get; } = metadataClause;
}

internal sealed class GuardedExpression(IrTerm value, IrTerm safeCondition, FrontendSubsetClassification classification)
{
    public IrTerm Value { get; } = (value ?? throw new System.ArgumentNullException(nameof(value)));
    public IrTerm SafeCondition { get; } = (safeCondition ?? throw new System.ArgumentNullException(nameof(safeCondition)));
    public FrontendSubsetClassification Classification { get; } = classification;
}

internal sealed partial class TotalLoweringContext
{
    private readonly RoslynTypeMapper _types;
    private readonly Func<SyntaxTree, string> _document;
    private readonly bool _allowGenericContainer;
    private Dictionary<ISymbol, IrVarId>? _locals;
    private List<ISymbol>? _localOrder;
    private Dictionary<CaptureId, IrVarId>? _captures;
    private Dictionary<CaptureId, ImmutableArray<IrTerm>>? _concatenationOperands;
    private HashSet<(SyntaxTree Tree, int Start, int Length)>? _specificationCalls;
    private Dictionary<BasicBlock, ExactSpecificationContinuation>? _exactSpecificationContinuations;
    private ControlFlowGraph? _exactSpecificationGraph;
    private Compilation? _exactSpecificationCompilation;
    private Compilation? _sourceTypeCompilation;
    private Dictionary<(SyntaxTree Tree, int Start, int Length), (IrTerm Condition, OperationId Site)>? _assumptions;
    private List<(IrTerm Condition, OperationId Site)>? _entryAssumptions;
    private int _temporary;

    private static readonly string[] s_entryNames = CreateIndexedNames("entry:", 32);
    private static readonly string[] s_currentNames = CreateIndexedNames("current:", 32);
    private static readonly string[] s_oldNames = CreateIndexedNames("old:", 32);
    private static readonly string?[] s_temporaryNames = CreateTemporaryNames(4096, 128);

    private static string?[] CreateTemporaryNames(int capacity, int eagerCount)
    {
        var names = new string?[capacity];
        for (var i = 0; i < eagerCount; i++)
        { names[i] = "temp:" + i.ToString(CultureInfo.InvariantCulture); }
        return names;
    }

    private static string[] CreateIndexedNames(string prefix, int count)
    {
        var names = new string[count];
        for (var i = 0; i < count; i++)
        { names[i] = prefix + i.ToString(CultureInfo.InvariantCulture); }
        return names;
    }

    private static string EntryName(int ordinal)
    { return IndexedName(s_entryNames, "entry:", ordinal); }

    private static string CurrentName(int ordinal)
    { return IndexedName(s_currentNames, "current:", ordinal); }

    private static string OldName(int ordinal)
    { return IndexedName(s_oldNames, "old:", ordinal); }

    private static string IndexedName(string[] names, string prefix, int ordinal)
    {
        return (uint)ordinal < (uint)names.Length ? names[ordinal] : prefix + ordinal.ToString(CultureInfo.InvariantCulture);
    }

    public TotalLoweringContext(IrFactory factory, IMethodSymbol target)
        : this(factory, target, tree => string.IsNullOrEmpty(tree.FilePath) ? "source" : tree.FilePath)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
    }

    internal TotalLoweringContext(IrFactory factory, IMethodSymbol target, Func<SyntaxTree, string> document)
        : this(factory, target, document, 0)
    {
        document = RepositoryParameterGuard.NotNull(document, nameof(document));
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
    }

    private TotalLoweringContext(IrFactory factory, IMethodSymbol target, Func<SyntaxTree, string> document, int leadingParameters,
        bool allowGenericContainer = false, RoslynTypeMapper? callerTypes = null)
    {
        Factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        Target = ArgumentNullGuard.NotNull(target, nameof(target));
        _document = ArgumentNullGuard.NotNull(document, nameof(document));
        _allowGenericContainer = allowGenericContainer;
        _types = new RoslynTypeMapper(factory, callerTypes);
        FirstVariable = factory.Mark().Variables;
        var sourceParameters = target.Parameters;
        var count = sourceParameters.Length - leadingParameters;
        if (count <= 0)
        {
            Parameters = [];
        }
        else
        {
            var bindings = ImmutableArray.CreateBuilder<TotalParameterBinding>(count);
            for (var index = leadingParameters; index < sourceParameters.Length; index++)
            {
                var parameter = RepositoryParameterGuard.NotNull(sourceParameters[index], nameof(target));
                var type = parameter.Type.TypeKind == TypeKind.Dynamic ? factory.ObjectType : _types.GetTypeId(parameter.Type);
                bindings.Add(FreshParameterBinding(parameter, parameter.Ordinal, type));
            }
            Parameters = bindings.MoveToImmutable();
        }
        Result = ReturnedType(target) is { } returned
            ? factory.CreateVariable("result", returned.TypeKind == TypeKind.Dynamic ||
                target.IsAsync && CSharpOperationSemantics.IsAdmittedArray(returned) ? factory.ObjectType : _types.GetTypeId(returned))
            : null;
    }

    internal bool AdmitsAsync { get; init; }
    internal bool AdmitsAnonymousFunction { get; init; }
    internal bool AdmitsDestructor { get; init; }
    internal bool BindsEventAccessorContract { get; set; }
    internal bool BindsInterfaceDeclarationContract { get; set; }
    internal bool AwaitsAsync { get; set; }
    internal bool DetachesAsync { get; set; }

    internal bool BindsOpaqueAsyncCall { get; set; }

    internal static bool IsAdmittedAsync(IMethodSymbol method, bool allowRootBuilders = false)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        if (!method.IsAsync)
        { return false; }
        // The state machine owns a copy of a struct receiver. At the root an
        // unmodeled copy can use the ordinary unknown-field-read rules. Inlining
        // still requires a modeled receiver so we can bind it to the caller.
        // An async local or anonymous function inside a struct cannot access
        // `this` in C#, so it never depends on the struct receiver.
        var supportedReceiver = method.IsStatic || method.ContainingType.IsReferenceType ||
            method.MethodKind is MethodKind.LocalFunction or MethodKind.AnonymousFunction &&
                method.ContainingType.TypeKind == TypeKind.Struct ||
            (allowRootBuilders
                ? method.MethodKind is MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation or
                    MethodKind.AnonymousFunction or MethodKind.LocalFunction &&
                    method.ContainingType is { TypeKind: TypeKind.Struct, IsRefLikeType: false }
                : method.MethodKind == MethodKind.Ordinary && CSharpOperationSemantics.IsModeledStruct(method.ContainingType));
        if (!supportedReceiver)
        { return false; }
        // C# always selects AsyncVoidMethodBuilder for async void, even with a method-level override.
        if (method.ReturnsVoid)
        { return allowRootBuilders && HasDefaultAsyncVoidBuilder(method); }
        if (allowRootBuilders && IsCustomTaskLike(method))
        { return true; }
        return AsyncResultKind(method.ReturnType) != AsyncReturnKind.None &&
            HasSupportedTaskBuilder(method, allowPooling: allowRootBuilders);
    }

    internal static bool HasSupportedTaskBuilder(IMethodSymbol method, bool allowPooling = false)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        AttributeData? selected = null;
        foreach (var candidate in method.GetAttributes())
        {
            if (!IsMethodBuilderAttribute(candidate))
            { continue; }
            if (selected != null)
            { return false; }
            selected = candidate;
        }
        if (selected == null)
        { return true; }
        if (method.MethodKind is not (MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation or MethodKind.LocalFunction or MethodKind.AnonymousFunction) ||
            method.ReturnType is not INamedTypeSymbol { ContainingAssembly: { } core } task ||
            !IsTaskType(task) || !IsCoreAssembly(core) ||
            selected is not { AttributeClass: { } attribute, ConstructorArguments.Length: 1 } ||
            selected.ConstructorArguments[0].Value is not INamedTypeSymbol builder ||
            !CSharpOperationSemantics.IsFrameworkSymbol(builder.OriginalDefinition) ||
            task.Arity == 1 && !builder.IsUnboundGenericType)
        { return false; }

        const string prefix = "System.Runtime.CompilerServices.";
        if (!SymbolEqualityComparer.Default.Equals(attribute, core.GetTypeByMetadataName(prefix + "AsyncMethodBuilderAttribute")))
        { return false; }
        var suffix = task.Arity == 1 ? "`1" : "";
        var defaultName = prefix + "Async" + task.Name + "MethodBuilder" + suffix;
        return SymbolEqualityComparer.Default.Equals(builder.OriginalDefinition, core.GetTypeByMetadataName(defaultName)) ||
            allowPooling && task.Name == "ValueTask" &&
            SymbolEqualityComparer.Default.Equals(builder.OriginalDefinition, core.GetTypeByMetadataName(prefix + "PoolingAsyncValueTaskMethodBuilder" + suffix));
    }

    private static bool HasDefaultAsyncVoidBuilder(IMethodSymbol method)
    {
        const string builderName = "System.Runtime.CompilerServices.AsyncVoidMethodBuilder";
        if (!method.ReturnsVoid ||
            method.MethodKind is not (MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation or MethodKind.LocalFunction or MethodKind.AnonymousFunction) ||
            method.ContainingAssembly.GetTypeByMetadataName(builderName) != null)
        { return false; }
        var coreBuilder = method.ReturnType.ContainingAssembly?.GetTypeByMetadataName(builderName);
        if (coreBuilder == null)
        {
            foreach (var assembly in method.ContainingModule.ReferencedAssemblySymbols)
            {
                if (assembly.GetTypeByMetadataName(builderName) is not { } candidate)
                { continue; }
                if (!CSharpOperationSemantics.IsFrameworkAsyncVoidBuilder(candidate))
                { return false; }
                coreBuilder ??= candidate;
            }
        }
        return coreBuilder != null &&
            !method.ContainingModule.ReferencedAssemblySymbols.Any(assembly =>
                assembly.GetTypeByMetadataName(builderName) is { } builder && !SymbolEqualityComparer.Default.Equals(builder, coreBuilder));
    }

    internal static bool IsStaticLocalAsyncIterator(IMethodSymbol method)
    {
        return method is { MethodKind: MethodKind.LocalFunction, IsStatic: true } && IsAsyncIterator(method);
    }

    internal static bool IsAsyncIterator(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        // Top-level only: the framework types are System.Collections.Generic.
        // IAsyncEnumerable`1/IAsyncEnumerator`1 (pinned: dotnet/runtime
        // 9d5a6a9aa463d6d10b0b0ba6d5982cc82f363dc3,
        // src/libraries/System.Private.CoreLib/src/System/Collections/Generic/IAsyncEnumerable.cs),
        // recognized by full metadata name; no core-assembly anchor, so
        // metadata polyfill assemblies defining the same full name still match.
        return method.IsAsync && method.ReturnType is INamedTypeSymbol
        {
            Name: "IAsyncEnumerable" or "IAsyncEnumerator", Arity: 1, TypeKind: TypeKind.Interface, DeclaringSyntaxReferences.IsEmpty: true,
            ContainingType: null,
            ContainingNamespace: { Name: "Generic", ContainingNamespace: { Name: "Collections", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } }
        } && !HasMethodBuilder(method);
    }

    internal static bool HasMethodBuilder(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return method.GetAttributes().Any(IsMethodBuilderAttribute);
    }

    private static bool IsMethodBuilderAttribute(AttributeData attribute)
    {
        attribute = RepositoryParameterGuard.NotNull(attribute, nameof(attribute));
        // Top-level only: the framework type is System.Runtime.CompilerServices.
        // AsyncMethodBuilderAttribute (pinned: dotnet/runtime
        // 9d5a6a9aa463d6d10b0b0ba6d5982cc82f363dc3,
        // src/libraries/System.Private.CoreLib/src/System/Runtime/CompilerServices/AsyncMethodBuilderAttribute.cs),
        // recognized by full metadata name, so a nested same-name lookalike
        // (metadata name Outer+AsyncMethodBuilderAttribute) is not it. No
        // core-assembly anchor here: the compiler also honors a top-level
        // source-defined attribute of this full name (polyfill shapes), and
        // the selected attribute is anchored to the core type downstream in
        // HasSupportedTaskBuilder/TryGetTaskLikeBuilder.
        return attribute.AttributeClass is
        {
            Name: "AsyncMethodBuilderAttribute", ContainingType: null,
            ContainingNamespace: { Name: "CompilerServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } }
        };
    }

    // The assembly that declares System.Object is the core assembly every
    // framework-shape check anchors to; a null assembly is never the core.
    private static bool IsCoreAssembly(IAssemblySymbol? assembly)
    {
        return assembly != null &&
            SymbolEqualityComparer.Default.Equals(assembly, assembly.GetTypeByMetadataName("System.Object")?.ContainingAssembly);
    }

    private enum AsyncReturnKind { None, Completion, Value }

    internal static bool IsTaskType(ITypeSymbol type)
    { return AsyncResultKind(RepositoryParameterGuard.NotNull(type, nameof(type))) != AsyncReturnKind.None; }

    private static AsyncReturnKind AsyncResultKind(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        if (type is not INamedTypeSymbol { ContainingNamespace: { Name: "Tasks", ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } } named ||
            named.ContainingType != null || named.Name is not ("Task" or "ValueTask") || !named.DeclaringSyntaxReferences.IsEmpty ||
            named.ContainingAssembly is not { } assembly ||
            !(IsCoreAssembly(assembly) ||
                CSharpOperationSemantics.IsFrameworkTaskFacade(named) ||
                named.Name == "ValueTask" && TotalSourceCallSession.IsExtensionsValueTask(named)))
        { return AsyncReturnKind.None; }
        return named.Arity switch { 0 => AsyncReturnKind.Completion, 1 => AsyncReturnKind.Value, _ => AsyncReturnKind.None };
    }

    internal static ITypeSymbol? ReturnedType(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        if (method.IsAsync && AsyncResultKind(method.ReturnType) is var kind && kind != AsyncReturnKind.None)
        { return kind == AsyncReturnKind.Value ? ((INamedTypeSymbol)method.ReturnType).TypeArguments[0] : null; }
        if (method.IsAsync && IsCustomTaskLike(method) && method.ReturnType is INamedTypeSymbol task)
        { return task.Arity == 0 ? null : task.TypeArguments[0]; }
        return method.ReturnsVoid ? null : method.ReturnType;
    }

    internal ITypeSymbol? ReturnedType()
    { return ReturnedType(Target); }

    public IrFactory Factory { get; }
    public IMethodSymbol Target { get; }
    internal bool CaptureShadowCallAncestry { get; init; }
    internal bool CaptureCallFrames { get; init; }
    internal bool CaptureResourceLoopEntries { get; init; }
    internal bool AdmitsUnknownInitializerCalls { get; init; }
    internal bool UncheckedTypeInitialization { get; set; }
    internal bool AdmitsStorageInitializer { get; set; }
    internal object Origin { get; } = new();
    internal TotalLoweringContext CreateFrame(IMethodSymbol target)
    {
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
        return new(Factory, target, _document, 0, allowGenericContainer: true, callerTypes: _types)
        {
            _sourceTypeCompilation = Compilation ?? _sourceTypeCompilation,
            CaptureCallFrames = CaptureCallFrames,
            _runtimeTypeArguments = target.MethodKind == MethodKind.LocalFunction && _runtimeTypeArguments != null
                ? new(_runtimeTypeArguments, SymbolEqualityComparer.Default) : null
        };
    }
    internal TotalLoweringContext CreateContractFrame(IMethodSymbol target, bool omitReceiver)
    {
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
        return new(Factory, target, _document, omitReceiver ? 1 : 0, _allowGenericContainer, _types) { AdmitsOutParameters = AdmitsOutParameters };
    }
    public ImmutableArray<TotalParameterBinding> Parameters { get; private set; }

    internal TotalInputBinding? Receiver { get; private set; }

    internal void ModelReceiver()
    {
        if (Receiver != null || Target.IsStatic || Target.ContainingType.IsExtension ||
            Target.IsAsync && Target.MethodKind is MethodKind.LocalFunction or MethodKind.AnonymousFunction &&
                Target.ContainingType.TypeKind == TypeKind.Struct ||
            !Target.ContainingType.IsReferenceType && !CSharpOperationSemantics.IsModeledStruct(Target.ContainingType) &&
            !CSharpOperationSemantics.CanLowerOpenStructConstructor(Target) &&
            !CSharpOperationSemantics.IsDelegatingOpaqueStructConstructor(Target, default))
        { return; }
        var ordinal = Parameters.Length;
        var type = Type(Target.ContainingType);
        Receiver = FreshInputBinding(ordinal, type);
    }

    internal static IParameterSymbol? ExtensionReceiver(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return method is { IsStatic: false, MethodKind: MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet, ContainingType: { } owner } &&
            owner.IsExtension &&
            owner.ExtensionParameter is { RefKind: RefKind.None, Type.IsRefLikeType: false } receiver
            ? receiver : null;
    }

    internal void ModelExtensionReceiver()
    {
        if (ExtensionReceiver(Target) is not { } receiver || OwnsParameter(receiver))
        { return; }
        var ordinal = Parameters.Length;
        var type = Type(receiver.Type);
        Parameters = Parameters.Add(FreshParameterBinding(receiver, ordinal, type));
    }

    internal IrTerm? ReceiverValue(TotalParameterState state = TotalParameterState.Current)
    {
        return Receiver == null ? null : Factory.Variable(InputVariable(Receiver, state));
    }

    internal IrTerm? ThisValue(TotalParameterState state = TotalParameterState.Current)
    { return Target.MethodKind == MethodKind.Constructor && !Target.ContainingType.IsReferenceType ? null : ReceiverValue(state); }

    private bool _copiesReceiver;
    internal bool CopiesReceiver
    {
        get => _copiesReceiver || Receiver != null && Target.IsAsync && Target.ContainingType.TypeKind == TypeKind.Struct;
        set => _copiesReceiver = value;
    }

    internal bool MutatesOwnReceiver => CopiesReceiver && Receiver != null && !Target.IsStatic && !Target.IsReadOnly &&
        Target.MethodKind != MethodKind.Constructor && CSharpOperationSemantics.IsMutableModeledStruct(Target.ContainingType);

    internal ImmutableArray<TotalInputBinding> CaptureInputs { get; private set; } = [];

    internal void ModelCaptureInputs(IMethodSymbol owner, ImmutableArray<ISymbol> captures)
    {
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        RepositoryParameterGuard.ThrowIfInvalid(captures.IsDefaultOrEmpty, nameof(captures));
        var frames = new Dictionary<IMethodSymbol, TotalLoweringContext>(SymbolEqualityComparer.Default);
        var owners = new List<IMethodSymbol>();
        for (var current = owner; current != null; current = current.ContainingSymbol as IMethodSymbol)
        {
            if (SymbolEqualityComparer.Default.Equals(current, owner) ||
                captures.Any(capture => SymbolEqualityComparer.Default.Equals(capture.ContainingSymbol, current)))
            { owners.Add(current); }
        }
        TotalLoweringContext? chain = null;
        for (var index = owners.Count - 1; index >= 0; index--)
        {
            var enclosing = owners[index];
            var next = new TotalLoweringContext(Factory, enclosing, _document) { CaptureOwner = chain };
            frames[enclosing] = next;
            chain = next;
        }
        var inputs = ImmutableArray.CreateBuilder<TotalInputBinding>(captures.Length);
        foreach (var capture in captures)
        {
            var frame = capture.ContainingSymbol is IMethodSymbol containing && TryGetStoredValue(frames, containing, out var found)
                ? found : frames[owner];
            if (capture is IParameterSymbol parameter)
            {
                inputs.Add(frame.Parameters[parameter.Ordinal].Input);
                continue;
            }
            var current = frame.Variable(capture);
            var type = Factory.GetVariableInfo(current).Type;
            inputs.Add(new TotalInputBinding(Factory.CreateVariable(EntryName(inputs.Count), type), current,
                Factory.CreateVariable(OldName(inputs.Count), type)));
        }
        CaptureOwner = chain;
        CaptureInputs = inputs.MoveToImmutable();
        _hasCapturedString = captures.Any(IsStringStorage);
    }

    internal ImmutableArray<TotalInputBinding> Inputs
    {
        get
        {
            var count = Parameters.Length + (Receiver == null ? 0 : 1) + CaptureInputs.Length;
            if (count == 0)
            { return []; }
            var inputs = ImmutableArray.CreateBuilder<TotalInputBinding>(count);
            for (var index = 0; index < Parameters.Length; index++)
            { inputs.Add(Parameters[index].Input); }
            if (Receiver != null)
            { inputs.Add(Receiver); }
            inputs.AddRange(CaptureInputs);
            return inputs.MoveToImmutable();
        }
    }
    internal ImmutableArray<TotalMetadataPrecondition> MetadataCallPreconditions { get; set; } = [];
    internal ImmutableArray<TotalSourcePrecondition> SourceCallPreconditions { get; set; } = [];
    internal Action<IOperation>? ApproximationObserver { get; init; }
    internal Action<FrontendProgramAbstention>? FirstAbstentionObserver { get; init; }
    internal ImmutableArray<TotalExportedPrecondition> ExportedCallPreconditions { get; set; } = [];
    public IrVarId? Result { get; private set; }
    public ImmutableArray<IrVarId> EntryVariables => [.. Inputs.Select(binding => binding.Entry)];

    internal bool HasScalarSignature => !CSharpOperationSemantics.HasSynchronizedValueTypeMember(Target.ContainingType) &&
        (Target.IsStatic || AdmitsAnonymousFunction && Target.MethodKind == MethodKind.AnonymousFunction ||
        AdmitsDestructor && Target.MethodKind == MethodKind.Destructor ||
        BindsEventAccessorContract && Target.MethodKind is MethodKind.EventAdd or MethodKind.EventRemove ||
        BindsInterfaceDeclarationContract ||
        Target.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet or
        MethodKind.PropertySet or MethodKind.Constructor or MethodKind.LocalFunction or MethodKind.ExplicitInterfaceImplementation &&
        !Target.IsAbstract) &&
        (!Target.IsAsync || IsAsyncIterator(Target) || BindsOpaqueAsyncCall ||
            (AdmitsAsync || AwaitsAsync || DetachesAsync) && IsAdmittedAsync(Target, allowRootBuilders: AdmitsAsync)) &&
        (Target.Arity == 0 && (!Target.ContainingType.IsGenericType || _allowGenericContainer) ||
            SymbolEqualityComparer.Default.Equals(Target, Target.OriginalDefinition)) &&
        Target.PartialImplementationPart == null &&
        (ProjectsReferenceAddress || CopiesReferenceResult || !Target.ReturnsByRef && !Target.ReturnsByRefReadonly) &&
        Parameters.All(binding => (binding.Parameter.RefKind == RefKind.None || IsReadOnlyReference(binding.Parameter) ||
                ForgetsReferenceOutputs && binding.Parameter.RefKind.IsReadOnlyParameter() ||
                WritesBackReferences && binding.Parameter.RefKind is RefKind.Ref or RefKind.Out &&
                    (ForgetsReferenceOutputs || CSharpOperationSemantics.IsScalar(binding.Parameter.Type) ||
                        CSharpOperationSemantics.IsReferenceDomain(binding.Parameter.Type) ||
                        CSharpOperationSemantics.IsAdmittedArray(binding.Parameter.Type) ||
                        CSharpOperationSemantics.IsPointerType(binding.Parameter.Type)) ||
                AdmitsOutParameters && binding.Parameter.RefKind == RefKind.Out && CSharpOperationSemantics.IsScalar(binding.Parameter.Type) &&
                    Parameters.Count(other => other.Parameter.RefKind != RefKind.None) == 1 ||
                IsCallerStorageReference(binding.Parameter)) &&
            (CSharpOperationSemantics.IsValueDomain(binding.Parameter.Type) || IsDynamicOutput(binding.Parameter) ||
                IsProjectedDynamicReference(binding.Parameter) ||
                IsAdmittedArrayParameter(binding.Parameter) ||
                // A by-value dynamic slot stores an object in every callable. Operations
                // that need the runtime binder still require their own lowering.
                binding.Parameter is { RefKind: RefKind.None, Type.TypeKind: TypeKind.Dynamic } ||
                UsesCallSiteArguments && binding.Parameter is { RefKind: RefKind.None, Type: IArrayTypeSymbol, HasExplicitDefaultValue: true, ExplicitDefaultValue: null })) &&
        (ProjectsReferenceReturn || ReturnsDynamicReference || ReturnedType() is not { } returned || CSharpOperationSemantics.IsValueDomain(returned) ||
            IsAsyncJaggedResult(returned) || CSharpOperationSemantics.HasJaggedReturn(Target));

    internal bool SupportsNestedVector(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        var type = operation.Type;
        if (!CSharpOperationSemantics.IsNestedVector(type) && !CSharpOperationSemantics.IsMixedArrayType(type))
        { return false; }
        // Locals and branch temporaries copy a reference independently of the
        // enclosing result type. A direct argument is checked by the callee.
        var parent = operation.Parent;
        while (parent is IConversionOperation { OperatorMethod: null, IsImplicit: true })
        { parent = parent.Parent; }
        if (operation is IFlowCaptureReferenceOperation || parent is IFlowCaptureOperation ||
            parent is ISimpleAssignmentOperation { IsRef: false, Target: ILocalReferenceOperation target } &&
                (CSharpOperationSemantics.IsNestedVectorLocal(target.Local) || CSharpOperationSemantics.IsMixedArrayLocal(target.Local)) ||
            parent is ISimpleAssignmentOperation { IsRef: false, Target: IFieldReferenceOperation targetField } &&
                CSharpOperationSemantics.IsNestedVector(targetField.Type) ||
            parent is ISimpleAssignmentOperation { IsRef: false, Target: IPropertyReferenceOperation targetProperty } &&
                CSharpOperationSemantics.IsNestedVector(targetProperty.Type) ||
            parent is ISimpleAssignmentOperation { IsRef: false, Target: IArrayElementReferenceOperation targetElement } &&
                CSharpOperationSemantics.IsNestedVector(targetElement.Type) ||
            parent is ISimpleAssignmentOperation { IsRef: false, Target: IParameterReferenceOperation targetParameter } &&
                CSharpOperationSemantics.IsJaggedArrayInput(targetParameter.Parameter) ||
            parent is IArgumentOperation { Parameter.RefKind: RefKind.None or RefKind.In or RefKind.RefReadOnlyParameter } ||
            parent is IPropertyReferenceOperation property && CSharpOperationSemantics.IsLength(property) ||
            parent is IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals } ||
            parent is IIsNullOperation ||
            parent is IConditionalOperation { IsRef: false } ||
            parent is ICoalesceOperation { ValueConversion.MethodSymbol: null } ||
            parent is IExpressionStatementOperation)
        { return true; }
        if (Target.IsAsync && CSharpOperationSemantics.IsNestedVector(ReturnedType()))
        { return IsAsyncJaggedResult(type); }
        if (!CSharpOperationSemantics.HasJaggedReturn(Target))
        { return false; }
        for (var current = Target.ReturnType; current is IArrayTypeSymbol array; current = array.ElementType)
        {
            if (SymbolEqualityComparer.Default.Equals(type, current))
            { return true; }
        }
        return false;
    }

    internal bool IsJaggedResult(ITypeSymbol? type)
    {
        return IsAsyncJaggedResult(type) || CSharpOperationSemantics.HasJaggedReturn(Target) &&
            SymbolEqualityComparer.Default.Equals(type, Target.ReturnType);
    }

    internal bool IsAsyncJaggedResult(ITypeSymbol? type)
    {
        return AdmitsAsync && Target is
        {
            IsAsync: true,
            MethodKind: MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation or MethodKind.LocalFunction or MethodKind.AnonymousFunction
        } && CSharpOperationSemantics.IsAdmittedArray(type) && SymbolEqualityComparer.Default.Equals(type, ReturnedType());
    }

    internal bool IsWritableArrayReference(IParameterSymbol parameter)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        return CSharpOperationSemantics.IsAdmittedArray(parameter.Type) &&
            (IsWritableRootReference(parameter) || WritesBackReferences && OwnsParameter(parameter) &&
                parameter.RefKind is RefKind.Ref or RefKind.Out);
    }

    internal bool IsAdmittedArrayParameter(IParameterSymbol parameter)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        return CSharpOperationSemantics.IsAdmittedArray(parameter.Type) &&
            (parameter.RefKind == RefKind.None || IsCallerStorageReference(parameter) || IsReadOnlyReference(parameter) ||
                IsWritableArrayReference(parameter) || ForgetsReferenceOutputs && parameter.RefKind.IsReadOnlyParameter());
    }

    internal bool AcceptsAdmittedArray(ITypeSymbol? type)
    {
        return type != null && (IsJaggedResult(type) ||
            Parameters.Any(binding => IsWritableArrayReference(binding.Parameter) &&
                SymbolEqualityComparer.Default.Equals(binding.Parameter.Type, type)));
    }

    internal bool SupportsArray(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return SupportsNestedVector(operation) || AcceptsAdmittedArray(operation.Type);
    }

    internal bool ReturnsDynamicReference => Target is
    {
        ReturnsByRef: false, ReturnsByRefReadonly: false
    } && (!Target.IsAsync || AdmitsAsync) && ReturnedType()?.TypeKind == TypeKind.Dynamic;

    internal bool AdmitsDynamicCommand => Target is
    {
        IsAsync: true, MethodKind: MethodKind.Ordinary, ReturnType: INamedTypeSymbol { Name: "Task", Arity: 0 } task
    } && IsTaskType(task);

    internal bool AdmitsOutParameters { get; set; }

    internal bool AdmitsReferenceParameters { get; set; }

    // A caller-owned dynamic slot holds an object reference. Treating
    // it as a writable root also makes stores invalidate possible aliases.
    internal bool IsDynamicOutput(IParameterSymbol parameter)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        return parameter.Type.TypeKind == TypeKind.Dynamic &&
            (IsWritableRootReference(parameter) ||
                parameter.RefKind == RefKind.Ref && IsProjectedDynamicReference(parameter) && IsSharedReference(parameter));
    }

    private bool IsProjectedDynamicReference(IParameterSymbol parameter)
    {
        return ProjectsReferenceReturn && Target.ReturnType.TypeKind == TypeKind.Dynamic &&
            parameter.Type.TypeKind == TypeKind.Dynamic &&
            (parameter.RefKind == RefKind.Ref || parameter.RefKind.IsReadOnlyParameter());
    }

    internal bool IsWritableRootReference(IParameterSymbol parameter)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        return (AdmitsReferenceParameters || AdmitsAnonymousFunction && Target.MethodKind == MethodKind.AnonymousFunction) &&
            !WritesBackReferences && parameter.RefKind is RefKind.Ref or RefKind.Out &&
            SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, Target) &&
            (CSharpOperationSemantics.IsScalar(parameter.Type) || CSharpOperationSemantics.IsReferenceDomain(parameter.Type) ||
                CSharpOperationSemantics.IsAdmittedArray(parameter.Type) ||
                IsRootStructOrTypeParameter(parameter.Type) ||
                parameter is { RefKind: RefKind.Out, Type.TypeKind: TypeKind.Dynamic } || IsProjectedDynamicReference(parameter));
    }

    internal bool WritesBackReferences { get; set; }

    internal bool ForgetsReferenceOutputs { get; set; }

    internal bool UsesCallSiteArguments { get; set; }

    internal bool CopiesReferenceResult { get; set; }

    internal bool ProjectsReadOnlyFieldAddress { get; private set; }

    internal bool ProjectsReferenceReturn { get; private set; }

    internal bool ProjectsReferenceAddress => ProjectsReadOnlyFieldAddress || ProjectsReferenceReturn;

    internal void ProjectReadOnlyFieldAddress(SyntaxNode declaration, SemanticModel model, CancellationToken cancellationToken)
    {
        if (!SourceBodyGraphs.IsReadOnlyFieldAddress(Target, declaration, model, cancellationToken))
        { return; }
        ProjectsReadOnlyFieldAddress = true;
        Result = null;
    }

    internal void ProjectReferenceReturn()
    {
        if (!Target.ReturnsByRef && !Target.ReturnsByRefReadonly ||
            !CSharpOperationSemantics.IsAdmittedReferenceReturnType(Target.ReturnType))
        { return; }
        ProjectsReferenceReturn = true;
        Result = null;
    }

    // Nullable-set membership: a lazily-created set that has not been
    // allocated yet contains nothing. ICollection covers both the lazy
    // HashSet fields and the per-scan ImmutableHashSet builders.
    private static bool Contains<T>(ICollection<T>? set, T value) where T : notnull
    { return set?.Contains(value) == true; }

    private HashSet<IParameterSymbol>? _sharedReferences;

    internal bool IsSharedReference(IParameterSymbol parameter)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        return Contains(_sharedReferences, parameter);
    }

    internal bool IsCallerStorageReference(IParameterSymbol parameter)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        return IsWritableRootReference(parameter) || IsSharedReference(parameter);
    }

    internal void ShareReference(IParameterSymbol parameter, IrVarId storage)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        RepositoryParameterGuard.ThrowIfInvalid(storage.IsDefault, nameof(storage));
        _ = (_sharedReferences ??= new HashSet<IParameterSymbol>(SymbolEqualityComparer.Default)).Add(parameter);
        ReplaceParameters(binding => SymbolEqualityComparer.Default.Equals(binding.Parameter, parameter)
            ? new TotalParameterBinding(parameter, storage, storage, Factory.CreateVariable(OldName(parameter.Ordinal), Factory.GetVariableInfo(storage).Type))
            : binding);
    }

    private bool IsReadOnlyReference(IParameterSymbol parameter)
    {
        var readOnly = parameter.RefKind.IsReadOnlyParameter();
        var root = (AdmitsReferenceParameters || readOnly && AdmitsAnonymousFunction && Target.MethodKind == MethodKind.AnonymousFunction) &&
            !WritesBackReferences && SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, Target);
        if (parameter.RefKind != RefKind.Ref && !readOnly || Target.DeclaringSyntaxReferences.Length != 1 ||
            !CSharpOperationSemantics.IsScalar(parameter.Type) && !CSharpOperationSemantics.IsReferenceDomain(parameter.Type) &&
            !CSharpOperationSemantics.IsPointerType(parameter.Type) &&
            !(root && (CSharpOperationSemantics.IsAdmittedArray(parameter.Type) ||
                readOnly && (IsRootStructOrTypeParameter(parameter.Type) || IsProjectedDynamicReference(parameter)))))
        { return false; }
        var name = parameter.Name;
        bool Names(Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax? expression)
        {
            while (expression is Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax parenthesized)
            { expression = parenthesized.Expression; }
            return expression is Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax identifier && identifier.Identifier.ValueText == name;
        }
        return !Target.DeclaringSyntaxReferences[0].GetSyntax().DescendantNodes().Any(node => node switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax assignment =>
                assignment.Parent is not Microsoft.CodeAnalysis.CSharp.Syntax.InitializerExpressionSyntax &&
                Names(assignment.Left),
            Microsoft.CodeAnalysis.CSharp.Syntax.PrefixUnaryExpressionSyntax prefix => Names(prefix.Operand) &&
                (!readOnly || prefix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.AddressOfExpression) ||
                    prefix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreIncrementExpression) ||
                    prefix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreDecrementExpression)),
            Microsoft.CodeAnalysis.CSharp.Syntax.PostfixUnaryExpressionSyntax postfix => Names(postfix.Operand) &&
                !(readOnly && postfix.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.SuppressNullableWarningExpression)),
            Microsoft.CodeAnalysis.CSharp.Syntax.ArgumentSyntax argument => !argument.RefKindKeyword.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.None) &&
                !(root && (argument.RefKindKeyword.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.InKeyword) ||
                    readOnly && argument.RefKindKeyword.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.RefKeyword))) &&
                Names(argument.Expression),
            Microsoft.CodeAnalysis.CSharp.Syntax.RefExpressionSyntax reference => !(root && readOnly) && Names(reference.Expression),
            _ => false
        });
    }

    private static bool IsRootStructOrTypeParameter(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return type is ITypeParameterSymbol || CSharpOperationSemantics.IsPointerType(type) ||
            type.TypeKind == TypeKind.Struct && CSharpOperationSemantics.IsOpaqueDomain(type);
    }

    private IOperation? _lastOwnedBody;
    private bool _lastOwnedBodyResult;

    internal bool OwnsBody(IOperation body)
    {
        body = RepositoryParameterGuard.NotNull(body, nameof(body));
        if (ReferenceEquals(body, _lastOwnedBody))
        { return _lastOwnedBodyResult; }
        bool owns;
        if (body is IAnonymousFunctionOperation anonymous && SymbolEqualityComparer.Default.Equals(Target, anonymous.Symbol))
        { owns = true; }
        else
        {
            var model = body.SemanticModel;
            var owner = model?.GetDeclaredSymbol(body.Syntax) as IMethodSymbol ??
                model?.GetEnclosingSymbol(body.Syntax.SpanStart) as IMethodSymbol;
            owns = SymbolEqualityComparer.Default.Equals(Target, owner);
        }
        _lastOwnedBody = body;
        _lastOwnedBodyResult = owns;
        return owns;
    }

    internal IrTypeId Type(ITypeSymbol? type)
    {
        // Dynamic is an annotation on object storage. Dynamic operations
        // still have to pass the expression lowerer's own admission checks.
        if (type?.TypeKind == TypeKind.Dynamic)
        { return Factory.ObjectType; }
        return _types.GetTypeId(type is IArrayTypeSymbol && _runtimeTypeArguments != null ? RuntimeType(type) : type);
    }

    internal TotalLoweringContext? CaptureOwner { get; set; }

    private bool _ownerCapturedStorageComputed;
    private ImmutableArray<ISymbol> _ownerCapturedStorage;
    private HashSet<ISymbol>? _capturedValueStorage;

    internal ImmutableArray<ISymbol> OwnerCapturedStorage(Action? spend, TotalSourceCallSession? calls = null)
    {
        if (!_ownerCapturedStorageComputed)
        {
            var charge = spend ?? (static () => { });
            _ownerCapturedStorage = calls == null ? AnonymousFunctionCreation.OwnerCapturedStorage(Target, Compilation, charge, default)
                : calls.CapturedStorage(Target, charge);
            if (!_ownerCapturedStorage.IsDefault)
            {
                _hasCapturedString |= _ownerCapturedStorage.Any(IsStringStorage);
                _capturedValueStorage = new HashSet<ISymbol>(_ownerCapturedStorage.Where(SourceBodyGraphs.IsScalarCapture),
                    SymbolEqualityComparer.Default);
            }
            _ownerCapturedStorageComputed = true;
        }
        return _ownerCapturedStorage;
    }

    private bool? _referenceStorageUnreadAfterExposure;

    internal bool ReferenceStorageUnreadAfterExposure(ImmutableArray<ISymbol> storage, Action? spend)
    {
        return CaptureOwner == null && (_referenceStorageUnreadAfterExposure ??= AnonymousFunctionCreation.ReferenceStorageUnreadAfterExposure(
            Target, storage, Compilation, spend ?? (static () => { }), default));
    }

    internal bool StorageUnreadAfterExposure(ImmutableArray<ISymbol> watched, ImmutableArray<ISymbol> storage, Action? spend)
    {
        return CaptureOwner == null && AnonymousFunctionCreation.StorageUnreadAfterExposure(
            Target, watched, storage, Compilation, spend, default);
    }

    // Shared capture-admission gate for delegate-creation and expression-tree
    // lowering. Sites differ only in their unread-write set and tail condition.
    // Evaluation order matches the previous per-site conditions exactly (spend
    // and cache effects included): default storage rejects first, then the
    // unread-after-exposure check for watched writes, then the scalar,
    // forgotten-cell, and unread-reference alternatives, with tail evaluated
    // only when every alternative fails.
    internal bool AdmitsCapturedStorageGate(ImmutableArray<ISymbol> storage, bool captures,
        ImmutableArray<ISymbol> mustBeUnread, Action? spend, Func<bool>? tail = null)
    {
        if (storage.IsDefault ||
            !mustBeUnread.IsEmpty && !StorageUnreadAfterExposure(mustBeUnread, storage, spend))
        { return false; }
        return !captures || AdmitsCapturedStorage(storage) || ForgetsCapturedReferences ||
            ReferenceStorageUnreadAfterExposure(storage, spend) || tail?.Invoke() == false;
    }

    internal static bool AdmitsCapturedStorage(ImmutableArray<ISymbol> storage)
    {
        return !storage.IsDefault && storage.All(static symbol => CSharpOperationSemantics.IsScalar(
            StorageType(symbol)));
    }

    internal bool TryTrackOpaqueLocalCaptures(ImmutableArray<ISymbol> captures)
    {
        if (_capturedValueStorage == null || !captures.All(symbol => Contains(_capturedValueStorage, symbol) ||
            AnonymousFunctionCreation.IsForgettableStruct(StorageType(symbol))))
        { return false; }

        // An opaque local can replace a captured struct or pass a callback that writes it later.
        // Invalidate the whole cell at calls, preserving independent value copies.
        _capturedValueStorage.UnionWith(captures);
        return true;
    }

    private bool HasCapturedValueStorage(ISymbol symbol)
    {
        return Contains(_capturedValueStorage, symbol) || CaptureOwner?.HasCapturedValueStorage(symbol) == true;
    }

    internal bool HasAnyForgottenCells =>
        !CaptureInputs.IsEmpty || _hasCapturedString || _capturedValueStorage is { Count: > 0 } ||
        _forgottenReferences is { Count: > 0 } || HasEscapedAddresses ||
        CaptureOwner?.HasAnyForgottenCells == true;

    internal bool OwnsParameter(IParameterSymbol parameter)
    { parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter)); return Parameters.Any(binding => SymbolEqualityComparer.Default.Equals(binding.Parameter, parameter)); }

    internal bool ReadsParameter(IParameterSymbol parameter)
    { parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter)); return OwnsParameter(parameter) || CaptureOwner?.ReadsParameter(parameter) == true; }

    internal bool HasParameterStorage(IParameterSymbol parameter)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        return OwnsParameter(parameter) || parameter.RefKind == RefKind.None &&
            CSharpOperationSemantics.IsScalar(parameter.Type) && CaptureOwner?.HasParameterStorage(parameter) == true;
    }

    // A lazily-created lookup table that has not been allocated yet contains
    // nothing; a hit returns the stored value even when it is default.
    private static bool TryGetStoredValue<TKey, TValue>(Dictionary<TKey, TValue>? values, TKey key, out TValue value)
        where TKey : notnull
    {
        if (values != null && values.TryGetValue(key, out var stored))
        {
            value = stored;
            return true;
        }
        value = default!;
        return false;
    }

    // Same stored-value lookup over the dictionary interface, for the
    // per-scan ImmutableDictionary builders that are not Dictionary<,>:
    // a miss (or a null table) still yields default and false.
    private static bool TryGetStoredValue<TKey, TValue>(IDictionary<TKey, TValue>? values, TKey key, out TValue value)
        where TKey : notnull
    {
        if (values != null && values.ContainsKey(key))
        {
            value = values[key];
            return true;
        }
        value = default!;
        return false;
    }

    // Entry/current/pre-state selection for one input binding; any state
    // other than Entry or PreState reads the current variable.
    private static IrVarId InputVariable(TotalInputBinding binding, TotalParameterState state)
    {
        return state switch
        {
            TotalParameterState.Entry => binding.Entry,
            TotalParameterState.PreState => binding.PreState,
            _ => binding.Current
        };
    }

    // Declared storage type of a local or parameter capture symbol. Symbols
    // of any other kind fail the parameter cast, as at the former call sites.
    private static ITypeSymbol StorageType(ISymbol symbol)
    { return symbol is ILocalSymbol local ? local.Type : ((IParameterSymbol)symbol).Type; }

    private TotalInputBinding FreshInputBinding(int ordinal, IrTypeId type)
    {
        return new(Factory.CreateVariable(EntryName(ordinal), type),
            Factory.CreateVariable(CurrentName(ordinal), type),
            Factory.CreateVariable(OldName(ordinal), type));
    }

    private TotalParameterBinding FreshParameterBinding(IParameterSymbol parameter, int ordinal, IrTypeId type)
    {
        var input = FreshInputBinding(ordinal, type);
        return new(parameter, input.Entry, input.Current, input.PreState);
    }

    // Rebuilds the parameter list through one projection; each caller keeps
    // its own match predicate and replacement, evaluation order unchanged.
    private void ReplaceParameters(Func<TotalParameterBinding, TotalParameterBinding> projection)
    { Parameters = [.. Parameters.Select(projection)]; }

    // Specification-call identity: the syntax node location a call was
    // excluded or assumed at, shared by the specification tables below.
    private static (SyntaxTree Tree, int Start, int Length) SyntaxKey(SyntaxNode syntax)
    { return (syntax.SyntaxTree, syntax.SpanStart, syntax.Span.Length); }

    internal IrVarId Variable(ISymbol symbol, TotalParameterState state = TotalParameterState.Current)
    {
        if (CaptureOwner is { } owner &&
            (symbol is IParameterSymbol captured && !OwnsParameter(captured) ||
             symbol is ILocalSymbol capturedLocal && !SymbolEqualityComparer.Default.Equals(capturedLocal.ContainingSymbol, Target)))
        { return owner.Variable(symbol); }
        if (symbol is IParameterSymbol parameter)
        {
            var binding = Parameters.Single(item => SymbolEqualityComparer.Default.Equals(item.Parameter, parameter));
            return InputVariable(binding.Input, state);
        }
        if (!TryGetStoredValue(_locals, symbol, out var variable))
        {
            var local = symbol as ILocalSymbol ?? throw new ArgumentException("Variable symbol must be a parameter or local.", nameof(symbol));
            var type = Type(TryGetStoredValue(_arrayReceivers, local, out var array) ? array : local.Type);
            variable = string.IsNullOrEmpty(local.Name) && local.IsImplicitlyDeclared
                ? Temporary(type) : Factory.CreateVariable(local.Name, type);
            (_locals ??= new Dictionary<ISymbol, IrVarId>(SymbolEqualityComparer.Default)).Add(symbol, variable);
            (_localOrder ??= []).Add(symbol);
        }
        return variable;
    }

    internal ImmutableArray<IrTerm> ConcatenationOperands(CaptureId capture)
    { return TryGetStoredValue(_concatenationOperands, capture, out var operands) ? operands : default; }

    internal void RecordConcatenationOperands(CaptureId capture, ImmutableArray<IrTerm> operands)
    {
        if (operands.IsDefault)
        { _concatenationOperands?.Remove(capture); }
        else
        { (_concatenationOperands ??= [])[capture] = operands; }
    }

    private HashSet<CaptureId>? _thisCaptures;
    internal void RecordThisCapture(CaptureId capture)
    { (_thisCaptures ??= []).Add(capture); }
    internal bool IsThisCapture(CaptureId capture)
    { return Contains(_thisCaptures, capture); }

    internal void RecordFieldCapture(CaptureId capture, IFieldReferenceOperation field)
    { field = RepositoryParameterGuard.NotNull(field, nameof(field)); RecordCaptureStore(capture, field); }
    internal IFieldReferenceOperation? CapturedField(IOperation operation)
    { return CapturedStore<IFieldReferenceOperation>(operation); }

    // Symbol-valued capture store, deliberately separate from _capturedStores:
    // values are storage symbols resolved through Variable(), not operations.
    private Dictionary<CaptureId, ISymbol>? _storageCaptures;
    internal void RecordStorageCapture(CaptureId capture, ISymbol variable)
    { variable = RepositoryParameterGuard.NotNull(variable, nameof(variable)); (_storageCaptures ??= [])[capture] = variable; }
    internal IrVarId? CapturedStorage(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation is IFlowCaptureReferenceOperation reference && TryGetStoredValue(_storageCaptures, reference.Id, out var variable)
            ? Variable(variable) : null;
    }

    internal ISymbol? StorageCaptureSymbol(CaptureId capture)
    { return TryGetStoredValue(_storageCaptures, capture, out var variable) ? variable : null; }

    internal IParameterSymbol? CapturedRefStructReceiver(IOperation? instance)
    {
        // A later argument can branch after Roslyn has captured the receiver's address.
        // Only a single, unscoped root ref slot can be recovered from that capture.
        if (instance is not IFlowCaptureReferenceOperation { IsInitialization: false, Parent: IInvocationOperation call } capture ||
            !ReferenceEquals(call.Instance, capture) ||
            call.TargetMethod is not
            {
                MethodKind: MethodKind.Ordinary, IsStatic: false, ReturnsByRef: false, ReturnsByRefReadonly: false
            } method ||
            !method.ReturnsVoid && !CSharpOperationSemantics.IsScalar(method.ReturnType) &&
                !CSharpOperationSemantics.IsReferenceDomain(method.ReturnType) ||
            method.Parameters.Any(static p => p.RefKind != RefKind.None || p.Type.IsRefLikeType ||
                CSharpOperationSemantics.IsPointerType(p.Type) || p.Type is ITypeParameterSymbol { AllowsRefLikeType: true }) ||
            StorageCaptureSymbol(capture.Id) is not IParameterSymbol
                { RefKind: RefKind.Ref, ScopedKind: ScopedKind.None, Type.IsRefLikeType: true } parameter ||
            !SymbolEqualityComparer.Default.Equals(parameter.Type, method.ContainingType) || !IsWritableRootReference(parameter))
        { return null; }
        return parameter;
    }

    private Dictionary<CaptureId, (IOperation Value, bool FromEnd)>? _stringSliceCaptures;

    internal void TrackStringSliceCaptures(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        var flow = FactsOf(graph).Flow;
        Dictionary<CaptureId, IFlowCaptureOperation?>? definitions = null;
        foreach (var operation in flow)
        {
            // IsBoundFrameworkType anchors OriginalDefinition to the
            // compilation's bound System.Index, subsuming any leaf-name check.
            if (operation is not IFlowCaptureOperation capture ||
                !CSharpOperationSemantics.IsBoundFrameworkType(capture.Value.Type, "System.Index", Compilation))
            { continue; }
            definitions ??= [];
            definitions[capture.Id] = TryGetStoredValue(definitions, capture.Id, out _) ? null : capture;
        }
        if (definitions == null)
        { return; }

        foreach (var operation in flow)
        {
            if (operation is not IFlowCaptureReferenceOperation reference ||
                !TryGetStoredValue(definitions, reference.Id, out var definition) || definition == null)
            { continue; }
            if (reference.Parent is IRangeOperation { Parent: IImplicitIndexerReferenceOperation { Instance.Type.SpecialType: SpecialType.System_String } } range &&
                (range.LeftOperand == reference || range.RightOperand == reference) &&
                definition.Value.Syntax.SyntaxTree == reference.Syntax.SyntaxTree &&
                definition.Value.Syntax.Span == reference.Syntax.Span &&
                definition.Value is not IConversionOperation { IsImplicit: false } &&
                RoslynTotalExpressionLowerer.SliceBound(definition.Value) is { } bound)
            { (_stringSliceCaptures ??= [])[reference.Id] = bound; }
            else
            {
                definitions[reference.Id] = null;
                _stringSliceCaptures?.Remove(reference.Id);
            }
        }
    }

    internal (IOperation Value, bool FromEnd)? StringSliceCapture(CaptureId capture)
    {
        return TryGetStoredValue(_stringSliceCaptures, capture, out var bound) ? bound : null;
    }

    internal IrVarId Capture(CaptureId capture, ITypeSymbol? type)
    {
        if (!TryGetStoredValue(_captures, capture, out var variable))
        {
            variable = Temporary(Type(StringSliceCapture(capture)?.Value.Type ??
                (TryGetStoredValue(_arrayCaptures, capture, out var array) ? array : type)));
            (_captures ??= []).Add(capture, variable);
        }
        return variable;
    }

    internal IrVarId Temporary(IrTypeId type, string? ownedName = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        var ordinal = _temporary++;
        return Factory.CreateVariable(ownedName ?? TemporaryName(ordinal), type);
    }

    private static string TemporaryName(int ordinal)
    {
        if ((uint)ordinal < (uint)s_temporaryNames.Length)
        {
            return Volatile.Read(ref s_temporaryNames[ordinal]) ??
                PopulateTemporaryName(ordinal);
        }
        return "temp:" + ordinal.ToString(CultureInfo.InvariantCulture);
    }

    private static string PopulateTemporaryName(int ordinal)
    {
        var name = "temp:" + ordinal.ToString(CultureInfo.InvariantCulture);
        Volatile.Write(ref s_temporaryNames[ordinal], name);
        return name;
    }

    // Every site below is the same formulation: a description plus the
    // source span of the syntax it was derived from. The string form wraps
    // the text in a label exactly as the factory's string overload did.
    private OperationId CreateSite(IrOperationLabel description, SyntaxNode syntax)
    { return Factory.CreateOperation(description, Span(syntax)); }

    private OperationId CreateSite(string description, SyntaxNode syntax)
    { return CreateSite(new IrOperationLabel(description), syntax); }

    internal OperationId Site(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        var syntax = operation.Syntax;
        return CreateSite(IrOperationSites.At(operation.Kind.ToString(), syntax.SpanStart), syntax);
    }

    internal Compilation? Compilation { get; set; }

    internal OperationId FreshWriteSite(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return CreateSite(IrWriteSites.Fresh(operation.Syntax.SpanStart), operation.Syntax);
    }

    internal OperationId ConstructorWriteSite(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return CreateSite(IrWriteSites.ConstructorReceiver(operation.Syntax.SpanStart), operation.Syntax);
    }

    internal OperationId StructUpdateSite(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return CreateSite(IrOperationSites.StructUpdate(operation.Syntax.SpanStart), operation.Syntax);
    }

    internal OperationId StaticDelegateAllocationSite(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return CreateSite(IrStaticDelegateAllocationSite.Description, operation.Syntax);
    }

    internal OperationId InstanceDelegateAllocationSite(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return CreateSite(IrDelegateCaptureSite.Description, operation.Syntax);
    }

    internal OperationId InitializedStaticSite(IOperation operation, int index)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return CreateSite(IrOperationSites.InitializedStatic(operation.Syntax.SpanStart, index), operation.Syntax);
    }

    internal OperationId ImmutableStaticReadSite(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return CreateSite(IrOperationSites.ImmutableStaticRead(operation.Syntax.SpanStart), operation.Syntax);
    }

    internal OperationId StateReadSite(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return CreateSite(IrOperationSites.StateRead(operation.Syntax.SpanStart), operation.Syntax);
    }

    internal OperationId StaticReadSite(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return CreateSite(IrOperationSites.StaticFieldRead(operation.Syntax.SpanStart), operation.Syntax);
    }

    internal OperationId CapturedFieldReadSite(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return CreateSite(IrOperationSites.FieldRead(operation.Syntax.SpanStart), operation.Syntax);
    }

    internal OperationId SyntaxSite(OperationKind kind, SyntaxNode syntax)
    {
        syntax = RepositoryParameterGuard.NotNull(syntax, nameof(syntax));
        return CreateSite(IrOperationSites.At(kind.ToString(), syntax.SpanStart), syntax);
    }

    internal OperationId AttributeSite(SyntaxNode syntax)
    {
        syntax = RepositoryParameterGuard.NotNull(syntax, nameof(syntax));
        return CreateSite("closed-attribute", syntax);
    }

    internal OperationId ThrowSite(IOperation thrown, INamedTypeSymbol type, bool exact)
    {
        thrown = RepositoryParameterGuard.NotNull(thrown, nameof(thrown));
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        var hierarchy = ImmutableArray.CreateBuilder<string>();
        for (var current = type; current != null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        { hierarchy.Add(CompilerIdentityBridge.CreateTypeDisplay(current)); }
        return CreateSite(IrOperationSites.ExplicitThrow(hierarchy.ToImmutable(), exact), thrown.Syntax);
    }

    internal OperationId OpaqueCallSite(IOperation call, IrOpaqueCallEffects effects, string member, bool inductiveRoot = false)
    {
        call = RepositoryParameterGuard.NotNull(call, nameof(call));
        member = RepositoryParameterGuard.NotNull(member, nameof(member));
        RepositoryParameterGuard.ThrowIfInvalid(inductiveRoot && effects != IrOpaqueCallEffects.All, nameof(effects));
        return CreateSite(inductiveRoot ? IrOpaqueCallSite.InductiveRootCall(member) : IrOpaqueCallSite.Label(effects, member),
            call.Syntax);
    }

    private IrSourceSpan Span(SyntaxNode syntax)
    {
        var span = syntax.Span;
        var position = syntax.SyntaxTree.GetLineSpan(span).StartLinePosition;
        return new(_document(syntax.SyntaxTree), span.Start, span.Length,
            position.Line + 1, position.Character + 1);
    }

    internal void ExcludeSpecificationCall(IInvocationOperation invocation)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        var syntax = invocation.Syntax;
        var key = SyntaxKey(syntax);
        if ((_specificationCalls ??= []).Add(key))
        {
            _exactSpecificationContinuations?.Clear();
        }
    }

    internal void RestoreSpecificationCall(IInvocationOperation invocation)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        var syntax = invocation.Syntax;
        var key = SyntaxKey(syntax);
        if (_specificationCalls != null && _specificationCalls.Remove(key))
        {
            _exactSpecificationContinuations?.Clear();
        }
    }

    internal readonly struct ExactSpecificationContinuation
    {
        internal ExactSpecificationContinuation(BasicBlock continuation, int traversalWork)
        {
            continuation = RepositoryParameterGuard.NotNull(continuation, nameof(continuation));
            Continuation = continuation;
            TraversalWork = traversalWork;
        }

        internal BasicBlock Continuation { get; }
        internal int TraversalWork { get; }
    }

    internal bool TryGetExactSpecificationContinuation(ControlFlowGraph graph, Compilation? compilation,
        BasicBlock source, out ExactSpecificationContinuation continuation)
    {
        source = RepositoryParameterGuard.NotNull(source, nameof(source));
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        if (!ReferenceEquals(_exactSpecificationGraph, graph) ||
            !ReferenceEquals(_exactSpecificationCompilation, compilation))
        {
            _exactSpecificationContinuations?.Clear();
            _exactSpecificationGraph = graph;
            _exactSpecificationCompilation = compilation;
        }
        return TryGetStoredValue(_exactSpecificationContinuations, source, out continuation);
    }

    internal void CacheExactSpecificationContinuation(ControlFlowGraph graph, Compilation? compilation,
        BasicBlock source, ExactSpecificationContinuation continuation)
    {
        RepositoryParameterGuard.RequireInitialized(continuation.Continuation is null, nameof(continuation), "A continuation is required.");
        source = RepositoryParameterGuard.NotNull(source, nameof(source));
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        if (ReferenceEquals(_exactSpecificationGraph, graph) &&
            ReferenceEquals(_exactSpecificationCompilation, compilation))
        { (_exactSpecificationContinuations ??= [])[source] = continuation; }
    }

    internal ImmutableArray<(IrTerm Condition, OperationId Site)> EntrySpecificationAssumptions =>
        _entryAssumptions == null || _entryAssumptions.Count == 0 ? [] : [.. _entryAssumptions];

    internal bool HasSpecificationCalls => _specificationCalls is { Count: > 0 };

    internal bool HasSpecifications
    {
        get { return _specificationCalls is { Count: > 0 } || _assumptions is { Count: > 0 } || _entryAssumptions is { Count: > 0 }; }
    }

    internal void RegisterSpecificationAssumption(IInvocationOperation invocation, IrTerm condition, OperationId site, bool atEntry = false)
    {
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        condition = RepositoryParameterGuard.NotNull(condition, nameof(condition));
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        if (atEntry)
        {
            (_entryAssumptions ??= []).Add((condition, site));
            return;
        }
        var syntax = invocation.Syntax;
        (_assumptions ??= []).Add(SyntaxKey(syntax), (condition, site));
    }

    internal void DiscardSpecificationAssumptions()
    {
        _assumptions?.Clear();
        _entryAssumptions?.Clear();
    }

    internal bool TryGetSpecificationAssumption(IOperation operation, out IrTerm condition, out OperationId site)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        if (_assumptions is { Count: > 0 })
        {
            var syntax = (operation is IExpressionStatementOperation statement ? statement.Operation : operation).Syntax;
            if (TryGetStoredValue(_assumptions, SyntaxKey(syntax), out var assumption))
            {
                condition = assumption.Condition;
                site = assumption.Site;
                return true;
            }
        }
        condition = null!;
        site = default;
        return false;
    }

    internal bool IsExcludedSpecificationCall(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return IsExcludedSpecificationSyntax(operation.Syntax);
    }

    internal bool IsExcludedSpecificationSyntax(SyntaxNode syntax)
    {
        syntax = RepositoryParameterGuard.NotNull(syntax, nameof(syntax));
        return Contains(_specificationCalls, SyntaxKey(syntax));
    }
    internal bool IsSpecificationOperation(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        if (_specificationCalls == null || _specificationCalls.Count == 0)
        { return false; }
        var syntax = operation.Syntax;
        foreach (var call in _specificationCalls)
        {
            if (call.Tree == syntax.SyntaxTree &&
                call.Start <= syntax.SpanStart && syntax.Span.End <= call.Start + call.Length)
            { return true; }
        }
        return false;
    }

    internal ImmutableArray<FrontendVariableBinding> Variables
    {
        get
        {
            var localCount = _localOrder?.Count ?? 0;
            var total = Parameters.Length + localCount;
            if (total == 0)
            { return []; }
            var builder = ImmutableArray.CreateBuilder<FrontendVariableBinding>(total);
            for (var index = 0; index < Parameters.Length; index++)
            {
                var binding = Parameters[index];
                builder.Add(new FrontendVariableBinding(binding.Parameter, binding.Current));
            }
            if (_localOrder != null && _locals != null)
            {
                for (var index = 0; index < _localOrder.Count; index++)
                {
                    var symbol = _localOrder[index];
                    builder.Add(new FrontendVariableBinding(symbol, _locals[symbol]));
                }
            }
            return builder.MoveToImmutable();
        }
    }

    internal ImmutableArray<IrVarId> Captures =>
        _captures == null || _captures.Count == 0
            ? []
            : [.. _captures.Values.OrderBy(value => value.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(value)) : value.Value)];
}
