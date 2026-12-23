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
    private readonly HashSet<INamedTypeSymbol> _allocatingInitialization = new(SymbolEqualityComparer.Default);
    private int _remaining = RoslynTotalProgramLowerer.MaximumRegionSteps;
    private int _scale = 1;

    // How many times the usual budget this session starts with, and the allowance
    // a fallback may give back, which grows with it. A lowering that ran out of
    // work is repeated once with a larger session, and kept only if it is exact
    // (RoslynProgramLowering.LowerCandidate), so the larger budget can only add.
    internal int BudgetScale
    {
        get { return _scale; }
        init { _scale = value; _remaining = checked(RoslynTotalProgramLowerer.MaximumRegionSteps * value); }
    }

    internal bool SourceInitializationEffectsComplete { get; private set; } = true;
    // A callee's type initialization the body reaches constructs fresh
    // values: an effect only claims that count allocation see.
    internal bool SourceInitializationAllocates { get; private set; }
    internal bool ConstructionLimitExceeded { get; private set; }
    // Whether any step failed, even one whose work was later given back.
    // Until then a lowering does what it would do with a larger budget.
    internal bool EverRanOut { get; private set; }

    // What this lowering admits beyond what it admitted before the audit's first
    // gaps were closed binds in a callee's body only when the lowering is not a
    // retry (RoslynProgramLowering.LowerCandidate): a value the IR does not
    // model (a handler's exception variable, a primary constructor's parameter),
    // and a lock statement found through the reference assemblies. The root's
    // own always bind; a callee that has one that does not bind runs as an
    // unknown call, as it did before.
    internal CalleeExtension RefusedExtensions { get; private set; }

    // The features a callee consulted, whether or not the read or statement
    // that asked then bound, so a lowering that ran out of work knows which
    // retries may recover it. A callee that only asked still changed what the
    // lowering did, and lowering again without the features gives back the
    // outcome from before they were admitted.
    internal CalleeExtension BoundExtensions { get; private set; }

    internal bool CalleeExtensionBound
    {
        get { return BoundExtensions != CalleeExtension.None; }
    }

    // Whether `method` is the body being verified, not a callee expanded in it.
    internal bool IsRoot(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return SymbolEqualityComparer.Default.Equals(method, Root);
    }

    internal bool AdmitExtension(IMethodSymbol method, CalleeExtension extension)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        // Keep the advisory analyzer's existing classification. Only
        // the verifier checks a witness by replaying the reference casts.
        if (extension == CalleeExtension.ArrayWidening && !UnknownInitializerCalls)
        { return false; }
        if (SymbolEqualityComparer.Default.Equals(method, Root))
        { return true; }
        if ((RefusedExtensions & extension) != CalleeExtension.None)
        { return false; }
        BoundExtensions |= extension;
        return true;
    }

    // Whether an initializer that is admitted with every framework value binds:
    // one that needs some of them is an extension, so that a lowering that
    // fails can refuse it.
    private bool AdmitInitializer(CSharpCompilation compilation, INamedTypeSymbol type)
    {
        if (TypeInitialization.Classify(compilation, type, InitializerValues.Constants, cancellationToken) != InitializationEffect.Effectful)
        { return true; }
        var needed = TypeInitialization.Classify(compilation, type, InitializerValues.Framework, cancellationToken) != InitializationEffect.Effectful
            ? CalleeExtension.FrameworkInitializer
            : TypeInitialization.Classify(compilation, type, InitializerValues.Patterns, cancellationToken) != InitializationEffect.Effectful
            ? CalleeExtension.FrameworkInitializer | CalleeExtension.PatternInitializer
            : CalleeExtension.EncodingInitializer;
        if ((RefusedExtensions & needed) != CalleeExtension.None)
        { return false; }
        BoundExtensions |= needed;
        return true;
    }

    // Whether to try a call into a type with an explicit static constructor as
    // an unknown call. Such a constructor runs exactly at the type's first use
    // (it has no beforefieldinit), so its effects belong at the call and not
    // earlier. The extension is bound before that attempt, so that a lowering
    // that refuses it spends none of the attempt's work.
    internal bool MayRunUnknownInitializer(INamedTypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        if (!OpaqueCalls || !UnknownInitializerCalls ||
            (RefusedExtensions & CalleeExtension.UnknownInitializer) != CalleeExtension.None ||
            !type.StaticConstructors.Any(static constructor => !constructor.IsImplicitlyDeclared))
        { return false; }
        BoundExtensions |= CalleeExtension.UnknownInitializer;
        return true;
    }

    // Whether a `field` getter that computes is run as an unknown call, after
    // its preconditions are checked, instead of by its body.
    internal bool RunsFieldGetterUnexpanded(IMethodSymbol getter)
    {
        getter = RepositoryParameterGuard.NotNull(getter, nameof(getter));
        if (!OpaqueCalls || !CSharpOperationSemantics.IsComputingFieldGetter(getter))
        { return false; }
        var refused = (RefusedExtensions & CalleeExtension.FieldGetterBody) != CalleeExtension.None;
        BoundExtensions |= refused ? CalleeExtension.None : CalleeExtension.FieldGetterBody;
        return refused;
    }

    // Without a model for the receiver there is no value to write back.
    // Only the verifier's ordinary unknown-call retry may bind this contract.
    // Keep computing field getters on their separate initialization path.
    private bool CanOmitStructReceiver(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return UnknownInitializerCalls && method.ContainingType.TypeKind == TypeKind.Struct && method.IsReadOnly &&
            method.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet &&
            !CSharpOperationSemantics.IsComputingFieldGetter(method) &&
            method.Parameters.All(static p => p.RefKind == RefKind.None &&
                p.Type is not ITypeParameterSymbol { AllowsRefLikeType: true });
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
                type.DeclaringSyntaxReferences.IsEmpty && !TotalLoweringContext.HasMethodBuilder(method) &&
                type.ContainingNamespace is
                {
                    Name: "Tasks",
                    ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
                } && (TotalLoweringContext.IsTaskType(type) || IsExtensionsValueTask(type))) &&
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
        ImmutableArray<IArgumentOperation> arguments, bool writesReferences, bool readsReferences, bool dispatchedReferences, bool awaited = false)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        caller = RepositoryParameterGuard.NotNull(caller, nameof(caller));
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");
        // Only the advisory analyzer lowers an anonymous function as a
        // root. It can still account for all effects of a source method
        // called by value, with the usual type initialization checks.
        if (!UnknownInitializerCalls &&
            (Root?.MethodKind != MethodKind.AnonymousFunction || method.MethodKind != MethodKind.Ordinary ||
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
            if ((RefusedExtensions & CalleeExtension.ExpandedLocalFunction) != CalleeExtension.None)
            { return true; }
            BoundExtensions |= CalleeExtension.ExpandedLocalFunction;
            return false;
        }
        // A ref-like result can carry a reference back into the caller.
        // Only accept it here when the call has no way to receive a local
        // address through the receiver or arguments.
        // The target of a delegate invocation is unknown. Use only
        // the unchecked dispatch path with validated caller storage.
        var invokesDelegate = dispatchedReferences && writesReferences &&
            method is { MethodKind: MethodKind.DelegateInvoke, ContainingType.TypeKind: TypeKind.Delegate };
        if (!OpaqueCalls || method.IsAsync && !CanBindOpaqueAsync(method) || method.ContainingType.IsRefLikeType ||
            method.ReturnType.IsRefLikeType && !ReturnsCallerSpan(method, instance) &&
                (method.MethodKind != MethodKind.Ordinary || method.ContainingType.TypeKind != TypeKind.Class ||
                method.Parameters.Any(static p => p.RefKind != RefKind.None || p.Type is ITypeParameterSymbol { AllowsRefLikeType: true })) ||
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
            method.ContainingType.TypeKind != TypeKind.Class && (instance == null || !method.ContainingType.IsExtension) &&
                !(dispatchedReferences && method.ContainingType.TypeKind == TypeKind.Interface)) ||
            method.DeclaringSyntaxReferences.IsEmpty || method.Parameters.Any(static p => p.Type is ITypeParameterSymbol { AllowsRefLikeType: true })))
        { return false; }
        var feature = awaited ? CalleeExtension.ExpandedAwaitedCallee :
            method.IsAsync && method.ReturnType.TypeKind == TypeKind.Struct ? CalleeExtension.ExpandedValueTaskCallee :
            readsReferences ? CalleeExtension.ExpandedReadOnlyCallee :
            writesReferences ? CalleeExtension.ExpandedReferenceCallee : CalleeExtension.ExpandedCallee;
        if (method.Parameters.Any(static parameter => parameter.Type.IsRefLikeType))
        {
            // An unscoped ref-like input of the root has caller lifetime. It
            // cannot contain a reference to this frame's locals. Anything it
            // can reach in the heap or through another caller reference is
            // invalidated by the opaque call. A scoped input, local, or value
            // supplied by an inlined caller has no such guarantee.
            if (!writesReferences && (readsReferences || method.MethodKind != MethodKind.Ordinary ||
                method.ContainingType.TypeKind != TypeKind.Class || method.ReturnType.IsRefLikeType ||
                method.Parameters.Any(static p => p.RefKind != RefKind.None || p.Type is ITypeParameterSymbol { AllowsRefLikeType: true })) ||
                arguments.Any(argument => argument.Parameter is { Type.IsRefLikeType: true } parameter &&
                    !HasCallerLifetime(argument.Value, parameter.RefKind)))
            { return false; }
            feature = CalleeExtension.ExpandedRefLikeCallee;
        }
        if ((RefusedExtensions & feature) != CalleeExtension.None)
        { return true; }
        BoundExtensions |= feature;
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
    Func<TotalLoweringContext, bool>? prepareMetadataCallee = null, CalleeExtension refuseCalleeExtensions = CalleeExtension.None,
    int budgetScale = 1, bool unknownInitializerCalls = false, bool recoverFallbacks = false, bool isolatesCalls = false)
    {
        ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        ArgumentNullGuard.NotNull(prepareCallee, nameof(prepareCallee));
        return new(compilation, prepareCallee, resolveIl, cancellationToken, resolveScalarModel, prepareMetadata,
            opaqueCalls, opaqueEffects, approximateElementReads, pinElementReads, captureResourceLoopEntries, prepareMetadataCallee)
        {
            RefusedExtensions = refuseCalleeExtensions,
            BudgetScale = budgetScale,
            UnknownInitializerCalls = unknownInitializerCalls,
            RecoverFallbacks = recoverFallbacks,
            IsolatesCalls = isolatesCalls
        };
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

    internal bool MetadataRequiresEnabled => prepareMetadata != null;
    // Claim lowering admits unmodeled metadata calls as opaque calls. Shadow
    // and metadata-Requires lowering keep rejecting them.
    internal bool OpaqueCalls { get; } = opaqueCalls;
    private bool UnknownInitializerCalls { get; init; }
    internal Func<IMethodSymbol, IrOpaqueCallEffects?>? OpaqueEffects { get; } = opaqueEffects;
    internal bool ApproximateElementReads { get; } = approximateElementReads;
    // Element reads are assigned where they occur, so later stores cannot
    // change them.
    internal bool PinElementReads { get; } = pinElementReads;
    internal bool CaptureResourceLoopEntries { get; } = captureResourceLoopEntries;
    internal bool PrepareMetadata(TotalLoweringContext frame, TotalIlBody body)
    { body = RepositoryParameterGuard.NotNull(body, nameof(body)); frame = RepositoryParameterGuard.NotNull(frame, nameof(frame)); return prepareMetadata?.Invoke(frame, body) ?? true; }

    internal TotalScalarCallModel? PrepareScalarCall(IInvocationOperation invocation)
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
        var model = resolveScalarModel?.Invoke(method);
        return model != null && model.ParameterCount == method.Parameters.Length && Spend(method.Parameters.Length + 1)
            ? model : null;
    }

    internal bool Spend(int amount = 1)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (amount < 0 || amount > _remaining || !SpendTotal(amount))
        { _remaining = 0; ConstructionLimitExceeded = true; EverRanOut = true; return false; }
        _remaining -= amount;
        return true;
    }

    // Each source owner is scanned once while its paid work is retained.
    internal ImmutableArray<ISymbol> CapturedStorage(IMethodSymbol owner, Action spend)
    {
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        spend = RepositoryParameterGuard.NotNull(spend, nameof(spend));
        if (!_capturedStorage.TryGetValue(owner, out var captures))
        {
            captures = AnonymousFunctionCreation.OwnerCapturedStorage(owner, _compilation, spend, cancellationToken);
            _capturedStorage.Add(owner, captures);
        }
        return captures;
    }

    // The work a source callee's expansion may give back when it runs out
    // and the call becomes an unknown call instead. Work given back is never
    // given back again, so a lowering does at most this much more work than
    // its budget, however many of its calls fall back.
    internal const int MaximumRecoveredSteps = 3 * RoslynTotalProgramLowerer.MaximumRegionSteps;
    private int _recovered;

    internal readonly struct BudgetMark(int remaining, bool exceeded)
    {
        internal int Remaining { get; } = remaining;
        internal bool Exceeded { get; } = exceeded;
    }

    internal BudgetMark Mark()
    { return new(_remaining, ConstructionLimitExceeded); }

    // Ordinary sessions refund only expansions that hit a limit. Remember
    // when a discarded expansion kept work that a final retry could reclaim.
    private bool RecoverFallbacks { get; init; }
    internal bool KeptFallbackWork { get; private set; }

    // Gives back the work spent since the mark, when the expansion it paid
    // for produced nothing the caller keeps. False, leaving the budget as it
    // is, once that work would exceed what is left of the allowance. A frame
    // below the root keeps one budget of the allowance in reserve, so a deep
    // chain that keeps running out still falls back where the root calls it.
    internal bool TryRecover(BudgetMark mark, bool exceeded = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsolatesCalls)
        { return Refund(mark); }
        var spent = mark.Remaining - _remaining;
        if (!exceeded && !RecoverFallbacks)
        {
            KeptFallbackWork |= spent > 0;
            return false;
        }
        var reserve = _active.Count > 1 ? RoslynTotalProgramLowerer.MaximumRegionSteps * _scale : 0;
        if (spent < 0 || spent > MaximumRecoveredSteps * _scale - _recovered - reserve)
        { return false; }
        _recovered += spent;
        _remaining = mark.Remaining;
        ConstructionLimitExceeded = mark.Exceeded;
        // An abandoned callee's inventory may have been paid after this mark.
        _capturedStorage.Clear();
        return true;
    }

    internal bool Enter(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        if (!Spend() || _active.Count >= 256)
        { return false; }
        if (_active.Count == 0)
        { Root ??= method; }
        return _active.Add(method);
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
        return _active.Contains(method) || _active.Contains(method.OriginalDefinition);
    }

    internal void Leave(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        _active.Remove(method);
    }

    internal TotalIlBody? PrepareIl(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        if (resolveIl == null || !Spend(method.Parameters.Length + 1) || _activeIl.Contains(IlKey(method)))
        { return null; }
        return resolveIl(method, cancellationToken);
    }

    internal bool EnterIl(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        if (!Spend() || _active.Count + _activeIl.Count >= 256)
        { return false; }
        var key = IlKey(method);
        return _activeIl.Add(key);
    }

    internal void LeaveIl(IMethodSymbol method)
    { method = RepositoryParameterGuard.NotNull(method, nameof(method)); _activeIl.Remove(IlKey(method)); }

    // A prepared class method can run without reading the array in the IR
    // only when neither its body nor its preconditions will run there. Keep
    // writable storage, ref-like arguments and local captures out of this path.
    internal bool RunsWithOpaqueParams(IMethodSymbol method, IArrayCreationOperation array)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        array = RepositoryParameterGuard.NotNull(array, nameof(array));
        if (!OpaqueCalls || !UnknownInitializerCalls && (Root?.MethodKind != MethodKind.AnonymousFunction || method.IsAsync) ||
            method.MethodKind != MethodKind.Ordinary ||
            method.ContainingType.TypeKind != TypeKind.Class || method.ReturnType.IsRefLikeType ||
            method.Parameters.Any(static parameter => parameter.RefKind != RefKind.None || parameter.Type.IsRefLikeType ||
                parameter.Type is ITypeParameterSymbol { AllowsRefLikeType: true }) ||
            CSharpOperationSemantics.IsSupportedArrayCreation(array) ||
            CSharpOperationSemantics.IsSupportedElementwiseArrayInitializer(array))
        { return false; }
        // An isolated call takes this route at once: expanding would need the
        // array's contents, which the lines above found unsupported.
        if (IsolatesCalls || (RefusedExtensions & CalleeExtension.ExpandedParamsCallee) != CalleeExtension.None)
        { return true; }
        BoundExtensions |= CalleeExtension.ExpandedParamsCallee;
        return false;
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

    internal (IMethodSymbol Method, TotalScalarCallModel Model)? PrepareEmptyParamsArray(IArgumentOperation argument)
    {
        if (!IsEmptyParamsArray(argument) || !Spend() || argument.Value.Type is not IArrayTypeSymbol array)
        { return null; }
        return EmptyArrayModel(array);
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
            if (parent is IVariableDeclaratorOperation { Symbol.RefKind: not RefKind.None })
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
        bool unknownInitializer = false, bool unexpanded = false, bool copyResult = false)
    {
        caller = RepositoryParameterGuard.NotNull(caller, nameof(caller));
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        var opaqueAsync = contractOnly && unexpanded && (detached || awaited) && method.IsAsync &&
            (CanBindOpaqueAsync(method) || !awaited && method.MethodKind == MethodKind.LocalFunction && IsAdmittedLocalAsync(method));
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
        // A conversion taking a struct by in can receive an ordinary
        // call result as a temporary. There is no caller variable to
        // expose, and a conversion retry cannot use any preconditions.
        readOnlyArguments |= conversion && !operands.IsDefault && operands.Length == 1 &&
            operands[0] is IInvocationOperation
            {
                TargetMethod: { ReturnsByRef: false, ReturnsByRefReadonly: false },
                Type: INamedTypeSymbol { TypeKind: TypeKind.Struct, IsRefLikeType: false }
            } && method.Parameters[0].RefKind == RefKind.In;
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
        // A C# extension block passes its receiver as the first argument
        // of a static method. Its containing class owns the initializer.
        // Do not infer a non-null receiver or bind a clause to a synthetic this.
        var extension = opaqueMethod && instance != null && method.ContainingType.IsExtension;
        if (extension && (!UnknownInitializerCalls || method.IsAsync || method.IsExtern ||
            method.ReturnType.IsRefLikeType || method.ReturnsByRef || method.ReturnsByRefReadonly ||
            method.ContainingType is not
            {
                ContainingType: { TypeKind: TypeKind.Class, IsStatic: true } extensionClass,
                ExtensionParameter: { RefKind: RefKind.None, Type.IsRefLikeType: false }
            } || instance?.Type is not { IsRefLikeType: false } receiverType ||
            !CSharpOperationSemantics.IsValueDomain(receiverType) || receiverType is ITypeParameterSymbol { AllowsRefLikeType: true } ||
            !HasNoTypeInitialization(extensionClass)))
        { return false; }
        var referenceCopy = opaqueMethod && copyResult && (method.ReturnsByRef || method.ReturnsByRefReadonly) &&
            method.IsStatic && !method.IsExtern &&
            method.ContainingType.TypeKind == TypeKind.Class && !method.ReturnType.IsRefLikeType;
        if (!contractOnly && IsActive(method) ||
            method.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.Constructor or
                MethodKind.LocalFunction) && !(sourceOperator && !operands.IsDefault) ||
            assigned != (method.MethodKind == MethodKind.PropertySet) ||
            (method.MethodKind == MethodKind.Constructor
                ? instance != null || !CSharpOperationSemantics.IsDirectObjectConstructor(method, constructorInitializers, cancellationToken) &&
                    !(contractOnly && (method.ContainingType.TypeKind == TypeKind.Class ||
                        CSharpOperationSemantics.IsUnmodeledSourceStruct(method.ContainingType)))
                : method.MethodKind == MethodKind.LocalFunction ? instance != null : method.IsStatic != (instance == null)) ||
            instance != null && !extension && (instance.Type?.IsReferenceType != true || !method.ContainingType.IsReferenceType) &&
                !(SymbolEqualityComparer.Default.Equals(instance.Type, method.ContainingType) &&
                    (CSharpOperationSemantics.IsModeledStruct(method.ContainingType) ||
                     contractOnly && unexpanded && CanOmitStructReceiver(method))) ||
            // A dispatched member runs this body only when the caller resolved
            // it as the call's exact target.
            !exactTarget && (method.IsVirtual || method.IsOverride) || method.IsAbstract ||
            method.IsAsync && !asynchronous && !unknownInitializer && !opaqueAsync ||
            method.IsExtern && !nativeImport ||
            method.ReducedFrom != null || !referenceCopy && (method.ReturnsByRef || method.ReturnsByRefReadonly) ||
            method.PartialDefinitionPart != null || method.PartialImplementationPart is { } implementation &&
                !(contractOnly && unexpanded && method.MethodKind == MethodKind.Ordinary && !implementation.IsAsync &&
                    (!implementation.IsExtern || nativeImplementation) && !implementation.IsVararg && implementation.DeclaringSyntaxReferences.Length == 1 &&
                    SymbolEqualityComparer.Default.Equals(implementation.ContainingType, method.ContainingType) &&
                    SymbolEqualityComparer.Default.Equals(implementation.ReturnType, method.ReturnType) &&
                    implementation.Parameters.Length == method.Parameters.Length &&
                    implementation.Parameters.All(p => p.RefKind == method.Parameters[p.Ordinal].RefKind &&
                        SymbolEqualityComparer.Default.Equals(p.Type, method.Parameters[p.Ordinal].Type))) ||
            !CSharpOperationSemantics.SharesValueDomain(method.ReturnType, method.OriginalDefinition.ReturnType) && !valueReturnSpecialization && !opaqueMethod ||
            // A ref or out parameter is admitted only when the caller has checked
            // that each such argument is a local it can write back, and an
            // in parameter only when each in argument is a place nothing
            // writes while the call runs.
            method.Parameters.Any(parameter => parameter.RefKind != RefKind.None &&
                    !(referenceArguments && parameter.RefKind is RefKind.Ref or RefKind.Out) &&
                    !(readOnlyArguments && parameter.RefKind == RefKind.In) ||
                parameter.IsParams && parameter.Type is not IArrayTypeSymbol { IsSZArray: true } &&
                    !(opaqueMethod && parameter.Type is INamedTypeSymbol { IsReferenceType: true }) ||
                !CSharpOperationSemantics.IsValueDomain(parameter.Type) &&
                    !(opaqueMethod && (parameter is { RefKind: RefKind.None, Type.TypeKind: TypeKind.Dynamic } ||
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
            if (!opaqueMethod || parameter.RefKind != RefKind.None && !HasCompatibleStructStorage(parameter))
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
            if (method.OriginalDefinition.Parameters[parameter.Ordinal].Type is IArrayTypeSymbol { IsSZArray: true, ElementType: ITypeParameterSymbol } &&
                (parameter.Type is not IArrayTypeSymbol { IsSZArray: true } constructed ||
                 caller.ConcreteArray(argument.Value) is not { } array || caller.Type(constructed.ElementType) != caller.Type(array.ElementType)))
            {
                if (!opaqueMethod || parameter.RefKind != RefKind.None)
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
        if (!_compilation.ContainsSyntaxTree(reference.SyntaxTree) ||
            !primaryConstructor && declaration is not (MethodDeclarationSyntax or ConstructorDeclarationSyntax or OperatorDeclarationSyntax or
                ConversionOperatorDeclarationSyntax or AccessorDeclarationSyntax { Body: not null } or
                AccessorDeclarationSyntax { ExpressionBody: not null } or
                ArrowExpressionClauseSyntax { Parent: PropertyDeclarationSyntax or IndexerDeclarationSyntax } or
                LocalFunctionStatementSyntax))
        { return false; }
        // A local function runs from its arguments alone when it captures
        // nothing. Called from its owner's own frame, it may also read the
        // owner's locals and parameters, which it then shares; its graph is
        // part of its owner's.
        ControlFlowGraph? localGraph = null;
        var readsOwner = false;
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
            localGraph = CreateGraph(declaration, method.OriginalDefinition, model, cancellationToken);
            if (localGraph == null && SymbolEqualityComparer.Default.Equals(method.OriginalDefinition.ContainingSymbol, caller.Target))
            {
                // A class method's receiver is the same object throughout
                // the call. A constructor can expose an object under
                // construction and a struct receiver can change in place.
                readsOwner = ReadsOnlyOwner(localFunction, method.OriginalDefinition, caller.Target, model, cancellationToken);
                if (!readsOwner && OpaqueCalls && UnknownInitializerCalls && !method.IsStatic && caller.Receiver != null &&
                    caller.Target.MethodKind == MethodKind.Ordinary && caller.Target.ContainingType.TypeKind == TypeKind.Class &&
                    ReadsOnlyOwner(localFunction, method.OriginalDefinition, caller.Target, model, cancellationToken, allowReceiver: true))
                {
                    capturesReceiver = IsolatesCalls || (RefusedExtensions & CalleeExtension.LocalFunctionReceiver) != CalleeExtension.None;
                    if (!capturesReceiver)
                    { BoundExtensions |= CalleeExtension.LocalFunctionReceiver; }
                }
                if (readsOwner || capturesReceiver)
                { localGraph = CreateGraph(declaration, method.OriginalDefinition, model, cancellationToken, readOnlyCaptures: true); }
            }
            if (localGraph == null)
            { return false; }
        }
        var iterator = false;
        // A primary constructor has no body to yield from.
        if (primaryConstructor || _iterators.TryGetValue(method.OriginalDefinition, out iterator))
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
        }
        if (opaqueAsync && method.ReturnType.TypeKind == TypeKind.Interface && !iterator ||
            contractOnly && !unknownInitializer && !unexpanded && !IsActive(method) && !iterator &&
                !(method.MethodKind == MethodKind.Constructor && !CSharpOperationSemantics.IsPlainConstructor(method, cancellationToken)))
        { return false; }
        // A callee declared in the caller's own type runs under the initializer
        // the caller's frame already answers for: its body is as if written in
        // the caller, so the root's entry classification, or this check on an
        // earlier frame, covers it. Constructed types are compared as written
        // (C<int> does not share an initializer with C<string>), and an
        // enclosing type does not qualify: its initializer need not have run.
        var sameType = SymbolEqualityComparer.Default.Equals(caller.Target.ContainingType, method.ContainingType);
        var mayInitialize = !sameType && !HasNoTypeInitialization(method.ContainingType);
        // An unexpanded `field` getter's unknown call covers its type's
        // initializer too: it was read as a field before, which asked nothing
        // of that initializer.
        var coversInitializer = unexpanded && CSharpOperationSemantics.IsComputingFieldGetter(method);
        if (unknownInitializer ? !mayInitialize : mayInitialize && !coversInitializer)
        { return false; }
        var initializes = unknownInitializer || coversInitializer && mayInitialize;
        if (initializes)
        { SourceInitializationEffectsComplete = false; }
        if (!Spend(method.Parameters.Length * 3 + 1))
        { return false; }
        // Source operations bind to declaration symbols. Reconcile parameter and
        // result storage from validated arguments before binding contracts or bodies.
        frame = caller.CreateFrame(method.OriginalDefinition);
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
        if (readsOwner || capturesReceiver)
        { frame.CaptureOwner = caller; }
        // A constructed symbol supplies exact scalar/reference type arguments even when no
        // value parameter mentions them. Preserve each declaration's own symbols.
        if (!Spend(method.TypeArguments.Length))
        { frame = null; return false; }
        for (var ordinal = 0; ordinal < method.TypeArguments.Length; ordinal++)
        {
            if (KnownSourceValue(method.TypeArguments[ordinal]) is { } scalar)
            { frame.SpecializeTypeParameter(method.OriginalDefinition.TypeParameters[ordinal], scalar); }
        }
        for (var owner = method.ContainingType; owner != null; owner = owner.ContainingType)
        {
            frame.SpecializeSourceReferenceType(owner.OriginalDefinition, caller.SpecializeSourceType(owner)!);
            if (!Spend(owner.TypeArguments.Length + 1))
            { frame = null; return false; }
            for (var ordinal = 0; ordinal < owner.TypeArguments.Length; ordinal++)
            {
                if (KnownSourceValue(owner.TypeArguments[ordinal]) is { } scalar)
                { frame.SpecializeTypeParameter(owner.OriginalDefinition.TypeParameters[ordinal], scalar); }
            }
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

    // Declarations whose body the Total IR lowers: methods, operators,
    // accessors, expression-bodied properties, constructors and local
    // functions.
    internal static bool IsBodyDeclaration(SyntaxNode? declaration)
    {
        return declaration is MethodDeclarationSyntax or OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax or
            AccessorDeclarationSyntax or ArrowExpressionClauseSyntax { Parent: PropertyDeclarationSyntax or IndexerDeclarationSyntax } or
            ConstructorDeclarationSyntax or LocalFunctionStatementSyntax;
    }

    // The method a body declaration declares. An expression-bodied property or
    // indexer declares its getter by the arrow clause, and an anonymous
    // function declares no symbol of its own.
    internal static IMethodSymbol? BodySymbol(SyntaxNode declaration, SemanticModel model, CancellationToken cancellationToken)
    {
        declaration = RepositoryParameterGuard.NotNull(declaration, nameof(declaration));
        model = RepositoryParameterGuard.NotNull(model, nameof(model));
        return declaration switch
        {
            ArrowExpressionClauseSyntax { Parent: BasePropertyDeclarationSyntax property } =>
                (model.GetDeclaredSymbol(property, cancellationToken) as IPropertySymbol)?.GetMethod,
            AnonymousFunctionExpressionSyntax => model.GetSymbolInfo(declaration, cancellationToken).Symbol as IMethodSymbol,
            _ => model.GetDeclaredSymbol(declaration, cancellationToken) as IMethodSymbol
        };
    }

    // The control flow graph of a body declaration or anonymous function, or
    // null when its body does not run exactly as written: a constructor that
    // also runs member initializers or a base constructor other than object's,
    // a local or anonymous function that captures state, and an anonymous
    // function that is an expression tree.
    internal static ControlFlowGraph? CreateGraph(SyntaxNode declaration, IMethodSymbol method, SemanticModel model,
        CancellationToken cancellationToken, bool readOnlyCaptures = false)
    {
        declaration = RepositoryParameterGuard.NotNull(declaration, nameof(declaration));
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        model = RepositoryParameterGuard.NotNull(model, nameof(model));
        try
        {
            switch (declaration)
            {
                case ConstructorDeclarationSyntax constructor:
                    return CSharpOperationSemantics.IsPlainConstructor(method, cancellationToken)
                        ? ControlFlowGraph.Create(constructor, model, cancellationToken) : null;
                case LocalFunctionStatementSyntax local:
                    if (model.GetOperation(local, cancellationToken) is not { } operation ||
                        !readOnlyCaptures && Captures(operation, method, cancellationToken))
                    { return null; }
                    var owner = local.Ancestors().FirstOrDefault(node => node is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax ||
                        IsBodyDeclaration(node));
                    var ownerSymbol = owner == null ? null : model.GetDeclaredSymbol(owner, cancellationToken) as IMethodSymbol ??
                        (owner.Parent?.Parent is BasePropertyDeclarationSyntax property
                            ? (model.GetDeclaredSymbol(property, cancellationToken) as IPropertySymbol)?.GetMethod : null);
                    return owner is null or AnonymousFunctionExpressionSyntax || ownerSymbol == null ? null
                        : CreateGraph(owner, ownerSymbol, model, cancellationToken)?.GetLocalFunctionControlFlowGraph(method, cancellationToken);
                case AnonymousFunctionExpressionSyntax anonymous:
                    return CreateAnonymousFunctionGraph(anonymous, model, cancellationToken);
                default:
                    return ControlFlowGraph.Create(declaration, model, cancellationToken);
            }
        }
        catch (ArgumentException)
        { return null; }
    }

    // An anonymous function that captures nothing runs from its parameters
    // alone, as such a local function does. One converted to an expression
    // tree, or written inside one, is data rather than code that runs. Its
    // graph is part of the graph of the outermost body that contains it.
    private static ControlFlowGraph? CreateAnonymousFunctionGraph(AnonymousFunctionExpressionSyntax anonymous,
        SemanticModel model, CancellationToken cancellationToken)
    {
        if (IsInExpressionTree(anonymous, model, cancellationToken) ||
            model.GetOperation(anonymous, cancellationToken) is not IAnonymousFunctionOperation operation ||
            Captures(operation, operation.Symbol, cancellationToken))
        { return null; }
        IOperation root = operation;
        while (root.Parent is { } parent)
        { root = parent; }
        return FindAnonymousFunctionGraph(ControlFlowGraph.Create(root.Syntax, model, cancellationToken), anonymous, cancellationToken);
    }

    internal static bool IsInExpressionTree(SyntaxNode node, SemanticModel model, CancellationToken cancellationToken)
    {
        node = RepositoryParameterGuard.NotNull(node, nameof(node));
        model = RepositoryParameterGuard.NotNull(model, nameof(model));
        return node.AncestorsAndSelf().OfType<AnonymousFunctionExpressionSyntax>().Any(function =>
            IsExpressionType(model.GetTypeInfo(function, cancellationToken).ConvertedType));
    }

    // System.Linq.Expressions.Expression or a type derived from it.
    private static bool IsExpressionType(ITypeSymbol? type)
    {
        for (; type != null; type = type.BaseType)
        {
            if (type is
                {
                    Name: "Expression",
                    ContainingType: null,
                    ContainingNamespace:
                    {
                        Name: "Expressions",
                        ContainingNamespace: { Name: "Linq", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
                    }
                })
            { return true; }
        }
        return false;
    }

    private static ControlFlowGraph? FindAnonymousFunctionGraph(ControlFlowGraph? graph, SyntaxNode anonymous,
        CancellationToken cancellationToken)
    {
        // Only a function whose syntax contains the anonymous function can
        // hold its graph.
        foreach (var block in graph?.Blocks ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            IEnumerable<IOperation> operations = block.BranchValue is { } value ? block.Operations.Append(value) : block.Operations;
            foreach (var flow in operations.SelectMany(static operation => operation.DescendantsAndSelf()).OfType<IFlowAnonymousFunctionOperation>())
            {
                if (!flow.Syntax.Span.Contains(anonymous.Span))
                { continue; }
                var nested = graph!.GetAnonymousFunctionControlFlowGraph(flow, cancellationToken);
                return flow.Syntax == anonymous ? nested : FindAnonymousFunctionGraph(nested, anonymous, cancellationToken);
            }
        }
        var owner = graph?.LocalFunctions.FirstOrDefault(local => local.DeclaringSyntaxReferences.Any(reference =>
            reference.SyntaxTree == anonymous.SyntaxTree && reference.Span.Contains(anonymous.Span)));
        return owner == null ? null
            : FindAnonymousFunctionGraph(graph!.GetLocalFunctionControlFlowGraph(owner, cancellationToken), anonymous, cancellationToken);
    }

    // A local function that reads an enclosing local, parameter or `this`, or
    // nests another function, does not run from its own parameters alone.
    // Neither does one that calls or takes a delegate to another local
    // function that does: that callee's captures are the caller's too.
    private static bool Captures(IOperation body, IMethodSymbol method, CancellationToken cancellationToken,
        ImmutableHashSet<IMethodSymbol>.Builder? visited = null)
    {
        if (visited is null)
        {
            visited = ImmutableHashSet.CreateBuilder<IMethodSymbol>(SymbolEqualityComparer.Default);
            visited.Add(method);
        }
        return body.Descendants().Any(operation => operation switch
        {
            ILocalReferenceOperation local => !SymbolEqualityComparer.Default.Equals(local.Local.ContainingSymbol, method),
            IParameterReferenceOperation parameter => !SymbolEqualityComparer.Default.Equals(parameter.Parameter.ContainingSymbol, method),
            // An object initializer's receiver and a property pattern's input
            // are not `this`, so a lambda may read them. A local function may
            // not: admitting one expands it into its callers, which can then
            // run out of work.
            IInstanceReferenceOperation instance => method.MethodKind != MethodKind.AnonymousFunction ||
                instance.ReferenceKind == InstanceReferenceKind.ContainingTypeInstance,
            ILocalFunctionOperation or IAnonymousFunctionOperation => true,
            IInvocationOperation invocation => LocalFunctionCaptures(body, invocation.TargetMethod, visited, cancellationToken),
            IMethodReferenceOperation reference => LocalFunctionCaptures(body, reference.Method, visited, cancellationToken),
            _ => false
        });
    }

    // A local function whose only captures are reads of its owner's own
    // locals and parameters and, on a separate attempt, its class receiver.
    // No nested function, method group or write to a captured variable
    // is allowed. A call to another local function must be capture-free.
    internal static bool ReadsOnlyOwner(LocalFunctionStatementSyntax local, IMethodSymbol method, IMethodSymbol owner,
        SemanticModel model, CancellationToken cancellationToken, bool allowReceiver = false)
    {
        local = RepositoryParameterGuard.NotNull(local, nameof(local));
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        model = RepositoryParameterGuard.NotNull(model, nameof(model));
        // A by-reference parameter could alias a captured variable, and the
        // callee's copy of it is written back only on return, so a capture
        // read would miss the write.
        if (method.Parameters.Any(static parameter => parameter.RefKind != RefKind.None) ||
            model.GetOperation(local, cancellationToken) is not { } body)
        { return false; }
        var visited = ImmutableHashSet.CreateBuilder<IMethodSymbol>(SymbolEqualityComparer.Default);
        visited.Add(method);
        var captured = ImmutableHashSet.CreateBuilder<ISymbol>(SymbolEqualityComparer.Default);
        var receiver = false;
        var owned = true;
        foreach (var operation in body.Descendants())
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (operation)
            {
                case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } when allowReceiver:
                    receiver = true;
                    break;
                case IInstanceReferenceOperation or ILocalFunctionOperation or IAnonymousFunctionOperation:
                    return false;
                case IInvocationOperation invocation when LocalFunctionCaptures(body, invocation.TargetMethod, visited, cancellationToken):
                    return false;
                case IMethodReferenceOperation:
                    return false;
                case ILocalReferenceOperation reference when !SymbolEqualityComparer.Default.Equals(reference.Local.ContainingSymbol, method):
                    owned &= SymbolEqualityComparer.Default.Equals(reference.Local.ContainingSymbol, owner) && reference.Local.RefKind == RefKind.None;
                    captured.Add(reference.Local);
                    break;
                case IParameterReferenceOperation reference when !SymbolEqualityComparer.Default.Equals(reference.Parameter.ContainingSymbol, method):
                    owned &= SymbolEqualityComparer.Default.Equals(reference.Parameter.ContainingSymbol, owner) && reference.Parameter.RefKind == RefKind.None;
                    captured.Add(reference.Parameter);
                    break;
            }
        }
        SyntaxNode? region = local.Body ?? (SyntaxNode?)local.ExpressionBody?.Expression;
        if (!owned || !receiver && captured.Count == 0 || region == null)
        { return false; }
        var flow = RegionDataFlow.Analyze(model, region);
        return flow is { Succeeded: true } && !flow.WrittenInside.Any(captured.Contains);
    }

    private static bool LocalFunctionCaptures(IOperation body, IMethodSymbol target, ImmutableHashSet<IMethodSymbol>.Builder visited,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        target = target.OriginalDefinition;
        if (target.MethodKind != MethodKind.LocalFunction || !visited.Add(target))
        { return false; }
        return target.DeclaringSyntaxReferences.Length != 1 ||
            target.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not LocalFunctionStatementSyntax declaration ||
            body.SemanticModel is not { } model || declaration.SyntaxTree != model.SyntaxTree ||
            model.GetOperation(declaration, cancellationToken) is not { } callee || Captures(callee, target, cancellationToken, visited);
    }

    internal bool CanBindDelegate(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return !method.IsExtern && method.DeclaringSyntaxReferences.Length == 1 &&
            _compilation.ContainsSyntaxTree(method.DeclaringSyntaxReferences[0].SyntaxTree) &&
            HasNoTypeInitialization(method.ContainingType);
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
            TypeInitialization.Classify(compilation, type, cancellationToken) is var effect && effect != InitializationEffect.Effectful &&
            AdmitInitializer(compilation, type))
        {
            eligible = true;
            if (effect == InitializationEffect.FreshValues)
            {
                _allocatingInitialization.Add(type);
                SourceInitializationAllocates = true;
            }
        }
        _typeInitialization[type] = eligible;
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
