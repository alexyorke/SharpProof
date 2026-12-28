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

// One compiler-owned expansion session covers the caller and every fresh frame.
// It supplies source bodies and approved scalar models, never relational
// summaries or contract premises.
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
    // A callee's type initialization the body reaches constructs fresh
    // values: an effect only claims that count allocation see.
    internal bool SourceInitializationAllocates { get; private set; }
    internal bool ConstructionLimitExceeded => _budget.Exceeded;
    // Whether `method` is the body being verified, not a callee expanded in it.
    internal bool IsRoot(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return SymbolEqualityComparer.Default.Equals(method, Root);
    }

    // Whether to try a call into a type with an explicit static constructor as
    // an unknown call. Such a constructor runs exactly at the type's first use
    // (it has no beforefieldinit), so its effects belong at the call and not
    // earlier.
    internal bool MayRunUnknownInitializer(INamedTypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return OpaqueCalls && UnknownInitializerCalls &&
            type.StaticConstructors.Any(static constructor => !constructor.IsImplicitlyDeclared);
    }

    // When another type declares an explicit static constructor (no
    // beforefieldinit), accessing one of its statics runs that constructor no
    // earlier than the access itself. Recording it marks the body's
    // initialization effects incomplete and returns the constructor for an
    // opaque call at the access.
    internal IMethodSymbol? TryTakeUnknownInitializer(INamedTypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        if (!MayRunUnknownInitializer(type))
        { return null; }
        SourceInitializationEffectsComplete = false;
        return type.StaticConstructors.First(static constructor => !constructor.IsImplicitlyDeclared);
    }

    private static bool MayBeRefLike(ITypeSymbol type)
    {
        return type.IsRefLikeType || type is ITypeParameterSymbol { AllowsRefLikeType: true };
    }

    // A ref-like receiver has caller lifetime only at the root, when it is
    // `this`, an unscoped parameter of the root, or a non-static field chain
    // rooted in one of those: C# ref-safety forbids storing a local address
    // into any of them.
    private bool HasCallerLifetimeReceiver(IOperation? instance, TotalLoweringContext caller, bool callerStorageOnly = false)
    {
        if (instance == null || !SymbolEqualityComparer.Default.Equals(caller.Target, Root))
        { return false; }
        var current = instance;
        while (current is IFieldReferenceOperation { Field: { IsStatic: false, RefKind: RefKind.None }, Instance: { } owner })
        { current = owner; }
        return current is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } ||
            current is IParameterReferenceOperation { Parameter.ScopedKind: ScopedKind.None } input &&
            SymbolEqualityComparer.Default.Equals(input.Parameter.ContainingSymbol, Root) &&
            (!callerStorageOnly || input.Parameter.RefKind is RefKind.Ref or RefKind.In);
    }

    private bool HasNonLocalReturnReceiver(IMethodSymbol method, IOperation? instance, TotalLoweringContext caller)
    {
        return HasCallerLifetimeReceiver(instance, caller, callerStorageOnly: true) ||
            !method.ContainingType.IsRefLikeType &&
            !method.GetAttributes().Any(static a => a.AttributeClass?.Name == "UnscopedRefAttribute");
    }

    // Without a model for the receiver there is no value to write back.
    // Only the verifier's ordinary unknown-call retry may bind this contract.
    // Keep computing field getters on their separate initialization path.
    private bool CanOmitStructReceiver(IMethodSymbol method, IOperation? instance, TotalLoweringContext caller)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        caller = RepositoryParameterGuard.NotNull(caller, nameof(caller));
        return UnknownInitializerCalls && method.ContainingType.TypeKind == TypeKind.Struct &&
            (method.MethodKind == MethodKind.Ordinary
                ? !method.ContainingType.IsRefLikeType || HasCallerLifetimeReceiver(instance, caller)
                : method.MethodKind == MethodKind.PropertyGet && method.IsReadOnly &&
                    !method.ContainingType.IsRefLikeType &&
                    !CSharpOperationSemantics.IsComputingFieldGetter(method) &&
                    method.Parameters.All(static p => p.RefKind == RefKind.None &&
                        p.Type is not ITypeParameterSymbol { AllowsRefLikeType: true }));
    }

    // TryPrepare checks for yield in an iterator's own body. A ValueTask
    // returned directly to the caller may also come from the extensions
    // assembly. No part of the builder's behavior is assumed on this retry.
    // An async void invocation has no result. Its body can suspend and
    // send failures to a synchronization context, so retain all effects.
    private static bool CanBindOpaqueAsync(IMethodSymbol method)
    {
        return method.MethodKind == MethodKind.Ordinary && method.ContainingType.TypeKind == TypeKind.Class &&
            (method.ReturnsVoid && !TotalLoweringContext.HasMethodBuilder(method) ||
                method.ReturnType is INamedTypeSymbol { TypeKind: TypeKind.Interface, Arity: 1, Name: "IAsyncEnumerable" or "IAsyncEnumerator" } ||
                method.ReturnType is INamedTypeSymbol { TypeKind: TypeKind.Struct, Name: "ValueTask", Arity: 0 or 1, ContainingType: null } type &&
                type.DeclaringSyntaxReferences.IsEmpty &&
                (!TotalLoweringContext.HasMethodBuilder(method) || TotalLoweringContext.HasPoolingValueTaskBuilder(method)) &&
                type.ContainingNamespace is
                {
                    Name: "Tasks",
                    ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
                } && (TotalLoweringContext.IsTaskType(type) || IsExtensionsValueTask(type))) &&
            method.Parameters.All(static p => p.RefKind == RefKind.None && !p.Type.IsRefLikeType &&
                p.Type is not ITypeParameterSymbol { AllowsRefLikeType: true });
    }

    // An async class method with the default Task builder, whose awaited
    // call may run as an unknown call when its frame cannot be prepared.
    private static bool CanBindOpaqueTask(IMethodSymbol method)
    {
        return method.MethodKind == MethodKind.Ordinary && method.ContainingType.TypeKind == TypeKind.Class &&
            method.ReturnType.IsReferenceType && TotalLoweringContext.IsAdmittedAsync(method.OriginalDefinition) &&
            method.Parameters.All(static p => p.RefKind == RefKind.None && !p.Type.IsRefLikeType &&
                p.Type is not ITypeParameterSymbol { AllowsRefLikeType: true });
    }

    // The ValueTask of an older target comes from the extensions package,
    // not the core library. The retry assumes nothing about its builder.
    internal static bool IsExtensionsValueTask(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return type.ContainingAssembly?.Name == "System.Threading.Tasks.Extensions";
    }

    // A local function whose task the owner may return without expanding it.
    internal static bool IsAdmittedLocalAsync(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return TotalLoweringContext.IsAdmittedAsync(method) ||
            method.IsAsync && method.ReturnType is INamedTypeSymbol { TypeKind: TypeKind.Struct, Name: "ValueTask", Arity: 0 or 1, ContainingType: null } type &&
            type.DeclaringSyntaxReferences.IsEmpty && IsExtensionsValueTask(type) && !TotalLoweringContext.HasMethodBuilder(method) &&
            (method.IsStatic || method.ContainingType.IsReferenceType) && type.ContainingNamespace is
            {
                Name: "Tasks",
                ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
            };
    }

    // Whether a source callee runs as an unknown call. Resolved targets
    // check their preconditions. Unresolved dispatch stays unchecked. Only validated
    // reference arguments can be forgotten among the caller's locals. A local
    // function can reach other locals, as can a ref struct made in this
    // frame. A callee may never return. Ordinary advisory checks report
    // violations without replay, so they skip this retry. A lambda is
    // checked only for effects and the unknown call has all effects.
    internal bool RunsUnexpanded(IMethodSymbol method, IOperation operation, TotalLoweringContext caller, IOperation? instance,
        ImmutableArray<IArgumentOperation> arguments, bool writesReferences, bool readsReferences, bool dispatchedReferences,
        bool opaqueTask = false)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        caller = RepositoryParameterGuard.NotNull(caller, nameof(caller));
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");
        // Only the advisory analyzer lowers an anonymous function as a
        // root. It can still account for all effects of a source method or
        // conversion called by value, with the usual type initialization checks.
        if (!UnknownInitializerCalls &&
            (Root?.MethodKind != MethodKind.AnonymousFunction || method.MethodKind is not (MethodKind.Ordinary or MethodKind.Conversion) ||
                method.ContainingType.TypeKind != TypeKind.Class || method.ReturnType.IsRefLikeType ||
                method.Parameters.Any(static p => p.RefKind != RefKind.None || p.Type.IsRefLikeType ||
                    p.Type is ITypeParameterSymbol { AllowsRefLikeType: true })))
        { return false; }
        if (method.MethodKind == MethodKind.LocalFunction)
        {
            if (!OpaqueCalls || !UnknownInitializerCalls || method.ReturnType.IsRefLikeType ||
                method.IsAsync && !ImmediatelyReturnsTask(method, operation, caller) ||
                Root is not { MethodKind: MethodKind.Ordinary, ContainingType.TypeKind: TypeKind.Class, IsAsync: false } ||
                !SymbolEqualityComparer.Default.Equals(method.OriginalDefinition.ContainingSymbol, Root) ||
                method.Parameters.Any(static p => p.RefKind != RefKind.None || p.Type.IsRefLikeType ||
                    p.Type is ITypeParameterSymbol { AllowsRefLikeType: true }))
            { return false; }
            BoundExpansion |= !RefusesExpansion;
            return RefusesExpansion && !RefusesOnlyPlainCalls;
        }
        // A ref-like result can carry a reference back into the caller.
        // Only accept it here when the call has no way to receive a local
        // address through the receiver or arguments.
        // The target of a delegate invocation is unknown. Use only
        // the unchecked dispatch path with validated caller storage.
        var invokesDelegate = dispatchedReferences && writesReferences &&
            method is { MethodKind: MethodKind.DelegateInvoke, ContainingType.TypeKind: TypeKind.Delegate };
        var structInstance = instance != null && method.ContainingType.TypeKind == TypeKind.Struct &&
            method.MethodKind == MethodKind.Ordinary;
        if (!OpaqueCalls || method.IsAsync && !CanBindOpaqueAsync(method) && !(opaqueTask && CanBindOpaqueTask(method)) ||
            method.ContainingType.IsRefLikeType && !(structInstance && HasCallerLifetimeReceiver(instance, caller)) ||
            MayBeRefLike(method.ReturnType) && !ReturnsCallerSpan(method, instance) &&
                (method.MethodKind != MethodKind.Ordinary ||
                method.ContainingType.TypeKind != TypeKind.Class && !(structInstance && HasNonLocalReturnReceiver(method, instance, caller)) ||
                method.Parameters.Any(static p => p.RefKind != RefKind.None || MayBeRefLike(p.Type))) ||
            !invokesDelegate && method.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet or
                MethodKind.UserDefinedOperator or MethodKind.Conversion))
        { return false; }
        // A failed storage check also gives a null argument list. Do not
        // mistake it for a call with no reference arguments on dispatch.
        if (readsReferences && writesReferences
            ? dispatchedReferences || method.IsExtern || method.Parameters.Any(static p =>
                p.RefKind is not (RefKind.None or RefKind.In or RefKind.Out or RefKind.Ref))
            : readsReferences ? method.Parameters.Any(static p => p.RefKind is not (RefKind.None or RefKind.In))
                : writesReferences && method.Parameters.Any(static p => p.RefKind == RefKind.In))
        { return false; }
        if ((writesReferences || readsReferences) && (!invokesDelegate && (method.MethodKind != MethodKind.Ordinary ||
            method.ContainingType.TypeKind != TypeKind.Class && !structInstance &&
                (instance == null || !RoslynVersionCompatibility.IsExtension(method.ContainingType)) &&
                !(dispatchedReferences && method.ContainingType.TypeKind == TypeKind.Interface)) ||
            method.DeclaringSyntaxReferences.IsEmpty))
        { return false; }
        if (method.Parameters.Any(static parameter => MayBeRefLike(parameter.Type)))
        {
            // An unscoped ref-like input of the root has caller lifetime. It
            // cannot contain a reference to this frame's locals. Anything it
            // can reach in the heap or through another caller reference is
            // invalidated by the opaque call. A scoped input, local, or value
            // supplied by an inlined caller has no such guarantee.
            if (!writesReferences && (readsReferences || method.MethodKind != MethodKind.Ordinary ||
                method.ContainingType.TypeKind != TypeKind.Class && !structInstance &&
                    !(method.IsStatic && method.ContainingType.TypeKind == TypeKind.Struct) ||
                MayBeRefLike(method.ReturnType) ||
                method.Parameters.Any(static p => p.RefKind != RefKind.None)) ||
                arguments.Any(argument => argument.Parameter is { } parameter && MayBeRefLike(parameter.Type) &&
                    !HasCallerLifetime(argument.Value, parameter.RefKind)))
            { return false; }
        }
        if (RefusesExpansion && (!RefusesOnlyPlainCalls ||
            !readsReferences && !(method.IsAsync && method.ReturnType.IsValueType && !method.ReturnsVoid) &&
            !method.Parameters.Any(static parameter => MayBeRefLike(parameter.Type))))
        { return true; }
        BoundExpansion = true;
        return false;
    }

    // A directly returned task may keep the frame alive. The owner
    // must have no work after the call, including implicit cleanup or
    // a conversion of the task, and no earlier closure exposure. Only
    // declarations of local functions, bound contract clauses and plain
    // statements may come before it. A plain statement builds no closure
    // and names no local function, so none can run before the call.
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
                // A function body, a query, a resource or protected region, a
                // jump, or a reference or pointer could expose captured storage
                // before the call, or leave work for after it. A name of one of
                // the owner's local functions is a call or a conversion of it.
                if (!Spend() || node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or QueryExpressionSyntax or
                    UsingStatementSyntax or TryStatementSyntax or LockStatementSyntax or FixedStatementSyntax or UnsafeStatementSyntax or
                    AwaitExpressionSyntax or YieldStatementSyntax or GotoStatementSyntax or LabeledStatementSyntax or
                    RefExpressionSyntax or RefTypeSyntax or PointerTypeSyntax or FunctionPointerTypeSyntax or MakeRefExpressionSyntax or
                    RefValueExpressionSyntax or RefTypeExpressionSyntax or StackAllocArrayCreationExpressionSyntax or
                    ImplicitStackAllocArrayCreationExpressionSyntax or ArgumentSyntax { RefKindKeyword.RawKind: not 0 } ||
                    node.IsKind(SyntaxKind.AddressOfExpression) ||
                    node is IdentifierNameSyntax name && functions.Contains(name.Identifier.ValueText))
                { return false; }
            }
        }
        return true;
    }

    // A readonly getter with a scoped receiver cannot return a
    // reference into the receiver. Require an unmodeled by-value
    // input of the root and evaluate the getter with all its effects.
    // A referenced struct can expose the same property. Check the
    // receiver annotations on both the getter and the property.
    private bool ReturnsCallerSpan(IMethodSymbol getter, IOperation? instance)
    {
        return getter is
        {
            MethodKind: MethodKind.PropertyGet, IsReadOnly: true, IsStatic: false, Parameters.IsEmpty: true,
            ReturnsByRef: false, ReturnsByRefReadonly: false, ContainingType: { TypeKind: TypeKind.Struct, IsRefLikeType: false },
            AssociatedSymbol: IPropertySymbol property, ReturnType: INamedTypeSymbol result
        } && instance is IParameterReferenceOperation { Parameter: { RefKind: RefKind.None, ScopedKind: ScopedKind.None } } source &&
            SymbolEqualityComparer.Default.Equals(source.Parameter.ContainingSymbol, Root) &&
            CSharpOperationSemantics.IsOpaqueDomain(getter.ContainingType) && !CSharpOperationSemantics.IsModeledStruct(getter.ContainingType) &&
            CSharpOperationSemantics.IsBoundFrameworkType(result, "System.ReadOnlySpan`1", _compilation) &&
            !getter.GetAttributes().Any(static a => a.AttributeClass?.Name == "UnscopedRefAttribute") &&
            !property.GetAttributes().Any(static a => a.AttributeClass?.Name == "UnscopedRefAttribute");
    }

    // An optional array parameter that the value domain does not hold (an
    // array of arrays, a multidimensional array), whose argument is the
    // compiler's omitted `null` default. No value of that type exists in
    // the caller, so the unknown call can be given a null reference.
    internal static bool IsOmittedNullArray(IParameterSymbol parameter, IArgumentOperation? argument)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        return parameter is { RefKind: RefKind.None, Type: IArrayTypeSymbol, HasExplicitDefaultValue: true, ExplicitDefaultValue: null } &&
            !CSharpOperationSemantics.IsValueDomain(parameter.Type) &&
            argument is { ArgumentKind: ArgumentKind.DefaultValue, IsImplicit: true, Value.ConstantValue: { HasValue: true, Value: null } };
    }

    private bool HasCallerLifetime(IOperation value, RefKind kind)
    {
        if (kind == RefKind.None && value is IPropertyReferenceOperation { Property.GetMethod: { } getter } read &&
            ReturnsCallerSpan(getter, read.Instance))
        { return true; }
        // A span over a string or heap array cannot contain a reference to this
        // frame's locals. Anything reachable in the heap is invalidated by the
        // opaque call.
        if (kind == RefKind.None && (CSharpOperationSemantics.IsStringSpan(value, _compilation) ||
                CSharpOperationSemantics.IsArraySpan(value, _compilation)))
        { return true; }
        if (kind == RefKind.None && value is IConversionOperation spanToReadOnly &&
            CSharpOperationSemantics.IsSpanToReadOnlySpan(spanToReadOnly, _compilation))
        { value = spanToReadOnly.Operand; }
        // A slice of the caller's span still refers to caller storage.
        // Evaluate the call and its indices normally, including faults.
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
        return value is IParameterReferenceOperation { Parameter.ScopedKind: ScopedKind.None } input &&
            SymbolEqualityComparer.Default.Equals(input.Parameter.ContainingSymbol, Root) &&
            (kind == RefKind.None || kind == RefKind.Ref && input.Parameter.RefKind == RefKind.Ref);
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
        // How many times the usual budget this session starts with.
        session._budget.Scale = budgetScale;
        return session;
    }

    // A contract-only frame for a nonvirtual callee in another assembly: its
    // closed parameter attributes, read from the hashed reference image, the
    // clauses of a companion this compilation declares for it, and the
    // Requires its own project exported. Null when the callee has none, or
    // when any of them cannot be bound; then no clause of the call is checked,
    // and the call stays in the unchecked count.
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

    // Whether a call of the source method `method` has no clause to check.
    internal bool HasNoPreconditions(TotalLoweringContext caller, IMethodSymbol method)
    {
        caller = RepositoryParameterGuard.NotNull(caller, nameof(caller));
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        // Its out arguments are forgotten after the call, as those of any unknown call are.
        var frame = caller.CreateFrame(method.OriginalDefinition);
        // An awaited dynamic call asks about every candidate's entry clauses.
        frame.AwaitsAsync = method.IsAsync;
        frame.BindsEventAccessorContract = method.MethodKind is MethodKind.EventAdd or MethodKind.EventRemove;
        frame.WritesBackReferences = true;
        frame.ForgetsReferenceOutputs = true;
        return prepareCallee != null && Spend(method.Parameters.Length + 1) && prepareCallee(frame) &&
            frame.SourceCallPreconditions.IsEmpty;
    }

    internal bool MetadataRequiresEnabled => prepareMetadata != null;
    // Claim lowering admits unmodeled metadata calls as opaque calls. Shadow
    // and metadata-Requires lowering keep rejecting them.
    internal bool OpaqueCalls { get; } = opaqueCalls;
    internal bool UnknownInitializerCalls { get; private init; }
    internal Func<IMethodSymbol, IrOpaqueCallEffects?>? OpaqueEffects { get; } = opaqueEffects;
    internal bool ApproximateElementReads { get; } = approximateElementReads;
    // Element reads are assigned where they occur, so later stores cannot
    // change them.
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

    // Each source owner is scanned once while its paid work is retained.
    internal ImmutableArray<ISymbol> CapturedStorage(IMethodSymbol owner, Action spend)
    {
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        spend = RepositoryParameterGuard.NotNull(spend, nameof(spend));
        // Its cost depends on whether an earlier scan is still paid for.
        _unrepeatable++;
        if (!_capturedStorage.TryGetValue(owner, out var captures))
        {
            captures = AnonymousFunctionCreation.OwnerCapturedStorage(owner, _compilation, spend, cancellationToken);
            _capturedStorage.Add(owner, captures);
        }
        return captures;
    }

    // Whether an anonymous or local function that captures this local or
    // parameter could exist while `call` runs. One that cannot be analyzed
    // counts as captured.
    internal bool MayBeCaptured(ISymbol variable, SyntaxNode call, Action spend)
    {
        variable = RepositoryParameterGuard.NotNull(variable, nameof(variable));
        call = RepositoryParameterGuard.NotNull(call, nameof(call));
        spend = RepositoryParameterGuard.NotNull(spend, nameof(spend));
        var declaring = variable.ContainingSymbol as IMethodSymbol;
        var owner = declaring;
        // A lambda in a field initializer is contained in no method.
        while (owner is { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction, ContainingSymbol: IMethodSymbol outer })
        { owner = outer; }
        if (owner == null)
        { return true; }
        var captures = SymbolEqualityComparer.Default.Equals(owner, declaring) ? CapturedStorage(owner, spend)
            : AnonymousFunctionCreation.OwnerCapturedStorage(owner, _compilation, spend, cancellationToken, nested: true);
        return captures.IsDefault || captures.Contains(variable, SymbolEqualityComparer.Default) &&
            !IsCapturedOnlyAfter(variable, owner, call, spend);
    }

    // Whether every function that captures the variable is a lambda created
    // after the call has returned.
    private bool IsCapturedOnlyAfter(ISymbol variable, IMethodSymbol owner, SyntaxNode call, Action spend)
    {
        var declaration = owner.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
        // A loop or a jump can bring control back to the call after a later
        // lambda was created.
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
            // A local function can be called or converted from anywhere.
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

    // The callable this session lowers: the first one entered.
    internal IMethodSymbol? Root { get; private set; }

    // A call that recurses into the root: an ordinary method, called with
    // the root's own type arguments, while the root is being lowered.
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

    // A class method or modeled struct constructor can use an opaque params
    // array only when its body and preconditions will never read the elements
    // in the IR. Keep writable storage, ref-like arguments and captures out.
    internal bool RunsWithOpaqueParams(IMethodSymbol method, IArrayCreationOperation array)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        array = RepositoryParameterGuard.NotNull(array, nameof(array));
        if (!OpaqueCalls || !UnknownInitializerCalls && (Root?.MethodKind != MethodKind.AnonymousFunction || method.IsAsync) ||
            method.MethodKind is not (MethodKind.Ordinary or MethodKind.Constructor) ||
            method.ContainingType.TypeKind != TypeKind.Class &&
                (method.MethodKind != MethodKind.Constructor || !CSharpOperationSemantics.IsModeledStruct(method.ContainingType)) ||
            method.ReturnType.IsRefLikeType ||
            method.Parameters.Any(static parameter => parameter.RefKind != RefKind.None || parameter.Type.IsRefLikeType ||
                parameter.Type is ITypeParameterSymbol { AllowsRefLikeType: true }) ||
            CSharpOperationSemantics.IsSupportedArrayCreation(array) ||
            CSharpOperationSemantics.IsSupportedElementwiseArrayInitializer(array))
        { return false; }
        // Expanding would need the array's contents, which the lines above
        // found unsupported.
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

    // The same for an empty `[]` that is an array of the element type or one of the interfaces the compiler fills with one.
    internal (IMethodSymbol Method, TotalScalarCallModel Model)? PrepareEmptyArray(ITypeSymbol element)
    {
        element = RepositoryParameterGuard.NotNull(element, nameof(element));
        var array = _compilation.CreateArrayTypeSymbol(element);
        return CSharpOperationSemantics.IsReferenceDomain(array) && Spend() ? EmptyArrayModel(array) : null;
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

    // An instance callee is a nonvirtual member on a reference receiver. Its
    // implicit `this` is never null and is the caller's receiver value.
    // An accessor takes its property's arguments, and a setter also takes the
    // assigned value as its final `value` parameter. A generic callee runs its
    // declaration, whose parameters must share the call's value domains.
    // With `contractOnly`, a callee already being inlined (a recursive call)
    // gets a frame for its preconditions and no body; so does a class
    // constructor whose body is not admitted. An iterator's body runs only as
    // its result is enumerated, so its frame lowers the call as the creation
    // of that result; an iterator with preconditions is not admitted.
    // constructorInitializers is set only by a caller that explicitly lowers
    // instance initializers.
    internal bool TryPrepare(TotalLoweringContext caller, IMethodSymbol method, IOperation? instance,
        ImmutableArray<IArgumentOperation> arguments, out TotalLoweringContext? frame, out ControlFlowGraph? graph,
        bool assigned = false, bool contractOnly = false, bool constructorInitializers = false, ImmutableArray<IOperation> operands = default,
        bool referenceArguments = false, bool exactTarget = false, bool readOnlyArguments = false,
        ImmutableArray<(int Ordinal, IrVarId Storage)> sharedReferences = default, bool awaited = false, bool detached = false,
        bool unknownInitializer = false, bool unexpanded = false, bool copyResult = false, bool opaqueTask = false)
    {
        caller = RepositoryParameterGuard.NotNull(caller, nameof(caller));
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        var opaqueAsync = contractOnly && (unexpanded || unknownInitializer) && (detached || awaited) && method.IsAsync &&
            (CanBindOpaqueAsync(method) || opaqueTask && awaited && CanBindOpaqueTask(method) || !awaited && method.MethodKind == MethodKind.LocalFunction && IsAdmittedLocalAsync(method) ||
                unknownInitializer && TotalLoweringContext.IsAdmittedAsync(method.OriginalDefinition));
        // An async callee runs as its body only when its call is awaited
        // (RoslynTotalProgramLowerer.Async.cs); a contract alone describes no task.
        var asynchronous = (awaited || detached) && method.IsAsync && !contractOnly && TotalLoweringContext.IsAdmittedAsync(method.OriginalDefinition);
        detached = asynchronous && !awaited;
        awaited = asynchronous && awaited;
        if (arguments.IsDefault)
        { throw new ArgumentNullException(nameof(arguments)); }
        // Operands stand for the arguments of a user-defined operator, which
        // takes them positionally and has no optional or params parameters.
        var conversion = contractOnly && unexpanded && method.MethodKind == MethodKind.Conversion;
        var sourceOperator = method.MethodKind == MethodKind.UserDefinedOperator || conversion;
        var mismatched = !operands.IsDefault && (!sourceOperator || !arguments.IsEmpty || assigned ||
            operands.Length != method.Parameters.Length || operands.Any(static operand => operand is null));
        var argumentCount = operands.IsDefault ? arguments.Length : operands.Length;
        frame = null;
        graph = null;
        if (mismatched || !Spend(method.Parameters.Length + 1))
        { return false; }
        // A by-value call or property getter supplies a temporary to a
        // conversion taking a struct by in. A ref return would expose
        // caller storage. A conversion retry cannot use preconditions.
        readOnlyArguments |= conversion && !operands.IsDefault && operands.Length == 1 &&
            operands[0].Type is INamedTypeSymbol { TypeKind: TypeKind.Struct, IsRefLikeType: false } &&
            operands[0] is (IInvocationOperation { TargetMethod: { ReturnsByRef: false, ReturnsByRefReadonly: false } } or
                IPropertyReferenceOperation { Property: { ReturnsByRef: false, ReturnsByRefReadonly: false } }) &&
            method.Parameters[0].RefKind == RefKind.In;
        // Scalar, reference and opaque specialization belongs to a supported collection
        // boundary. Other generic source calls specialize a type parameter only
        // to a type its declaration's values cannot carry by a reference cast
        // (TotalLoweringContext.KnownSourceSpecialization); class, interface
        // and delegate arguments stay bridged.
        // Most attempts are rejected before any type is specialized, so the
        // collection-parameter scan runs only when a type is first asked for.
        bool? collectionElementSpecialization = null;
        ITypeSymbol? KnownSourceValue(ITypeSymbol? type)
        {
            collectionElementSpecialization ??= method.OriginalDefinition.Parameters.Any(parameter =>
                TotalLoweringContext.IsListReceiverType(parameter.Type) ||
                    TotalLoweringContext.IsDictionaryReceiverType(parameter.Type) || TotalLoweringContext.IsStackReceiverType(parameter.Type) ||
                    TotalLoweringContext.IsHashSetReceiverType(parameter.Type) || TotalLoweringContext.IsQueueReceiverType(parameter.Type));
            return collectionElementSpecialization.Value ? caller.KnownValueType(type) : caller.KnownSourceSpecialization(type);
        }
        // A source P/Invoke has a signature and possibly preconditions, but
        // no body. Only the verifier's unknown-call retry can run it. Keep
        // the ordinary argument, storage and type initialization checks.
        // A source-generated import (`LibraryImport`) declares the method
        // in one part of the class and implements it as an extern method
        // with the same signature in another. That part carries the import
        // data and has no body either. The declaring part reports it as extern.
        var nativeImplementation = method.PartialImplementationPart is { IsExtern: true } nativePart && nativePart.GetDllImportData() != null;
        var nativeImport = contractOnly && unexpanded && method.IsExtern && method.IsStatic &&
            method.MethodKind == MethodKind.Ordinary && method.ContainingType.TypeKind == TypeKind.Class &&
            !method.IsVararg && (method.GetDllImportData() != null || nativeImplementation);
        var valueReturnSpecialization = method.OriginalDefinition.ReturnType is ITypeParameterSymbol &&
            KnownSourceValue(method.ReturnType) != null;
        // The retry binds only entry clauses. It never uses the result of
        // the declaration's body, so no value has to cross from e.g. T[]
        // to int[]. The call produces a fresh value of the constructed type.
        var opaqueMethod = contractOnly && unexpanded && method.MethodKind == MethodKind.Ordinary;
        var opaqueConstructor = contractOnly && method.MethodKind == MethodKind.Constructor &&
            method.ContainingType.TypeKind == TypeKind.Class;
        var opaqueCallable = opaqueMethod || opaqueConstructor || contractOnly && (unexpanded || unknownInitializer) &&
            method.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet;
        // A C# extension block passes its receiver as the first argument
        // of a static method. Its containing class owns the initializer.
        // Do not infer a non-null receiver or bind a clause to a synthetic this.
        var extension = opaqueMethod && instance != null && RoslynVersionCompatibility.IsExtension(method.ContainingType);
        if (extension && (!UnknownInitializerCalls || method.IsAsync || method.IsExtern ||
            method.ReturnType.IsRefLikeType || method.ReturnsByRef || method.ReturnsByRefReadonly ||
            method.ContainingType.ContainingType is not { TypeKind: TypeKind.Class, IsStatic: true } extensionClass ||
            RoslynVersionCompatibility.ExtensionParameter(method.ContainingType) is not { RefKind: RefKind.None, Type.IsRefLikeType: false } ||
            instance?.Type is not { IsRefLikeType: false } receiverType ||
            !CSharpOperationSemantics.IsValueDomain(receiverType) || receiverType is ITypeParameterSymbol { AllowsRefLikeType: true } ||
            !HasNoTypeInitialization(extensionClass)))
        { return false; }
        var referenceCopy = opaqueMethod && copyResult && (method.ReturnsByRef || method.ReturnsByRefReadonly) &&
            !method.IsExtern &&
            (method.IsStatic && method.ContainingType.TypeKind == TypeKind.Class ||
                !method.IsStatic && method.ContainingType.TypeKind == TypeKind.Struct) &&
            !method.ReturnType.IsRefLikeType;
        if (!contractOnly && IsActive(method))
        {
            SawActiveRecursion = true;
            return false;
        }
        if (method.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.Constructor or
                MethodKind.LocalFunction) && !(sourceOperator && !operands.IsDefault) ||
            assigned != (method.MethodKind == MethodKind.PropertySet) ||
            (method.MethodKind == MethodKind.Constructor
                ? instance != null || !CSharpOperationSemantics.IsDirectObjectConstructor(method, constructorInitializers, cancellationToken) &&
                    !(contractOnly && (method.ContainingType.TypeKind == TypeKind.Class ||
                        CSharpOperationSemantics.IsUnmodeledSourceStruct(method.ContainingType) ||
                        unknownInitializer && method.ContainingType.TypeKind == TypeKind.Struct))
                : method.MethodKind == MethodKind.LocalFunction ? instance != null : method.IsStatic != (instance == null)) ||
            instance != null && !extension && (instance.Type?.IsReferenceType != true || !method.ContainingType.IsReferenceType) &&
                !(SymbolEqualityComparer.Default.Equals(instance.Type, method.ContainingType) &&
                    (CSharpOperationSemantics.IsModeledStruct(method.ContainingType) ||
                     contractOnly && (unexpanded || unknownInitializer && method.MethodKind == MethodKind.PropertyGet) &&
                         CanOmitStructReceiver(method, instance, caller))) ||
            // A dispatched member runs this body only when the caller resolved
            // it as the call's exact target.
            !exactTarget && (method.IsVirtual || method.IsOverride) || method.IsAbstract ||
            method.IsAsync && !asynchronous && !unknownInitializer && !opaqueAsync ||
            method.IsExtern && !nativeImport ||
            method.ReducedFrom != null || !referenceCopy && (method.ReturnsByRef || method.ReturnsByRefReadonly) ||
            method.PartialDefinitionPart != null || method.PartialImplementationPart is { } implementation &&
                !(contractOnly && unexpanded && !implementation.IsAsync &&
                    method.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet &&
                    (!implementation.IsExtern || nativeImplementation) && !implementation.IsVararg && implementation.DeclaringSyntaxReferences.Length == 1 &&
                    SymbolEqualityComparer.Default.Equals(implementation.ContainingType, method.ContainingType) &&
                    SymbolEqualityComparer.Default.Equals(implementation.ReturnType, method.ReturnType) &&
                    implementation.Parameters.Length == method.Parameters.Length &&
                    implementation.Parameters.All(p => p.RefKind == method.Parameters[p.Ordinal].RefKind &&
                        SymbolEqualityComparer.Default.Equals(p.Type, method.Parameters[p.Ordinal].Type))) ||
            !CSharpOperationSemantics.SharesValueDomain(method.ReturnType, method.OriginalDefinition.ReturnType) && !valueReturnSpecialization && !opaqueCallable ||
            // A ref or out parameter is admitted only when the caller has checked
            // that each such argument is a local it can write back, and an
            // in parameter only when each in argument is a place nothing
            // writes while the call runs.
            method.Parameters.Any(parameter => parameter.RefKind != RefKind.None &&
                    !(referenceArguments && parameter.RefKind is RefKind.Ref or RefKind.Out) &&
                    !(readOnlyArguments && parameter.RefKind == RefKind.In) ||
                parameter.IsParams && parameter.Type is not IArrayTypeSymbol { IsSZArray: true } &&
                    !(opaqueCallable && parameter.Type is INamedTypeSymbol { IsReferenceType: true }) ||
                !CSharpOperationSemantics.IsValueDomain(parameter.Type) &&
                    !(opaqueCallable && (parameter is { RefKind: RefKind.None, Type.TypeKind: TypeKind.Dynamic } ||
                        IsOmittedNullArray(parameter, arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == parameter.Ordinal))))) ||
            !method.ReturnsVoid && !CSharpOperationSemantics.IsValueDomain(method.ReturnType) ||
            !SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, _compilation.Assembly) ||
            method.DeclaringSyntaxReferences.Length != 1 || argumentCount + (assigned ? 1 : 0) != method.Parameters.Length)
        { return false; }
        // RunsUnexpanded has checked that a ref-like argument is an
        // unscoped input of the root. Its cell stays in the caller when
        // the declaration has no way to represent its constructed type.
        bool HasCompatibleStructStorage(IParameterSymbol parameter)
        {
            return opaqueMethod && referenceArguments &&
                (parameter.RefKind == RefKind.Ref || readOnlyArguments && parameter.RefKind == RefKind.In && !parameter.Type.IsRefLikeType) &&
                parameter.Type is INamedTypeSymbol { TypeKind: TypeKind.Struct } actual &&
                method.OriginalDefinition.Parameters[parameter.Ordinal].Type is INamedTypeSymbol declared &&
                SymbolEqualityComparer.Default.Equals(actual.OriginalDefinition, declared.OriginalDefinition) &&
                (actual.IsRefLikeType
                    ? !sharedReferences.IsDefaultOrEmpty && sharedReferences.Any(item => item.Ordinal == parameter.Ordinal)
                    : actual.IsGenericType);
        }

        // By-value arguments and compatible struct cells can retain their
        // constructed types when no precondition needs a declaration variable.
        // A mixed call might alias a readonly input through a writable
        // argument. Use only the caller's values and require no clauses.
        var useCallSiteArguments = extension || referenceCopy || opaqueMethod && readOnlyArguments && referenceArguments;
        foreach (var parameter in method.Parameters)
        {
            var declared = method.OriginalDefinition.Parameters[parameter.Ordinal].Type;
            if (CSharpOperationSemantics.SharesValueDomain(parameter.Type, declared))
            { continue; }
            if (!(assigned && parameter.Ordinal == method.Parameters.Length - 1) &&
                (declared is IArrayTypeSymbol { IsSZArray: true, ElementType: ITypeParameterSymbol } ||
                 declared is ITypeParameterSymbol && KnownSourceValue(parameter.Type) != null))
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
                argument.ArgumentKind is not (ArgumentKind.Explicit or ArgumentKind.DefaultValue or ArgumentKind.ParamArray) ||
                argument.ArgumentKind == ArgumentKind.ParamArray && !parameter.IsParams ||
                parameter.IsParams && parameter.Type is not IArrayTypeSymbol &&
                    (argument.ArgumentKind != ArgumentKind.Explicit || argument.IsImplicit || !argument.InConversion.IsIdentity) ||
                argument.ArgumentKind == ArgumentKind.DefaultValue &&
                    (!parameter.HasExplicitDefaultValue ||
                     !argument.Value.ConstantValue.HasValue && !CSharpOperationSemantics.IsOmittedOpaqueDefault(argument)))
            { return false; }
            // A supplied collection needs no compiler-generated builder.
            if (parameter.IsParams && parameter.Type is not IArrayTypeSymbol)
            { useCallSiteArguments = true; }
            // An omitted null for a dynamic parameter does not invoke
            // the runtime binder. The selected method is statically known.
            if (parameter.Type.TypeKind == TypeKind.Dynamic)
            {
                if (argument.ArgumentKind != ArgumentKind.DefaultValue || !argument.IsImplicit || parameter.ExplicitDefaultValue != null ||
                    argument.Value.ConstantValue is not { HasValue: true, Value: null })
                { return false; }
                useCallSiteArguments = true;
            }
            // The parameter check admitted an array the value domain does not
            // hold only as an omitted null. The unknown call is handed a null.
            if (!CSharpOperationSemantics.IsValueDomain(parameter.Type) && parameter.Type is IArrayTypeSymbol)
            { useCallSiteArguments = true; }
            // A by-value empty array has an exact runtime element type, even
            // when the scalar array tracker cannot represent its elements.
            // A local function inherits that closed type from its caller.
            if (method.MethodKind == MethodKind.LocalFunction && parameter.RefKind == RefKind.None &&
                parameter.Type is IArrayTypeSymbol { IsSZArray: true, ElementType: ITypeParameterSymbol } &&
                SymbolEqualityComparer.Default.Equals(argument.Value.Type, parameter.Type) &&
                (argument.Value is IInvocationOperation { TargetMethod: { Name: "Empty", ContainingType.SpecialType: SpecialType.System_Array }, Arguments.IsEmpty: true } ||
                    CSharpOperationSemantics.EmptyCollectionElement(argument.Value) != null))
            { continue; }
            if (method.OriginalDefinition.Parameters[parameter.Ordinal].Type is IArrayTypeSymbol { IsSZArray: true, ElementType: ITypeParameterSymbol } &&
                (parameter.Type is not IArrayTypeSymbol { IsSZArray: true } constructed ||
                 caller.ConcreteArray(argument.Value) is not { } array || caller.Type(constructed.ElementType) != caller.Type(array.ElementType)))
            {
                if (!opaqueCallable || parameter.RefKind != RefKind.None)
                { return false; }
                useCallSiteArguments = true;
            }
        }
        // Roslyn binds named and optional arguments to the defining
        // declaration. Once checked by ordinal, use the implementation
        // for its body and Requires, even if the parameter names differ.
        method = method.PartialImplementationPart ?? method;
        var reference = method.DeclaringSyntaxReferences[0];
        var declaration = reference.GetSyntax(cancellationToken);
        // An expression-bodied property or indexer (`int P => 0;`) declares
        // its getter by the arrow clause itself. A class's primary
        // constructor is declared by the class itself; it has no body to
        // expand, so it runs only as an unknown call.
        var primaryConstructor = contractOnly && method.MethodKind == MethodKind.Constructor &&
            method.ContainingType.TypeKind == TypeKind.Class &&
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
        // A local function runs from its arguments alone when it captures
        // nothing. Called from its owner's own frame, it may also share the
        // owner's locals and parameters, including mutable scalars; its graph is
        // part of its owner's.
        ControlFlowGraph? localGraph = null;
        var sharesOwner = false;
        var capturesReceiver = false;
        var opaqueLocal = method.MethodKind == MethodKind.LocalFunction && contractOnly && unexpanded;
        if (opaqueLocal)
        {
            // Include every sibling and every nested function, even one
            // in unreachable code. The owner invalidates all such scalar
            // cells on writes. A captured reference can retain stale
            // collection or alias facts. Only the immediate task return
            // has no later read of those cells by the owner.
            if (!SymbolEqualityComparer.Default.Equals(caller.Target, Root) ||
                caller.OwnerCapturedStorage(() => Spend(), this) is not { IsDefault: false } captures ||
                !opaqueAsync && !captures.All(caller.HasCapturedScalarStorage))
            { return false; }
        }
        else if (declaration is LocalFunctionStatementSyntax localFunction)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var model = CompilationModelProvider.GetSemanticModel(_compilation, reference.SyntaxTree);
            localGraph = SourceBodyGraphs.CreateGraph(declaration, method.OriginalDefinition, model, cancellationToken);
            if (localGraph == null && SymbolEqualityComparer.Default.Equals(method.OriginalDefinition.ContainingSymbol, caller.Target))
            {
                // A class method's receiver is the same object throughout
                // the call. A constructor can expose an object under
                // construction and a struct receiver can change in place.
                sharesOwner = !SourceBodyGraphs.SharedOwnerStorage(localFunction, method.OriginalDefinition, caller.Target, model, cancellationToken).IsDefault;
                if (!sharesOwner && OpaqueCalls && UnknownInitializerCalls && !method.IsStatic && caller.Receiver != null &&
                    caller.Target.MethodKind == MethodKind.Ordinary && caller.Target.ContainingType.TypeKind == TypeKind.Class &&
                    !SourceBodyGraphs.SharedOwnerStorage(localFunction, method.OriginalDefinition, caller.Target, model, cancellationToken, allowReceiver: true).IsDefault)
                {
                    capturesReceiver = true;
                }
                if (sharesOwner || capturesReceiver)
                { localGraph = SourceBodyGraphs.CreateGraph(declaration, method.OriginalDefinition, model, cancellationToken, shareOwnerStorage: true); }
            }
            if (localGraph == null)
            { return false; }
        }
        var iterator = false;
        // A primary constructor or auto-accessor has no body to yield from.
        if (primaryConstructor || autoAccessor || _iterators.TryGetValue(method.OriginalDefinition, out iterator))
        {
            if (!Spend())
            { return false; }
        }
        else
        {
            foreach (var node in declaration.DescendantNodesAndSelf(node => ReferenceEquals(node, declaration) ||
                node is not (LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax)))
            {
                if (!Spend())
                { return false; }
                if (node is YieldStatementSyntax)
                { iterator = true; break; }
            }
            _iterators[method.OriginalDefinition] = iterator;
            _unrepeatable++;
        }
        if (opaqueAsync && method.ReturnType.TypeKind == TypeKind.Interface && !iterator ||
            contractOnly && !unknownInitializer && !unexpanded && !IsActive(method) && !iterator &&
                method.MethodKind != MethodKind.Constructor)
        { return false; }
        // A callee declared in the caller's own type runs under the initializer
        // the caller's frame already answers for: its body is as if written in
        // the caller, so the root's entry classification, or this check on an
        // earlier frame, covers it. Constructed types are compared as written
        // (C<int> does not share an initializer with C<string>), and an
        // enclosing type does not qualify: its initializer need not have run.
        var sameType = !caller.UncheckedTypeInitialization &&
            SymbolEqualityComparer.Default.Equals(caller.Target.ContainingType, method.ContainingType);
        var mayInitialize = !sameType && !HasNoTypeInitialization(method.ContainingType);
        // An unexpanded `field` getter's unknown call covers its type's
        // initializer too: it was read as a field before, which asked nothing
        // of that initializer.
        var coversInitializer = unexpanded && CSharpOperationSemantics.IsComputingFieldGetter(method);
        var beforeFieldInitInstance = mayInitialize && !unknownInitializer && !coversInitializer &&
            !method.IsStatic && !extension &&
            method.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet &&
            method.ContainingType.StaticConstructors.All(static constructor => constructor.IsImplicitlyDeclared) &&
            (!contractOnly || unexpanded && HasNoBeforeFieldInitStaticAccess(method, declaration));
        // Calling a static method does not run a beforefieldinit initializer
        // either; only an access to one of the type's static fields does. The
        // whole body must show it reaches none, expanded or not. The callee
        // may still sit in a type whose initializer does anything, so effect
        // claims stay incomplete.
        var beforeFieldInitStatic = mayInitialize && !unknownInitializer && !coversInitializer && UnknownInitializerCalls &&
            method.IsStatic && method.MethodKind == MethodKind.Ordinary && !method.IsAsync && (!contractOnly || unexpanded) &&
            HasNoExplicitStaticConstructor(method.ContainingType) &&
            HasNoBeforeFieldInitStaticAccess(method, declaration);
        if (unknownInitializer ? !mayInitialize :
            mayInitialize && !coversInitializer && !beforeFieldInitInstance && !beforeFieldInitStatic)
        { return false; }
        var initializes = unknownInitializer || coversInitializer && mayInitialize;
        HasUncheckedStaticInitializer |= beforeFieldInitStatic;
        if (initializes || beforeFieldInitStatic)
        { SourceInitializationEffectsComplete = false; }
        if (!Spend(method.Parameters.Length * 3 + 1))
        { return false; }
        // Source operations bind to declaration symbols. Reconcile parameter and
        // result storage from validated arguments before binding contracts or bodies.
        frame = caller.CreateFrame(method.OriginalDefinition);
        frame.UncheckedTypeInitialization = beforeFieldInitInstance || beforeFieldInitStatic;
        frame.AwaitsAsync = awaited;
        frame.DetachesAsync = detached;
        frame.BindsOpaqueAsyncCall = opaqueAsync;
        frame.CopiesReferenceResult = referenceCopy;
        frame.WritesBackReferences = referenceArguments;
        // A declared constructor that is not expanded is an unknown call as well: its `in` arguments are
        // forgotten after it as those of an unexpanded method are, which is how an `in` struct parameter is
        // admitted for it.
        frame.ForgetsReferenceOutputs = (referenceArguments || readOnlyArguments) && contractOnly &&
            (unexpanded || method.MethodKind == MethodKind.Constructor);
        if (sharesOwner || capturesReceiver)
        { frame.CaptureOwner = caller; }
        // A constructed symbol supplies exact scalar/reference type arguments even when no
        // value parameter mentions them. Preserve each declaration's own symbols.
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
            // An instance call must preserve the constructed receiver type
            // through nested calls, including calls on a generic field.
            // Constructor storage and static calls have no incoming receiver.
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
        // An omitted params array carries the identity of the closed cache.
        // Its parameter storage must use the same sequence type as that value.
        foreach (var argument in arguments)
        {
            if (IsEmptyParamsArray(argument) && argument.Value.Type is IArrayTypeSymbol empty)
            { frame.SpecializeSourceReferenceType(method.OriginalDefinition.Parameters[argument.Parameter!.Ordinal].Type, caller.RuntimeType(empty)); }
            // A by-value parameter of a constructed source class uses the
            // caller's closed type. A cast to the open class can otherwise
            // lose the correspondence between the receiver and its fields.
            if (argument.Parameter is { RefKind: RefKind.None, Type: INamedTypeSymbol { TypeKind: TypeKind.Class, IsGenericType: true } actual } classParameter &&
                method.OriginalDefinition.Parameters[classParameter.Ordinal].Type is INamedTypeSymbol { TypeKind: TypeKind.Class } declared &&
                SymbolEqualityComparer.Default.Equals(declared.OriginalDefinition, actual.OriginalDefinition) &&
                SymbolEqualityComparer.Default.Equals(actual.ContainingAssembly, method.ContainingAssembly) &&
                !SymbolEqualityComparer.Default.Equals(declared, actual))
            { frame.SpecializeSourceReferenceType(declared, caller.RuntimeType(actual)); }
        }
        // Value and array parameters keep their representation through rebinding. Interface
        // provenance requires immutable storage without captures or ref escapes.
        var receiverArguments = arguments.Where(argument =>
            (TotalLoweringContext.IsArrayInterface(method.OriginalDefinition.Parameters[argument.Parameter!.Ordinal].Type) ||
             method.OriginalDefinition.Parameters[argument.Parameter.Ordinal].Type is IArrayTypeSymbol { IsSZArray: true, ElementType: ITypeParameterSymbol }) &&
            caller.ConcreteArray(argument.Value) != null || caller.IsDefaultIntegerComparer(argument.Value) ||
            caller.IsIntegerComparerType(argument.Parameter.Type) && caller.IsNullableDefaultIntegerComparer(argument.Value) ||
            method.OriginalDefinition.Parameters[argument.Parameter.Ordinal].Type is ITypeParameterSymbol && KnownSourceValue(argument.Parameter.Type) != null ||
            TotalLoweringContext.IsListReceiverType(method.OriginalDefinition.Parameters[argument.Parameter.Ordinal].Type) ||
            TotalLoweringContext.IsDictionaryReceiverType(method.OriginalDefinition.Parameters[argument.Parameter.Ordinal].Type) ||
            TotalLoweringContext.IsStackReceiverType(method.OriginalDefinition.Parameters[argument.Parameter.Ordinal].Type) ||
            TotalLoweringContext.IsHashSetReceiverType(method.OriginalDefinition.Parameters[argument.Parameter.Ordinal].Type) ||
            TotalLoweringContext.IsQueueReceiverType(method.OriginalDefinition.Parameters[argument.Parameter.Ordinal].Type)).ToImmutableArray();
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
        // A forwarded ref T must use the caller's type identity. Unlike a
        // by-value argument, its storage cannot be bridged by a cast.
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
        // A parameter the caller shares is the caller's own cell, so the two
        // must have one representation.
        var represented = true;
        foreach (var (ordinal, storage) in sharedReferences.IsDefault ? [] : sharedReferences)
        {
            var binding = frame.Parameters.Single(item => item.Parameter.Ordinal == ordinal);
            var same = caller.Factory.GetVariableInfo(storage).Type == frame.Factory.GetVariableInfo(binding.Entry).Type;
            // An out argument carries no input to the method. Keep the constructed
            // reference cell in the caller and forget it on return. As for other
            // call-site arguments, a precondition still disqualifies this retry.
            if (!same && opaqueMethod && referenceArguments && method.Parameters[ordinal] is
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
        // An iterator checks its preconditions only once enumerated, so a
        // call cannot be checked against them. A static constructor may run
        // between the check and the callee, so neither can a call that runs one.
        // A call-site value may have no representation in a Requires clause.
        if ((iterator || conversion || opaqueAsync || opaqueLocal || initializes || useCallSiteArguments ||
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

    // Neither the type nor one that encloses it declares a static
    // constructor. A member of an extension block is compiled into the class
    // around the block, whose explicit constructor the call would run.
    private static bool HasNoExplicitStaticConstructor(INamedTypeSymbol type)
    {
        for (var current = type; current != null; current = current.ContainingType)
        {
            if (current.StaticConstructors.Any(static constructor => !constructor.IsImplicitlyDeclared))
            { return false; }
        }
        return true;
    }

    // Whether a member of a beforefieldinit type executes without reaching
    // any static field or unverified source type initializer.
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

        bool IsSafeInstanceMethod(IMethodSymbol target)
        {
            target = target.PartialImplementationPart ?? target;
            return IsSafeSourceType(target.ContainingType) ||
                target.ContainingType.StaticConstructors.All(static constructor => constructor.IsImplicitlyDeclared) &&
                target.DeclaringSyntaxReferences.Length == 1 &&
                _compilation.ContainsSyntaxTree(target.DeclaringSyntaxReferences[0].SyntaxTree) &&
                HasNoBeforeFieldInitStaticAccess(target, target.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken), depth + 1);
        }

        bool IsSafeHelperMethod(IMethodSymbol target)
        {
            return target.IsStatic
                ? IsSafeSourceType(target.ContainingType)
                : target.IsVirtual || target.IsOverride || target.IsAbstract ||
                    target.ContainingType.TypeKind == TypeKind.Interface ||
                    IsSafeInstanceMethod(target);
        }

        bool IsSafeOperation(IOperation node, SemanticModel model)
        {
            var initializedType = node switch
            {
                IFieldReferenceOperation { Field: { IsStatic: true, HasConstantValue: false } field } => field.ContainingType,
                IPropertyReferenceOperation { Property: { IsStatic: true } property } => property.ContainingType,
                IEventReferenceOperation { Event: { IsStatic: true } evt } => evt.ContainingType,
                IInvocationOperation { TargetMethod: { IsStatic: true } target } => target.ContainingType,
                IObjectCreationOperation { Constructor: { } ctor } => ctor.ContainingType,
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
                IInvocationOperation { TargetMethod: { IsStatic: false } target } invocation =>
                    invocation.IsVirtual || target.ContainingType.TypeKind == TypeKind.Interface ||
                    IsSafeInstanceMethod(target),
                IMethodReferenceOperation { Method: { IsStatic: false } target } =>
                    IsSafeHelperMethod(target),
                IEventReferenceOperation { Event: { IsStatic: false } evt } =>
                    evt.IsVirtual || evt.IsOverride || evt.IsAbstract ||
                    evt.ContainingType.TypeKind == TypeKind.Interface ||
                    IsSafeSourceType(evt.ContainingType) ||
                    evt.AddMethod is { IsImplicitlyDeclared: true } && evt.RemoveMethod is { IsImplicitlyDeclared: true } &&
                        RoslynVersionCompatibility.PartialImplementationPart(evt) == null ||
                    (evt.AddMethod is not { } add || IsSafeInstanceMethod(add)) &&
                        (evt.RemoveMethod is not { } remove || IsSafeInstanceMethod(remove)),
                IForEachLoopOperation forEach => IsSafeForEach(forEach, model),
                IAwaitOperation awaitOp => IsSafeAwait(awaitOp, model),
                IUsingOperation usingOp => IsSafeUsing(usingOp.Resources),
                IUsingDeclarationOperation usingDecl => IsSafeUsing(usingDecl.DeclarationGroup),
                IRecursivePatternOperation { DeconstructSymbol: IMethodSymbol deconstruct } => IsSafeHelperMethod(deconstruct),
                IDeconstructionAssignmentOperation deconstruction =>
                    deconstruction.Value.Type is INamedTypeSymbol { IsTupleType: true },
                IImplicitIndexerReferenceOperation implicitIndexer =>
                    IsSafeMember(implicitIndexer.LengthSymbol) && IsSafeMember(implicitIndexer.IndexerSymbol),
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
            return (isSimpleWrite || property.GetMethod is not { } getter || IsSafeInstanceMethod(getter)) &&
                (!(isSimpleWrite || isReadModifyWrite) || property.SetMethod is not { } setter || IsSafeInstanceMethod(setter));
        }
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
        // An initializer that is not only constants may still be a closed
        // computation that finishes without an observable effect.
        // Framework values that only store their arguments are admitted as an
        // extension, so that a lowering that runs out of work can refuse them.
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

    private bool TryCheckTypeInitialization(INamedTypeSymbol type, out bool eligible)
    {
        eligible = false;
        for (var current = type; current != null; current = current.ContainingType)
        {
            foreach (var member in current.GetMembers())
            {
                if (!Spend())
                { return false; }
                if (member is IMethodSymbol { MethodKind: MethodKind.StaticConstructor, IsImplicitlyDeclared: false })
                { return true; }
                if (!member.IsStatic || member is IFieldSymbol { IsConst: true })
                { continue; }
                foreach (var reference in member.DeclaringSyntaxReferences)
                {
                    if (!Spend())
                    { return false; }
                    var syntax = reference.GetSyntax(cancellationToken);
                    var value = syntax switch
                    {
                        VariableDeclaratorSyntax variable => variable.Initializer?.Value,
                        PropertyDeclarationSyntax property => property.Initializer?.Value,
                        _ => null
                    };
                    if (value != null && (!CompilationModelProvider.GetSemanticModel(_compilation, reference.SyntaxTree).GetConstantValue(value, cancellationToken).HasValue ||
                        !CSharpOperationSemantics.IsScalar(member is IFieldSymbol field ? field.Type : (member as IPropertySymbol)?.Type)))
                    { return true; }
                    // Storing a constant into a mutable static is no more
                    // observable than into a readonly one (TypeInitialization),
                    // but it is classed with fresh values: claims that count
                    // every write of static state still see an effect.
                    if (value != null && member is IFieldSymbol { IsReadOnly: false } or IPropertySymbol { SetMethod: not null })
                    {
                        if (member.GetAttributes().Any(static attribute => attribute.AttributeClass is { Name: "ThreadStaticAttribute" }))
                        { SourceInitializationEffectsComplete = false; }
                        else
                        { _allocatingInitialization.Add(type); }
                    }
                }
            }
        }
        eligible = true;
        return true;
    }
}
