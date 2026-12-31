using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpProof.Frontend.Host;

namespace SharpProof.Frontend;

internal sealed class TotalScalarCallModel(int parameterCount, Func<ImmutableArray<IrTerm>, TotalScalarRule> apply,
    bool stringConcatenation = false, IrOpaqueCallEffects effects = IrOpaqueCallEffects.None, bool exceptionResourceEffects = false)
{
    private readonly Func<ImmutableArray<IrTerm>, TotalScalarRule> _apply = ArgumentNullGuard.NotNull(apply, nameof(apply));
    internal int ParameterCount { get; } = parameterCount;
    internal bool StringConcatenation { get; } = stringConcatenation;
    internal IrOpaqueCallEffects Effects { get; } = effects;
    internal bool ExceptionResourceEffects { get; } = exceptionResourceEffects;
    internal TotalScalarRule Apply(ImmutableArray<IrTerm> arguments) { RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized."); return _apply(arguments); }
}

internal sealed partial class TotalSourceCallSession(Compilation compilation,
    Func<TotalLoweringContext, bool>? prepareCallee, ResolveTotalIlBody? resolveIl, CancellationToken cancellationToken,
    Func<IMethodSymbol, TotalScalarCallModel?>? resolveScalarModel = null,
    Func<TotalLoweringContext, TotalIlBody, bool>? prepareMetadata = null,
    bool opaqueCalls = false, Func<IMethodSymbol, IrOpaqueCallEffects?>? opaqueEffects = null,
    bool approximateElementReads = false, bool pinElementReads = false, bool captureResourceLoopEntries = false,
    Func<TotalLoweringContext, bool>? prepareMetadataCallee = null)
{
    private readonly Compilation _compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
    private readonly ImmutableHashSet<IMethodSymbol>.Builder _active = ImmutableHashSet.CreateBuilder<IMethodSymbol>(SymbolEqualityComparer.Default);
    private readonly ImmutableHashSet<string>.Builder _activeIl = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
    private readonly ImmutableDictionary<IMethodSymbol, bool>.Builder _iterators = ImmutableDictionary.CreateBuilder<IMethodSymbol, bool>(SymbolEqualityComparer.Default);
    private readonly Dictionary<IMethodSymbol, ImmutableArray<ISymbol>> _capturedStorage = new(SymbolEqualityComparer.Default);
    private readonly ImmutableDictionary<INamedTypeSymbol, bool>.Builder _typeInitialization = ImmutableDictionary.CreateBuilder<INamedTypeSymbol, bool>(SymbolEqualityComparer.Default);
    private readonly Dictionary<IMethodSymbol, bool> _beforeFieldInitStaticFree = new(SymbolEqualityComparer.Default);
    private readonly HashSet<INamedTypeSymbol> _allocatingInitialization = new(SymbolEqualityComparer.Default);
    private readonly LoweringWorkBudget _budget = new(cancellationToken);

    internal bool HasUncheckedStaticInitializer { get; private set; }
    internal bool SourceInitializationEffectsComplete { get; private set; } = true;
    internal bool SourceInitializationAllocates { get; private set; }
    internal bool ConstructionLimitExceeded => _budget.Exceeded;
    internal bool IsRoot(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return SymbolEqualityComparer.Default.Equals(method, Root);
    }

    internal bool MayRunUnknownInitializer(INamedTypeSymbol type, bool leadingConstruction = false, bool anonymousCall = false)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        // A beforefieldinit type has no precise initializer call site. Its
        // effects may precede the constructor, so a construction covers them
        // only when the caller has observed nothing earlier.
        return OpaqueCalls && (UnknownInitializerCalls || anonymousCall && Root?.MethodKind == MethodKind.AnonymousFunction) &&
            (type.StaticConstructors.Any(static constructor => !constructor.IsImplicitlyDeclared) ||
             leadingConstruction && type.TypeKind == TypeKind.Class && !type.StaticConstructors.IsEmpty && HasNoExplicitStaticConstructor(type));
    }

    internal bool MarkUncheckedBeforeFieldInit(INamedTypeSymbol type, bool anonymousCall = false)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        if (!OpaqueCalls || !(UnknownInitializerCalls || anonymousCall && Root?.MethodKind == MethodKind.AnonymousFunction) ||
            !HasNoExplicitStaticConstructor(type))
        { return false; }
        MarkInitializerTaken(markUnchecked: true);
        return true;
    }

    private void MarkInitializerTaken(bool markUnchecked)
    {
        if (markUnchecked)
        { HasUncheckedStaticInitializer = true; }
        SourceInitializationEffectsComplete = false;
    }

    private IMethodSymbol? TakeInitializer(IMethodSymbol? initializer, bool markUnchecked)
    {
        if (initializer == null)
        { return null; }
        MarkInitializerTaken(markUnchecked);
        return initializer;
    }

    // A storage access on a beforefieldinit type runs its implicit initializer
    // at the access itself, wherever that access occurs. The initializer can
    // therefore be taken at the access site, unlike at a construction.
    internal bool MayRunStorageInitializer(INamedTypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return OpaqueCalls && UnknownInitializerCalls &&
            HasNoExplicitWithImplicitStaticInitializer(type) && !HasNoTypeInitialization(type);
    }

    // One walk over the containing chain: no explicit static constructor
    // anywhere, and an implicit one somewhere.
    private static bool HasNoExplicitWithImplicitStaticInitializer(INamedTypeSymbol type)
    {
        var hasImplicit = false;
        for (var current = type; current != null; current = current.ContainingType)
        {
            foreach (var constructor in current.StaticConstructors)
            {
                if (constructor.IsImplicitlyDeclared)
                { hasImplicit = true; }
                else
                { return false; }
            }
        }
        return hasImplicit;
    }

    // The one call shape whose callee frame may take a beforefieldinit
    // initializer at its storage accesses: a non-extern static ordinary
    // method on a type whose implicit initializer may run at the access.
    // The protected-region condition stays at the Calls.cs gate; this
    // predicate is shared with the AdmitsStorageInitializer frame flag.
    internal bool MayAdmitStorageInitializerCall(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return method is { IsStatic: true, IsExtern: false, MethodKind: MethodKind.Ordinary } &&
            MayRunStorageInitializer(method.ContainingType);
    }

    internal IMethodSymbol? TryTakeUnknownInitializer(INamedTypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        if (!MayRunUnknownInitializer(type))
        { return null; }
        return TakeInitializer(type.StaticConstructors.First(static constructor => !constructor.IsImplicitlyDeclared), markUnchecked: false);
    }

    internal IMethodSymbol? TryTakeStorageInitializer(INamedTypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        if (!MayRunUnknownInitializer(type) && !MayRunStorageInitializer(type))
        { return null; }
        return TakeInitializer(type.StaticConstructors.FirstOrDefault(static constructor => !constructor.IsImplicitlyDeclared) ??
            type.StaticConstructors.FirstOrDefault(static constructor => constructor.IsImplicitlyDeclared), markUnchecked: false);
    }

    // Both leading-initializer predicates gate on the session admitting
    // unknown initializers for a same-assembly class or struct type.
    private bool IsOpaqueSameAssemblyType(INamedTypeSymbol type, bool anonymousCall = false)
    {
        return OpaqueCalls && (UnknownInitializerCalls || anonymousCall && Root?.MethodKind == MethodKind.AnonymousFunction) &&
            type.TypeKind is TypeKind.Class or TypeKind.Struct &&
            SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, _compilation.Assembly);
    }

    internal bool CanTakeLeadingInitializer(INamedTypeSymbol type, bool anonymousCall = false)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return IsOpaqueSameAssemblyType(type, anonymousCall) &&
            type.StaticConstructors.Length == 1 && type.StaticConstructors[0].IsImplicitlyDeclared;
    }

    internal bool MayRunLeadingCallInitializer(INamedTypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return IsOpaqueSameAssemblyType(type) && HasNoExplicitWithImplicitStaticInitializer(type);
    }

    // A nested caller can reach an enclosing generic helper before its
    // initializer runs. Keep the whole call opaque when its body observes
    // the owner's storage after work that cannot be moved to entry.
    internal bool ReadsOwnStaticStorageWithoutRecursion(IMethodSymbol method)
    {
        if (method.DeclaringSyntaxReferences.Length != 1 || IsActive(method))
        { return false; }
        var syntax = method.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
        if (!_compilation.ContainsSyntaxTree(syntax.SyntaxTree))
        { return false; }
        var model = CompilationModelProvider.GetSemanticModel(_compilation, syntax.SyntaxTree);
        if (model.GetOperation(syntax, cancellationToken) is not IMethodBodyOperation body)
        { return false; }
        var readsStorage = false;
        foreach (var operation in body.Descendants())
        {
            if (!Spend() || operation is IInvocationOperation call &&
                (SymbolEqualityComparer.Default.Equals(call.TargetMethod.OriginalDefinition, method.OriginalDefinition) ||
                    IsActive(call.TargetMethod)))
            { return false; }
            if (operation is IFieldReferenceOperation { Field: { IsStatic: true, IsConst: false } field } &&
                SymbolEqualityComparer.Default.Equals(field.ContainingType, method.OriginalDefinition.ContainingType) &&
                CSharpOperationSemantics.IsStaticFieldReadAfterInitialization(field))
            { readsStorage = true; }
        }
        return readsStorage;
    }

    internal IMethodSymbol? TryTakeLeadingInitializer(INamedTypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        if (!CanTakeLeadingInitializer(type))
        { return null; }
        // A beforefieldinit initializer may already have run before entry.
        // Even a handler for the read would not cover every possible fault.
        return TakeInitializer(type.StaticConstructors[0], markUnchecked: true);
    }

    internal static bool MayBeRefLike(ITypeSymbol type)
    {
        return type.IsRefLikeType || type is ITypeParameterSymbol { AllowsRefLikeType: true };
    }

    // Reference-kind coverage is per parameter: a writable kind (ref/out) needs
    // captured writable storage, a read-only kind (in/ref-readonly) needs
    // captured read-only storage. Combinations of the two flags admit each
    // kind independently instead of enumerating flag combinations.
    private static bool IsCoveredReferenceKind(RefKind kind, bool writesCovered, bool readsCovered)
    {
        if (kind == RefKind.None)
        { return true; }
        if (kind is RefKind.Ref or RefKind.Out)
        { return writesCovered; }
        return kind.IsReadOnlyParameter() && readsCovered;
    }

    private static bool HasOnlyNonRefLikeByValueParameters(IMethodSymbol method)
    {
        return method.Parameters.All(static parameter => parameter.RefKind == RefKind.None && !MayBeRefLike(parameter.Type));
    }

    private bool HasCallerLifetimeReceiver(IOperation? instance, TotalLoweringContext caller, bool callerStorageOnly = false)
    {
        if (instance == null || !SymbolEqualityComparer.Default.Equals(caller.Target, Root))
        { return false; }
        if (caller.CapturedRefStructReceiver(instance) != null)
        { return true; }
        var current = instance;
        while (current is IFieldReferenceOperation { Field: { IsStatic: false, RefKind: RefKind.None }, Instance: { } owner })
        { current = owner; }
        return current is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } ||
            current is IParameterReferenceOperation { Parameter.ScopedKind: ScopedKind.None } input &&
            SymbolEqualityComparer.Default.Equals(input.Parameter.ContainingSymbol, Root) &&
            (!callerStorageOnly || input.Parameter.RefKind == RefKind.Ref || input.Parameter.RefKind.IsReadOnlyParameter());
    }

    private bool HasNonLocalReturnReceiver(IMethodSymbol method, IOperation? instance, TotalLoweringContext caller)
    {
        return HasCallerLifetimeReceiver(instance, caller, callerStorageOnly: true) ||
            !method.ContainingType.IsRefLikeType &&
            !method.GetAttributes().Any(IsUnscopedRefAttribute) &&
            !(method.AssociatedSymbol is IPropertySymbol property &&
                property.GetAttributes().Any(IsUnscopedRefAttribute));
    }

    private static bool IsUnscopedRefAttribute(AttributeData attribute)
    {
        return attribute.AttributeClass is
        {
            MetadataName: "UnscopedRefAttribute", ContainingType: null,
            ContainingNamespace:
            {
                Name: "CodeAnalysis",
                ContainingNamespace: { Name: "Diagnostics", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
            }
        };
    }

    // The receiver of a direct construction has no caller slot to update.
    // Keep the opaque call within the temporary's lifetime and exclude any
    // parameter or return that could expose its storage.
    internal static bool IsTemporaryStructReceiver(IMethodSymbol method, IOperation? instance)
    {
        return method is { MethodKind: MethodKind.Ordinary, IsStatic: false, IsAsync: false, RefKind: RefKind.None,
                ContainingType.TypeKind: TypeKind.Struct, DeclaringSyntaxReferences.Length: 1 } &&
            instance is IObjectCreationOperation { Initializer: null, Constructor: { IsImplicitlyDeclared: false } constructor } creation &&
            SymbolEqualityComparer.Default.Equals(constructor.ContainingType, method.ContainingType) &&
            CSharpOperationSemantics.IsByValueSourceConstructor(constructor, creation.Arguments) &&
            constructor.Parameters.All(static parameter => IsOrdinaryValue(parameter.Type)) &&
            method.Parameters.All(static parameter => parameter.RefKind == RefKind.None && IsOrdinaryValue(parameter.Type)) &&
            IsOrdinaryValue(method.ReturnType);

        static bool IsOrdinaryValue(ITypeSymbol type) => !MayBeRefLike(type) && !CSharpOperationSemantics.IsPointerType(type);
    }

    private bool HasConstructedLocalReceiver(IMethodSymbol method, IOperation? instance, TotalLoweringContext caller)
    {
        static bool HasByValueInputs(IMethodSymbol symbol)
        {
            return symbol.Parameters.All(static p => p.RefKind == RefKind.None && !MayBeRefLike(p.Type) &&
                !CSharpOperationSemantics.IsPointerType(p.Type));
        }

        // The opaque call path invalidates a mutable receiver on both normal and exceptional exits.
        if (method is not { MethodKind: MethodKind.Ordinary, IsStatic: false, ReturnsByRef: false, ReturnsByRefReadonly: false } ||
            !method.ReturnsVoid && !CSharpOperationSemantics.IsScalar(method.ReturnType) &&
                !CSharpOperationSemantics.IsReferenceDomain(method.ReturnType) ||
            !HasByValueInputs(method) ||
            instance is not ILocalReferenceOperation
            {
                Local: { RefKind: RefKind.None, ScopedKind: ScopedKind.None, IsUsing: false, IsForEach: false,
                    DeclaringSyntaxReferences.Length: 1 } local
            } ||
            Root is not { DeclaringSyntaxReferences.Length: 1 } root ||
            !SymbolEqualityComparer.Default.Equals(caller.Target, root) ||
            !SymbolEqualityComparer.Default.Equals(local.ContainingSymbol, root) ||
            local.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not VariableDeclaratorSyntax
            {
                Initializer.Value: BaseObjectCreationExpressionSyntax creation
            })
        { return false; }

        var model = CompilationModelProvider.GetSemanticModel(_compilation, creation.SyntaxTree);
        if (model.GetOperation(creation, cancellationToken) is not IObjectCreationOperation
            {
                Constructor: { IsImplicitlyDeclared: false } constructor, Initializer: null
            } || !HasByValueInputs(constructor))
        { return false; }

        var members = method.ContainingType.GetMembers();
        if (!Spend(members.Length) || members.OfType<IFieldSymbol>().Any(field =>
            !field.IsStatic && (field.RefKind != RefKind.None || CSharpOperationSemantics.IsPointerType(field.Type) ||
                MayBeRefLike(field.Type) && !CSharpOperationSemantics.IsBoundFrameworkType(field.Type, "System.Span`1", _compilation) &&
                    !CSharpOperationSemantics.IsBoundFrameworkType(field.Type, "System.ReadOnlySpan`1", _compilation))))
        { return false; }

        // A reassignment or a ref alias could introduce borrowed storage after construction.
        if (model.GetOperation(root.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken), cancellationToken) is not { } body)
        { return false; }
        foreach (var operation in body.DescendantsAndSelf())
        {
            if (!Spend() || operation is ILocalReferenceOperation use && SymbolEqualityComparer.Default.Equals(use.Local, local) &&
                (use.Parent is not IInvocationOperation invocation || !ReferenceEquals(invocation.Instance, use)))
            { return false; }
        }
        return true;
    }

    private bool CanUseOpaqueStructReceiver(IMethodSymbol method, IOperation? instance, TotalLoweringContext caller)
    {
        if (!method.ContainingType.IsRefLikeType || HasCallerLifetimeReceiver(instance, caller) ||
            IsRoot(caller.Target) && IsTemporaryStructReceiver(method, instance))
        { return true; }

        if (method.MethodKind == MethodKind.Ordinary)
        { return HasConstructedLocalReceiver(method, instance, caller); }

        // A readonly receiver with only scalars and managed references cannot carry an alias to a caller slot.
        // A getter returning one of those values cannot extend the receiver's lifetime either.
        static bool HasIndependentLifetime(ITypeSymbol type)
        { return CSharpOperationSemantics.IsScalar(type) || CSharpOperationSemantics.IsReferenceDomain(type); }

        if (method is not
            {
                MethodKind: MethodKind.PropertyGet, IsStatic: false, IsReadOnly: true, Parameters.IsEmpty: true,
                ReturnsByRef: false, ReturnsByRefReadonly: false, ContainingType.IsReadOnly: true
            } || !HasIndependentLifetime(method.ReturnType) ||
            !SymbolEqualityComparer.Default.Equals(caller.Target, Root))
        { return false; }
        ISymbol? storage = instance switch
        {
            ILocalReferenceOperation { Local.RefKind: RefKind.None } local => local.Local,
            IParameterReferenceOperation { Parameter: { ScopedKind: ScopedKind.ScopedValue, RefKind: RefKind.None } } input => input.Parameter,
            _ => null
        };
        if (instance is not (IDefaultValueOperation or IObjectCreationOperation) &&
            (storage == null || !SymbolEqualityComparer.Default.Equals(storage.ContainingSymbol, caller.Target)))
        { return false; }
        var members = method.ContainingType.GetMembers();
        return Spend(members.Length) && members.OfType<IFieldSymbol>().All(static field =>
            field.IsStatic || field.RefKind == RefKind.None && HasIndependentLifetime(field.Type));
    }

    private bool CanOmitStructReceiver(IMethodSymbol method, IOperation? instance, TotalLoweringContext caller)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        caller = RepositoryParameterGuard.NotNull(caller, nameof(caller));
        var lambdaAllowed = Root?.MethodKind == MethodKind.AnonymousFunction && !method.ContainingType.IsRefLikeType;
        return (UnknownInitializerCalls || lambdaAllowed) && method.ContainingType.TypeKind == TypeKind.Struct &&
            CanUseOpaqueStructReceiver(method, instance, caller) &&
            (method.MethodKind == MethodKind.Ordinary ||
                method.MethodKind == MethodKind.PropertyGet &&
                (!method.ContainingType.IsRefLikeType || !CSharpOperationSemantics.IsComputingFieldGetter(method)) &&
                method.Parameters.All(static p => p.RefKind == RefKind.None &&
                    p.Type is not ITypeParameterSymbol { AllowsRefLikeType: true }));
    }

    private static bool IsStaticInterfaceMethod(IMethodSymbol method)
    {
        return method.IsStatic && method.ContainingType.TypeKind == TypeKind.Interface &&
            !method.IsAbstract && !method.IsVirtual;
    }

    private static bool CanBindOpaqueAsync(IMethodSymbol method)
    {
        method = method.PartialImplementationPart ?? method;
        return method.MethodKind == MethodKind.Ordinary &&
            (method.ContainingType.TypeKind == TypeKind.Class || !method.IsStatic && method.ContainingType.IsExtension ||
                method.ContainingType is { TypeKind: TypeKind.Struct, IsRefLikeType: false } ||
                IsStaticInterfaceMethod(method)) &&
            (method.ReturnsVoid && (!TotalLoweringContext.HasMethodBuilder(method) ||
                TotalLoweringContext.IsAdmittedAsync(method, allowRootBuilders: true)) ||
                TotalLoweringContext.IsCustomTaskLike(method) ||
                method.ReturnType is INamedTypeSymbol
                {
                    TypeKind: TypeKind.Interface, Arity: 1, ContainingType: null,
                    Name: "IAsyncEnumerable" or "IAsyncEnumerator",
                    ContainingNamespace:
                    {
                        Name: "Generic",
                        ContainingNamespace: { Name: "Collections", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
                    }
                } ||
                method.ReturnType is INamedTypeSymbol { TypeKind: TypeKind.Struct, Name: "ValueTask", Arity: 0 or 1, ContainingType: null } type &&
                type.DeclaringSyntaxReferences.IsEmpty &&
                TotalLoweringContext.HasSupportedTaskBuilder(method, allowPooling: true) &&
                type.ContainingNamespace is
                {
                    Name: "Tasks",
                    ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
                } && (TotalLoweringContext.IsTaskType(type) || IsExtensionsValueTask(type))) &&
            HasOnlyNonRefLikeByValueParameters(method);
    }

    private static bool CanBindOpaqueTask(IMethodSymbol method)
    {
        method = method.PartialImplementationPart ?? method;
        if (method.MethodKind != MethodKind.Ordinary || !HasOnlyNonRefLikeByValueParameters(method))
        { return false; }
        if (method.ContainingType.TypeKind == TypeKind.Class || !method.IsStatic && method.ContainingType.IsExtension ||
            IsStaticInterfaceMethod(method))
        { return method.ReturnType.IsReferenceType && TotalLoweringContext.IsAdmittedAsync(method.OriginalDefinition); }
        return method.ContainingType is { TypeKind: TypeKind.Struct, IsRefLikeType: false } &&
            TotalLoweringContext.HasSupportedTaskBuilder(method, allowPooling: true) &&
            TotalLoweringContext.IsTaskType(method.ReturnType);
    }

    internal static bool IsExtensionsValueTask(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return type is INamedTypeSymbol
        {
            Name: "ValueTask", Arity: 0 or 1, ContainingType: null,
            ContainingNamespace:
            {
                Name: "Tasks",
                ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
            }
        } && type.ContainingAssembly?.Name == "System.Threading.Tasks.Extensions";
    }

    internal static bool IsAdmittedLocalAsync(IMethodSymbol method, bool allowPooling = false)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return TotalLoweringContext.IsAdmittedAsync(method) ||
            method.IsAsync && method.ReturnType is INamedTypeSymbol { TypeKind: TypeKind.Struct, Name: "ValueTask", Arity: 0 or 1, ContainingType: null } type &&
            type.DeclaringSyntaxReferences.IsEmpty &&
            (IsExtensionsValueTask(type) || allowPooling) &&
            TotalLoweringContext.HasSupportedTaskBuilder(method, allowPooling) &&
            (method.IsStatic || method.ContainingType.IsReferenceType || method.ContainingType.TypeKind == TypeKind.Struct) && type.ContainingNamespace is
            {
                Name: "Tasks",
                ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
            };
    }

    internal bool RunsUnexpanded(IMethodSymbol method, IOperation operation, TotalLoweringContext caller, IOperation? instance,
        ImmutableArray<IArgumentOperation> arguments, bool writesReferences, bool readsReferences, bool dispatchedReferences,
        bool opaqueTask = false)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        caller = RepositoryParameterGuard.NotNull(caller, nameof(caller));
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");
        if (!UnknownInitializerCalls && !(writesReferences && !readsReferences &&
            ForwardsLambdaParameters(method, caller, arguments, dispatchedReferences)) &&
            (Root?.MethodKind != MethodKind.AnonymousFunction ||
                method.MethodKind is not (MethodKind.Ordinary or MethodKind.Conversion or MethodKind.PropertyGet or MethodKind.PropertySet) ||
                method.ContainingType.TypeKind is not (TypeKind.Class or TypeKind.Struct) ||
                method.MethodKind == MethodKind.PropertySet && method.ContainingType.TypeKind != TypeKind.Class ||
                method.ContainingType.IsRefLikeType || method.ReturnType.IsRefLikeType ||
                !HasOnlyNonRefLikeByValueParameters(method)))
        { return false; }
        if (method.MethodKind == MethodKind.LocalFunction)
        {
            if (!OpaqueCalls || !UnknownInitializerCalls || method.ReturnType.IsRefLikeType ||
                Root is not { MethodKind: MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation, ContainingType.TypeKind: TypeKind.Class or TypeKind.Struct } ||
                Root.ContainingType.IsRefLikeType ||
                !Root.IsAsync && Root.ContainingType.TypeKind == TypeKind.Struct && method is { IsAsync: true, IsStatic: false } ||
                (Root.IsAsync
                    ? !opaqueTask || !method.IsAsync || !IsAdmittedLocalAsync(method, allowPooling: true)
                    : method.IsAsync && !ImmediatelyReturnsTask(method, operation, caller)) ||
                !SymbolEqualityComparer.Default.Equals(method.OriginalDefinition.ContainingSymbol, Root) ||
                (method.IsAsync || dispatchedReferences) && (writesReferences || readsReferences) ||
                method.Parameters.Any(static p => MayBeRefLike(p.Type) ||
                    p.RefKind != RefKind.None && !(p.RefKind is RefKind.Ref or RefKind.Out || p.RefKind.IsReadOnlyParameter())))
            { return false; }
            if (RefusesExpansion && !method.IsStatic && (writesReferences || readsReferences))
            {
                // A local can access the same cell through a capture and a by-reference argument.
                // Check the entire local call chain before treating the arguments as independent.
                var remaining = AnonymousFunctionCreation.MaximumWork;
                var independent = AnonymousFunctionCreation.LocalFunctionHasNoCaptures(method, _compilation, ref remaining, cancellationToken);
                if (!Spend(AnonymousFunctionCreation.MaximumWork - remaining) || !independent)
                { return false; }
            }
            BoundExpansion |= !RefusesExpansion;
            return RefusesExpansion && !RefusesOnlyPlainCalls;
        }
        var invokesDelegate = dispatchedReferences && writesReferences &&
            method is { MethodKind: MethodKind.DelegateInvoke, ContainingType.TypeKind: TypeKind.Delegate };
        var structInstance = instance != null && method.ContainingType.TypeKind == TypeKind.Struct &&
            method.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet;
        var structStatic = instance == null && method.ContainingType.TypeKind == TypeKind.Struct &&
            method.MethodKind == MethodKind.Ordinary;
        var effectiveMethod = method.PartialImplementationPart ?? method;
        if (!OpaqueCalls || effectiveMethod.IsAsync && !CanBindOpaqueAsync(effectiveMethod) && !(opaqueTask && CanBindOpaqueTask(effectiveMethod)) ||
            method.ContainingType.IsRefLikeType && !structStatic && !(structInstance && CanUseOpaqueStructReceiver(method, instance, caller)) ||
            MayBeRefLike(method.ReturnType) && !ReturnsCallerSpan(method, instance) &&
                ((method.MethodKind != MethodKind.Ordinary || method.ContainingType.TypeKind != TypeKind.Class) &&
                !structStatic && !(structInstance && HasNonLocalReturnReceiver(method, instance, caller)) ||
                method.Parameters.Any(static p => p.RefKind != RefKind.None || MayBeRefLike(p.Type))) ||
            !invokesDelegate && method.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet or
                MethodKind.UserDefinedOperator or MethodKind.Conversion))
        { return false; }
        if (readsReferences && writesReferences && (dispatchedReferences || method.IsExtern) ||
            (writesReferences || readsReferences) &&
            method.Parameters.Any(p => !IsCoveredReferenceKind(p.RefKind, writesReferences, readsReferences)))
        { return false; }
        var readOnlyOperator = readsReferences && !writesReferences && !dispatchedReferences &&
            method.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion &&
            method.ContainingType.TypeKind is TypeKind.Class or TypeKind.Struct;
        if ((writesReferences || readsReferences) && (!invokesDelegate && !readOnlyOperator && (method.MethodKind != MethodKind.Ordinary ||
            method.ContainingType.TypeKind != TypeKind.Class && !structInstance && !structStatic &&
                (instance == null || !method.ContainingType.IsExtension) &&
                !(dispatchedReferences && method.ContainingType.TypeKind == TypeKind.Interface)) ||
            method.DeclaringSyntaxReferences.IsEmpty))
        { return false; }
        if (method.Parameters.Any(static parameter => MayBeRefLike(parameter.Type)))
        {
            if (!writesReferences && (!readsReferences && method.Parameters.Any(static p => p.RefKind != RefKind.None) ||
                method.MethodKind != MethodKind.Ordinary ||
                method.ContainingType.TypeKind != TypeKind.Class && !structInstance && !structStatic ||
                MayBeRefLike(method.ReturnType)) ||
                arguments.Any(argument => argument.Parameter is { } parameter && MayBeRefLike(parameter.Type) &&
                    !HasCallerLifetime(argument.Value, parameter.RefKind, caller)))
            { return false; }
        }
        if (RefusesExpansion && (!RefusesOnlyPlainCalls ||
            !readsReferences && !(method.IsAsync && method.ReturnType.IsValueType && !method.ReturnsVoid) &&
            !method.Parameters.Any(static parameter => MayBeRefLike(parameter.Type))))
        { return true; }
        BoundExpansion = true;
        return false;
    }

    private bool ForwardsLambdaParameters(IMethodSymbol method, TotalLoweringContext caller,
        ImmutableArray<IArgumentOperation> arguments, bool dispatched)
    {
        if (Root?.MethodKind != MethodKind.AnonymousFunction || !SymbolEqualityComparer.Default.Equals(caller.Target, Root) ||
            method.MethodKind != MethodKind.Ordinary || MayBeRefLike(method.ReturnType))
        { return false; }
        // An interface can mutate caller-owned ref inputs. A direct source call can
        // also overwrite the lambda's own value parameters and locals, which are local slots.
        var callerStorage = dispatched && !method.IsStatic && method.ContainingType.TypeKind == TypeKind.Interface;
        if (!callerStorage && (dispatched ||
            method.ContainingType.TypeKind != TypeKind.Class &&
                !(method.IsStatic && method.ContainingType.TypeKind == TypeKind.Struct) ||
            method.Parameters.Any(static p => MayBeRefLike(p.Type))))
        { return false; }
        return arguments.All(argument => argument.Parameter?.RefKind == RefKind.None ||
            (callerStorage
                ? argument is { Parameter.RefKind: RefKind.Ref, Value: IParameterReferenceOperation input } &&
                    input.Parameter.RefKind == RefKind.Ref && caller.IsWritableRootReference(input.Parameter)
                : argument.Parameter!.RefKind is RefKind.Ref or RefKind.Out &&
                    (argument.Value is IDeclarationExpressionOperation { Expression: var declared } ? declared : argument.Value) switch
                    {
                        IDiscardOperation when argument.Parameter.RefKind == RefKind.Out => true,
                        IParameterReferenceOperation parameterInput => parameterInput.Parameter.RefKind == RefKind.None &&
                            SymbolEqualityComparer.Default.Equals(parameterInput.Parameter.ContainingSymbol, Root),
                        ILocalReferenceOperation local => local.Local.RefKind == RefKind.None &&
                            SymbolEqualityComparer.Default.Equals(local.Local.ContainingSymbol, Root),
                        _ => false
                    }));
    }

    private bool ImmediatelyReturnsTask(IMethodSymbol method, IOperation operation, TotalLoweringContext caller)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        caller = RepositoryParameterGuard.NotNull(caller, nameof(caller));
        if (!IsAdmittedLocalAsync(method) || method.Parameters.Length != 0 ||
            Root is not { } owner || !SymbolEqualityComparer.Default.Equals(owner.ReturnType, method.ReturnType) ||
            owner.Parameters.Any(static p => p.RefKind != RefKind.None) ||
            operation.Syntax is not InvocationExpressionSyntax
            {
                Parent: ReturnStatementSyntax { Parent: BlockSyntax { Parent: MethodDeclarationSyntax } body }
            })
        { return false; }
        var functions = new HashSet<string>(body.Statements.OfType<LocalFunctionStatementSyntax>().Select(static local => local.Identifier.ValueText),
            StringComparer.Ordinal);
        foreach (var statement in body.Statements)
        {
            if (statement is LocalFunctionStatementSyntax || statement == operation.Syntax.Parent ||
                statement is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax clause } &&
                    caller.IsExcludedSpecificationSyntax(clause))
            { continue; }
            if (statement is not (LocalDeclarationStatementSyntax { UsingKeyword.RawKind: 0, AwaitKeyword.RawKind: 0 } or
                ExpressionStatementSyntax or IfStatementSyntax))
            { return false; }
            foreach (var node in statement.DescendantNodesAndSelf())
            {
                if (!Spend() || node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or QueryExpressionSyntax or
                    UsingStatementSyntax or TryStatementSyntax or LockStatementSyntax or FixedStatementSyntax or UnsafeStatementSyntax or
                    AwaitExpressionSyntax or YieldStatementSyntax or GotoStatementSyntax or LabeledStatementSyntax or
                    RefExpressionSyntax or RefTypeSyntax or MakeRefExpressionSyntax or
                    RefValueExpressionSyntax or RefTypeExpressionSyntax or StackAllocArrayCreationExpressionSyntax or
                    ImplicitStackAllocArrayCreationExpressionSyntax or ArgumentSyntax { RefKindKeyword.RawKind: not 0 } ||
                    CSharpOperationSemantics.IsPointerTypeSyntax(node) ||
                    node.IsKind(SyntaxKind.AddressOfExpression) ||
                    node is IdentifierNameSyntax name && functions.Contains(name.Identifier.ValueText))
                { return false; }
            }
        }
        return true;
    }

    private bool ReturnsCallerSpan(IMethodSymbol getter, IOperation? instance)
    {
        return getter is
        {
            MethodKind: MethodKind.PropertyGet, IsReadOnly: true, IsStatic: false, Parameters.IsEmpty: true,
            ReturnsByRef: false, ReturnsByRefReadonly: false, ContainingType: { TypeKind: TypeKind.Struct, IsRefLikeType: false },
            AssociatedSymbol: IPropertySymbol property, ReturnType: INamedTypeSymbol result
        } && IsCallerSpanSource(property, instance) &&
            CSharpOperationSemantics.IsOpaqueDomain(getter.ContainingType) && !CSharpOperationSemantics.IsModeledStruct(getter.ContainingType) &&
            CSharpOperationSemantics.IsBoundFrameworkType(result, "System.ReadOnlySpan`1", _compilation) &&
            !getter.GetAttributes().Any(IsUnscopedRefAttribute) &&
            !property.GetAttributes().Any(IsUnscopedRefAttribute);
    }

    private bool IsCallerSpanSource(IPropertySymbol property, IOperation? instance)
    {
        // A by-value foreach item of ReadOnlyMemory<T> cannot borrow the iteration slot.
        // Its framework Span getter views the backing memory, even when the item is a copy.
        return instance switch
        {
            IParameterReferenceOperation { Parameter: { RefKind: RefKind.None, ScopedKind: ScopedKind.None } source } =>
                SymbolEqualityComparer.Default.Equals(source.ContainingSymbol, Root),
            ILocalReferenceOperation { Local: { IsForEach: true, RefKind: RefKind.None, ScopedKind: ScopedKind.None } item } =>
                SymbolEqualityComparer.Default.Equals(item.ContainingSymbol, Root) && property.Name == "Span" &&
                CSharpOperationSemantics.IsBoundFrameworkType(property.ContainingType, "System.ReadOnlyMemory`1", _compilation),
            _ => false
        };
    }

    internal static bool IsOmittedNullArray(IParameterSymbol parameter, IArgumentOperation? argument)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        return parameter is { Type: IArrayTypeSymbol, HasExplicitDefaultValue: true, ExplicitDefaultValue: null } &&
            (parameter.RefKind == RefKind.None ||
                parameter.RefKind.IsReadOnlyParameter() && CSharpOperationSemantics.IsAdmittedArray(parameter.Type)) &&
            !CSharpOperationSemantics.IsValueDomain(parameter.Type) &&
            argument is { ArgumentKind: ArgumentKind.DefaultValue, IsImplicit: true, Value.ConstantValue: { HasValue: true, Value: null } };
    }

    internal static bool IsOmittedNullDynamic(IParameterSymbol parameter, IArgumentOperation? argument)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        return parameter is { RefKind: RefKind.None, Type.TypeKind: TypeKind.Dynamic, HasExplicitDefaultValue: true, ExplicitDefaultValue: null } &&
            argument is { ArgumentKind: ArgumentKind.DefaultValue, IsImplicit: true, Value.ConstantValue: { HasValue: true, Value: null } };
    }

    private bool HasCallerLifetime(IOperation value, RefKind kind, TotalLoweringContext caller)
    {
        // The root struct receiver is caller-owned even though Roslyn does not expose it as a parameter.
        if (kind != RefKind.None && value is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } &&
            HasCallerLifetimeReceiver(value, caller))
        { return true; }
        if (kind == RefKind.None && value is ICollectionExpressionOperation { Type: INamedTypeSymbol { Arity: 1 } span } &&
            (CSharpOperationSemantics.IsBoundFrameworkType(span, "System.ReadOnlySpan`1", _compilation) ||
                CSharpOperationSemantics.IsBoundFrameworkType(span, "System.Span`1", _compilation)))
        { return true; }
        if (kind == RefKind.None && value is IPropertyReferenceOperation { Property.GetMethod: { } getter } read &&
            ReturnsCallerSpan(getter, read.Instance))
        { return true; }
        if (kind == RefKind.None && (CSharpOperationSemantics.IsStringSpan(value, _compilation) ||
                CSharpOperationSemantics.IsArraySpan(value, _compilation)))
        { return true; }
        if (kind == RefKind.None && value is IConversionOperation spanToReadOnly &&
            CSharpOperationSemantics.IsSpanToReadOnlySpan(spanToReadOnly, _compilation))
        { value = spanToReadOnly.Operand; }
        if (kind == RefKind.None && value is IInvocationOperation
            {
                TargetMethod: { Name: "Slice", IsStatic: false, ReturnsByRef: false, ReturnsByRefReadonly: false } slice,
                Instance: IParameterReferenceOperation source
            } && slice.Parameters.Length is 1 or 2 &&
            slice.Parameters.All(static p => p is { RefKind: RefKind.None, Type.SpecialType: SpecialType.System_Int32 }) &&
            (CSharpOperationSemantics.IsBoundFrameworkType(slice.ContainingType, "System.ReadOnlySpan`1", _compilation) ||
                CSharpOperationSemantics.IsBoundFrameworkType(slice.ContainingType, "System.Span`1", _compilation)))
        { value = source; }
        if (kind == RefKind.None && value is IImplicitIndexerReferenceOperation
            {
                Instance: IParameterReferenceOperation implicitSource,
                IndexerSymbol: IMethodSymbol { Name: "Slice", IsStatic: false, ReturnsByRef: false, ReturnsByRefReadonly: false, Parameters.Length: 2 } implicitSlice
            } &&
            (CSharpOperationSemantics.IsBoundFrameworkType(implicitSlice.ContainingType, "System.ReadOnlySpan`1", _compilation) ||
                CSharpOperationSemantics.IsBoundFrameworkType(implicitSlice.ContainingType, "System.Span`1", _compilation)))
        { value = implicitSource; }
        if (kind == RefKind.None && value is ILocalReferenceOperation local && IsBufferWriterSpan(local.Local))
        { return true; }
        return value is IParameterReferenceOperation { Parameter.ScopedKind: ScopedKind.None } input &&
            SymbolEqualityComparer.Default.Equals(input.Parameter.ContainingSymbol, Root) &&
            (kind == RefKind.None || kind == RefKind.Ref && input.Parameter.RefKind == RefKind.Ref ||
                kind == RefKind.In && input.Parameter.RefKind == RefKind.None &&
                    CSharpOperationSemantics.IsBoundFrameworkType(input.Type, "System.ReadOnlySpan`1", _compilation));
    }

    private bool IsBufferWriterSpan(ILocalSymbol local)
    {
        // The span borrows storage from the caller's writer. Reassignment could replace
        // it with a span backed by the current frame, so check the entire local lifetime.
        if (local is not { RefKind: RefKind.None, ScopedKind: ScopedKind.None, DeclaringSyntaxReferences.Length: 1 } ||
            !SymbolEqualityComparer.Default.Equals(local.ContainingSymbol, Root) ||
            !CSharpOperationSemantics.IsBoundFrameworkType(local.Type, "System.Span`1", _compilation) ||
            local.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not VariableDeclaratorSyntax
            {
                Initializer.Value: InvocationExpressionSyntax invocation,
                Parent: VariableDeclarationSyntax { Variables.Count: 1, Parent: LocalDeclarationStatementSyntax statement }
            })
        { return false; }

        var model = CompilationModelProvider.GetSemanticModel(_compilation, statement.SyntaxTree);
        return model.GetOperation(invocation, cancellationToken) is IInvocationOperation
        {
            TargetMethod: { Name: "GetSpan", IsStatic: false, ReturnsByRef: false, ReturnsByRefReadonly: false } getter,
            Instance: IParameterReferenceOperation { Parameter: { RefKind: RefKind.Ref, ScopedKind: ScopedKind.None } writer }
        } && SymbolEqualityComparer.Default.Equals(writer.ContainingSymbol, Root) &&
            CSharpOperationSemantics.IsBoundFrameworkType(getter.ContainingType, "System.Buffers.IBufferWriter`1", _compilation) &&
            RegionDataFlow.Analyze(model, statement) is { Succeeded: true } flow &&
            !flow.WrittenOutside.Contains(local, SymbolEqualityComparer.Default);
    }

    internal static TotalSourceCallSession CreatePrepared(Compilation compilation,
        Func<TotalLoweringContext, bool> prepareCallee, ResolveTotalIlBody? resolveIl, CancellationToken cancellationToken,
        Func<IMethodSymbol, TotalScalarCallModel?>? resolveScalarModel = null,
        Func<TotalLoweringContext, TotalIlBody, bool>? prepareMetadata = null,
    bool opaqueCalls = false, Func<IMethodSymbol, IrOpaqueCallEffects?>? opaqueEffects = null,
    bool approximateElementReads = false, bool pinElementReads = false, bool captureResourceLoopEntries = false,
    Func<TotalLoweringContext, bool>? prepareMetadataCallee = null, bool refusesExpansion = false,
    int budgetScale = 1, bool unknownInitializerCalls = false,
        bool refusesOnlyPlainCalls = false)
    {
        ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        ArgumentNullGuard.NotNull(prepareCallee, nameof(prepareCallee));
        var session = new TotalSourceCallSession(compilation, prepareCallee, resolveIl, cancellationToken, resolveScalarModel, prepareMetadata,
            opaqueCalls, opaqueEffects, approximateElementReads, pinElementReads, captureResourceLoopEntries, prepareMetadataCallee)
        {
            RefusesExpansion = refusesExpansion,
            RefusesOnlyPlainCalls = refusesOnlyPlainCalls,
            UnknownInitializerCalls = unknownInitializerCalls
        };
        session._budget.Scale = budgetScale;
        return session;
    }

    internal TotalLoweringContext? PrepareMetadataCallee(TotalLoweringContext caller, IMethodSymbol method)
    {
        caller = RepositoryParameterGuard.NotNull(caller, nameof(caller));
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        if (prepareMetadataCallee == null || !Spend(method.Parameters.Length + 1) ||
            method.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.Constructor) &&
                method is not { MethodKind: MethodKind.UserDefinedOperator, Parameters.Length: 2 } ||
            method.IsVirtual || method.IsOverride || method.IsAbstract || method.ContainingType.TypeKind == TypeKind.Interface ||
            method.IsAsync || method.IsExtern || method.IsVararg || method.ReducedFrom != null ||
            !method.DeclaringSyntaxReferences.IsEmpty ||
            SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, _compilation.Assembly) ||
            method.IsGenericMethod || IsInGenericType(method.ContainingType) ||
            method.Parameters.Length > 128 ||
            method.Parameters.Any(parameter => parameter.RefKind != RefKind.None || parameter.IsParams ||
                !CSharpOperationSemantics.IsValueDomain(parameter.Type)))
        { return null; }
        var frame = caller.CreateFrame(method);
        return prepareMetadataCallee(frame) &&
            !(frame.SourceCallPreconditions.IsEmpty && frame.MetadataCallPreconditions.IsEmpty &&
                frame.ExportedCallPreconditions.IsEmpty) ? frame : null;

        static bool IsInGenericType(INamedTypeSymbol? type)
        {
            for (; type != null; type = type.ContainingType)
            {
                if (type.IsGenericType)
                { return true; }
            }
            return false;
        }
    }

    internal bool HasNoPreconditions(TotalLoweringContext caller, IMethodSymbol method)
    {
        caller = RepositoryParameterGuard.NotNull(caller, nameof(caller));
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        var frame = caller.CreateFrame(method.OriginalDefinition);
        frame.AwaitsAsync = method.IsAsync;
        frame.BindsEventAccessorContract = method.MethodKind is MethodKind.EventAdd or MethodKind.EventRemove;
        frame.BindsInterfaceDeclarationContract = method is
        {
            IsStatic: false, IsAbstract: true, MethodKind: MethodKind.Ordinary, ContainingType.TypeKind: TypeKind.Interface
        };
        frame.WritesBackReferences = true;
        frame.ForgetsReferenceOutputs = true;
        return prepareCallee != null && Spend(method.Parameters.Length + 1) && prepareCallee(frame) &&
            frame.SourceCallPreconditions.IsEmpty;
    }

    internal bool MetadataRequiresEnabled => prepareMetadata != null;
    internal bool OpaqueCalls { get; } = opaqueCalls;
    internal bool UnknownInitializerCalls { get; private init; }
    internal Func<IMethodSymbol, IrOpaqueCallEffects?>? OpaqueEffects { get; } = opaqueEffects;
    internal bool ApproximateElementReads { get; } = approximateElementReads;
    internal bool PinElementReads { get; } = pinElementReads;
    internal bool CaptureResourceLoopEntries { get; } = captureResourceLoopEntries;
    internal bool PrepareMetadata(TotalLoweringContext frame, TotalIlBody body)
    { body = RepositoryParameterGuard.NotNull(body, nameof(body)); frame = RepositoryParameterGuard.NotNull(frame, nameof(frame)); return prepareMetadata?.Invoke(frame, body) ?? true; }

    internal TotalScalarCallModel? PrepareScalarCall(IInvocationOperation invocation, TotalLoweringContext? caller = null)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        var method = invocation.TargetMethod;
        if (invocation.Instance != null || !method.IsStatic || method.Parameters.Length > 128 ||
            invocation.Arguments.Length != method.Parameters.Length ||
            method.Parameters.Any(parameter => parameter.RefKind != RefKind.None))
        { return null; }
        var ordinals = ImmutableHashSet.CreateBuilder<int>();
        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter is not { } parameter ||
                !SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, method) ||
                !ordinals.Add(parameter.Ordinal) || argument.ArgumentKind is not (ArgumentKind.Explicit or ArgumentKind.DefaultValue))
            { return null; }
        }
        if (caller != null && method is { Name: "Empty", ContainingType.SpecialType: SpecialType.System_Array, TypeArguments.Length: 1 })
        { method = method.ConstructedFrom.Construct(caller.RuntimeType(method.TypeArguments[0])); }
        var model = resolveScalarModel?.Invoke(method);
        return model != null && model.ParameterCount == method.Parameters.Length && Spend(method.Parameters.Length + 1)
            ? model : null;
    }

    internal bool Spend(int amount = 1)
    { return _budget.Spend(amount); }

    internal ImmutableArray<ISymbol> CapturedStorage(IMethodSymbol owner, Action spend)
    {
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        spend = RepositoryParameterGuard.NotNull(spend, nameof(spend));
        _unrepeatable++;
        if (!_capturedStorage.TryGetValue(owner, out var captures))
        {
            captures = AnonymousFunctionCreation.OwnerCapturedStorage(owner, _compilation, spend, cancellationToken);
            if (!captures.IsDefault)
            { _capturedStorage.Add(owner, captures); }
        }
        return captures;
    }

    internal bool MayBeCaptured(ISymbol variable, SyntaxNode call, Action spend)
    {
        variable = RepositoryParameterGuard.NotNull(variable, nameof(variable));
        call = RepositoryParameterGuard.NotNull(call, nameof(call));
        spend = RepositoryParameterGuard.NotNull(spend, nameof(spend));
        var declaring = variable.ContainingSymbol as IMethodSymbol;
        var owner = declaring;
        while (owner is { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction, ContainingSymbol: IMethodSymbol outer })
        { owner = outer; }
        if (owner == null)
        { return true; }
        var captures = SymbolEqualityComparer.Default.Equals(owner, declaring) ? CapturedStorage(owner, spend)
            : AnonymousFunctionCreation.OwnerCapturedStorage(owner, _compilation, spend, cancellationToken, nested: true);
        return captures.IsDefault || captures.Contains(variable, SymbolEqualityComparer.Default) &&
            !IsCapturedOnlyAfter(variable, owner, call, spend);
    }

    private bool IsCapturedOnlyAfter(ISymbol variable, IMethodSymbol owner, SyntaxNode call, Action spend)
    {
        var declaration = owner.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
        if (call.SyntaxTree != declaration.SyntaxTree || !declaration.Span.Contains(call.Span) ||
            call.Ancestors().TakeWhile(node => node != declaration).Any(static node =>
                node is ForStatementSyntax or CommonForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax))
        { return false; }
        var model = CompilationModelProvider.GetSemanticModel(_compilation, declaration.SyntaxTree);
        foreach (var node in declaration.DescendantNodes())
        {
            spend();
            if (node is GotoStatementSyntax)
            { return false; }
            if (node is not IdentifierNameSyntax name || name.Identifier.ValueText != variable.Name)
            { continue; }
            SyntaxNode? lambda = null;
            var local = false;
            foreach (var enclosing in node.Ancestors().TakeWhile(ancestor => ancestor != declaration))
            {
                if (enclosing is AnonymousFunctionExpressionSyntax or QueryExpressionSyntax)
                { lambda = enclosing; }
                local |= enclosing is LocalFunctionStatementSyntax;
            }
            if ((local || lambda != null && lambda.SpanStart < call.Span.End) &&
                SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(name, cancellationToken).Symbol, variable))
            { return false; }
        }
        return true;
    }

    internal LoweringWorkBudget.Snapshot Mark()
    { return _budget.Mark(); }

    internal bool Enter(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        if (!Spend())
        { _unrepeatable++; return false; }
        if (_active.Count >= 256)
        {
            _unrepeatable++;
            SawActiveRecursion = true;
            return false;
        }
        if (_active.Count == 0)
        { Root ??= method; }
        if (!_active.Add(method))
        {
            _unrepeatable++;
            SawActiveRecursion = true;
            return false;
        }
        if (_recording > 0)
        {
            _asked.Add(method);
            _deepest = Math.Max(_deepest, _active.Count);
        }
        return true;
    }

    internal IMethodSymbol? Root { get; private set; }

    internal bool IsRecursiveRootCall(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return Root is { MethodKind: MethodKind.Ordinary } root && SymbolEqualityComparer.Default.Equals(method, root) && IsActive(method);
    }

    internal bool IsActive(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        var active = _active.Contains(method) || _active.Contains(method.OriginalDefinition);
        if (active)
        { _unrepeatable++; }
        else if (_recording > 0)
        { _asked.Add(method); }
        return active;
    }

    internal void Leave(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        _active.Remove(method);
    }

    internal TotalIlBody? PrepareIl(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        _unrepeatable++;
        if (resolveIl == null || !Spend(method.Parameters.Length + 1) || _activeIl.Contains(IlKey(method)))
        { return null; }
        return resolveIl(method, cancellationToken);
    }

    internal bool EnterIl(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        _unrepeatable++;
        if (!Spend() || _active.Count + _activeIl.Count >= 256)
        { return false; }
        var key = IlKey(method);
        return _activeIl.Add(key);
    }

    internal void LeaveIl(IMethodSymbol method)
    { method = RepositoryParameterGuard.NotNull(method, nameof(method)); _activeIl.Remove(IlKey(method)); }

    internal bool RunsWithOpaqueParams(IMethodSymbol method, IArrayCreationOperation array)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        array = RepositoryParameterGuard.NotNull(array, nameof(array));
        if (!OpaqueCalls || !UnknownInitializerCalls && (Root?.MethodKind != MethodKind.AnonymousFunction || method.IsAsync) ||
            method.MethodKind is not (MethodKind.Ordinary or MethodKind.Constructor) ||
            method.ContainingType.TypeKind != TypeKind.Class &&
                (method.MethodKind != MethodKind.Constructor || !CSharpOperationSemantics.IsModeledStruct(method.ContainingType)) ||
            method.ReturnType.IsRefLikeType ||
            !HasOnlyNonRefLikeByValueParameters(method) ||
            CSharpOperationSemantics.IsSupportedArrayCreation(array) ||
            CSharpOperationSemantics.IsSupportedElementwiseArrayInitializer(array))
        { return false; }
        return true;
    }

    internal static bool IsEmptyParamsArray(IArgumentOperation argument)
    {
        argument = RepositoryParameterGuard.NotNull(argument, nameof(argument));
        return argument.ArgumentKind == ArgumentKind.ParamArray && argument.Parameter?.IsParams == true &&
            argument.Value is IArrayCreationOperation
            {
                IsImplicit: true, Initializer.ElementValues.Length: 0,
                DimensionSizes.Length: 1, Type: IArrayTypeSymbol { IsSZArray: true }
            } creation &&
            creation.DimensionSizes[0].ConstantValue is { HasValue: true, Value: 0 };
    }

    internal (IMethodSymbol Method, TotalScalarCallModel Model)? PrepareEmptyParamsArray(IArgumentOperation argument,
        TotalLoweringContext? caller = null)
    {
        if (!IsEmptyParamsArray(argument) || !Spend() || argument.Value.Type is not IArrayTypeSymbol array)
        { return null; }
        return EmptyArrayModel((IArrayTypeSymbol)(caller?.RuntimeType(array) ?? array));
    }

    internal (IMethodSymbol Method, TotalScalarCallModel Model)? PrepareEmptyArray(ITypeSymbol element)
    {
        element = RepositoryParameterGuard.NotNull(element, nameof(element));
        var array = _compilation.CreateArrayTypeSymbol(element);
        return CSharpOperationSemantics.IsVectorValue(array) && Spend() ? EmptyArrayModel(array) : null;
    }

    private (IMethodSymbol Method, TotalScalarCallModel Model)? EmptyArrayModel(IArrayTypeSymbol array)
    {
        var emptyMethods = _compilation.GetSpecialType(SpecialType.System_Array).GetMembers("Empty")
            .OfType<IMethodSymbol>().Where(method => method.IsStatic && method.DeclaredAccessibility == Accessibility.Public &&
                method.Arity == 1 && method.Parameters.IsEmpty &&
                method.ReturnType is IArrayTypeSymbol { IsSZArray: true } returned &&
                SymbolEqualityComparer.Default.Equals(returned.ElementType, method.TypeParameters[0])).ToImmutableArray();
        if (emptyMethods.Length != 1 || !Spend(emptyMethods.Length))
        { return null; }
        var empty = emptyMethods[0].Construct(array.ElementType);
        var model = resolveScalarModel?.Invoke(empty);
        return model?.ParameterCount == 0 && SymbolEqualityComparer.Default.Equals(empty.ReturnType, array)
            ? (empty, model) : null;
    }

    // EmptyArrayModel gates ParameterCount == 0, so the empty-argument rule
    // has no parameters left to admit: it is exact exactly when it throws nothing.
    internal static bool IsExactWithNoThrows(TotalScalarCallModel model, out TotalScalarRule rule)
    {
        rule = model.Apply([]);
        return rule.Classification.IsExact && rule.Throws.IsEmpty;
    }

    private static bool IsCapturedParameterUse(IParameterReferenceOperation use)
    {
        for (var parent = use.Parent; parent != null; parent = parent.Parent)
        {
            if (parent is IVariableDeclaratorOperation { Symbol.RefKind: not RefKind.None } or IConditionalOperation { IsRef: true })
            { return true; }
            if (parent is IDeconstructionAssignmentOperation assignment && assignment.Target.DescendantsAndSelf().Contains(use))
            { return true; }
            if (parent is IAnonymousFunctionOperation lambda && !SymbolEqualityComparer.Default.Equals(lambda.Symbol, use.Parameter.ContainingSymbol) ||
                parent is ILocalFunctionOperation local && !SymbolEqualityComparer.Default.Equals(local.Symbol, use.Parameter.ContainingSymbol))
            { return true; }
        }
        return false;
    }

    private static string IlKey(IMethodSymbol method)
    { return method.ContainingAssembly.Identity + "/" + method.ContainingModule.Name + "/" + method.MetadataToken; }

    // A local function called from a sibling local function is declared by
    // the same enclosing function as its caller. That enclosing frame is
    // reachable through the caller's CaptureOwner chain exactly when the
    // caller itself shared the enclosing storage, which is also the only
    // case in which the callee's captured cells resolve to that frame.
    private static bool DeclaredByCaptureAncestor(IMethodSymbol method, TotalLoweringContext caller)
    {
        for (TotalLoweringContext? frame = caller; frame != null; frame = frame.CaptureOwner)
        {
            if (SymbolEqualityComparer.Default.Equals(method.OriginalDefinition.ContainingSymbol, frame.Target))
            { return true; }
        }
        return false;
    }

    internal bool TryPrepare(TotalLoweringContext caller, IMethodSymbol method, IOperation? instance,
        ImmutableArray<IArgumentOperation> arguments, out TotalLoweringContext? frame, out ControlFlowGraph? graph,
        bool assigned = false, bool contractOnly = false, bool constructorInitializers = false, ImmutableArray<IOperation> operands = default,
        bool referenceArguments = false, bool exactTarget = false, bool readOnlyArguments = false,
        ImmutableArray<(int Ordinal, IrVarId Storage)> sharedReferences = default, bool awaited = false, bool detached = false,
        bool unknownInitializer = false, bool unexpanded = false, bool copyResult = false, bool opaqueTask = false,
        bool chainedConstructor = false, INamedTypeSymbol? initializedOwner = null, bool projectReferenceReturn = false,
        bool staticFreeConstruction = false)
    {
        caller = RepositoryParameterGuard.NotNull(caller, nameof(caller));
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        var effectiveMethod = method.PartialImplementationPart ?? method;
        var opaqueAsync = contractOnly && (unexpanded || unknownInitializer) && (detached || awaited) && effectiveMethod.IsAsync &&
            (CanBindOpaqueAsync(effectiveMethod) || opaqueTask && (awaited || detached) && CanBindOpaqueTask(effectiveMethod) ||
                (!awaited || opaqueTask) && effectiveMethod.MethodKind == MethodKind.LocalFunction && IsAdmittedLocalAsync(effectiveMethod, allowPooling: awaited && opaqueTask) ||
                unknownInitializer && TotalLoweringContext.IsAdmittedAsync(effectiveMethod.OriginalDefinition));
        var opaqueAwait = opaqueAsync && awaited;
        var asyncLocalIterator = !contractOnly && !awaited && !detached && TotalLoweringContext.IsStaticLocalAsyncIterator(method);
        var asynchronous = (awaited || detached) && method.IsAsync && !contractOnly && TotalLoweringContext.IsAdmittedAsync(method.OriginalDefinition);
        detached = asynchronous && !awaited;
        awaited = asynchronous && awaited;
        if (arguments.IsDefault)
        { throw new ArgumentNullException(nameof(arguments)); }
        var conversion = contractOnly && unexpanded && method.MethodKind == MethodKind.Conversion;
        var sourceOperator = method.MethodKind == MethodKind.UserDefinedOperator || conversion;
        var mismatched = !operands.IsDefault && (!sourceOperator || !arguments.IsEmpty || assigned ||
            operands.Length != method.Parameters.Length || operands.Any(static operand => operand is null));
        var argumentCount = operands.IsDefault ? arguments.Length : operands.Length;
        frame = null;
        graph = null;
        if (mismatched || !Spend(method.Parameters.Length + 1))
        { return false; }
        readOnlyArguments |= conversion && !operands.IsDefault && operands.Length == 1 &&
            operands[0].Type is INamedTypeSymbol { TypeKind: TypeKind.Struct, IsRefLikeType: false } &&
            operands[0] is (IInvocationOperation { TargetMethod: { ReturnsByRef: false, ReturnsByRefReadonly: false } } or
                IPropertyReferenceOperation { Property: { ReturnsByRef: false, ReturnsByRefReadonly: false } }) &&
            method.Parameters[0].RefKind == RefKind.In;
        // A static helper can return the same nested vector as T, T[] or T[][].
        // Bind the corresponding type argument in both the parameter and result slots.
        var nestedVectorReturn = method.IsStatic && method.MethodKind == MethodKind.Ordinary &&
            CSharpOperationSemantics.IsNestedVector(method.ReturnType);
        bool? collectionElementSpecialization = null;
        var mixedArrayResult = method.IsStatic && method.MethodKind == MethodKind.Ordinary &&
            CSharpOperationSemantics.HasJaggedReturn(method) && !CSharpOperationSemantics.IsNestedVector(method.ReturnType);
        ITypeSymbol? KnownSourceValue(ITypeSymbol? type)
        {
            if (nestedVectorReturn && (SymbolEqualityComparer.Default.Equals(type, method.ReturnType) ||
                type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }))
            { return type; }
            collectionElementSpecialization ??= method.OriginalDefinition.Parameters.Any(parameter =>
                TotalLoweringContext.IsCollectionReceiverType(parameter.Type));
            var known = collectionElementSpecialization.Value ? caller.KnownValueType(type) : caller.KnownSourceSpecialization(type);
            if (known != null || !mixedArrayResult)
            { return known; }
            if (SymbolEqualityComparer.Default.Equals(type, method.ReturnType))
            { return type; }
            return type is IArrayTypeSymbol { IsSZArray: false } or INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }
                ? caller.KnownValueType(type) : null;
        }

        // A rectangular level is stored as a reference. Match each declared
        // rank before using the remaining concrete type as the generic argument.
        bool IsMixedArraySpecialization(ITypeSymbol actual, ITypeSymbol declared)
        {
            if (!mixedArrayResult || !CSharpOperationSemantics.IsAdmittedArray(actual))
            { return false; }
            while (actual is IArrayTypeSymbol array && declared is IArrayTypeSymbol definition)
            {
                if (array.Rank != definition.Rank || array.IsSZArray != definition.IsSZArray)
                { return false; }
                actual = array.ElementType;
                declared = definition.ElementType;
            }
            return declared is ITypeParameterSymbol && KnownSourceValue(actual) != null;
        }
        bool IsNestedVectorSpecialization(ITypeSymbol actual, ITypeSymbol declared)
        {
            if (!nestedVectorReturn || !CSharpOperationSemantics.IsNestedVector(actual) ||
                declared is not IArrayTypeSymbol { IsSZArray: true })
            { return false; }
            while (actual is IArrayTypeSymbol actualArray && declared is IArrayTypeSymbol declaredArray)
            {
                actual = actualArray.ElementType;
                declared = declaredArray.ElementType;
            }
            return declared is ITypeParameterSymbol && KnownSourceValue(actual) != null;
        }
        var nativeImplementation = method.PartialImplementationPart is { IsExtern: true } nativePart && nativePart.GetDllImportData() != null;
        var nativeImport = contractOnly && unexpanded && method.IsExtern && method.IsStatic &&
            method.MethodKind == MethodKind.Ordinary && method.ContainingType.TypeKind == TypeKind.Class &&
            !method.IsVararg && (method.GetDllImportData() != null || nativeImplementation);
        var valueReturnSpecialization = method.OriginalDefinition.ReturnType is ITypeParameterSymbol &&
            KnownSourceValue(method.ReturnType) != null ||
            IsNestedVectorSpecialization(method.ReturnType, method.OriginalDefinition.ReturnType);
        var opaqueMethod = contractOnly && (unexpanded || unknownInitializer) && method.MethodKind == MethodKind.Ordinary;
        var opaqueLocalCall = contractOnly && unexpanded && method.MethodKind == MethodKind.LocalFunction;
        var opaqueConstructor = contractOnly && method.MethodKind == MethodKind.Constructor &&
            (method.ContainingType.TypeKind == TypeKind.Class ||
                chainedConstructor && method.ContainingType.TypeKind == TypeKind.Struct);
        var opaqueCallable = opaqueMethod || opaqueLocalCall || opaqueConstructor || conversion ||
            contractOnly && unexpanded && method.MethodKind == MethodKind.UserDefinedOperator ||
            contractOnly && (unexpanded || unknownInitializer) &&
            method.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet;
        var vectorCall = method.MethodKind is MethodKind.Ordinary or MethodKind.LocalFunction or
            MethodKind.PropertyGet or MethodKind.PropertySet && !method.IsAsync && !method.IsExtern;
        var dynamicCallable = !method.IsVararg && method.MethodKind is MethodKind.Ordinary or MethodKind.LocalFunction or
            MethodKind.PropertyGet or MethodKind.PropertySet;
        var extension = opaqueMethod && instance != null && method.ContainingType.IsExtension;
        if (extension && (!UnknownInitializerCalls || method.IsAsync && !opaqueAwait || method.IsExtern ||
            method.ReturnType.IsRefLikeType || method.ReturnsByRef || method.ReturnsByRefReadonly ||
            method.ContainingType.ContainingType is not { TypeKind: TypeKind.Class, IsStatic: true } extensionClass ||
            method.ContainingType.ExtensionParameter is not { RefKind: RefKind.None, Type.IsRefLikeType: false } ||
            instance?.Type is not { IsRefLikeType: false } receiverType ||
            !CSharpOperationSemantics.IsValueDomain(receiverType) || receiverType is ITypeParameterSymbol { AllowsRefLikeType: true } ||
            !HasNoTypeInitialization(extensionClass)))
        { return false; }
        var referenceCopy = (opaqueMethod || contractOnly && unexpanded && method.MethodKind == MethodKind.PropertyGet) &&
            copyResult && (method.ReturnsByRef || method.ReturnsByRefReadonly) &&
            !method.IsExtern &&
            (method.ContainingType.TypeKind == TypeKind.Class || method.IsStatic && method.ContainingType.TypeKind == TypeKind.Struct && method.MethodKind == MethodKind.Ordinary ||
                !method.IsStatic && method.ContainingType.TypeKind == TypeKind.Struct) &&
            !method.ReturnType.IsRefLikeType;
        var projectedReferenceReturn = projectReferenceReturn && (method.ReturnsByRef || method.ReturnsByRefReadonly) &&
            !method.IsExtern && CSharpOperationSemantics.IsAdmittedReferenceReturnType(method.ReturnType);
        if (!contractOnly && IsActive(method))
        {
            SawActiveRecursion = true;
            return false;
        }
        if (method.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.Constructor or
                MethodKind.LocalFunction) && !(sourceOperator && !operands.IsDefault) ||
            assigned != (method.MethodKind == MethodKind.PropertySet) ||
            (method.MethodKind == MethodKind.Constructor
                ? instance != null || !CSharpOperationSemantics.IsDirectObjectConstructor(method, constructorInitializers,
                    cancellationToken, allowMetadataBase: OpaqueCalls && chainedConstructor) &&
                    !(contractOnly && (method.ContainingType.TypeKind == TypeKind.Class ||
                        CSharpOperationSemantics.IsUnmodeledSourceStruct(method.ContainingType) ||
                        chainedConstructor && method.ContainingType.TypeKind == TypeKind.Struct ||
                        unknownInitializer && method.ContainingType.TypeKind == TypeKind.Struct))
                : method.MethodKind == MethodKind.LocalFunction ? instance != null : method.IsStatic != (instance == null)) ||
            instance != null && !extension && (instance.Type?.IsReferenceType != true || !method.ContainingType.IsReferenceType) &&
                !(SymbolEqualityComparer.Default.Equals(instance.Type, method.ContainingType) &&
                    (CSharpOperationSemantics.IsModeledStruct(method.ContainingType) ||
                     contractOnly && (unexpanded || unknownInitializer && method.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet) &&
                         CanOmitStructReceiver(method, instance, caller))) ||
            !exactTarget && (method.IsVirtual || method.IsOverride) || method.IsAbstract ||
            method.IsAsync && !asynchronous && !unknownInitializer && !opaqueAsync && !asyncLocalIterator ||
            method.IsExtern && !nativeImport ||
            method.ReducedFrom != null || !(referenceCopy || projectedReferenceReturn) && (method.ReturnsByRef || method.ReturnsByRefReadonly) ||
            method.PartialDefinitionPart != null || method.PartialImplementationPart is { } implementation &&
                !(contractOnly && unexpanded && (!implementation.IsAsync || opaqueAsync) &&
                    method.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet &&
                    (!implementation.IsExtern || nativeImplementation) && !implementation.IsVararg && implementation.DeclaringSyntaxReferences.Length == 1 &&
                    SymbolEqualityComparer.Default.Equals(implementation.ContainingType, method.ContainingType) &&
                    SymbolEqualityComparer.Default.Equals(implementation.ReturnType, method.ReturnType) &&
                    implementation.Parameters.Length == method.Parameters.Length &&
                    implementation.Parameters.All(p => p.RefKind == method.Parameters[p.Ordinal].RefKind &&
                        SymbolEqualityComparer.Default.Equals(p.Type, method.Parameters[p.Ordinal].Type))) ||
            !CSharpOperationSemantics.SharesValueDomain(method.ReturnType, method.OriginalDefinition.ReturnType) && !valueReturnSpecialization &&
                !IsMixedArraySpecialization(method.ReturnType, method.OriginalDefinition.ReturnType) && !opaqueCallable ||
            method.Parameters.Any(parameter => !IsCoveredReferenceKind(parameter.RefKind, referenceArguments, readOnlyArguments) ||
                parameter.IsParams && parameter.Type is not IArrayTypeSymbol { IsSZArray: true } &&
                    !(opaqueCallable && parameter.Type is INamedTypeSymbol) ||
                !CSharpOperationSemantics.IsValueDomain(parameter.Type) &&
                    !(projectedReferenceReturn && parameter.RefKind != RefKind.None &&
                        SymbolEqualityComparer.Default.Equals(parameter.Type, method.ReturnType) &&
                        !sharedReferences.IsDefaultOrEmpty && sharedReferences.Any(reference => reference.Ordinal == parameter.Ordinal)) &&
                    !((vectorCall || opaqueAsync) && CSharpOperationSemantics.IsJaggedArrayInput(parameter)) &&
                    !(vectorCall && method.IsStatic && method.MethodKind == MethodKind.Ordinary &&
                        parameter.RefKind != RefKind.None && CSharpOperationSemantics.IsAdmittedArray(parameter.Type)) &&
                    !(dynamicCallable && parameter is { RefKind: RefKind.None, Type.TypeKind: TypeKind.Dynamic }) &&
                    !(opaqueCallable &&
                        (IsOmittedNullDynamic(parameter, arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == parameter.Ordinal)) ||
                         IsOmittedNullArray(parameter, arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == parameter.Ordinal))))) ||
            !method.ReturnsVoid && !projectedReferenceReturn && !CSharpOperationSemantics.IsValueDomain(method.ReturnType) &&
                !(vectorCall && CSharpOperationSemantics.HasJaggedReturn(method)) &&
                !(method.ReturnType.TypeKind == TypeKind.Dynamic &&
                    (opaqueCallable || method.MethodKind is MethodKind.Ordinary or MethodKind.LocalFunction or MethodKind.PropertyGet)) ||
            !SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, _compilation.Assembly) ||
            method.DeclaringSyntaxReferences.Length != 1 || argumentCount + (assigned ? 1 : 0) != method.Parameters.Length)
        { return false; }
        bool HasCompatibleStructStorage(IParameterSymbol parameter)
        {
            return ((opaqueMethod || opaqueLocalCall) && referenceArguments && parameter.RefKind == RefKind.Ref ||
                    opaqueCallable && readOnlyArguments && parameter.RefKind.IsReadOnlyParameter() && !parameter.Type.IsRefLikeType) &&
                parameter.Type is INamedTypeSymbol { TypeKind: TypeKind.Struct } actual &&
                method.OriginalDefinition.Parameters[parameter.Ordinal].Type is INamedTypeSymbol declared &&
                SymbolEqualityComparer.Default.Equals(actual.OriginalDefinition, declared.OriginalDefinition) &&
                (actual.IsRefLikeType
                    ? !sharedReferences.IsDefaultOrEmpty && sharedReferences.Any(item => item.Ordinal == parameter.Ordinal)
                    : actual.IsGenericType);
        }

        var useCallSiteArguments = extension || referenceCopy || (opaqueMethod || opaqueLocalCall) && readOnlyArguments && referenceArguments;
        foreach (var parameter in method.Parameters)
        {
            var declared = method.OriginalDefinition.Parameters[parameter.Ordinal].Type;
            if (CSharpOperationSemantics.SharesValueDomain(parameter.Type, declared) ||
                parameter.RefKind == RefKind.None && IsMixedArraySpecialization(parameter.Type, declared))
            { continue; }
            if (!(assigned && parameter.Ordinal == method.Parameters.Length - 1) &&
                (declared is IArrayTypeSymbol { IsSZArray: true, ElementType: ITypeParameterSymbol } ||
                 declared is ITypeParameterSymbol && KnownSourceValue(parameter.Type) != null ||
                 parameter.RefKind == RefKind.None && IsNestedVectorSpecialization(parameter.Type, declared)))
            { continue; }
            if (!opaqueCallable || parameter.RefKind != RefKind.None && !HasCompatibleStructStorage(parameter))
            { return false; }
            useCallSiteArguments = true;
        }
        var ordinals = ImmutableHashSet.CreateBuilder<int>();
        foreach (var argument in arguments)
        {
            if (!Spend() || argument.Parameter is not { } parameter ||
                !SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, method) &&
                    !SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, method.AssociatedSymbol) ||
                !ordinals.Add(parameter.Ordinal) ||
                argument.ArgumentKind is not (ArgumentKind.Explicit or ArgumentKind.DefaultValue or ArgumentKind.ParamArray or ArgumentKind.ParamCollection) ||
                argument.ArgumentKind == ArgumentKind.ParamArray && !parameter.IsParams ||
                argument.ArgumentKind == ArgumentKind.ParamCollection && (!opaqueCallable || !parameter.IsParams || argument.Value is not ICollectionExpressionOperation) ||
                parameter.IsParams && parameter.Type is not IArrayTypeSymbol && argument.ArgumentKind != ArgumentKind.ParamCollection &&
                    (argument.ArgumentKind != ArgumentKind.Explicit || argument.IsImplicit || !argument.InConversion.IsIdentity) ||
                argument.ArgumentKind == ArgumentKind.DefaultValue &&
                    (!argument.Value.ConstantValue.HasValue && !CSharpOperationSemantics.IsOmittedOpaqueDefault(argument)))
            { return false; }
            if (parameter.IsParams && parameter.Type is not IArrayTypeSymbol)
            { useCallSiteArguments = true; }
            if (parameter.Type.TypeKind == TypeKind.Dynamic)
            {
                if (IsOmittedNullDynamic(parameter, argument))
                {
                    if (opaqueCallable && !dynamicCallable)
                    { useCallSiteArguments = true; }
                }
                else if (argument.ArgumentKind != ArgumentKind.Explicit ||
                    (opaqueAsync || asynchronous) && argument.Value is IConversionOperation { Operand.Type: { IsReferenceType: false } })
                { return false; }
            }
            if (!CSharpOperationSemantics.IsValueDomain(parameter.Type) && parameter.Type is IArrayTypeSymbol)
            {
                if (parameter.RefKind is RefKind.Ref or RefKind.Out && argument.Value is not
                    (ILocalReferenceOperation or IParameterReferenceOperation or IDeclarationExpressionOperation or IDiscardOperation))
                { return false; }
                if (IsOmittedNullArray(parameter, argument) && (opaqueCallable || OpaqueCalls && CSharpOperationSemantics.IsAdmittedArray(parameter.Type)))
                {
                    if (opaqueCallable && !CSharpOperationSemantics.IsAdmittedArray(parameter.Type))
                    { useCallSiteArguments = true; }
                }
                else if (OpaqueCalls && IsEmptyParamsArray(argument) && CSharpOperationSemantics.IsJaggedArrayInput(parameter))
                { }
                else if (OpaqueCalls && argument.ArgumentKind == ArgumentKind.ParamArray && parameter.IsParams &&
                    CSharpOperationSemantics.IsJaggedArrayInput(parameter) &&
                    SymbolEqualityComparer.Default.Equals(argument.Value.Type, parameter.Type))
                { }
                else if (argument.ArgumentKind != ArgumentKind.Explicit || !argument.InConversion.IsIdentity ||
                    !SymbolEqualityComparer.Default.Equals(argument.Value.Type, parameter.Type))
                { return false; }
            }
            if (method.MethodKind == MethodKind.LocalFunction && parameter.RefKind == RefKind.None &&
                parameter.Type is IArrayTypeSymbol { IsSZArray: true, ElementType: ITypeParameterSymbol } &&
                SymbolEqualityComparer.Default.Equals(argument.Value.Type, parameter.Type) &&
                (argument.Value is IInvocationOperation { TargetMethod: { Name: "Empty", ContainingType.SpecialType: SpecialType.System_Array }, Arguments.IsEmpty: true } ||
                    CSharpOperationSemantics.EmptyCollectionElement(argument.Value) != null))
            { continue; }
            if (method.OriginalDefinition.Parameters[parameter.Ordinal].Type is IArrayTypeSymbol { IsSZArray: true, ElementType: ITypeParameterSymbol } declaredArray &&
                !IsNestedVectorSpecialization(parameter.Type, declaredArray) &&
                (parameter.Type is not IArrayTypeSymbol { IsSZArray: true } constructed ||
                 caller.ConcreteArray(argument.Value) is not { } array || caller.Type(constructed.ElementType) != caller.Type(array.ElementType)) &&
                !IsMixedArraySpecialization(parameter.Type, method.OriginalDefinition.Parameters[parameter.Ordinal].Type))
            {
                if (!opaqueCallable || parameter.RefKind != RefKind.None)
                { return false; }
                useCallSiteArguments = true;
            }
        }
        method = method.PartialImplementationPart ?? method;
        opaqueAsync |= contractOnly && unexpanded && method.IsAsync &&
            TotalLoweringContext.IsAsyncIterator(method) && CanBindOpaqueAsync(method);
        var reference = method.DeclaringSyntaxReferences[0];
        var declaration = reference.GetSyntax(cancellationToken);
        var primaryConstructor = contractOnly && method.MethodKind == MethodKind.Constructor &&
            (method.ContainingType.TypeKind == TypeKind.Class ||
                method.ContainingType.IsRecord && CSharpOperationSemantics.IsModeledStruct(method.ContainingType) ||
                chainedConstructor && method.ContainingType.TypeKind == TypeKind.Struct) &&
            declaration is TypeDeclarationSyntax { ParameterList: not null };
        var autoAccessor = contractOnly && unknownInitializer &&
            method.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet &&
            declaration is AccessorDeclarationSyntax { Body: null, ExpressionBody: null } or ParameterSyntax;
        if (!_compilation.ContainsSyntaxTree(reference.SyntaxTree) ||
            !primaryConstructor && !autoAccessor && declaration is not (MethodDeclarationSyntax or ConstructorDeclarationSyntax or OperatorDeclarationSyntax or
                ConversionOperatorDeclarationSyntax or AccessorDeclarationSyntax { Body: not null } or
                AccessorDeclarationSyntax { ExpressionBody: not null } or
                ArrowExpressionClauseSyntax { Parent: PropertyDeclarationSyntax or IndexerDeclarationSyntax } or
                LocalFunctionStatementSyntax))
        { return false; }
        ControlFlowGraph? localGraph = null;
        var sharesOwner = false;
        var capturesReceiver = false;
        var opaqueLocal = method.MethodKind == MethodKind.LocalFunction && contractOnly && unexpanded;
        if (opaqueLocal)
        {
            if (!SymbolEqualityComparer.Default.Equals(caller.Target, Root))
            { return false; }
            if (!method.IsStatic)
            {
                if (caller.OwnerCapturedStorage(() => Spend(), this) is not { IsDefault: false } captures ||
                    !opaqueAsync && !caller.TryTrackOpaqueLocalCaptures(captures))
                { return false; }
                if (opaqueTask && !captures.IsEmpty)
                {
                    // Havoc at the call cannot cover an escaping callback that reassigns a captured
                    // variable later. Check the owner as a whole, including sibling local functions.
                    var model = CompilationModelProvider.GetSemanticModel(_compilation, reference.SyntaxTree);
                    if (!HasStableOwnerCaptures(declaration, model, captures))
                    { return false; }
                }
            }
        }
        else if (declaration is LocalFunctionStatementSyntax localFunction)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var model = CompilationModelProvider.GetSemanticModel(_compilation, reference.SyntaxTree);
            localGraph = SourceBodyGraphs.CreateGraph(declaration, method.OriginalDefinition, model, cancellationToken);
            if (localGraph == null && DeclaredByCaptureAncestor(method.OriginalDefinition, caller))
            {
                sharesOwner = !SourceBodyGraphs.SharedOwnerStorage(localFunction, method.OriginalDefinition, caller.Target, model, cancellationToken).IsDefault;
                if (!sharesOwner && OpaqueCalls && UnknownInitializerCalls && !method.IsStatic && caller.Receiver != null &&
                    caller.Target.MethodKind == MethodKind.Ordinary && caller.Target.ContainingType.TypeKind == TypeKind.Class &&
                    !SourceBodyGraphs.SharedOwnerStorage(localFunction, method.OriginalDefinition, caller.Target, model, cancellationToken, allowReceiver: true).IsDefault)
                {
                    capturesReceiver = true;
                }
                if (!sharesOwner && !capturesReceiver && !method.IsStatic && !method.IsAsync &&
                    OpaqueCalls && UnknownInitializerCalls && caller.Target.MethodKind == MethodKind.Ordinary &&
                    caller.Target.ContainingType.TypeKind == TypeKind.Class && SymbolEqualityComparer.Default.Equals(caller.Target, Root) &&
                    CanBeIterator(method) && TryCheckOwnBodyIterator(method, declaration, out var deferred) && deferred &&
                    caller.OwnerCapturedStorage(() => Spend(), this) is { IsDefault: false } captures)
                {
                    // Constructing the iterator does not execute its nested functions. A later
                    // enumeration can run them, so no captured cell may be reassigned by a closure.
                    sharesOwner = HasStableOwnerCaptures(declaration, model, captures);
                }
                if (sharesOwner || capturesReceiver)
                { localGraph = SourceBodyGraphs.CreateGraph(declaration, method.OriginalDefinition, model, cancellationToken, shareOwnerStorage: true); }
            }
            if (localGraph == null)
            { return false; }
        }
        var iterator = false;
        if (primaryConstructor || autoAccessor || unexpanded && !CanBeIterator(method))
        {
            if (!Spend())
            { return false; }
        }
        else if (!TryCheckOwnBodyIterator(method, declaration, out iterator))
        { return false; }
        if ((asyncLocalIterator || opaqueAsync && method.ReturnType.TypeKind == TypeKind.Interface) && !iterator ||
            contractOnly && !unknownInitializer && !unexpanded && !IsActive(method) && !iterator &&
                method.MethodKind != MethodKind.Constructor)
        { return false; }
        var sameType = IsCallerContainingType(caller.UncheckedTypeInitialization, caller.Target.ContainingType, method) ||
            !caller.UncheckedTypeInitialization &&
            (method.IsStatic || method.MethodKind is MethodKind.Ordinary or MethodKind.Constructor && method.ContainingType.TypeKind is TypeKind.Class or TypeKind.Struct) &&
            SymbolEqualityComparer.Default.Equals(initializedOwner, method.ContainingType);
        var mayInitialize = !sameType && !HasNoTypeInitialization(method.ContainingType) &&
            !HasNoNestedFieldInitialization(method.ContainingType);
        var coversInitializer = unexpanded && CSharpOperationSemantics.IsComputingFieldGetter(method);
        var beforeFieldInitInstance = mayInitialize && !unknownInitializer && !coversInitializer &&
            !method.IsStatic && !extension &&
            (method.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet &&
                method.ContainingType.StaticConstructors.All(static constructor => constructor.IsImplicitlyDeclared) &&
                (!contractOnly || unexpanded && (iterator || HasNoBeforeFieldInitStaticAccess(method, declaration))) ||
             // A root body with opaque calls keeps the opaque boundary below,
             // which reports the initializer's effects as incomplete.
             !(UnknownInitializerCalls && IsRoot(caller.Target)) &&
             chainedConstructor && method.MethodKind == MethodKind.Constructor &&
                method.ContainingType.TypeKind == TypeKind.Class &&
                HasNoExplicitStaticConstructor(method.ContainingType) &&
                (!contractOnly || CSharpOperationSemantics.IsDirectObjectConstructor(method, false, cancellationToken, allowSourceBase: true) &&
                    !CSharpOperationSemantics.ConstructorDispatchesOnThis(method, _compilation, cancellationToken) &&
                    HasNoBeforeFieldInitStaticAccess(method, declaration)));
        var beforeFieldInitStatic = mayInitialize && !unknownInitializer && !coversInitializer && UnknownInitializerCalls &&
            (method.IsStatic && method.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet &&
                (!method.IsAsync || opaqueAwait || detached) && (!contractOnly || unexpanded) &&
                HasNoExplicitStaticConstructor(method.ContainingType) &&
                (iterator || HasNoBeforeFieldInitStaticAccess(method, declaration)) ||
             staticFreeConstruction && !contractOnly && CanConstructWithoutStaticAccess(method));
        var beforeFieldInitChainedConstructor = mayInitialize && !unknownInitializer && !coversInitializer &&
            UnknownInitializerCalls && contractOnly && chainedConstructor && IsRoot(caller.Target) &&
            method.MethodKind == MethodKind.Constructor && method.ContainingType.TypeKind == TypeKind.Class &&
            HasNoExplicitStaticConstructor(method.ContainingType);
        if (unknownInitializer ? !mayInitialize :
            mayInitialize && !coversInitializer && !beforeFieldInitInstance && !beforeFieldInitStatic && !beforeFieldInitChainedConstructor)
        { return false; }
        var initializes = unknownInitializer || coversInitializer && mayInitialize;
        var uncheckedStaticInitializer = beforeFieldInitStatic || beforeFieldInitChainedConstructor ||
            unknownInitializer && HasNoExplicitStaticConstructor(method.ContainingType);
        // When the guard is false, unknownInitializer is false, so
        // uncheckedStaticInitializer is false too and marking is a no-op.
        if (initializes || beforeFieldInitStatic || beforeFieldInitChainedConstructor)
        { MarkInitializerTaken(uncheckedStaticInitializer); }
        if (!Spend(method.Parameters.Length * 3 + 1))
        { return false; }
        frame = caller.CreateFrame(method.OriginalDefinition);
        frame.UncheckedTypeInitialization = beforeFieldInitInstance || beforeFieldInitStatic;
        frame.AdmitsStorageInitializer = caller.AdmitsStorageInitializer ||
            (unknownInitializer && MayAdmitStorageInitializerCall(method)) ||
            beforeFieldInitInstance && ReceiverIsFreshAllocation(instance, caller, method.ContainingType);
        frame.AwaitsAsync = awaited;
        frame.DetachesAsync = detached;
        frame.BindsOpaqueAsyncCall = opaqueAsync;
        frame.CopiesReferenceResult = referenceCopy;
        if (projectedReferenceReturn)
        { frame.ProjectReferenceReturn(); }
        frame.WritesBackReferences = referenceArguments;
        frame.AdmitsReferenceParameters = readOnlyArguments && !referenceArguments && !contractOnly;
        frame.ForgetsReferenceOutputs = (referenceArguments || readOnlyArguments) && contractOnly &&
            (unexpanded || method.MethodKind == MethodKind.Constructor);
        if (sharesOwner || capturesReceiver)
        { frame.CaptureOwner = caller; }
        if (!Spend(method.TypeArguments.Length))
        { frame = null; return false; }
        for (var ordinal = 0; ordinal < method.TypeArguments.Length; ordinal++)
        {
            frame.BindRuntimeTypeArgument(method.OriginalDefinition.TypeParameters[ordinal], caller.RuntimeType(method.TypeArguments[ordinal]));
            if (KnownSourceValue(method.TypeArguments[ordinal]) is { } scalar)
            { frame.SpecializeTypeParameter(method.OriginalDefinition.TypeParameters[ordinal], scalar); }
        }
        for (var owner = method.ContainingType; owner != null; owner = owner.ContainingType)
        {
            frame.SpecializeSourceReferenceType(owner.OriginalDefinition, instance != null && !extension
                ? caller.RuntimeType(owner) : caller.SpecializeSourceType(owner)!);
            if (!Spend(owner.TypeArguments.Length + 1))
            { frame = null; return false; }
            for (var ordinal = 0; ordinal < owner.TypeArguments.Length; ordinal++)
            {
                frame.BindRuntimeTypeArgument(owner.OriginalDefinition.TypeParameters[ordinal], caller.RuntimeType(owner.TypeArguments[ordinal]));
                if (KnownSourceValue(owner.TypeArguments[ordinal]) is { } scalar)
                { frame.SpecializeTypeParameter(owner.OriginalDefinition.TypeParameters[ordinal], scalar); }
            }
        }
        foreach (var argument in arguments)
        {
            if (IsEmptyParamsArray(argument) && argument.Value.Type is IArrayTypeSymbol empty)
            { frame.SpecializeSourceReferenceType(method.OriginalDefinition.Parameters[argument.Parameter!.Ordinal].Type, caller.RuntimeType(empty)); }
            if (argument.Parameter is { RefKind: RefKind.None, Type: INamedTypeSymbol { TypeKind: TypeKind.Class, IsGenericType: true } actual } classParameter &&
                method.OriginalDefinition.Parameters[classParameter.Ordinal].Type is INamedTypeSymbol { TypeKind: TypeKind.Class } declared &&
                SymbolEqualityComparer.Default.Equals(declared.OriginalDefinition, actual.OriginalDefinition) &&
                SymbolEqualityComparer.Default.Equals(actual.ContainingAssembly, method.ContainingAssembly) &&
                !SymbolEqualityComparer.Default.Equals(declared, actual))
            { frame.SpecializeSourceReferenceType(declared, caller.RuntimeType(actual)); }
        }
        var receiverArguments = arguments.Where(argument =>
            (TotalLoweringContext.IsArrayInterface(method.OriginalDefinition.Parameters[argument.Parameter!.Ordinal].Type) ||
             method.OriginalDefinition.Parameters[argument.Parameter.Ordinal].Type is IArrayTypeSymbol { IsSZArray: true, ElementType: ITypeParameterSymbol }) &&
            caller.ConcreteArray(argument.Value) != null || caller.IsDefaultIntegerComparer(argument.Value) ||
            caller.IsIntegerComparerType(argument.Parameter.Type) && caller.IsNullableDefaultIntegerComparer(argument.Value) ||
            method.OriginalDefinition.Parameters[argument.Parameter.Ordinal].Type is ITypeParameterSymbol && KnownSourceValue(argument.Parameter.Type) != null ||
            TotalLoweringContext.IsCollectionReceiverType(method.OriginalDefinition.Parameters[argument.Parameter.Ordinal].Type)).ToImmutableArray();
        ImmutableArray<IOperation> declarationOperations = [];
        if (receiverArguments.Length != 0)
        {
            try
            {
                declarationOperations = CompilationModelProvider.GetSemanticModel(_compilation, reference.SyntaxTree)
                    .GetOperation(declaration, cancellationToken)?.DescendantsAndSelf().ToImmutableArray() ?? [];
            }
            catch (ArgumentException)
            { frame = null; return false; }
        }
        foreach (var argument in receiverArguments)
        {
            var parameter = method.OriginalDefinition.Parameters[argument.Parameter!.Ordinal];
            if (parameter.Type.IsReferenceType && argument.Parameter.Type.IsReferenceType)
            { frame.SpecializeSourceReferenceType(parameter.Type, caller.SpecializeSourceType(argument.Parameter.Type)!); }
            if (caller.IsIntegerComparerType(argument.Parameter.Type) && caller.IsNullableDefaultIntegerComparer(argument.Value))
            { frame.SpecializeNullableDefaultComparerParameter(parameter); }
            if (parameter.Type is ITypeParameterSymbol && KnownSourceValue(argument.Parameter.Type) is { } scalar)
            {
                frame.SpecializeScalarParameter(parameter, scalar);
                continue;
            }
            if ((TotalLoweringContext.IsListReceiverType(parameter.Type) || TotalLoweringContext.IsStackReceiverType(parameter.Type) ||
                TotalLoweringContext.IsHashSetReceiverType(parameter.Type) ||
                TotalLoweringContext.IsQueueReceiverType(parameter.Type)) && parameter.Type is INamedTypeSymbol declaredList &&
                declaredList.TypeArguments[0] is ITypeParameterSymbol element && argument.Parameter.Type is INamedTypeSymbol actualList &&
                KnownSourceValue(actualList.TypeArguments[0]) is { } actualElement)
            { frame.SpecializeTypeParameter(element, actualElement); }
            if (TotalLoweringContext.IsDictionaryReceiverType(parameter.Type) && parameter.Type is INamedTypeSymbol declaredDictionary &&
                argument.Parameter.Type is INamedTypeSymbol actualDictionary)
            {
                for (var ordinal = 0; ordinal < declaredDictionary.TypeArguments.Length; ordinal++)
                {
                    if (declaredDictionary.TypeArguments[ordinal] is ITypeParameterSymbol argumentType &&
                        KnownSourceValue(actualDictionary.TypeArguments[ordinal]) is { } actualType)
                    { frame.SpecializeTypeParameter(argumentType, actualType); }
                }
            }
            if (parameter.Type is IArrayTypeSymbol { IsSZArray: true } || declarationOperations.Length != 0 &&
                !declarationOperations.OfType<IParameterReferenceOperation>().Any(use =>
                    SymbolEqualityComparer.Default.Equals(use.Parameter, parameter) &&
                    (use.Parent is IAssignmentOperation assignment && assignment.Target == use ||
                     use.Parent is IArgumentOperation { Parameter.RefKind: not RefKind.None } ||
                     IsCapturedParameterUse(use))))
            {
                if (caller.ConcreteArray(argument.Value) is { } array)
                { frame.SpecializeArrayParameter(parameter, array); }
                if (caller.IsDefaultIntegerComparer(argument.Value))
                { frame.SpecializeDefaultComparerParameter(parameter); }
                if (TotalLoweringContext.IsListReceiverType(parameter.Type) && caller.IsExactList(argument.Value))
                { frame.SpecializeListParameter(parameter); }
                if (TotalLoweringContext.IsDictionaryReceiverType(parameter.Type) && caller.IsDefaultDictionaryOrigin(argument.Value))
                { frame.SpecializeDictionaryOriginParameter(parameter); }
                if (TotalLoweringContext.IsHashSetReceiverType(parameter.Type) && caller.IsDefaultHashSetOrigin(argument.Value))
                { frame.SpecializeHashSetOriginParameter(parameter); }
            }
        }
        if (frame.ForgetsReferenceOutputs && !sharedReferences.IsDefaultOrEmpty)
        {
            foreach (var (ordinal, _) in sharedReferences)
            {
                if (method.OriginalDefinition.Parameters[ordinal].Type is ITypeParameterSymbol declared &&
                    caller.KnownValueType(method.Parameters[ordinal].Type) is { } actual)
                { frame.SpecializeTypeParameter(declared, actual); }
            }
        }
        frame.RefreshSourceBindingTypes();
        var represented = true;
        foreach (var (ordinal, storage) in sharedReferences.IsDefault ? [] : sharedReferences)
        {
            var binding = frame.Parameters.Single(item => item.Parameter.Ordinal == ordinal);
            var same = caller.Factory.GetVariableInfo(storage).Type == frame.Factory.GetVariableInfo(binding.Entry).Type;
            if (!same && (opaqueMethod || opaqueLocalCall) && referenceArguments && method.Parameters[ordinal] is
                { RefKind: RefKind.Out, Type: INamedTypeSymbol { IsGenericType: true, IsReferenceType: true } })
            { useCallSiteArguments = true; }
            else
            { represented &= same || useCallSiteArguments && HasCompatibleStructStorage(method.Parameters[ordinal]); }
            if (same)
            { frame.ShareReference(binding.Parameter, storage); }
        }
        if (instance != null && !extension || capturesReceiver || constructorInitializers && method.MethodKind == MethodKind.Constructor)
        { frame.ModelReceiver(); }
        frame.UsesCallSiteArguments = useCallSiteArguments;
        if (!represented || prepareCallee == null || !prepareCallee(frame))
        { frame = null; return false; }
        if ((iterator || conversion || opaqueAsync || opaqueLocal || initializes || beforeFieldInitChainedConstructor || useCallSiteArguments ||
            unexpanded && Root?.MethodKind == MethodKind.AnonymousFunction) && !frame.SourceCallPreconditions.IsEmpty)
        { frame = null; return false; }
        if (contractOnly)
        { return true; }
        cancellationToken.ThrowIfCancellationRequested();
        if (localGraph != null)
        { graph = localGraph; return true; }
        try
        { graph = CompilationModelProvider.GetCalleeGraph(_compilation, declaration, cancellationToken); }
        catch (ArgumentException)
        { frame = null; return false; }
        return graph != null;
    }

    internal bool CanBindDelegate(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return !method.IsExtern && method.DeclaringSyntaxReferences.Length == 1 &&
            _compilation.ContainsSyntaxTree(method.DeclaringSyntaxReferences[0].SyntaxTree) &&
            HasNoTypeInitialization(method.ContainingType);
    }

    // A caller already initializing the method's containing type needs no
    // separate initializer coverage for the call.
    internal static bool IsCallerContainingType(bool uncheckedTypeInitialization, INamedTypeSymbol? callerType, IMethodSymbol method)
    {
        return !uncheckedTypeInitialization &&
            SymbolEqualityComparer.Default.Equals(callerType, method.ContainingType);
    }

    private static bool HasNoExplicitStaticConstructor(INamedTypeSymbol type)
    {
        for (var current = type; current != null; current = current.ContainingType)
        {
            if (current.StaticConstructors.Any(static constructor => !constructor.IsImplicitlyDeclared))
            { return false; }
        }
        return true;
    }

    // An allocation alone does not trigger a beforefieldinit initializer. A
    // plain constructor can run in an unchecked frame if it never reads static
    // state. Exclude instance initializers and base calls outside its body.
    internal bool CanConstructWithoutStaticAccess(IMethodSymbol constructor, bool anonymousCall = false)
    {
        var type = constructor.ContainingType;
        var result = type is { TypeKind: TypeKind.Class, IsRecord: false } &&
            CanTakeLeadingInitializer(type, anonymousCall) && HasNoExplicitStaticConstructor(type) &&
            ((type.BaseType is { SpecialType: SpecialType.System_Object } &&
                ((CSharpOperationSemantics.IsPlainConstructor(constructor, cancellationToken) &&
                    (constructor.IsImplicitlyDeclared || constructor.DeclaringSyntaxReferences.Length == 1 &&
                        !CSharpOperationSemantics.ConstructorDispatchesOnThis(constructor, _compilation, cancellationToken) &&
                        HasNoBeforeFieldInitStaticAccess(constructor, constructor.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken)))) ||
                 constructor.IsImplicitlyDeclared && HasSafeInstanceInitializersForConstruction(type))) ||
             (constructor.IsImplicitlyDeclared && type.BaseType is not { SpecialType: SpecialType.System_Object } &&
                HasStaticFreeBaseChain(type, null)) ||
             constructor is { IsImplicitlyDeclared: false, Parameters.IsEmpty: true } &&
                HasStaticFreeBaseChain(type, constructor));
        return result;
    }

    // A constructor over a source base chain runs without triggering the
    // beforefieldinit initializer when every level's instance initializers
    // avoid its own statics and every explicit parameterless constructor in
    // the chain is static-free (no this-chaining, no base-call arguments).
    // The first level uses the given constructor when supplied (explicit
    // top-level admission) and otherwise its implicit parameterless one.
    // Record levels keep the refusal conservative. A single terminal
    // metadata level is admitted: source levels (and the allocation itself)
    // never trigger the derived beforefieldinit initializer, while the
    // metadata parameterless base constructor stays an opaque call whose
    // own initializer effects that call models.
    private bool HasStaticFreeBaseChain(INamedTypeSymbol type, IMethodSymbol? firstConstructor)
    {
        if (type.SpecialType == SpecialType.System_Object || type.BaseType is { SpecialType: SpecialType.System_Object })
        { return false; }
        var first = true;
        for (var level = type; level != null && level.SpecialType != SpecialType.System_Object; level = level.BaseType)
        {
            if (!Spend() || level.TypeKind != TypeKind.Class || level.IsRecord)
            { return false; }
            if (!SymbolEqualityComparer.Default.Equals(level.OriginalDefinition.ContainingAssembly, _compilation.Assembly))
            {
                if (first || level.DeclaringSyntaxReferences.Length != 0)
                { return false; }
                return level.InstanceConstructors.Count(static constructor => constructor.Parameters.IsEmpty) == 1 &&
                    level.InstanceConstructors.FirstOrDefault(static constructor => constructor.Parameters.IsEmpty)
                        is { DeclaredAccessibility: not Accessibility.Private };
            }
            if (!HasNoExplicitStaticConstructor(level) || !HasSafeInstanceInitializersForConstruction(level))
            { return false; }
            var levelConstructor = first && firstConstructor != null ? firstConstructor :
                level.InstanceConstructors.FirstOrDefault(static constructor => constructor.Parameters.IsEmpty);
            first = false;
            if (levelConstructor == null)
            { return false; }
            if (levelConstructor.IsImplicitlyDeclared)
            { continue; }
            if (levelConstructor.DeclaringSyntaxReferences.Length != 1 ||
                !_compilation.ContainsSyntaxTree(levelConstructor.DeclaringSyntaxReferences[0].SyntaxTree) ||
                levelConstructor.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not ConstructorDeclarationSyntax declaration ||
                declaration.Initializer is { ArgumentList.Arguments.Count: > 0 } ||
                CSharpOperationSemantics.ConstructorDispatchesOnThis(levelConstructor, _compilation, cancellationToken) ||
                !HasNoBeforeFieldInitStaticAccess(levelConstructor, declaration))
            { return false; }
        }
        return true;
    }

    // An implicit constructor whose instance initializers never access the
    // type's own static storage (or allocate the type itself) runs without
    // triggering the beforefieldinit initializer, like a plain constructor.
    private bool HasSafeInstanceInitializersForConstruction(INamedTypeSymbol type)
    {
        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            if (!Spend() || !_compilation.ContainsSyntaxTree(reference.SyntaxTree) ||
                reference.GetSyntax(cancellationToken) is not TypeDeclarationSyntax declaration)
            { return false; }
            var model = CompilationModelProvider.GetSemanticModel(_compilation, declaration.SyntaxTree);
            foreach (var member in declaration.Members)
            {
                foreach (var clause in InstanceInitializerClauses.InstanceInitializerExpressions(member))
                {
                    var initializer = model.GetOperation(clause, cancellationToken);
                    if (initializer == null)
                    { return false; }
                    foreach (var child in initializer.DescendantsAndSelf())
                    {
                        if (!Spend())
                        { return false; }
                        if (child is IFieldReferenceOperation { Field: { IsStatic: true } ownField } &&
                                SymbolEqualityComparer.Default.Equals(ownField.ContainingType?.OriginalDefinition, type.OriginalDefinition) ||
                            child is IPropertyReferenceOperation { Property: { IsStatic: true } ownProperty } &&
                                SymbolEqualityComparer.Default.Equals(ownProperty.ContainingType?.OriginalDefinition, type.OriginalDefinition) ||
                            child is IInvocationOperation { TargetMethod: { IsStatic: true } ownCall } &&
                                SymbolEqualityComparer.Default.Equals(ownCall.ContainingType?.OriginalDefinition, type.OriginalDefinition) ||
                            child is IObjectCreationOperation { Type: { } ownCreation } &&
                                SymbolEqualityComparer.Default.Equals(ownCreation.OriginalDefinition, type.OriginalDefinition))
                        { return false; }
                    }
                }
            }
        }
        return true;
    }

    // A receiver local initialized directly by allocating the method's
    // containing type cannot have observed that type's statics yet: the
    // allocation itself does not run a beforefieldinit initializer. Static
    // reads in the callee are therefore the first accesses and may take the
    // storage initializer at the read site.
    private static bool IsCreationOfOwner(IOperation? operation, INamedTypeSymbol owner)
    {
        return operation is IObjectCreationOperation creation &&
            SymbolEqualityComparer.Default.Equals(creation.Type?.OriginalDefinition, owner.OriginalDefinition);
    }

    private bool ReceiverIsFreshAllocation(IOperation? instance, TotalLoweringContext caller, INamedTypeSymbol owner)
    {
        if (IsCreationOfOwner(instance, owner))
        {
            return true;
        }
        if (instance is IObjectCreationOperation)
        {
            return false;
        }
        var symbol = instance switch
        {
            ILocalReferenceOperation localReference => (ISymbol)localReference.Local,
            IFlowCaptureReferenceOperation capture => caller.StorageCaptureSymbol(capture.Id),
            _ => null
        };
        if (symbol is not ILocalSymbol { DeclaringSyntaxReferences.Length: 1 } local ||
            !Spend() ||
            local.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not VariableDeclaratorSyntax { Initializer: { } initializer } declarator ||
            !_compilation.ContainsSyntaxTree(declarator.SyntaxTree))
        { return false; }
        var model = CompilationModelProvider.GetSemanticModel(_compilation, declarator.SyntaxTree);
        return IsCreationOfOwner(model.GetOperation(initializer.Value, cancellationToken), owner);
    }

    // Allocating the factory's own type need not touch static state. Require
    // the compiler-generated constructor to do nothing beyond object..ctor.
    // The caller still scans every expression in the object initializer.
    internal bool IsStaticFreeConstruction(IMethodSymbol factory, IMethodSymbol constructor)
    {
        return UnknownInitializerCalls && OpaqueCalls &&
            factory is { IsStatic: true, MethodKind: MethodKind.Ordinary } &&
            constructor is { IsImplicitlyDeclared: true, Parameters.IsEmpty: true,
                ContainingType: { TypeKind: TypeKind.Class, IsRecord: false, IsGenericType: false,
                    BaseType.SpecialType: SpecialType.System_Object } type } &&
            SymbolEqualityComparer.Default.Equals(factory.ContainingType, type) &&
            IsOpaqueSameAssemblyType(type) &&
            HasNoExplicitStaticConstructor(type) &&
            CSharpOperationSemantics.IsDirectObjectConstructor(constructor, false, cancellationToken);
    }

    private bool HasStableOwnerCaptures(SyntaxNode declaration, SemanticModel model, ImmutableArray<ISymbol> captures)
    {
        return declaration.FirstAncestorOrSelf<MethodDeclarationSyntax>()?.Body is { } ownerBody &&
            model.GetOperation(ownerBody, cancellationToken) is { } body &&
            AnonymousFunctionCreation.HasStableNestedCaptures(body, captures, () => Spend(), cancellationToken);
    }

    private bool TryCheckOwnBodyIterator(IMethodSymbol method, SyntaxNode declaration, out bool iterator)
    {
        var definition = method.OriginalDefinition;
        if (_iterators.TryGetValue(definition, out iterator))
        { return Spend(); }
        iterator = false;
        foreach (var node in declaration.DescendantNodesAndSelf(node => ReferenceEquals(node, declaration) ||
            node is not (LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax)))
        {
            if (!Spend())
            { return false; }
            if (node is YieldStatementSyntax)
            { iterator = true; break; }
        }
        _iterators[definition] = iterator;
        _unrepeatable++;
        return true;
    }

    internal bool HasNoBeforeFieldInitStaticAccess(IMethodSymbol method, SyntaxNode declaration, int depth = 0)
    {
        var definition = method.OriginalDefinition;
        if (_beforeFieldInitStaticFree.TryGetValue(definition, out var cached))
        { return cached; }
        if (depth > 4 || !Spend())
        { return false; }
        _beforeFieldInitStaticFree[definition] = false;
        var safe = CheckBody(declaration);
        _beforeFieldInitStaticFree[definition] = safe;
        return safe;

        bool CheckBody(SyntaxNode syntax)
        {
            if (!method.IsExtern && syntax is AccessorDeclarationSyntax { Body: null, ExpressionBody: null } or ParameterSyntax)
            { return true; }
            if (!method.IsExtern && TryCheckOwnBodyIterator(method, syntax, out var isIterator) && isIterator)
            { return true; }
            var model = CompilationModelProvider.GetSemanticModel(_compilation, syntax.SyntaxTree);
            var operation = model.GetOperation(syntax, cancellationToken);
            if (operation == null)
            { return false; }
            foreach (var node in operation.DescendantsAndSelf())
            {
                if (!Spend() || !IsSafeOperation(node, model))
                { return false; }
            }
            return true;
        }

        bool IsSafeSourceType(INamedTypeSymbol type)
        {
            return !SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, _compilation.Assembly) ||
                HasNoTypeInitialization(type);
        }

        bool IsSafeSourceMethod(IMethodSymbol target)
        {
            target = target.PartialImplementationPart ?? target;
            return IsSafeSourceType(target.ContainingType) ||
                (target.IsStatic
                    ? target.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.LocalFunction &&
                        (!target.IsAsync || TotalLoweringContext.HasSupportedTaskBuilder(target)) && !target.IsExtern &&
                        !target.IsAbstract && !target.IsVirtual && !target.IsPartialDefinition &&
                        HasNoExplicitStaticConstructor(target.ContainingType)
                    : target.ContainingType.StaticConstructors.All(static constructor => constructor.IsImplicitlyDeclared)) &&
                target.DeclaringSyntaxReferences.Length == 1 &&
                _compilation.ContainsSyntaxTree(target.DeclaringSyntaxReferences[0].SyntaxTree) &&
                HasNoBeforeFieldInitStaticAccess(target, target.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken), depth + 1);
        }

        bool HasSafeInstanceInitializers(INamedTypeSymbol owner)
        {
            if (owner.DeclaringSyntaxReferences.IsEmpty)
            { return false; }
            foreach (var member in owner.GetMembers())
            {
                if (member.IsStatic || member is not (IFieldSymbol { IsConst: false } or IPropertySymbol or IEventSymbol))
                { continue; }
                foreach (var reference in member.DeclaringSyntaxReferences)
                {
                    if (!Spend() || !_compilation.ContainsSyntaxTree(reference.SyntaxTree))
                    { return false; }
                    var syntax = reference.GetSyntax(cancellationToken);
                    if (InstanceInitializerClauses.IsPartialPropertyDeclaration(syntax))
                    { return false; }
                    var clause = InstanceInitializerClauses.MemberInitializerClause(syntax);
                    if (clause == null)
                    { continue; }
                    if (member is IEventSymbol)
                    { return false; }
                    var model = CompilationModelProvider.GetSemanticModel(_compilation, reference.SyntaxTree);
                    var initializer = model.GetOperation(clause, cancellationToken);
                    if (initializer == null)
                    { return false; }
                    foreach (var child in initializer.DescendantsAndSelf())
                    {
                        if (!Spend() || !IsSafeOperation(child, model))
                        { return false; }
                    }
                }
            }
            return true;
        }

        bool IsSafeSourceConstructor(IMethodSymbol ctor, int ctorDepth)
        {
            if (ctorDepth > 4 || !Spend())
            { return false; }
            var type = ctor.ContainingType;
            if (IsSafeSourceType(type))
            { return true; }
            if (method.MethodKind is not (MethodKind.Ordinary or MethodKind.Constructor) ||
                ctor.IsExtern || ctor.IsImplicitlyDeclared ||
                type.TypeKind is not (TypeKind.Class or TypeKind.Struct) ||
                !HasNoExplicitStaticConstructor(type))
            { return false; }
            if (type.TypeKind == TypeKind.Class)
            {
                for (var ancestor = type.BaseType; ancestor != null && ancestor.SpecialType != SpecialType.System_Object; ancestor = ancestor.BaseType)
                {
                    if (!Spend() || !IsSafeSourceType(ancestor) && !HasNoExplicitStaticConstructor(ancestor))
                    { return false; }
                }
            }
            if (ctor.DeclaringSyntaxReferences.Length != 1 || !_compilation.ContainsSyntaxTree(ctor.DeclaringSyntaxReferences[0].SyntaxTree))
            { return false; }
            var syntax = ctor.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
            if (syntax is ConstructorDeclarationSyntax ctorDecl)
            {
                var chainsToThis = CSharpOperationSemantics.HasThisConstructorInitializer(ctorDecl);
                return (chainsToThis || HasSafeInstanceInitializers(type)) &&
                    HasNoBeforeFieldInitStaticAccess(ctor, ctorDecl, ctorDepth + 1);
            }
            return false;
        }

        bool IsSafeStaticPropertyRead(IPropertyReferenceOperation propRef, IPropertySymbol property)
        {
            if (IsSafeSourceType(property.ContainingType))
            { return true; }
            var isWrite = propRef.Parent is ISimpleAssignmentOperation assignment && assignment.Target == propRef ||
                propRef.Parent is ICompoundAssignmentOperation compound && compound.Target == propRef ||
                propRef.Parent is IIncrementOrDecrementOperation step && step.Target == propRef ||
                propRef.Parent is ICoalesceAssignmentOperation coalesce && coalesce.Target == propRef ||
                propRef.Parent is ITupleOperation or IDeconstructionAssignmentOperation ||
                propRef.Parent is IArgumentOperation { Parameter.RefKind: not RefKind.None };
            if (isWrite || property.GetMethod is not { } getter ||
                CSharpOperationSemantics.StaticGetOnlyAutoPropertyField(property) != null ||
                CSharpOperationSemantics.SetterField(property) != null)
            { return false; }
            return getter.DeclaringSyntaxReferences.Length == 1 &&
                getter.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not AccessorDeclarationSyntax { Body: null, ExpressionBody: null } &&
                IsSafeSourceMethod(getter);
        }

        bool IsSafeHelperMethod(IMethodSymbol target)
        {
            return target.IsStatic
                ? IsSafeSourceType(target.ContainingType)
                : target.IsVirtual || target.IsOverride || target.IsAbstract ||
                    target.ContainingType.TypeKind == TypeKind.Interface ||
                    IsSafeSourceMethod(target);
        }

        bool IsStaticFreeDeclaredOwnConstruction(IMethodSymbol constructor)
        {
            return constructor is
            {
                IsImplicitlyDeclared: false, MethodKind: MethodKind.Constructor, IsStatic: false,
                ContainingType: { TypeKind: TypeKind.Class, BaseType.SpecialType: SpecialType.System_Object } owner
            } &&
                SymbolEqualityComparer.Default.Equals(owner, method.ContainingType) &&
                SymbolEqualityComparer.Default.Equals(owner.ContainingAssembly, _compilation.Assembly) &&
                HasNoExplicitStaticConstructor(owner) &&
                CSharpOperationSemantics.IsDirectObjectConstructor(constructor, false, cancellationToken) &&
                constructor.DeclaringSyntaxReferences.Length == 1 &&
                _compilation.ContainsSyntaxTree(constructor.DeclaringSyntaxReferences[0].SyntaxTree) &&
                HasNoBeforeFieldInitStaticAccess(constructor, constructor.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken), depth + 1);
        }

        bool IsSafeOperation(IOperation node, SemanticModel model)
        {
            if (node is IObjectCreationOperation { Constructor: { } constructor })
            {
                return IsStaticFreeConstruction(method, constructor) ||
                    IsStaticFreeDeclaredOwnConstruction(constructor) ||
                    IsSafeSourceConstructor(constructor, depth);
            }
            if (node is IPropertyReferenceOperation { Property: { IsStatic: true } staticProperty } staticPropRef)
            { return IsSafeStaticPropertyRead(staticPropRef, staticProperty); }
            var initializedType = node switch
            {
                IFieldReferenceOperation { Field: { IsStatic: true, HasConstantValue: false } field } => field.ContainingType,
                IEventReferenceOperation { Event: { IsStatic: true } evt } => evt.ContainingType,
                IMethodReferenceOperation { Method: { IsStatic: true } target } => target.ContainingType,
                IBinaryOperation { OperatorMethod: { } op } => op.ContainingType,
                IUnaryOperation { OperatorMethod: { } op } => op.ContainingType,
                IConversionOperation { OperatorMethod: { } op } => op.ContainingType,
                ICompoundAssignmentOperation { OperatorMethod: { } op } => op.ContainingType,
                IIncrementOrDecrementOperation { OperatorMethod: { } op } => op.ContainingType,
                _ => null
            };
            if (initializedType != null)
            { return IsSafeSourceType(initializedType); }
            return node switch
            {
                IPropertyReferenceOperation { Property: { IsStatic: false } property } propRef =>
                    !CSharpOperationSemantics.IsBaseAccess(propRef.Instance) &&
                        (property.IsVirtual || property.IsOverride || property.IsAbstract ||
                            property.ContainingType.TypeKind == TypeKind.Interface) ||
                    IsSafeInstanceProperty(propRef, property),
                IInvocationOperation { TargetMethod: { MethodKind: MethodKind.Constructor } chainedCtor } =>
                    IsSafeSourceConstructor(chainedCtor, depth),
                IInvocationOperation { TargetMethod: { IsStatic: false } target } invocation =>
                    invocation.IsVirtual || target.ContainingType.TypeKind == TypeKind.Interface ||
                    IsSafeSourceMethod(target),
                IInvocationOperation { TargetMethod: { IsStatic: true } target } => IsSafeSourceMethod(target),
                IMethodReferenceOperation { Method: { IsStatic: false } target } =>
                    IsSafeHelperMethod(target),
                IEventReferenceOperation { Event: { IsStatic: false } evt } =>
                    evt.IsVirtual || evt.IsOverride || evt.IsAbstract ||
                    evt.ContainingType.TypeKind == TypeKind.Interface ||
                    IsSafeSourceType(evt.ContainingType) ||
                    evt.AddMethod is { IsImplicitlyDeclared: true } && evt.RemoveMethod is { IsImplicitlyDeclared: true } &&
                        evt.PartialImplementationPart == null ||
                    (evt.AddMethod is not { } add || IsSafeSourceMethod(add)) &&
                        (evt.RemoveMethod is not { } remove || IsSafeSourceMethod(remove)),
                IForEachLoopOperation forEach => IsSafeForEach(forEach, model),
                IAwaitOperation awaitOp => IsSafeAwait(awaitOp, model),
                IUsingOperation usingOp => IsSafeUsing(usingOp.Resources),
                IUsingDeclarationOperation usingDecl => IsSafeUsing(usingDecl.DeclarationGroup),
                IRecursivePatternOperation { DeconstructSymbol: IMethodSymbol deconstruct } => IsSafeHelperMethod(deconstruct),
                IDeconstructionAssignmentOperation deconstruction =>
                    deconstruction.Value.Type is INamedTypeSymbol { IsTupleType: true },
                IImplicitIndexerReferenceOperation implicitIndexer =>
                    IsSafeMember(implicitIndexer.LengthSymbol) && IsSafeMember(implicitIndexer.IndexerSymbol),
                // CheckBody visits the local body as well. A local helper inside
                // the awaited method introduces no new initializer on its own.
                ILocalFunctionOperation { Symbol: { IsExtern: false,
                    ContainingSymbol: IMethodSymbol { IsAsync: true, MethodKind: MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation } } local }
                    when !local.IsAsync || TotalLoweringContext.HasSupportedTaskBuilder(local) => true,
                IAnonymousFunctionOperation or ILocalFunctionOperation or ICollectionExpressionOperation or
                    ITypeParameterObjectCreationOperation or ITranslatedQueryOperation or
                    IDynamicInvocationOperation or IDynamicMemberReferenceOperation or IDynamicIndexerAccessOperation or
                    IDynamicObjectCreationOperation => false,
                _ => true
            };
        }

        bool IsSafeMember(ISymbol? symbol)
        {
            return symbol is IMethodSymbol target ? IsSafeHelperMethod(target)
                : symbol is not IPropertySymbol property ||
                    (property.GetMethod is not { } getter || IsSafeHelperMethod(getter)) &&
                    (property.SetMethod is not { } setter || IsSafeHelperMethod(setter));
        }

        bool IsSafeForEach(IForEachLoopOperation forEach, SemanticModel model)
        {
            return forEach.Syntax is CommonForEachStatementSyntax syntax &&
                model.GetForEachStatementInfo(syntax) is var info &&
                (info.GetEnumeratorMethod is not { } getEnumerator || IsSafeHelperMethod(getEnumerator)) &&
                (info.MoveNextMethod is not { } moveNext || IsSafeHelperMethod(moveNext)) &&
                (info.CurrentProperty?.GetMethod is not { } current || IsSafeHelperMethod(current)) &&
                (info.DisposeMethod is not { } dispose || IsSafeHelperMethod(dispose)) &&
                (info.ElementConversion.MethodSymbol is not { } conversion || IsSafeSourceType(conversion.ContainingType));
        }

        bool IsSafeAwait(IAwaitOperation awaitOp, SemanticModel model)
        {
            return awaitOp.Syntax is AwaitExpressionSyntax syntax &&
                model.GetAwaitExpressionInfo(syntax) is var info &&
                (info.GetAwaiterMethod is not { } getAwaiter || IsSafeHelperMethod(getAwaiter)) &&
                (info.IsCompletedProperty?.GetMethod is not { } isCompleted || IsSafeHelperMethod(isCompleted)) &&
                (info.GetResultMethod is not { } getResult || IsSafeHelperMethod(getResult));
        }

        bool IsSafeUsing(IOperation resource)
        {
            if (resource is IVariableDeclarationGroupOperation group)
            {
                foreach (var declaration in group.Declarations)
                {
                    foreach (var declarator in declaration.Declarators)
                    {
                        if (!IsSafeUsingType(declarator.Symbol.Type))
                        { return false; }
                    }
                }
                return true;
            }
            return IsSafeUsingType(resource.Type);
        }

        bool IsSafeUsingType(ITypeSymbol? resourceType)
        {
            return resourceType is not INamedTypeSymbol { TypeKind: TypeKind.Struct } structType ||
                IsSafeSourceType(structType);
        }

        bool IsSafeInstanceProperty(IPropertyReferenceOperation propRef, IPropertySymbol property)
        {
            var isSimpleWrite = propRef.Parent is ISimpleAssignmentOperation assignment && assignment.Target == propRef &&
                !property.ReturnsByRef && !property.ReturnsByRefReadonly && property.SetMethod != null;
            var isReadModifyWrite = propRef.Parent is ICompoundAssignmentOperation compound && compound.Target == propRef ||
                propRef.Parent is IIncrementOrDecrementOperation step && step.Target == propRef ||
                propRef.Parent is ICoalesceAssignmentOperation coalesce && coalesce.Target == propRef ||
                propRef.Parent is ITupleOperation or IDeconstructionAssignmentOperation;
            return (isSimpleWrite || property.GetMethod is not { } getter || IsSafeSourceMethod(getter)) &&
                (!(isSimpleWrite || isReadModifyWrite) || property.SetMethod is not { } setter || IsSafeSourceMethod(setter));
        }
    }

    // A nested field triggers initialization of its declaring type. The enclosing type
    // matters only if the declaring type's own initializer actually accesses it.
    internal bool HasNoNestedFieldInitialization(INamedTypeSymbol type)
    {
        if (type is not { TypeKind: TypeKind.Class or TypeKind.Struct, ContainingType: not null } ||
            type.StaticConstructors.Length != 1 || !type.StaticConstructors[0].IsImplicitlyDeclared ||
            _compilation is not CSharpCompilation compilation || !Spend())
        { return false; }
        var effect = TypeInitialization.Classify(compilation, type, cancellationToken, includeContainingTypes: false,
            admitThreadStaticFields: true);
        if (effect == InitializationEffect.FreshValues)
        { SourceInitializationAllocates = true; }
        return effect != InitializationEffect.Effectful;
    }

    internal bool HasNoTypeInitialization(INamedTypeSymbol type)
    {
        if (_typeInitialization.TryGetValue(type, out var eligible))
        {
            if (eligible && _allocatingInitialization.Contains(type))
            { SourceInitializationAllocates = true; }
            return Spend() && eligible;
        }
        if (!TryCheckTypeInitialization(type, out eligible))
        { return false; }
        if (eligible && _allocatingInitialization.Contains(type))
        { SourceInitializationAllocates = true; }
        if (!eligible && _compilation is CSharpCompilation compilation &&
            TypeInitialization.Classify(compilation, type, cancellationToken) is var effect && effect != InitializationEffect.Effectful)
        {
            eligible = true;
            if (effect == InitializationEffect.FreshValues)
            {
                _allocatingInitialization.Add(type);
                SourceInitializationAllocates = true;
            }
        }
        _typeInitialization[type] = eligible;
        _unrepeatable++;
        return eligible;
    }

    private static bool CanBeIterator(IMethodSymbol method)
    {
        if (method.ReturnsVoid || method.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.LocalFunction) ||
            method.ReturnType is not INamedTypeSymbol { TypeKind: TypeKind.Interface } returnType)
        { return false; }
        return returnType.OriginalDefinition.SpecialType is
            SpecialType.System_Collections_IEnumerable or
            SpecialType.System_Collections_IEnumerator or
            SpecialType.System_Collections_Generic_IEnumerable_T or
            SpecialType.System_Collections_Generic_IEnumerator_T ||
            returnType.Arity == 1 && returnType.Name is "IAsyncEnumerable" or "IAsyncEnumerator" &&
            returnType.ContainingNamespace is
            {
                Name: "Generic",
                ContainingNamespace:
                {
                    Name: "Collections",
                    ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true }
                }
            };
    }

    private bool TryCheckTypeInitialization(INamedTypeSymbol type, out bool eligible)
    {
        eligible = false;
        for (var current = type; current != null; current = current.ContainingType)
        {
            if (current.StaticConstructors.Any(static constructor => !constructor.IsImplicitlyDeclared))
            {
                if (!Spend())
                { return false; }
                return true;
            }
            foreach (var member in current.GetMembers())
            {
                if (!Spend())
                { return false; }
                if (!member.IsStatic || member is IFieldSymbol { IsConst: true })
                { continue; }
                foreach (var reference in member.DeclaringSyntaxReferences)
                {
                    if (!Spend())
                    { return false; }
                    var syntax = reference.GetSyntax(cancellationToken);
                    var value = InstanceInitializerClauses.MemberInitializerClause(syntax)?.Value;
                    if (value != null && (!CompilationModelProvider.GetSemanticModel(_compilation, reference.SyntaxTree).GetConstantValue(value, cancellationToken).HasValue ||
                        !CSharpOperationSemantics.IsScalar(member is IFieldSymbol field ? field.Type : (member as IPropertySymbol)?.Type)))
                    { return true; }
                    if (value == null)
                    { continue; }
                    if (member is IFieldSymbol perThread && CSharpOperationSemantics.HasThreadStaticAttribute(perThread) ||
                        member is IPropertySymbol { SetMethod: not null } threadStaticProperty &&
                            CSharpOperationSemantics.HasThreadStaticAttribute(threadStaticProperty) ||
                        member is IPropertySymbol staticProperty && staticProperty.IsStatic &&
                            (CSharpOperationSemantics.StaticGetOnlyAutoPropertyField(staticProperty) ??
                                CSharpOperationSemantics.SetterField(staticProperty)) is { } backing &&
                            CSharpOperationSemantics.HasThreadStaticAttribute(backing))
                    { MarkInitializerTaken(markUnchecked: false); }
                    else if (member is IFieldSymbol { IsReadOnly: false } or IPropertySymbol { SetMethod: not null })
                    { _allocatingInitialization.Add(type); }
                }
            }
        }
        eligible = true;
        return true;
    }
}
