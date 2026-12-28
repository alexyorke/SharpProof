using System.Collections.Concurrent;

namespace SharpProof.Frontend;

// A callable input: its value on entry, its current storage and its Old
// snapshot.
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

// A Requires clause another project of the same build exported for a callee
// in its assembly. The clause site has no span in this compilation; the
// origin, owned by the compiler artifact, names the export and the clause.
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

// A caller-declared row checks a clause the calling project declared for a
// callee in another assembly, through a companion.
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

internal sealed class GuardedExpression(IrTerm value, IrTerm safeCondition, FrontendSubsetClassification classification /* SPINT001: all values valid - every classification, including default Exact, is valid */)
{
    public IrTerm Value { get; } = (value ?? throw new System.ArgumentNullException(nameof(value)));
    public IrTerm SafeCondition { get; } = (safeCondition ?? throw new System.ArgumentNullException(nameof(safeCondition)));
    public FrontendSubsetClassification Classification { get; } = classification;
}

// One callable context is shared by its body and clauses. Entry values are
// immutable inputs; current parameter storage and Old snapshots remain distinct.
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
    // Array symbol reconstruction does not admit a frame for semantic lowering.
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
    { return (uint)ordinal < (uint)s_entryNames.Length ? s_entryNames[ordinal] : "entry:" + ordinal.ToString(CultureInfo.InvariantCulture); }

    private static string CurrentName(int ordinal)
    { return (uint)ordinal < (uint)s_currentNames.Length ? s_currentNames[ordinal] : "current:" + ordinal.ToString(CultureInfo.InvariantCulture); }

    private static string OldName(int ordinal)
    { return (uint)ordinal < (uint)s_oldNames.Length ? s_oldNames[ordinal] : "old:" + ordinal.ToString(CultureInfo.InvariantCulture); }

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
                bindings.Add(new TotalParameterBinding(parameter,
                    factory.CreateVariable(EntryName(parameter.Ordinal), type),
                    factory.CreateVariable(CurrentName(parameter.Ordinal), type),
                    factory.CreateVariable(OldName(parameter.Ordinal), type)));
            }
            Parameters = bindings.MoveToImmutable();
        }
        // The worker's result slot can hold an object reference but only one
        // sequence dimension. A jagged async result crosses this boundary as
        // the same object, after evaluating its operand in its original type.
        Result = ReturnedType(target) is { } returned
            ? factory.CreateVariable("result", returned.TypeKind == TypeKind.Dynamic ||
                target.IsAsync && CSharpOperationSemantics.IsJaggedVector(returned) ? factory.ObjectType : _types.GetTypeId(returned))
            : null;
    }

    // An async root (AdmitsAsync), or the frame of an async callee whose call
    // is the operand of an await (AwaitsAsync), may be lowered when
    // the builder and return type are admitted; see RoslynTotalProgramLowerer.Async.cs.
    internal bool AdmitsAsync { get; init; }
    // An anonymous function lowered on its own captures nothing, which
    // SourceBodyGraphs.CreateGraph checks, so it binds as a static one does.
    internal bool AdmitsAnonymousFunction { get; init; }
    // Only the developer census lowers a finalizer body. It checks the base
    // finalizer chain before admitting this context.
    internal bool AdmitsDestructor { get; init; }
    // A checked call needs the accessor's contract, not a separately lowered
    // event body. Only the callee precondition check enables this signature.
    internal bool BindsEventAccessorContract { get; set; }
    internal bool AwaitsAsync { get; set; }
    // The frame of an async callee whose call is not awaited: its task is
    // stored, returned or passed on, so its exceptions fault that task.
    internal bool DetachesAsync { get; set; }

    // Only for checking that an async void, async iterator or ValueTask
    // call has no entry clauses. Its body supplies no facts here.
    internal bool BindsOpaqueAsyncCall { get; set; }

    // The async methods whose body can be lowered as written: one returning
    // Task, Task<T>, ValueTask or ValueTask<T> through the default builder
    // of that type. A root can also use the framework's pooling ValueTask
    // builder. A modeled struct's async method runs on the
    // state machine's copy of `this`. An async iterator returns neither task type.
    internal static bool IsAdmittedAsync(IMethodSymbol method, bool allowRootBuilders = false)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        // A void root's body can be checked with opaque synchronization-context
        // callbacks. Its caller cannot wait for completion, so it is never inlined.
        var ordinaryReceiver = method.IsStatic || method.ContainingType.IsReferenceType;
        return method.IsAsync && (!HasMethodBuilder(method) || allowRootBuilders && HasPoolingValueTaskBuilder(method)) && (method.ReturnsVoid
            ? ordinaryReceiver && allowRootBuilders && HasDefaultAsyncVoidBuilder(method)
            : AsyncResultKind(method.ReturnType) != AsyncReturnKind.None && (ordinaryReceiver ||
                method.MethodKind == MethodKind.Ordinary && CSharpOperationSemantics.IsModeledStruct(method.ContainingType)));
    }

    // A pooling builder may reuse a state machine box. The root still runs
    // the same body and records a possible allocation. Only a root can use
    // this rule, since a caller could observe or consume the pooled task.
    internal static bool HasPoolingValueTaskBuilder(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        if (method.MethodKind != MethodKind.Ordinary ||
            method.ReturnType is not INamedTypeSymbol { Name: "ValueTask", TypeKind: TypeKind.Struct, ContainingAssembly: { } core } task ||
            !SymbolEqualityComparer.Default.Equals(core, core.GetTypeByMetadataName("System.Object")?.ContainingAssembly))
        { return false; }
        AttributeData? selected = null;
        foreach (var candidate in method.GetAttributes())
        {
            if (!IsMethodBuilderAttribute(candidate))
            { continue; }
            if (selected != null)
            { return false; }
            selected = candidate;
        }
        if (selected is not { AttributeClass: { } attribute, ConstructorArguments.Length: 1 } ||
            selected.ConstructorArguments[0].Value is not INamedTypeSymbol builder)
        { return false; }
        const string prefix = "System.Runtime.CompilerServices.";
        var builderName = prefix + "PoolingAsyncValueTaskMethodBuilder" + (task.Arity == 1 ? "`1" : "");
        return SymbolEqualityComparer.Default.Equals(attribute, core.GetTypeByMetadataName(prefix + "AsyncMethodBuilderAttribute")) &&
            SymbolEqualityComparer.Default.Equals(builder.OriginalDefinition, core.GetTypeByMetadataName(builderName)) &&
            (task.Arity == 0 || builder.IsUnboundGenericType);
    }

    private static bool HasDefaultAsyncVoidBuilder(IMethodSymbol method)
    {
        const string builderName = "System.Runtime.CompilerServices.AsyncVoidMethodBuilder";
        return method.ReturnsVoid &&
            method.MethodKind is MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation or MethodKind.LocalFunction or MethodKind.AnonymousFunction &&
            method.ReturnType.ContainingAssembly?.GetTypeByMetadataName(builderName) is { } coreBuilder &&
            method.ContainingAssembly.GetTypeByMetadataName(builderName) == null &&
            !method.ContainingModule.ReferencedAssemblySymbols.Any(assembly =>
                assembly.GetTypeByMetadataName(builderName) is { } builder && !SymbolEqualityComparer.Default.Equals(builder, coreBuilder));
    }

    // An async iterator, `async IAsyncEnumerable<T>` or `async IAsyncEnumerator<T>` with a `yield` in its own body. Calling one
    // runs none of the body, as for an iterator: the call only creates the compiler's object, which holds the receiver and the
    // arguments, and returns it. The body runs as the result is enumerated, through later calls on that object. So it needs no
    // builder, no await and no admitted async receiver; it is the creation alone that is lowered.
    internal static bool IsAsyncIterator(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return method.IsAsync && method.ReturnType is INamedTypeSymbol
        {
            Name: "IAsyncEnumerable" or "IAsyncEnumerator", Arity: 1, TypeKind: TypeKind.Interface, DeclaringSyntaxReferences.IsEmpty: true,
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
        return attribute.AttributeClass is
        {
            Name: "AsyncMethodBuilderAttribute",
            ContainingNamespace: { Name: "CompilerServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } }
        };
    }

    private enum AsyncReturnKind { None, Completion, Value }

    // Early .NET Standard targets get Task and Task<T> from the signed
    // System.Threading.Tasks reference assembly, separate from System.Object.
    // Task, Task<T>, ValueTask or ValueTask<T> of the core library, or the ValueTask types of the extensions package that an
    // older target takes in their place. Its `ValueTask` is the same struct, awaited through the same awaiter and built by the
    // same default builder, so an `async` method returning one is lowered as one returning the core library's.
    internal static bool IsTaskType(ITypeSymbol type)
    { return AsyncResultKind(RepositoryParameterGuard.NotNull(type, nameof(type))) != AsyncReturnKind.None; }

    private static AsyncReturnKind AsyncResultKind(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        if (type is not INamedTypeSymbol { ContainingNamespace: { Name: "Tasks", ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } } named ||
            named.ContainingType != null || named.Name is not ("Task" or "ValueTask") || !named.DeclaringSyntaxReferences.IsEmpty ||
            named.ContainingAssembly is not { } assembly ||
            !(SymbolEqualityComparer.Default.Equals(assembly, assembly.GetTypeByMetadataName("System.Object")?.ContainingAssembly) ||
                CSharpOperationSemantics.IsFrameworkTaskFacade(named) ||
                named.Name == "ValueTask" && TotalSourceCallSession.IsExtensionsValueTask(named)))
        { return AsyncReturnKind.None; }
        return named.Arity switch { 0 => AsyncReturnKind.Completion, 1 => AsyncReturnKind.Value, _ => AsyncReturnKind.None };
    }

    // The type a `return` statement of the body converts its value to: the
    // declared return type, or for an async method the task's result type,
    // which `return` of an async body supplies. Null when a `return` carries
    // no value.
    internal static ITypeSymbol? ReturnedType(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        if (method.IsAsync && AsyncResultKind(method.ReturnType) is var kind && kind != AsyncReturnKind.None)
        { return kind == AsyncReturnKind.Value ? ((INamedTypeSymbol)method.ReturnType).TypeArguments[0] : null; }
        return method.ReturnsVoid ? null : method.ReturnType;
    }

    internal ITypeSymbol? ReturnedType()
    { return ReturnedType(Target); }

    public IrFactory Factory { get; }
    public IMethodSymbol Target { get; }
    internal bool CaptureShadowCallAncestry { get; init; }
    // Records the inlined frames each call precondition sits in, without the
    // shadow lowering of dead code.
    internal bool CaptureCallFrames { get; init; }
    internal bool CaptureResourceLoopEntries { get; init; }
    // The verifier replays a counterexample before it reports one, so it may
    // lower a call into a type with an explicit static constructor as an
    // unknown call. The analyzer reports violations without a replay, and that
    // constructor may throw, so it keeps refusing such a call.
    internal bool AdmitsUnknownInitializerCalls { get; init; }
    // Whether this frame entered an instance member of a beforefieldinit type
    // without proving its type initializer free, so static members of its own
    // type must still verify type initialization.
    internal bool UncheckedTypeInitialization { get; set; }
    // Opt-in prototype (docs/design/lowering-core.md): one lowering, in which
    // each inlined call fails alone and becomes an unknown call.
    internal object Origin { get; } = new();
    internal TotalLoweringContext CreateFrame(IMethodSymbol target)
    {
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
        return new(Factory, target, _document, 0, allowGenericContainer: true, callerTypes: _types)
        {
            _sourceTypeCompilation = Compilation ?? _sourceTypeCompilation,
            CaptureCallFrames = CaptureCallFrames,
            // A static local function still sees its enclosing type arguments.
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

    // `this` of a class instance member, once modeled, is a trailing input
    // whose fields are read and stored like those of any other object. An
    // inlined callee's receiver is assigned by its caller.
    internal TotalInputBinding? Receiver { get; private set; }

    internal void ModelReceiver()
    {
        if (Receiver != null || Target.IsStatic || RoslynVersionCompatibility.IsExtension(Target.ContainingType) ||
            !Target.ContainingType.IsReferenceType && !CSharpOperationSemantics.IsModeledStruct(Target.ContainingType))
        { return; }
        var ordinal = Parameters.Length;
        var type = Type(Target.ContainingType);
        Receiver = new(Factory.CreateVariable(EntryName(ordinal), type), Factory.CreateVariable(CurrentName(ordinal), type),
            Factory.CreateVariable(OldName(ordinal), type));
    }

    // The receiver an instance member of a C# 14 extension block declares:
    // `extension(Box b) { int Get() => b.N; }`. It is a by-value parameter of
    // the block, not `this`, so it may be null. A type parameter of the block
    // is opaque, as one of a generic method is.
    internal static IParameterSymbol? ExtensionReceiver(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return method is { IsStatic: false, MethodKind: MethodKind.Ordinary, ContainingType: { } owner } &&
            RoslynVersionCompatibility.IsExtension(owner) &&
            RoslynVersionCompatibility.ExtensionParameter(owner) is { RefKind: RefKind.None, Type.IsRefLikeType: false } receiver
            ? receiver : null;
    }

    // Binds that receiver as one more input, after the method's own
    // parameters, and not as the trailing `this` receiver: the worker assumes
    // `this` is not null, which a call to an extension member does not
    // guarantee. A caller expands an extension member only as a contract, so
    // only a member lowered as a root takes this input.
    internal void ModelExtensionReceiver()
    {
        if (ExtensionReceiver(Target) is not { } receiver || OwnsParameter(receiver))
        { return; }
        var ordinal = Parameters.Length;
        var type = _types.GetTypeId(receiver.Type);
        Parameters = Parameters.Add(new TotalParameterBinding(receiver, Factory.CreateVariable(EntryName(ordinal), type),
            Factory.CreateVariable(CurrentName(ordinal), type), Factory.CreateVariable(OldName(ordinal), type)));
    }

    internal IrTerm? ReceiverValue(TotalParameterState state = TotalParameterState.Current)
    {
        return Receiver == null ? null : Factory.Variable(state switch
        {
            TotalParameterState.Entry => Receiver.Entry,
            TotalParameterState.PreState => Receiver.PreState,
            _ => Receiver.Current
        });
    }

    // A constructor's `this` stays a receiver only: once it escapes, its
    // earlier field writes are no longer those of an unobserved object.
    internal IrTerm? ThisValue(TotalParameterState state = TotalParameterState.Current)
    { return Target.MethodKind == MethodKind.Constructor ? null : ReceiverValue(state); }

    // A frame whose `this` is a struct value no other code can
    // reach: its caller passed a copy, or one of its own variables, which it
    // assigns the frame's final `this` to on normal return. Elsewhere `this`
    // of a struct member is the caller's storage, which may be a field or an
    // element that other code can write. An async state machine always owns
    // its receiver copy, even when the method is lowered as a root.
    private bool _copiesReceiver;
    internal bool CopiesReceiver
    {
        get => _copiesReceiver || Receiver != null && Target.IsAsync && Target.ContainingType.TypeKind == TypeKind.Struct;
        set => _copiesReceiver = value;
    }

    // Whether a store into `this`, or a mutating call on it, changes only
    // the frame's receiver variable. A readonly member cannot change `this`,
    // and a constructor builds the object its caller already holds.
    internal bool MutatesOwnReceiver => CopiesReceiver && Receiver != null && !Target.IsStatic && !Target.IsReadOnly &&
        Target.MethodKind != MethodKind.Constructor && CSharpOperationSemantics.IsMutableModeledStruct(Target.ContainingType);

    // Only a standalone audit of a local function needs captured cells as
    // inputs. A direct call already has its owner's live variables.
    private ImmutableArray<TotalInputBinding> _auditCaptureInputs = [];

    internal void ModelAuditCaptures(IMethodSymbol owner, ImmutableArray<ISymbol> captures)
    {
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        RepositoryParameterGuard.ThrowIfInvalid(captures.IsDefaultOrEmpty, nameof(captures));
        var frame = new TotalLoweringContext(Factory, owner, _document);
        var inputs = ImmutableArray.CreateBuilder<TotalInputBinding>(captures.Length);
        foreach (var capture in captures)
        {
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
        CaptureOwner = frame;
        _auditCaptureInputs = inputs.MoveToImmutable();
    }

    internal ImmutableArray<TotalInputBinding> Inputs
    {
        get
        {
            var count = Parameters.Length + (Receiver == null ? 0 : 1) + _auditCaptureInputs.Length;
            if (count == 0)
            { return []; }
            var inputs = ImmutableArray.CreateBuilder<TotalInputBinding>(count);
            for (var index = 0; index < Parameters.Length; index++)
            { inputs.Add(Parameters[index].Input); }
            if (Receiver != null)
            { inputs.Add(Receiver); }
            inputs.AddRange(_auditCaptureInputs);
            return inputs.MoveToImmutable();
        }
    }
    internal ImmutableArray<TotalMetadataPrecondition> MetadataCallPreconditions { get; set; } = [];
    internal ImmutableArray<TotalSourcePrecondition> SourceCallPreconditions { get; set; } = [];
    // Developer evidence: told of each operation this frame's body
    // approximates, innermost first, so a census can name the operand an
    // abstention stands for rather than the statement that records it.
    // Inlined frames have their own contexts and report nothing here.
    internal Action<IOperation>? ApproximationObserver { get; init; }
    // The census can still name a real blocker when construction later
    // runs out of work. Only an attempt with all features enabled reports it.
    internal Action<FrontendProgramAbstention>? FirstAbstentionObserver { get; init; }
    internal ImmutableArray<TotalExportedPrecondition> ExportedCallPreconditions { get; set; } = [];
    public IrVarId? Result { get; private set; }
    // The program's initialization reads Entry, so concrete replay must bind
    // these identities themselves before executing the first instruction.
    public ImmutableArray<IrVarId> EntryVariables => [.. Inputs.Select(binding => binding.Entry)];

    // A virtual or overriding body is lowered as written; callers dispatching
    // to it are a separate concern, so only a body-free method is excluded.
    internal bool HasScalarSignature => (Target.IsStatic || AdmitsAnonymousFunction && Target.MethodKind == MethodKind.AnonymousFunction ||
        AdmitsDestructor && Target.MethodKind == MethodKind.Destructor ||
        BindsEventAccessorContract && Target.MethodKind is MethodKind.EventAdd or MethodKind.EventRemove ||
        Target.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet or
        MethodKind.PropertySet or MethodKind.Constructor or MethodKind.LocalFunction or MethodKind.ExplicitInterfaceImplementation &&
        !Target.IsAbstract) &&
        (!Target.IsAsync || IsAsyncIterator(Target) || BindsOpaqueAsyncCall ||
            (AdmitsAsync || AwaitsAsync || DetachesAsync) && IsAdmittedAsync(Target, allowRootBuilders: AdmitsAsync)) &&
        (Target.Arity == 0 && (!Target.ContainingType.IsGenericType || _allowGenericContainer) ||
            SymbolEqualityComparer.Default.Equals(Target, Target.OriginalDefinition)) &&
        Target.PartialImplementationPart == null &&
        (ProjectsReadOnlyFieldAddress || CopiesReferenceResult || !Target.ReturnsByRef && !Target.ReturnsByRefReadonly) &&
        Parameters.All(binding => (binding.Parameter.RefKind == RefKind.None || IsReadOnlyReference(binding.Parameter) ||
                ForgetsReferenceOutputs && binding.Parameter.RefKind == RefKind.In ||
                WritesBackReferences && binding.Parameter.RefKind is RefKind.Ref or RefKind.Out &&
                    (ForgetsReferenceOutputs || CSharpOperationSemantics.IsScalar(binding.Parameter.Type) ||
                        CSharpOperationSemantics.IsReferenceDomain(binding.Parameter.Type)) ||
                AdmitsOutParameters && binding.Parameter.RefKind == RefKind.Out && CSharpOperationSemantics.IsScalar(binding.Parameter.Type) &&
                    Parameters.Count(other => other.Parameter.RefKind != RefKind.None) == 1 ||
                IsCallerStorageReference(binding.Parameter)) &&
            (CSharpOperationSemantics.IsValueDomain(binding.Parameter.Type) ||
                CSharpOperationSemantics.IsJaggedArrayInput(binding.Parameter) ||
                binding.Parameter is { RefKind: RefKind.None, Type.TypeKind: TypeKind.Dynamic } &&
                    (UsesCallSiteArguments || Target is { MethodKind: MethodKind.Ordinary, IsAsync: false }) ||
                UsesCallSiteArguments && binding.Parameter is { RefKind: RefKind.None, Type: IArrayTypeSymbol, HasExplicitDefaultValue: true, ExplicitDefaultValue: null })) &&
        (ReturnsDynamicReference || ReturnedType() is not { } returned || CSharpOperationSemantics.IsValueDomain(returned) ||
            IsAsyncJaggedResult(returned) || CSharpOperationSemantics.HasFreshJaggedReturn(Target));

    // A root can carry the outer reference of a jagged result across the
    // task boundary. This grants no access to either array's elements.
    internal bool IsAsyncJaggedResult(ITypeSymbol? type)
    {
        return AdmitsAsync && Target is { IsAsync: true, MethodKind: MethodKind.Ordinary } &&
            CSharpOperationSemantics.IsJaggedVector(type) && SymbolEqualityComparer.Default.Equals(type, ReturnedType());
    }

    // A dynamic result carries an object reference. In an async root this
    // is the body result, not the task. Awaited callers keep their own
    // admission rules, and no dynamic dispatch is modeled here.
    internal bool ReturnsDynamicReference => Target is
    {
        MethodKind: MethodKind.Ordinary or MethodKind.PropertyGet,
        ReturnsByRef: false, ReturnsByRefReadonly: false
    } && (!Target.IsAsync || AdmitsAsync) && ReturnedType()?.TypeKind == TypeKind.Dynamic;

    // A completion-only Task method can also hold an object in a dynamic
    // local before dispatch. This grants no other dynamic operations.
    internal bool AdmitsDynamicCommand => Target is
    {
        IsAsync: true, MethodKind: MethodKind.Ordinary, ReturnType: INamedTypeSymbol { Name: "Task", Arity: 0 } task
    } && IsTaskType(task);

    internal bool UsesAsyncDynamicStorage => Target.IsAsync && ReturnsDynamicReference || AdmitsDynamicCommand;

    // A root callable verified for its postconditions, and its companion's
    // contract frame, admit a scalar out parameter. It is an ordinary
    // variable whose entry value C# never reads; Ensures names its final
    // value through Contract.ValueAtReturn. The caller may pass a field or
    // element, so the collector admits such a body only when it touches no
    // memory. It must be the only by-reference parameter: a caller may pass
    // one variable to two of them, and writes to one would change the other.
    internal bool AdmitsOutParameters { get; set; }

    // The root callable of a claim admits writable ref and out parameters of
    // a scalar, reference, type-parameter or struct type, including a
    // nullable scalar. Each is the caller's storage, which may be
    // a field, an element, or the same variable as another such parameter.
    // A store to one is a write the caller can see, so it counts as an
    // argument write and forgets memory; the final program pass then forgets
    // the other by-reference parameters, and forgets every one of them after
    // any other write. Inlined frames do not inherit this: their by-reference
    // parameters are copied back (WritesBackReferences), share the caller's
    // own cell (ShareReference), or are refused.
    internal bool AdmitsReferenceParameters { get; set; }

    internal bool IsWritableRootReference(IParameterSymbol parameter)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        return AdmitsReferenceParameters && !WritesBackReferences && parameter.RefKind is RefKind.Ref or RefKind.Out &&
            SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, Target) &&
            (CSharpOperationSemantics.IsScalar(parameter.Type) || CSharpOperationSemantics.IsReferenceDomain(parameter.Type) ||
                IsRootStructOrTypeParameter(parameter.Type));
    }

    // An inlined frame whose caller passes each ref or out argument as one of
    // its own variables, used nowhere else in the call, and copies the
    // parameter back on normal return. Such a parameter is an ordinary
    // variable of the frame.
    internal bool WritesBackReferences { get; set; }

    // Only the contract frame of an unknown by-reference call accepts other
    // value domains. The caller checks Requires against the inputs, then
    // forgets the outputs without copying a value from a callee body.
    internal bool ForgetsReferenceOutputs { get; set; }

    // Only an opaque call without entry clauses can keep arguments in
    // the caller's types. A forwarded ref struct stays in caller storage.
    internal bool UsesCallSiteArguments { get; set; }

    // Only a contract frame for an immediate by-value copy can admit
    // a reference return. The caller never receives the address.
    internal bool CopiesReferenceResult { get; set; }

    // An effect-only root can return a field's address without reading it.
    // The address has no value variable and is never passed into a caller.
    internal bool ProjectsReadOnlyFieldAddress { get; private set; }

    internal void ProjectReadOnlyFieldAddress(SyntaxNode declaration, SemanticModel model, CancellationToken cancellationToken)
    {
        if (!SourceBodyGraphs.IsReadOnlyFieldAddress(Target, declaration, model, cancellationToken))
        { return; }
        ProjectsReadOnlyFieldAddress = true;
        Result = null;
    }

    // Parameters of an inlined frame whose entry and current cell are the
    // caller's own by-reference parameter: the caller passed its storage on,
    // not a copy. A store to it is a store to that parameter, which the
    // root's final pass treats as a write to argument state.
    private HashSet<IParameterSymbol>? _sharedReferences;

    internal bool IsSharedReference(IParameterSymbol parameter)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        return _sharedReferences != null && _sharedReferences.Contains(parameter);
    }

    // A by-reference parameter whose cell is storage of this frame's caller,
    // which may be a field, an element or another such parameter. It is
    // never copied into a callee, only shared.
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
        Parameters = [.. Parameters.Select(binding => SymbolEqualityComparer.Default.Equals(binding.Parameter, parameter)
            ? new TotalParameterBinding(parameter, storage, storage, Factory.CreateVariable(OldName(parameter.Ordinal), Factory.GetVariableInfo(storage).Type))
            : binding)];
    }

    // A `ref` or `in` parameter of a scalar or reference type that the body
    // never writes (no assignment, increment, compound assignment or ref or
    // out argument naming it) starts with its caller's value. The final
    // program pass invalidates its current cell after possible alias writes.
    // The root callable of a claim admits an `in` parameter of a struct or
    // type parameter the same way. A `ref` struct is not read-only: a call on
    // it may mutate the caller's storage, while C# calls a member that is not
    // readonly on a copy of an `in` parameter.
    private bool IsReadOnlyReference(IParameterSymbol parameter)
    {
        var root = AdmitsReferenceParameters && !WritesBackReferences &&
            SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, Target);
        if (parameter.RefKind is not (RefKind.Ref or RefKind.In) || Target.DeclaringSyntaxReferences.Length != 1 ||
            !CSharpOperationSemantics.IsScalar(parameter.Type) && !CSharpOperationSemantics.IsReferenceDomain(parameter.Type) &&
            !(root && parameter.RefKind == RefKind.In && IsRootStructOrTypeParameter(parameter.Type)))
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
            Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax assignment => Names(assignment.Left),
            Microsoft.CodeAnalysis.CSharp.Syntax.PrefixUnaryExpressionSyntax prefix => Names(prefix.Operand),
            Microsoft.CodeAnalysis.CSharp.Syntax.PostfixUnaryExpressionSyntax postfix => Names(postfix.Operand),
            // An `in` argument is read-only too. A root admits it; an inlined
            // frame keeps the narrower rule.
            Microsoft.CodeAnalysis.CSharp.Syntax.ArgumentSyntax argument => !argument.RefKindKeyword.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.None) &&
                !(root && argument.RefKindKeyword.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.InKeyword)) &&
                Names(argument.Expression),
            Microsoft.CodeAnalysis.CSharp.Syntax.RefExpressionSyntax reference => Names(reference.Expression),
            _ => false
        });
    }

    // A store replaces the whole value. A nullable scalar is either absent or
    // an immutable object containing the scalar. Aliases can change the cell
    // but not a value already read from it. A nullable struct may expose
    // further field aliases and needs a separate storage model.
    private static bool IsRootStructOrTypeParameter(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return type is ITypeParameterSymbol ||
            type.TypeKind == TypeKind.Struct && CSharpOperationSemantics.IsOpaqueDomain(type) &&
            (CSharpOperationSemantics.ModeledNullableUnderlying(type) is not { } underlying ||
                CSharpOperationSemantics.IsScalar(underlying));
    }

    private IOperation? _lastOwnedBody;
    private bool _lastOwnedBodyResult;

    internal bool OwnsBody(IOperation body)
    {
        body = RepositoryParameterGuard.NotNull(body, nameof(body));
        if (ReferenceEquals(body, _lastOwnedBody))
        { return _lastOwnedBodyResult; }
        // An anonymous function declares no symbol, and its syntax starts
        // outside its own body, so its operation names it. The same operation
        // can also be the expression body of the method around it.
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
        if (type?.TypeKind == TypeKind.Dynamic && UsesAsyncDynamicStorage)
        { return Factory.ObjectType; }
        // Sequence storage and its cached empty value must agree even when
        // the element alone would be represented by an open reference.
        return _types.GetTypeId(type is IArrayTypeSymbol && _runtimeTypeArguments != null ? RuntimeType(type) : type);
    }

    // An inlined local function shares the owner frame's variables for
    // captured locals and parameters, including mutable scalar cells.
    internal TotalLoweringContext? CaptureOwner { get; set; }

    private bool _ownerCapturedStorageComputed;
    private ImmutableArray<ISymbol> _ownerCapturedStorage;
    private HashSet<ISymbol>? _capturedScalarStorage;

    internal ImmutableArray<ISymbol> OwnerCapturedStorage(Action? spend, TotalSourceCallSession? calls = null)
    {
        if (!_ownerCapturedStorageComputed)
        {
            var charge = spend ?? (static () => { });
            _ownerCapturedStorage = calls == null ? AnonymousFunctionCreation.OwnerCapturedStorage(Target, Compilation, charge, default)
                : calls.CapturedStorage(Target, charge);
            if (!_ownerCapturedStorage.IsDefault)
            {
                _capturedScalarStorage = new HashSet<ISymbol>(_ownerCapturedStorage.Where(static symbol => CSharpOperationSemantics.IsScalar(
                    symbol is ILocalSymbol local ? local.Type : ((IParameterSymbol)symbol).Type)), SymbolEqualityComparer.Default);
            }
            _ownerCapturedStorageComputed = true;
        }
        return _ownerCapturedStorage;
    }

    private bool? _referenceStorageUnreadAfterExposure;

    internal bool ReferenceStorageUnreadAfterExposure(ImmutableArray<ISymbol> storage, Action? spend)
    {
        // A local function inlined into its owner reads the owner's frame
        // under the owner's exposure order, not its own.
        return CaptureOwner == null && (_referenceStorageUnreadAfterExposure ??= AnonymousFunctionCreation.ReferenceStorageUnreadAfterExposure(
            Target, storage, Compilation, spend ?? (static () => { }), default));
    }

    internal bool StorageUnreadAfterExposure(ImmutableArray<ISymbol> watched, ImmutableArray<ISymbol> storage, Action? spend)
    {
        return CaptureOwner == null && AnonymousFunctionCreation.StorageUnreadAfterExposure(
            Target, watched, storage, Compilation, spend, default);
    }

    internal bool HasCapturedScalarStorage(ISymbol symbol)
    {
        symbol = RepositoryParameterGuard.NotNull(symbol, nameof(symbol));
        var type = symbol switch { ILocalSymbol local => local.Type, IParameterSymbol parameter => parameter.Type, _ => null };
        return CSharpOperationSemantics.IsScalar(type) &&
            (_capturedScalarStorage?.Contains(symbol) == true ||
                CaptureOwner?.HasCapturedScalarStorage(symbol) == true);
    }

    internal bool HasAnyForgottenCells =>
        _capturedScalarStorage is { Count: > 0 } ||
        _forgottenReferences is { Count: > 0 } ||
        CaptureOwner?.HasAnyForgottenCells == true;

    internal bool OwnsParameter(IParameterSymbol parameter)
    { parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter)); return Parameters.Any(binding => SymbolEqualityComparer.Default.Equals(binding.Parameter, parameter)); }

    // A parameter this frame may read: its own, or one it captured from its owner.
    internal bool ReadsParameter(IParameterSymbol parameter)
    { parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter)); return OwnsParameter(parameter) || CaptureOwner?.ReadsParameter(parameter) == true; }

    // A captured by-value scalar parameter uses its owner's current variable.
    // Its entry and pre-state bindings remain private to that owner.
    internal bool HasParameterStorage(IParameterSymbol parameter)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        return OwnsParameter(parameter) || parameter.RefKind == RefKind.None &&
            CSharpOperationSemantics.IsScalar(parameter.Type) && CaptureOwner?.OwnsParameter(parameter) == true;
    }

    internal IrVarId Variable(ISymbol symbol, TotalParameterState state = TotalParameterState.Current)
    {
        if (CaptureOwner is { } owner &&
            (symbol is IParameterSymbol captured && !OwnsParameter(captured) ||
             symbol is ILocalSymbol capturedLocal && !SymbolEqualityComparer.Default.Equals(capturedLocal.ContainingSymbol, Target)))
        { return owner.Variable(symbol); }
        if (symbol is IParameterSymbol parameter)
        {
            var binding = Parameters.Single(item => SymbolEqualityComparer.Default.Equals(item.Parameter, parameter));
            return state switch
            {
                TotalParameterState.Entry => binding.Entry,
                TotalParameterState.PreState => binding.PreState,
                _ => binding.Current
            };
        }
        if (_locals == null || !_locals.TryGetValue(symbol, out var variable))
        {
            var local = symbol as ILocalSymbol ?? throw new ArgumentException("Variable symbol must be a parameter or local.", nameof(symbol));
            var type = Type(_arrayReceivers != null && _arrayReceivers.TryGetValue(local, out var array) ? array : local.Type);
            variable = string.IsNullOrEmpty(local.Name) && local.IsImplicitlyDeclared
                ? Temporary(type) : Factory.CreateVariable(local.Name, type);
            (_locals ??= new Dictionary<ISymbol, IrVarId>(SymbolEqualityComparer.Default)).Add(symbol, variable);
            (_localOrder ??= []).Add(symbol);
        }
        return variable;
    }

    internal ImmutableArray<IrTerm> ConcatenationOperands(CaptureId capture)
    { return _concatenationOperands != null && _concatenationOperands.TryGetValue(capture, out var operands) ? operands : default; }

    internal void RecordConcatenationOperands(CaptureId capture /* SPINT001: all values valid - every capture token, including zero, is a valid lookup or storage key */, ImmutableArray<IrTerm> operands)
    {
        if (operands.IsDefault)
        { _concatenationOperands?.Remove(capture); }
        else
        { (_concatenationOperands ??= [])[capture] = operands; }
    }

    // Roslyn captures `this` to keep evaluation order around a branching
    // right-hand side; such a capture stands for the never-null receiver.
    private HashSet<CaptureId>? _thisCaptures;
    internal void RecordThisCapture(CaptureId capture /* SPINT001: all values valid - every capture token, including zero, is a valid lookup or storage key */)
    { (_thisCaptures ??= []).Add(capture); }
    internal bool IsThisCapture(CaptureId capture)
    { return _thisCaptures != null && _thisCaptures.Contains(capture); }

    // Roslyn also captures a field of `this` used as an assignment target. A
    // read through it is a fresh approximate field read, which
    // over-approximates the value at capture time.
    private Dictionary<CaptureId, IFieldReferenceOperation>? _fieldCaptures;
    internal void RecordFieldCapture(CaptureId capture /* SPINT001: all values valid - every capture token, including zero, is a valid lookup or storage key */, IFieldReferenceOperation field)
    { field = RepositoryParameterGuard.NotNull(field, nameof(field)); (_fieldCaptures ??= [])[capture] = field; }
    internal IFieldReferenceOperation? CapturedField(IOperation operation)
    { operation = RepositoryParameterGuard.NotNull(operation, nameof(operation)); return operation is IFlowCaptureReferenceOperation reference && _fieldCaptures != null && _fieldCaptures.TryGetValue(reference.Id, out var field) ? field : null; }

    // A capture of a local or parameter, as an assignment target, is that
    // variable's storage.
    private Dictionary<CaptureId, ISymbol>? _storageCaptures;
    internal void RecordStorageCapture(CaptureId capture /* SPINT001: all values valid - every capture token, including zero, is a valid lookup or storage key */, ISymbol variable)
    { variable = RepositoryParameterGuard.NotNull(variable, nameof(variable)); (_storageCaptures ??= [])[capture] = variable; }
    internal IrVarId? CapturedStorage(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation is IFlowCaptureReferenceOperation reference && _storageCaptures != null && _storageCaptures.TryGetValue(reference.Id, out var variable)
            ? Variable(variable) : null;
    }

    // The local or parameter every capture of this id names.
    internal ISymbol? StorageCaptureSymbol(CaptureId capture /* SPINT001: all values valid - every capture token, including zero, is a valid lookup key */)
    { return _storageCaptures != null && _storageCaptures.TryGetValue(capture, out var variable) ? variable : null; }

    // The CFG can capture a written Index while it evaluates a later bound.
    // String lowering sends its integer to Substring without constructing an
    // Index. Preserve that integer at the capture, including its direction.
    private Dictionary<CaptureId, (IOperation Value, bool FromEnd)>? _stringSliceCaptures;

    internal void TrackStringSliceCaptures(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        var flow = FactsOf(graph).Flow;
        Dictionary<CaptureId, IFlowCaptureOperation?>? definitions = null;
        foreach (var operation in flow)
        {
            if (operation is not IFlowCaptureOperation { Value.Type.Name: "Index" } capture ||
                !CSharpOperationSemantics.IsBoundFrameworkType(capture.Value.Type, "System.Index", Compilation))
            { continue; }
            definitions ??= [];
            definitions[capture.Id] = definitions.ContainsKey(capture.Id) ? null : capture;
        }
        if (definitions == null)
        { return; }

        // Only keep captures that are read exclusively as the same written
        // endpoint of a string range. In particular, an Index produced by
        // separate conditional arms must keep its normal construction.
        foreach (var operation in flow)
        {
            if (operation is not IFlowCaptureReferenceOperation reference ||
                !definitions.TryGetValue(reference.Id, out var definition) || definition == null)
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

    internal (IOperation Value, bool FromEnd)? StringSliceCapture(CaptureId capture /* SPINT001: all values valid - every capture token, including zero, is a valid lookup key */)
    {
        return _stringSliceCaptures != null && _stringSliceCaptures.TryGetValue(capture, out var bound) ? bound : null;
    }

    internal IrVarId Capture(CaptureId capture /* SPINT001: all values valid - every capture token, including zero, is a valid lookup or storage key */, ITypeSymbol? type)
    {
        if (_captures == null || !_captures.TryGetValue(capture, out var variable))
        {
            variable = Temporary(Type(StringSliceCapture(capture)?.Value.Type ??
                (_arrayCaptures != null && _arrayCaptures.TryGetValue(capture, out var array) ? array : type)));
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

    // Every body numbers its temporaries from zero.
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

    internal OperationId Site(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        var syntax = operation.Syntax;
        return Factory.CreateOperation(IrOperationSites.At(operation.Kind.ToString(), syntax.SpanStart), Span(syntax));
    }

    // The compilation of the body being lowered; control flow graph
    // operations carry no semantic model.
    internal Compilation? Compilation { get; set; }

    internal OperationId FreshWriteSite(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return Factory.CreateOperation(IrWriteSites.Fresh(operation.Syntax.SpanStart), Span(operation.Syntax));
    }

    // The allocation of the new value a mutation of a struct variable builds.
    internal OperationId StructUpdateSite(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return Factory.CreateOperation(IrOperationSites.StructUpdate(operation.Syntax.SpanStart), Span(operation.Syntax));
    }

    internal OperationId StaticDelegateAllocationSite(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return Factory.CreateOperation(IrStaticDelegateAllocationSite.Description, Span(operation.Syntax));
    }

    internal OperationId InstanceDelegateAllocationSite(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return Factory.CreateOperation(IrDelegateCaptureSite.Description, Span(operation.Syntax));
    }

    // A static field read is a read of ambient state.
    // The allocation of the index-th struct value a read of an initialized
    // static materializes.
    internal OperationId InitializedStaticSite(IOperation operation, int index)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return Factory.CreateOperation(IrOperationSites.InitializedStatic(operation.Syntax.SpanStart, index), Span(operation.Syntax));
    }

    // A read of a static that holds an object no code can change; unlike
    // StaticReadSite, it is not an ambient read.
    internal OperationId ImmutableStaticReadSite(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return Factory.CreateOperation(IrOperationSites.ImmutableStaticRead(operation.Syntax.SpanStart), Span(operation.Syntax));
    }

    // A read of the current instance's state through something that does not
    // name a field, such as a field-like event or a captured parameter.
    internal OperationId StateReadSite(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return Factory.CreateOperation(IrOperationSites.StateRead(operation.Syntax.SpanStart), Span(operation.Syntax));
    }

    internal OperationId StaticReadSite(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return Factory.CreateOperation(IrOperationSites.StaticFieldRead(operation.Syntax.SpanStart), Span(operation.Syntax));
    }

    // A captured field is read through its flow capture, but the effect is
    // still a field read.
    internal OperationId CapturedFieldReadSite(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return Factory.CreateOperation(IrOperationSites.FieldRead(operation.Syntax.SpanStart), Span(operation.Syntax));
    }

    internal OperationId SyntaxSite(OperationKind kind, SyntaxNode syntax)
    {
        syntax = RepositoryParameterGuard.NotNull(syntax, nameof(syntax));
        return Factory.CreateOperation(IrOperationSites.At(kind.ToString(), syntax.SpanStart), Span(syntax));
    }

    internal OperationId AttributeSite(SyntaxNode syntax)
    {
        syntax = RepositoryParameterGuard.NotNull(syntax, nameof(syntax));
        return Factory.CreateOperation("closed-attribute", Span(syntax));
    }

    // The description names the thrown static type and its base classes, most
    // derived first; "exact:" marks a freshly created exception.
    internal OperationId ThrowSite(IOperation thrown, INamedTypeSymbol type, bool exact)
    {
        thrown = RepositoryParameterGuard.NotNull(thrown, nameof(thrown));
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        var hierarchy = ImmutableArray.CreateBuilder<string>();
        for (var current = type; current != null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        { hierarchy.Add(CompilerIdentityBridge.CreateTypeDisplay(current)); }
        return Factory.CreateOperation(IrOperationSites.ExplicitThrow(hierarchy.ToImmutable(), exact), Span(thrown.Syntax));
    }

    internal OperationId OpaqueCallSite(IOperation call, IrOpaqueCallEffects effects, string member, bool inductiveRoot = false)
    {
        call = RepositoryParameterGuard.NotNull(call, nameof(call));
        member = RepositoryParameterGuard.NotNull(member, nameof(member));
        // An inductive root call may do anything.
        RepositoryParameterGuard.ThrowIfInvalid(inductiveRoot && effects != IrOpaqueCallEffects.All, nameof(effects));
        return Factory.CreateOperation(inductiveRoot ? IrOpaqueCallSite.InductiveRootCall(member) : IrOpaqueCallSite.Label(effects, member),
            Span(call.Syntax));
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
        var key = (syntax.SyntaxTree, syntax.SpanStart, syntax.Span.Length);
        if ((_specificationCalls ??= []).Add(key))
        {
            _exactSpecificationContinuations?.Clear();
        }
    }

    internal void RestoreSpecificationCall(IInvocationOperation invocation)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        var syntax = invocation.Syntax;
        var key = (syntax.SyntaxTree, syntax.SpanStart, syntax.Span.Length);
        if (_specificationCalls != null && _specificationCalls.Remove(key))
        {
            _exactSpecificationContinuations?.Clear();
        }
    }

    // Entries are successes in the exact, same-region mode only. Classification
    // mutations invalidate them; graph and fixed emission compilation scope reuse.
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
        if (_exactSpecificationContinuations != null)
        { return _exactSpecificationContinuations.TryGetValue(source, out continuation); }
        continuation = default;
        return false;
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

    // Whether the target has any bound contract clause or assumption: a
    // Requires, Ensures or Assume prologue call, or a companion or closed
    // attribute fact.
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
            // A companion prologue has no executable source site in the target body.
            (_entryAssumptions ??= []).Add((condition, site));
            return;
        }
        var syntax = invocation.Syntax;
        (_assumptions ??= []).Add((syntax.SyntaxTree, syntax.SpanStart, syntax.Span.Length), (condition, site));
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
            if (_assumptions.TryGetValue((syntax.SyntaxTree, syntax.SpanStart, syntax.Span.Length), out var assumption))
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
        return _specificationCalls != null && _specificationCalls.Contains((syntax.SyntaxTree, syntax.SpanStart, syntax.Span.Length));
    }
    internal bool IsSpecificationOperation(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        if (_specificationCalls == null || _specificationCalls.Count == 0)
        { return false; }
        var syntax = operation.Syntax;
        // Every operation of every body asks this, and few bodies have clauses.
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
