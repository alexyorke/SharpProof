using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpProof.Frontend.Host;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalProgramLowerer
{
    private sealed class SourceCallFrame(IrBlockId entry, Action<IrBlockId, OperationId, IrTerm?> returned,
        Func<IrExceptionKind, OperationId, Func<IrBlockId, IrBlockId>, IrBlockId> search)
    {
        private readonly Func<IrExceptionKind, OperationId, Func<IrBlockId, IrBlockId>, IrBlockId> _guarded_search = search ?? throw new System.ArgumentNullException(nameof(search));
        private readonly Action<IrBlockId, OperationId, IrTerm?> _guarded_returned = returned ?? throw new System.ArgumentNullException(nameof(returned));
        internal IrBlockId Entry { get; } = entry.IsDefault ? throw new ArgumentOutOfRangeException(nameof(entry)) : entry;
        internal void Return(IrBlockId block, OperationId site, IrTerm? value)
        { RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block)); RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site)); _guarded_returned(block, site, value); }
        internal IrBlockId Search(IrExceptionKind kind, OperationId site, Func<IrBlockId, IrBlockId> unwind)
        { unwind = RepositoryParameterGuard.NotNull(unwind, nameof(unwind)); RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site)); return _guarded_search(kind, site, unwind); }
    }

    private TotalBodyValue? PreserveSourceCall(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var method = invocation.TargetMethod;
        if (invocation.Instance != null || method.MethodKind != MethodKind.Ordinary ||
            !method.IsStatic || method.IsAsync || method.IsExtern || method.IsVirtual || method.IsAbstract || method.IsOverride ||
            method.Arity != 0 || method.ContainingType.IsGenericType || method.ReducedFrom != null ||
            method.ReturnsByRef || method.ReturnsByRefReadonly ||
            method.PartialDefinitionPart != null || method.PartialImplementationPart != null ||
            !SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, _context.Target.ContainingAssembly) ||
            method.DeclaringSyntaxReferences.Length != 1 || invocation.Arguments.Length != method.Parameters.Length ||
            method.Parameters.Any(parameter => parameter.RefKind != RefKind.None ||
                !CSharpOperationSemantics.IsValueDomain(parameter.Type)) ||
            !method.ReturnsVoid && !CSharpOperationSemantics.IsValueDomain(method.ReturnType))
        { return null; }
        var ordinals = ImmutableHashSet.CreateBuilder<int>();
        foreach (var argument in invocation.Arguments)
        {
            SpendRegion();
            if (argument.Parameter is not { } parameter ||
                !SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, method) ||
                parameter.Ordinal < 0 || parameter.Ordinal >= method.Parameters.Length || !ordinals.Add(parameter.Ordinal) ||
                argument.ArgumentKind is not (ArgumentKind.Explicit or ArgumentKind.DefaultValue or ArgumentKind.ParamArray) ||
                argument.ArgumentKind == ArgumentKind.ParamArray && !parameter.IsParams ||
                argument.ArgumentKind == ArgumentKind.DefaultValue &&
                    (!parameter.HasExplicitDefaultValue ||
                     !argument.Value.ConstantValue.HasValue && !CSharpOperationSemantics.IsOmittedOpaqueDefault(argument)))
            { return null; }
        }
        if (!_preserveSourceCall!(method.OriginalDefinition))
        { return null; }
        var resultType = _context.Type(method.ReturnType);
        var target = method.ReturnsVoid ? (IrVarId?)null : _context.Temporary(resultType);
        IrTerm value = target is { } returned ? _context.Factory.Variable(returned) : _context.Factory.Boolean(false);
        if (target is { } storage)
        { _builder.Assign(block, _context.Site(invocation), storage, CSharpOperationSemantics.DefaultValue(_context.Factory, resultType)); }
        var arguments = ImmutableArray.CreateBuilder<IrTerm>(method.Parameters.Length);
        arguments.Count = method.Parameters.Length;
        foreach (var argument in invocation.Arguments)
        {
            SpendRegion();
            if (TotalSourceCallSession.IsEmptyParamsArray(argument))
            {
                if (_calls?.PrepareEmptyParamsArray(argument) is not { } prepared ||
                    !TotalSourceCallSession.IsExactWithNoThrows(prepared.Model, out var empty))
                { return new(value, block, FrontendSubsetClassification.Abstain(FrontendAbstention.UnsupportedInvocationShape)); }
                _expressions.RecordScalarEffects(argument, prepared.Method, prepared.Model, [], block);
                arguments[argument.Parameter!.Ordinal] = empty.Value;
                continue;
            }
            var lowered = _expressions.LowerBodyValue(argument.Value, block, depth + 1);
            block = lowered.Continuation;
            if (!lowered.Classification.IsExact)
            { return new(value, block, lowered.Classification); }
            arguments[argument.Parameter!.Ordinal] = lowered.Value;
        }
        var member = _context.Factory.GetOrCreateMemberSnapshot(
            CompilerIdentityBridge.InternSymbol(_context.Factory, method), _context.Type(method.ContainingType),
            "shadow-call:" + CompilerIdentityBridge.CreateSymbolDisplay(method), resultType, true,
            method.Parameters.Select(parameter => _context.Type(parameter.Type)).ToImmutableArray());
        var call = _builder.CallSnapshot(block, _context.Site(invocation), target, member, null, arguments.ToImmutable());
        AddPreservedSourceCall(call, method.OriginalDefinition);
        return new(value, block, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue? InlineSourceCall(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (CSharpOperationSemantics.IsChainedConstructorCall(invocation, _context.Target, _context))
        { return InlineChainedConstruction(invocation, block, depth); }
        if (InlineBclGuardCall(invocation, block, depth) is { } guard)
        { return guard; }
        if (_calls?.PrepareScalarCall(invocation, _context) is { } model)
        { return _expressions.LowerScalarCall(invocation, model, block, depth); }
        if (_preserveSourceCall != null)
        { return PreserveSourceCall(invocation, block, depth); }
        if (invocation.TargetMethod.DeclaringSyntaxReferences.IsEmpty && _calls?.PrepareIl(invocation.TargetMethod) is { } body &&
            (!_expressions.AllowOpaqueCalls || TotalIlStack.TryValidate(body, _calls.Spend, out _)))
        { return InlineMetadataCall(invocation, body, block, depth); }
        if (InlineMetadataReferenceCall(invocation, block, depth) is { } metadata)
        { return metadata; }
        if (ExactVirtualTarget(invocation.TargetMethod, invocation.Instance, baseCall: !invocation.IsVirtual) is { } exact)
        { return InlineSourceMember(invocation, exact, invocation.Instance, invocation.Arguments, block, depth, exactTarget: true); }
        return InlineSourceMember(invocation, invocation.TargetMethod, invocation.Instance, invocation.Arguments, block, depth);
    }

    private TotalBodyValue? InlineMetadataReferenceCall(IInvocationOperation invocation, IrBlockId block, int depth,
        bool allowReferenceReturn = false)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var method = invocation.TargetMethod;
        if (!_expressions.AllowOpaqueCalls || _calls == null || !method.DeclaringSyntaxReferences.IsEmpty ||
            method.MethodKind != MethodKind.Ordinary ||
            !allowReferenceReturn && (method.ReturnsByRef || method.ReturnsByRefReadonly) ||
            method.IsVararg || TotalSourceCallSession.MayBeRefLike(method.ReturnType) ||
            !method.Parameters.Any(static parameter => parameter.RefKind != RefKind.None) ||
            (invocation.Instance == null) != method.IsStatic)
        { return null; }

        IrVarId? mutatedReceiver = null;
        if (invocation.Instance is { } receiver && receiver.Type is not { IsReferenceType: true })
        {
            if (!SymbolEqualityComparer.Default.Equals(receiver.Type, method.ContainingType) ||
                TotalSourceCallSession.MayBeRefLike(method.ContainingType) && !(method.IsReadOnly &&
                    CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Buffers.SequenceReader`1", _context.Compilation)))
            { return null; }
            if (!method.IsReadOnly)
            {
                if (!_expressions.TryReferenceArgumentStorage(receiver, out var storage))
                { return null; }
                mutatedReceiver = storage;
            }
        }

        if (IsReadOnlySequenceCall(method))
        {
            return _expressions.MetadataCallee?.Invoke(method) == null
                ? _expressions.LowerDispatchedReferenceCall(invocation, [], block, depth, allowReferenceReturn) : null;
        }

        var outOnly = method.Parameters.All(static parameter => parameter.RefKind is RefKind.None or RefKind.Out);
        var immutable = CSharpOperationSemantics.IsBoundImmutableType(method.ContainingType,
            "System.Collections.Immutable.ImmutableInterlocked", _context.Compilation);
        if (outOnly)
        {
            if (!SymbolEqualityComparer.Default.Equals(_context.Target, _calls.Root) ||
                mutatedReceiver == null && OutsideProtectedRegions() && ReferenceArguments(invocation.Arguments) != null ||
                !method.Parameters.All(IsOrdinaryOutputOrInput))
            { return null; }
        }
        else if (!SupportsWritableReferences(method, invocation, immutable))
        { return null; }

        return _expressions.MetadataCallee?.Invoke(method) == null &&
            ReferenceArguments(invocation.Arguments, new HashSet<int>(), allowOpaqueStorage: true, includeReadOnly: true,
                allowStaticStorage: !outOnly, allowImmutableArrayStorage: immutable, allowHeapOutputs: outOnly) is { } references
            ? _expressions.LowerDispatchedReferenceCall(invocation,
                mutatedReceiver == null ? references : CombineExposedOutputs(references, null, mutatedReceiver), block, depth, allowReferenceReturn) : null;
    }

    private bool IsOrdinaryOutputOrInput(IParameterSymbol parameter)
    {
        return !TotalSourceCallSession.MayBeRefLike(parameter.Type) ||
            parameter.RefKind == RefKind.None &&
            (CSharpOperationSemantics.IsBoundFrameworkType(parameter.Type, "System.Span`1", _context.Compilation) ||
                CSharpOperationSemantics.IsBoundFrameworkType(parameter.Type, "System.ReadOnlySpan`1", _context.Compilation));
    }

    private bool SupportsWritableReferences(IMethodSymbol method, IInvocationOperation invocation, bool immutable)
    {
        if (!method.IsStatic || invocation.IsVirtual)
        { return false; }
        if (method.Parameters.All(static parameter => !TotalSourceCallSession.MayBeRefLike(parameter.Type) &&
            (parameter.RefKind == RefKind.None || parameter.ScopedKind == ScopedKind.ScopedRef)))
        { return true; }
        if (method.Parameters.Any(static parameter => TotalSourceCallSession.MayBeRefLike(parameter.Type)))
        { return IsReaderCall(method) || IsMemoryWrite(method); }

        return immutable ||
            CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Threading.Interlocked", _context.Compilation) ||
            CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Threading.Volatile", _context.Compilation) ||
            CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Threading.Thread", _context.Compilation) ||
            CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Threading.LazyInitializer", _context.Compilation) ||
            !invocation.IsImplicit && method.ReturnsVoid && method.Parameters.Length >= 2 &&
                method.Parameters[method.Parameters.Length - 1] is { RefKind: RefKind.Ref, Type.SpecialType: SpecialType.System_Boolean } &&
                CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Threading.Monitor", _context.Compilation);
    }

    private bool IsReaderCall(IMethodSymbol method)
    {
        if (method.Parameters[0] is not { RefKind: RefKind.Ref, Type.IsRefLikeType: true } reader ||
            !method.Parameters.Skip(1).All(static parameter => parameter.RefKind is RefKind.None or RefKind.Out &&
                !TotalSourceCallSession.MayBeRefLike(parameter.Type)))
        { return false; }

        return CSharpOperationSemantics.IsBoundFrameworkType(reader.Type, "System.Buffers.SequenceReader`1", _context.Compilation) &&
            CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Buffers.SequenceReaderExtensions", _context.Compilation) ||
            CSharpOperationSemantics.IsBoundFrameworkType(reader.Type, "System.Text.Json.Utf8JsonReader", _context.Compilation) &&
            (CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Text.Json.JsonSerializer", _context.Compilation) ||
                CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Text.Json.Nodes.JsonNode", _context.Compilation) ||
                CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Text.Json.JsonDocument", _context.Compilation) ||
                CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Text.Json.JsonElement", _context.Compilation));
    }

    private bool IsMemoryWrite(IMethodSymbol method)
    {
        return method is
        {
            IsStatic: true, Arity: 1, Parameters.Length: 2
        } && (method.ReturnsVoid || method.ReturnType.SpecialType == SpecialType.System_Boolean) &&
            CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Runtime.InteropServices.MemoryMarshal", _context.Compilation) &&
            method.Parameters[0] is { RefKind: RefKind.None, Type: INamedTypeSymbol { Arity: 1 } span } &&
            span.TypeArguments[0].SpecialType == SpecialType.System_Byte &&
            CSharpOperationSemantics.IsBoundFrameworkType(span, "System.Span`1", _context.Compilation) &&
            method.Parameters[1] is { RefKind: RefKind.In or RefKind.Ref, Type: { IsUnmanagedType: true, IsRefLikeType: false } value } &&
            value is not ITypeParameterSymbol { AllowsRefLikeType: true } &&
            SymbolEqualityComparer.Default.Equals(value, method.TypeArguments[0]);
    }

    private bool IsReadOnlySequenceCall(IMethodSymbol method)
    {
        return method.IsStatic &&
            (CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Buffers.BuffersExtensions", _context.Compilation) ||
                CSharpOperationSemantics.IsFrameworkEncodingExtensions(method.ContainingType)) &&
            method.Parameters.All(parameter => parameter.RefKind == RefKind.None
                ? IsOrdinaryOutputOrInput(parameter)
                : parameter.RefKind == RefKind.In &&
                    CSharpOperationSemantics.IsBoundFrameworkType(parameter.Type, "System.Buffers.ReadOnlySequence`1", _context.Compilation));
    }

    internal static bool KeepsConstructedReceiver(IOperation body, Compilation? compilation, int depth, CancellationToken cancellationToken)
    {
        body = RepositoryParameterGuard.NotNull(body, nameof(body));
        return body.Descendants().OfType<IInstanceReferenceOperation>().All(receiver =>
            receiver.Parent is IFieldReferenceOperation field && field.Instance == receiver ||
            receiver.Parent is IPropertyReferenceOperation property && property.Instance == receiver &&
                (CSharpOperationSemantics.GetOnlyAutoPropertyField(property.Property) != null ||
                    CSharpOperationSemantics.StructAutoPropertyField(property.Property) != null ||
                    CSharpOperationSemantics.UnmodeledStructAutoPropertyField(property.Property) != null) ||
            receiver.Parent is ISimpleAssignmentOperation { IsRef: false } assigned && assigned.Target == receiver ||
            CSharpOperationSemantics.IsObjectConstructorCall(receiver.Parent) ||
            receiver.Parent is IInvocationOperation chained && chained.Instance == receiver &&
                (SymbolEqualityComparer.Default.Equals(chained.TargetMethod.ContainingType, receiver.Type) ||
                    CSharpOperationSemantics.IsSourceBaseConstructorCall(chained.TargetMethod, receiver.Type as INamedTypeSymbol)) &&
                Chained(chained.TargetMethod, depth));

        bool Chained(IMethodSymbol target, int level)
        {
            if (target.MethodKind != MethodKind.Constructor || level >= 16)
            { return false; }
            if (CSharpOperationSemantics.IsPrimaryConstructor(target, cancellationToken))
            { return false; }
            if (target.IsImplicitlyDeclared && target.ContainingType.TypeKind == TypeKind.Class)
            {
                return target.Parameters.IsEmpty &&
                    CSharpOperationSemantics.TryImplicitBaseConstructor(target.ContainingType, cancellationToken, out var implicitBase) &&
                    (implicitBase == null || Chained(implicitBase, level + 1));
            }
            if (target.IsImplicitlyDeclared)
            { return target.ContainingType.TypeKind == TypeKind.Struct; }
            return compilation != null && target.DeclaringSyntaxReferences.Length == 1 &&
                target.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is { } syntax &&
                compilation.ContainsSyntaxTree(syntax.SyntaxTree) &&
                CompilationModelProvider.GetSemanticModel(compilation, syntax.SyntaxTree).GetOperation(syntax, cancellationToken) is { } targetBody &&
                KeepsConstructedReceiver(targetBody, compilation, level + 1, cancellationToken);
        }
    }

    internal static IMethodSymbol? ExactVirtualTarget(IMethodSymbol method, IOperation? instance, bool baseCall)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        if (!(method.IsVirtual || method.IsOverride || method.IsAbstract) || instance == null ||
            method.ContainingType.TypeKind == TypeKind.Interface)
        { return null; }
        if (baseCall)
        { return method.IsAbstract ? null : method; }
        if (!method.IsAbstract && (method.IsSealed || method.ContainingType.IsSealed))
        { return method; }
        if (instance.Type is not INamedTypeSymbol { IsSealed: true, TypeKind: TypeKind.Class or TypeKind.Struct } receiver)
        { return null; }
        var chain = new List<INamedTypeSymbol>();
        for (INamedTypeSymbol? type = receiver; type != null; type = type.BaseType)
        { chain.Add(type); }
        var target = chain.SelectMany(type => type.GetMembers(method.Name).OfType<IMethodSymbol>())
            .FirstOrDefault(candidate => Replaces(candidate, method));
        return target is { IsAbstract: false } ? target : null;
    }

    private static bool Replaces(IMethodSymbol candidate, IMethodSymbol method)
    {
        var overridden = candidate;
        while (overridden != null && !SymbolEqualityComparer.Default.Equals(overridden.OriginalDefinition, method.OriginalDefinition))
        { overridden = overridden.OverriddenMethod; }
        return overridden != null;
    }

    private readonly record struct OperatorOperands(ImmutableArray<IOperation> Operations, ImmutableArray<IrTerm> Lifted = default,
        Func<IrTerm, IrBlockId, TotalBodyValue>? Adapt = null);

    private TotalBodyValue? InlineSourceOperator(IOperation operation, IMethodSymbol method, ImmutableArray<IOperation> operands,
        IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.RequireInitialized(operands.IsDefault, nameof(operands), "Array must be initialized.");
        if (_preserveSourceCall != null ||
            operation is ICompoundAssignmentOperation && _calls?.HasNoPreconditions(_context, method) != true)
        { return null; }
        if (operation is IBinaryOperation { IsLifted: true } binary)
        {
            return _expressions.LiftedSourceComparison(binary, method, block, depth, (present, values) =>
                InlineSourceMember(operation, method, null, [], present, depth, operands: new(operands, values)));
        }
        return InlineSourceMember(operation, method, null, [], block, depth, operands: new(operands));
    }

    private TotalBodyValue? InlineSourceConvertedOperator(IOperation operation, IMethodSymbol method, IOperation operand,
        Func<IrTerm, IrBlockId, TotalBodyValue> adapt, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        operand = RepositoryParameterGuard.NotNull(operand, nameof(operand));
        adapt = RepositoryParameterGuard.NotNull(adapt, nameof(adapt));
        if (_preserveSourceCall != null)
        { return null; }
        return InlineSourceMember(operation, method, null, [], block, depth, operands: new([operand], Adapt: adapt));
    }

    private TotalBodyValue? InlineSourceConstruction(IObjectCreationOperation creation, IrBlockId block, int depth)
    {
        if (_preserveSourceCall != null || creation.Constructor is not { } constructor)
        { return null; }
        return InlineSourceConstructionCore(creation, constructor, block, depth) ??
            LowerOpaqueConstructionFallback(creation, constructor, block, depth);
    }

    private TotalBodyValue? InlineSourceConstructionCore(IObjectCreationOperation creation, IMethodSymbol constructor,
        IrBlockId block, int depth)
    {
        // A static-free implicit/explicit parameterless constructor over a
        // terminal metadata base is direct for allocation purposes: its
        // source levels are inlined static-free and the metadata base
        // constructor is reached through the opaque base call below.
        var directConstructor = CSharpOperationSemantics.IsDirectObjectConstructor(constructor, true, _cancellationToken,
            allowMetadataBase: _calls?.CanConstructWithoutStaticAccess(constructor) == true);
        var opaqueStruct = _expressions.AllowOpaqueCalls && !constructor.IsImplicitlyDeclared &&
            CSharpOperationSemantics.IsUnmodeledStructConstruction(creation);
        var unknownInitializerConstructor = MayConstructWithUnknownInitializer(creation, constructor,
            IsAnonymousInitializerCall(creation, constructor));
        var canCallOpaque = _expressions.AllowOpaqueCalls &&
            (!constructor.IsImplicitlyDeclared || IsAnonymousInitializerCall(creation, constructor)) &&
            (constructor.ContainingType.TypeKind == TypeKind.Class || opaqueStruct || unknownInitializerConstructor);
        var opaqueConstructor = false;
        if (!directConstructor && !canCallOpaque || opaqueStruct && !(creation.Initializer?.Initializers ?? []).IsEmpty)
        { return null; }
        var hasGeneralInitializer = false;
        foreach (var initializer in creation.Initializer?.Initializers ?? [])
        {
            SpendRegion();
            if (initializer is not ISimpleAssignmentOperation
                {
                    IsRef: false, Target: IFieldReferenceOperation
                    { Field.IsStatic: false, Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver } }
                })
            {
                if (!_expressions.AllowOpaqueCalls || !InRootConstructionInitializer() ||
                    creation.Type?.IsReferenceType != true)
                { return null; }
                hasGeneralInitializer = true;
                break;
            }
        }
        ImmutableArray<(IFieldSymbol Field, IOperation Value)> initializers = [];
        if (opaqueStruct || unknownInitializerConstructor)
        {
            directConstructor = false;
            opaqueConstructor = true;
        }
        else if (!TryConstructionInitializers(constructor, out initializers) ||
            canCallOpaque && !CanLowerConstructionInitializers(initializers, creation.Type!, depth))
        {
            if (!canCallOpaque)
            { return null; }
            directConstructor = false;
            opaqueConstructor = true;
            initializers = [];
        }
        var valueStruct = CSharpOperationSemantics.IsModeledStruct(creation.Type);
        if (valueStruct && constructor.IsImplicitlyDeclared)
        {
            return creation.Arguments.IsEmpty && (creation.Initializer?.Initializers ?? []).IsEmpty
                ? new(_context.Factory.Null(_context.Type(creation.Type)), block, FrontendSubsetClassification.Exact)
                : null;
        }
        IrTerm? created = null;
        IrBlockId Allocate(IrBlockId current)
        {
            RepositoryParameterGuard.ThrowIfInvalid(current.IsDefault, nameof(current));
            var allocatedType = _context.Type(creation.Type);
            if (valueStruct)
            { _context.Factory.RegisterValueStructType(allocatedType); }
            var initializeDefaults = valueStruct;
            if (!valueStruct && CSharpOperationSemantics.CompleteObjectStorage(creation.Type, _cancellationToken) is { } storage &&
                _context.Factory.TryGetClosedClassReferenceBase(allocatedType, out var parent) && !parent.HasValue)
            {
                _context.Factory.RegisterObjectStorageType(allocatedType, storage);
                initializeDefaults = true;
            }
            var allocated = _expressions.AllocateValue(creation, current);
            created = allocated.Value;
            current = allocated.Continuation;
            if (initializeDefaults && creation.Type is INamedTypeSymbol owner)
            {
                StoreConstructionDefaults(owner, created, creation, current);
            }
            else if (directConstructor && !valueStruct &&
                creation.Type is INamedTypeSymbol { BaseType.SpecialType: not SpecialType.System_Object } derived)
            {
                for (INamedTypeSymbol? level = derived; level is { SpecialType: not SpecialType.System_Object }; level = level.BaseType)
                {
                    foreach (var member in level.GetMembers())
                    {
                        if (member is not IFieldSymbol { IsStatic: false, IsConst: false } field)
                        { continue; }
                        SpendRegion();
                        var value = CSharpOperationSemantics.DefaultValue(_context.Factory, _context.Type(field.Type));
                        _ = _expressions.StoreInitializer(field, created, creation, value, current, zeroInitialization: true);
                    }
                }
            }
            return StoreConstructionInitializers(initializers, created, current, depth, fresh: true);
        }
        TotalBodyValue Complete(IrBlockId current)
        {
            RepositoryParameterGuard.ThrowIfInvalid(current.IsDefault, nameof(current));
            if (hasGeneralInitializer && creation.Initializer != null)
            { return _expressions.LowerObjectInitializer(creation.Initializer, created!, current, depth); }
            foreach (var initializer in creation.Initializer?.Initializers ?? [])
            {
                SpendRegion();
                var assignment = (ISimpleAssignmentOperation)initializer;
                var target = (IFieldReferenceOperation)assignment.Target;
                var lowered = _expressions.LowerBodyValue(assignment.Value, current, depth + 1);
                if (!lowered.Classification.IsExact ||
                    !_expressions.StoreInitializer(target.Field, created!, assignment.Value, lowered.Value, lowered.Continuation))
                { throw new RegionIncompleteException(); }
                current = lowered.Continuation;
            }
            return new(created!, current, FrontendSubsetClassification.Exact);
        }
        if (constructor.IsImplicitlyDeclared)
        {
            if (!creation.Arguments.IsEmpty || _calls == null) { return null; }
            var uncheckedAdmission = false;
            if (!_calls.HasNoTypeInitialization(constructor.ContainingType) &&
                !(_context.UncheckedTypeInitialization && _calls.IsStaticFreeConstruction(_context.Target, constructor)))
            {
                uncheckedAdmission = _calls.CanConstructWithoutStaticAccess(constructor,
                    anonymousCall: IsAnonymousInitializerCall(creation, constructor)) &&
                    _calls.MarkUncheckedBeforeFieldInit(constructor.ContainingType,
                        anonymousCall: IsAnonymousInitializerCall(creation, constructor));
                if (!uncheckedAdmission &&
                    !SymbolEqualityComparer.Default.Equals(_initializedCallOwner ?? _expressions.InitializedAtEntry, constructor.ContainingType))
                { return null; }
            }
            if (constructor.ContainingType.BaseType?.SpecialType == SpecialType.System_Object)
            {
                if (_expressions.AllowOpaqueCalls && creation.Initializer == null &&
                    !CanLowerConstructionInitializers(initializers, creation.Type!, depth))
                { return null; }
                block = Allocate(block);
                return Complete(block);
            }
            var baseInitializers = ImmutableArray<(IFieldSymbol Field, IOperation Value)>.Empty;
            // A metadata base constructor (admitted only through the unchecked
            // gate above) has no source initializers to harvest and is invoked
            // as an opaque call below, so the declared-initializer requirement
            // applies to source base constructors only.
            if (!CSharpOperationSemantics.TryImplicitBaseConstructor(constructor.ContainingType, _cancellationToken, out var baseConstructor, allowMetadataBase: uncheckedAdmission) ||
                baseConstructor == null ||
                !baseConstructor.IsImplicitlyDeclared && baseConstructor.DeclaringSyntaxReferences.Length != 0 &&
                    !TryDeclaredBaseInitializers(baseConstructor, out baseInitializers, allowMetadataBase: uncheckedAdmission))
            { return null; }
            if (!baseConstructor.IsImplicitlyDeclared && _expressions.AllowOpaqueCalls && creation.Initializer == null &&
                _calls.HasNoPreconditions(_context, baseConstructor) &&
                (!CanLowerConstructionInitializers(initializers, creation.Type!, depth) ||
                 !CanLowerConstructionInitializers(baseInitializers, creation.Type!, depth)))
            { return null; }
            // A metadata base constructor has no source body to bind; invoke
            // it as an opaque call (as in InlineImplicitConstruction).
            var based = baseConstructor.IsImplicitlyDeclared
                ? InlineImplicitConstruction(creation, baseConstructor.ContainingType, () => created, block, depth, fresh: true, allocate: Allocate, derivedInitializers: initializers)
                : baseConstructor.DeclaringSyntaxReferences.IsEmpty
                    ? _expressions.EmitOpaqueCall(creation, baseConstructor, [], InitializeBase(block), null,
                        _calls.OpaqueEffects?.Invoke(baseConstructor) ?? IrOpaqueCallEffects.All)
                    : InlineSourceMember(creation, baseConstructor, null, [], block, depth,
                        prelude: InitializeBase,
                        constructedReceiver: () => created);
            if (based is not { } ran)
            { return null; }
            return ran.Classification.IsExact ? Complete(ran.Continuation) : new(created!, ran.Continuation, ran.Classification);

            IrBlockId InitializeBase(IrBlockId current)
            {
                current = Allocate(current);
                return StoreConstructionInitializers(baseInitializers, created!, current, depth, fresh: true);
            }
        }
        if (InlineSourceMember(creation, constructor, null, creation.Arguments, block, depth,
            prelude: opaqueStruct || unknownInitializerConstructor ? null : Allocate,
            constructedReceiver: () => created, opaqueConstructor: opaqueConstructor) is not { } body)
        { return null; }
        if (created == null)
        {
            var unknown = _context.Temporary(_context.Type(creation.Type));
            _builder.Havoc(body.Continuation, _context.Site(creation), IrHavocKind.Variables, IrHavocOrigin.Approximation, unknown);
            created = _context.Factory.Variable(unknown);
        }
        return body.Classification.IsExact ? Complete(body.Continuation) : new(created, body.Continuation, body.Classification);
    }

    // The caller supplies the anonymous-function feed (see
    // IsAnonymousInitializerCall) because only it knows its reference-argument
    // context. A type with an explicit static constructor runs that
    // initializer before its first construction (it is not a
    // beforefieldinit-only type; cf. the ECMA-335 BeforeFieldInit flag
    // semantics and TotalSourceCallSession.MayRunUnknownInitializer), so in a
    // lambda root body the construction site itself can take it, exactly as a
    // direct instance call already does. Implicit-initializer
    // (beforefieldinit) types still need the leading-construction clause.
    private bool MayConstructWithUnknownInitializer(IObjectCreationOperation creation, IMethodSymbol constructor,
        bool anonymousCall = false)
    {
        var type = constructor.ContainingType;
        return _expressions.AllowOpaqueCalls &&
            (!constructor.IsImplicitlyDeclared || IsAnonymousInitializerCall(creation, constructor)) &&
            _calls != null && (creation.Initializer?.Initializers ?? []).IsEmpty &&
            (type.TypeKind == TypeKind.Struct || type.TypeKind == TypeKind.Class && HasNoUncheckedBeforeFieldInitBase(type)) &&
            !_calls.HasNoTypeInitialization(type) &&
            (_calls.MayRunUnknownInitializer(type,
                leadingConstruction: HasLeadingStaticAccessIn(creation, includeDeferred: false, owner: type,
                    includeLeadingSelf: true, firstObservedOnly: true) && !IsWithinCallerTypeInitialization(type),
                anonymousCall: anonymousCall) ||
             CanInitializeTemporaryStruct(creation));
    }

    private bool CanInitializeTemporaryStruct(IObjectCreationOperation creation)
    {
        return creation.Parent is IInvocationOperation call &&
            TotalSourceCallSession.IsTemporaryStructReceiver(call.TargetMethod, creation) &&
            HasLeadingStaticAccessIn(creation, includeDeferred: false, owner: call.TargetMethod.ContainingType,
                includeLeadingSelf: true, scanDescendants: false, includeAlternativeOwner: true,
                alternativeOwner: _guardedTemporaryStructOwner) &&
            !IsWithinCallerTypeInitialization(call.TargetMethod.ContainingType) &&
            _calls?.MayRunLeadingCallInitializer(call.TargetMethod.ContainingType) == true;
    }

    private TotalBodyValue? LowerOpaqueConstructionFallback(IObjectCreationOperation creation, IMethodSymbol constructor,
        IrBlockId block, int depth)
    {
        var hasObjectInitializer = creation.Initializer is { Initializers.IsEmpty: false };
        if (!_expressions.AllowOpaqueCalls ||
            hasObjectInitializer && (!InRootConstructionInitializer() || creation.Type?.IsReferenceType != true) ||
            creation.Type is not INamedTypeSymbol type)
        { return null; }
        if (constructor.DeclaringSyntaxReferences.IsEmpty)
        {
            if (hasObjectInitializer || !type.DeclaringSyntaxReferences.IsEmpty || type.IsRefLikeType ||
                type.TypeKind == TypeKind.Struct && !CSharpOperationSemantics.IsOpaqueStructCreation(creation) ||
                !OutsideProtectedRegions() || _expressions.MetadataCallee?.Invoke(constructor) != null ||
                !constructor.Parameters.Any(static parameter => parameter.RefKind is RefKind.In or RefKind.RefReadOnlyParameter) ||
                constructor.Parameters.Any(static parameter =>
                    parameter.RefKind is not (RefKind.None or RefKind.In or RefKind.RefReadOnlyParameter) ||
                    !CSharpOperationSemantics.IsValueDomain(parameter.Type)))
            { return null; }
            return ReadOnlyArguments(creation.Arguments, null, []) is { } metadataReadOnly
                ? _expressions.LowerOpaqueConstruction(creation, block, depth, allowSource: false, references: metadataReadOnly)
                : null;
        }
        var admittedInit = HasAdmittedConstructionTypeInitialization(type);
        var unknownInit = !admittedInit && MayConstructWithUnknownInitializer(creation, constructor,
            IsAnonymousInitializerCall(creation, constructor));
        if (_calls == null || constructor.IsImplicitlyDeclared || type.DeclaringSyntaxReferences.IsEmpty ||
            type.TypeKind is not (TypeKind.Struct or TypeKind.Class) ||
            type.TypeKind == TypeKind.Struct &&
                (!CSharpOperationSemantics.IsOpaqueDomain(type) || type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T) ||
            !SymbolEqualityComparer.Default.Equals(constructor.ContainingAssembly, _context.Target.ContainingAssembly) ||
            constructor.DeclaringSyntaxReferences.Length != 1 ||
            !admittedInit && !unknownInit)
        { return null; }
        var hasReadOnly = false;
        var hasOutputs = false;
        foreach (var parameter in constructor.Parameters)
        {
            // A statically selected constructor receives dynamic by value as
            // an object. Runtime overload resolution takes a different path.
            if (parameter is { RefKind: RefKind.None, Type.TypeKind: TypeKind.Dynamic })
            { continue; }
            if (!CSharpOperationSemantics.IsValueDomain(parameter.Type) ||
                parameter.RefKind != RefKind.None && type.IsRefLikeType)
            { return null; }
            hasReadOnly |= parameter.RefKind.IsReadOnlyParameter();
            hasOutputs |= parameter.RefKind is RefKind.Ref or RefKind.Out;
        }
        ImmutableArray<(int Ordinal, IrVarId? Local)> references = default;
        if (hasOutputs)
        {
            // Constructor arguments must denote storage we can invalidate on both exits.
            // Heap locations have no local slot to forget: the opaque call's
            // all-effects invalidates them, as for dynamic reference arguments.
            if (type.TypeKind != TypeKind.Class || !constructor.Parameters.All(IsOrdinaryOutputOrInput) ||
                HasCapturedReferenceArgument(creation.Arguments, creation) ||
                ReferenceArguments(creation.Arguments, [], allowOpaqueStorage: true,
                    allowHeapFieldReferences: true) is not { } storage)
            { return null; }
            references = storage;
        }
        if (hasReadOnly)
        {
            if (!OutsideProtectedRegions() ||
                ReadOnlyArguments(creation.Arguments, hasOutputs ? references : null, [],
                    allowOpaqueReceiverField: CSharpOperationSemantics.IsUnmodeledStruct(type)) is not { } admitted)
            { return null; }
            references = hasOutputs ? CombineExposedOutputs(references, admitted, null) : admitted;
        }
        if (!_calls.HasNoPreconditions(_context, constructor))
        { return null; }
        if (unknownInit)
        {
            if (_calls.TryTakeUnknownInitializer(type) == null && _calls.TryTakeLeadingInitializer(type) == null)
            { return null; }
        }
        var created = _expressions.LowerOpaqueConstruction(creation, block, depth, allowSource: true, references: references,
            ignoreInitializer: hasObjectInitializer);
        if (created is not { Classification.IsExact: true } constructed || !hasObjectInitializer)
        { return created; }
        return _expressions.LowerObjectInitializer(creation.Initializer!, constructed.Value, constructed.Continuation, depth);
    }

    private bool AdmitsSourceCollectionConstruction(IMethodSymbol constructor)
    {
        if (_preserveSourceCall != null || _calls == null ||
            !SymbolEqualityComparer.Default.Equals(constructor.ContainingAssembly, _context.Target.ContainingAssembly) ||
            !HasAdmittedConstructionTypeInitialization(constructor.ContainingType))
        { return false; }
        if (!constructor.IsImplicitlyDeclared)
        {
            return constructor.DeclaringSyntaxReferences.Length == 1 &&
                _calls.HasNoPreconditions(_context, constructor);
        }
        return constructor.Parameters.IsEmpty &&
            constructor.ContainingType is { TypeKind: TypeKind.Class } type &&
            AdmitsImplicitSourceCollectionClass(type);
    }

    private bool AdmitsImplicitSourceCollectionClass(INamedTypeSymbol type)
    {
        var current = type;
        for (var depth = 0; depth < 16; depth++)
        {
            SpendRegion();
            if (current.SpecialType == SpecialType.System_Object)
            { return true; }
            if (current.DeclaringSyntaxReferences.IsEmpty)
            {
                var baseCtor = FindNoWrittenArgBaseConstructor(current);
                return baseCtor != null &&
                    !IsSharpProofApiNamespace(baseCtor.ContainingNamespace) &&
                    _expressions.MetadataCallee?.Invoke(baseCtor) == null;
            }
            if (!SymbolEqualityComparer.Default.Equals(current.ContainingAssembly, _context.Target.ContainingAssembly))
            { return false; }
            if (HasNonConstantInstanceInitializers(current))
            { return false; }
            if (current.BaseType is not { } baseType)
            { return false; }
            if (baseType.SpecialType == SpecialType.System_Object || baseType.DeclaringSyntaxReferences.IsEmpty)
            {
                current = baseType;
                continue;
            }
            var sourceBaseCtor = FindNoWrittenArgBaseConstructor(baseType);
            if (sourceBaseCtor == null)
            { return false; }
            if (!sourceBaseCtor.IsImplicitlyDeclared)
            { return AdmitsSourceCollectionConstruction(sourceBaseCtor); }
            current = baseType;
        }
        return false;
    }

    private static IMethodSymbol? FindNoWrittenArgBaseConstructor(INamedTypeSymbol type)
    {
        IMethodSymbol? found = null;
        foreach (var candidate in type.InstanceConstructors)
        {
            if (candidate.DeclaredAccessibility == Accessibility.Private)
            { continue; }
            if (candidate.Parameters.IsEmpty)
            {
                if (found != null && found.Parameters.IsEmpty)
                { return null; }
                found = candidate;
            }
            else if (candidate.Parameters.All(static p => p.RefKind == RefKind.None && (p.IsOptional || p.IsParams)))
            {
                if (found != null && !found.Parameters.IsEmpty)
                { return null; }
                found ??= candidate;
            }
        }
        return found;
    }

    private bool HasNonConstantInstanceInitializers(INamedTypeSymbol type)
    {
        var compilation = _context.Compilation;
        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax(_cancellationToken) is not Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax declaration)
            { return true; }
            foreach (var member in declaration.Members)
            {
                switch (member)
                {
                    case Microsoft.CodeAnalysis.CSharp.Syntax.FieldDeclarationSyntax field
                        when !field.Modifiers.Any(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StaticKeyword):
                        foreach (var variable in field.Declaration.Variables)
                        {
                            if (variable.Initializer != null && !IsConstantInitializer(variable.Initializer.Value, compilation))
                            { return true; }
                        }
                        break;
                    case Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax property
                        when !property.Modifiers.Any(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StaticKeyword) && property.Initializer != null:
                        if (!IsConstantInitializer(property.Initializer.Value, compilation))
                        { return true; }
                        break;
                    case Microsoft.CodeAnalysis.CSharp.Syntax.EventFieldDeclarationSyntax eventField
                        when !eventField.Modifiers.Any(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StaticKeyword):
                        foreach (var variable in eventField.Declaration.Variables)
                        {
                            if (variable.Initializer != null)
                            { return true; }
                        }
                        break;
                }
            }
        }
        return false;
    }

    private bool IsConstantInitializer(Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax expression, Compilation? compilation)
    {
        if (compilation == null || !compilation.ContainsSyntaxTree(expression.SyntaxTree))
        { return false; }
        var model = Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, expression.SyntaxTree);
        return model.GetConstantValue(expression, _cancellationToken).HasValue;
    }

    private static bool IsSharpProofApiNamespace(INamespaceSymbol? space)
    {
        while (space is { IsGlobalNamespace: false, ContainingNamespace.IsGlobalNamespace: false })
        { space = space.ContainingNamespace; }
        return space is { IsGlobalNamespace: false, Name: "SharpProof" };
    }

    private bool AdmitsSourceCollectionBuilder(IMethodSymbol builder, INamedTypeSymbol targetType)
    {
        return _preserveSourceCall == null && _calls != null && !builder.IsImplicitlyDeclared &&
            SymbolEqualityComparer.Default.Equals(builder.ContainingAssembly, _context.Target.ContainingAssembly) &&
            builder.DeclaringSyntaxReferences.Length == 1 &&
            HasAdmittedConstructionTypeInitialization(builder.ContainingType) &&
            HasAdmittedConstructionTypeInitialization(targetType) &&
            _calls.HasNoPreconditions(_context, builder);
    }

    private bool HasAdmittedConstructionTypeInitialization(INamedTypeSymbol type)
    {
        if (!IsWithinCallerTypeInitialization(type) && !_calls!.HasNoTypeInitialization(type))
        { return false; }
        if (type.TypeKind != TypeKind.Class)
        { return true; }
        for (var ancestor = type.BaseType; ancestor is { SpecialType: not SpecialType.System_Object }; ancestor = ancestor.BaseType)
        {
            SpendRegion();
            if (SymbolEqualityComparer.Default.Equals(ancestor.ContainingAssembly, _context.Target.ContainingAssembly) &&
                !IsWithinCallerTypeInitialization(ancestor) && !_calls!.HasNoTypeInitialization(ancestor))
            { return false; }
        }
        return true;
    }

    private bool IsWithinCallerTypeInitialization(INamedTypeSymbol constructedType)
    {
        if (_context.UncheckedTypeInitialization)
        { return false; }
        for (var current = constructedType; current != null; current = current.ContainingType)
        {
            for (var callerOwner = _context.Target.ContainingType; callerOwner != null; callerOwner = callerOwner.ContainingType)
            {
                if (SymbolEqualityComparer.Default.Equals(current, callerOwner))
                { return true; }
            }
            if (!current.StaticConstructors.IsEmpty)
            { return false; }
        }
        return false;
    }

    private bool HasNoUncheckedBeforeFieldInitBase(INamedTypeSymbol type)
    {
        for (var baseType = type.BaseType; baseType != null && baseType.SpecialType != SpecialType.System_Object; baseType = baseType.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(baseType.ContainingAssembly, _context.Target.ContainingAssembly) &&
                !_calls!.HasNoTypeInitialization(baseType) && !_calls.MayRunUnknownInitializer(baseType))
            { return false; }
        }
        return true;
    }
    private TotalBodyValue? InlineChainedConstruction(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var constructor = invocation.TargetMethod;
        var receiver = _preserveSourceCall == null ? _context.ReceiverValue() : null;
        var baseChain = !SymbolEqualityComparer.Default.Equals(constructor.ContainingType, _context.Target.ContainingType);
        // Primary constructors have no ordinary constructor body graph.
        // Keep their field captures, initializers and base call together at
        // the same opaque boundary used for construction by new.
        if (receiver != null && _expressions.AllowOpaqueCalls &&
            CSharpOperationSemantics.IsPrimaryConstructor(constructor, _cancellationToken) &&
            (baseChain || !CSharpOperationSemantics.IsDirectObjectConstructor(constructor, true, _cancellationToken)))
        {
            return InlineSourceMember(invocation, constructor, null, invocation.Arguments, block, depth,
                constructedReceiver: () => receiver, opaqueConstructor: true);
        }
        if (constructor.IsImplicitlyDeclared)
        {
            if (CSharpOperationSemantics.IsModeledStruct(constructor.ContainingType))
            {
                return receiver != null && invocation.Arguments.IsEmpty
                    ? new(_context.Factory.Boolean(false), block, FrontendSubsetClassification.Exact) : null;
            }
            if (constructor.ContainingType.TypeKind == TypeKind.Struct && !baseChain &&
                _preserveSourceCall == null && invocation.Arguments.IsEmpty)
            {
                return new(_context.Factory.Boolean(false), block, FrontendSubsetClassification.Exact);
            }
            if (receiver != null && baseChain && _expressions.AllowOpaqueCalls &&
                invocation.Arguments.Length == 1 &&
                CSharpOperationSemantics.IsSynthesizedRecordCopyConstructor(constructor))
            {
                return LowerSynthesizedRecordCopyBaseCall(invocation, constructor, block, depth);
            }
            if (receiver != null && baseChain && invocation.Arguments.IsEmpty && constructor.ContainingType.TypeKind == TypeKind.Class &&
                InlineImplicitConstruction(invocation, constructor.ContainingType, () => receiver, block, depth, _expressions.FreshReceiver) is { } implicitBase)
            {
                return implicitBase;
            }
            if (receiver != null && baseChain && IsRootBody() && _expressions.AllowOpaqueCalls && invocation.Arguments.IsEmpty &&
                constructor.ContainingType.TypeKind == TypeKind.Class && _calls != null &&
                !_calls.HasNoTypeInitialization(constructor.ContainingType))
            {
                if (_calls.MayRunUnknownInitializer(constructor.ContainingType))
                { _calls.TryTakeUnknownInitializer(constructor.ContainingType); }
                else if (!_calls.MarkUncheckedBeforeFieldInit(constructor.ContainingType))
                { return null; }
                return _expressions.EmitOpaqueCall(invocation, constructor, [], block, null, IrOpaqueCallEffects.All);
            }
            if (receiver != null && baseChain && invocation.Arguments.IsEmpty && constructor.ContainingType.TypeKind == TypeKind.Class)
            {
                return LowerOpaqueImplicitBaseConstructor(invocation, constructor, block);
            }
            return null;
        }
        if (constructor.ContainingType.TypeKind == TypeKind.Struct && !CSharpOperationSemantics.IsModeledStruct(constructor.ContainingType))
        {
            if (_preserveSourceCall != null || !IsRootBody() || !_expressions.AllowOpaqueCalls || baseChain)
            { return null; }
            if (TryRefFieldConstructorChain(invocation, block, depth) is { } forwarded)
            { return forwarded; }
            return InlineSourceMember(invocation, constructor, null, invocation.Arguments, block, depth,
                constructedReceiver: () => receiver, opaqueConstructor: true);
        }
        var canFallbackOpaque = receiver != null && _expressions.AllowOpaqueCalls && _calls != null &&
            constructor.ContainingType.TypeKind == TypeKind.Class && !constructor.IsImplicitlyDeclared &&
            _calls.HasNoPreconditions(_context, constructor) &&
            HasAdmittedChainedConstructorTypeInitialization(constructor.ContainingType);
        var directConstructor = receiver != null &&
            CSharpOperationSemantics.IsDirectObjectConstructor(constructor, true, _cancellationToken,
                allowMetadataBase: _expressions.AllowOpaqueCalls);
        if (directConstructor && receiver != null &&
            !(baseChain && CSharpOperationSemantics.ConstructorDispatchesOnThis(constructor, _context.Compilation, _cancellationToken)) &&
            TryConstructionInitializers(constructor, out var initializers, allowMetadataBase: _expressions.AllowOpaqueCalls))
        {
            // As for new, probe before emitting any stores. If the chained initializer
            // cannot expand, its effects and faults belong to the complete call.
            // Keep preconditions after the initializer when the call requires them.
            if (_expressions.AllowOpaqueCalls && !initializers.IsEmpty &&
                _calls!.HasNoPreconditions(_context, constructor) &&
                !CanLowerConstructionInitializers(initializers, _context.Target.ContainingType, depth))
            {
                return baseChain || canFallbackOpaque
                    ? InlineSourceMember(invocation, constructor, null, invocation.Arguments, block, depth,
                        constructedReceiver: () => receiver, opaqueConstructor: true)
                    : null;
            }
            var fresh = _expressions.FreshReceiver;
            if (InlineSourceMember(invocation, constructor, null, invocation.Arguments, block, depth,
                prelude: current => StoreConstructionInitializers(initializers, receiver, current, depth, fresh),
                constructedReceiver: () => receiver) is { } direct)
            { return direct; }
        }
        else if (directConstructor && _expressions.AllowOpaqueCalls && constructor.ContainingType.TypeKind == TypeKind.Class)
        {
            return InlineSourceMember(invocation, constructor, null, invocation.Arguments, block, depth,
                constructedReceiver: () => receiver, opaqueConstructor: true);
        }
        if (receiver != null && (IsRootBody() || !directConstructor && canFallbackOpaque) &&
            _expressions.AllowOpaqueCalls && constructor.ContainingType.TypeKind == TypeKind.Class)
        {
            return InlineSourceMember(invocation, constructor, null, invocation.Arguments, block, depth,
                constructedReceiver: () => receiver, opaqueConstructor: true);
        }
        return null;
    }

    private bool HasAdmittedChainedConstructorTypeInitialization(INamedTypeSymbol type)
    {
        return HasAdmittedConstructionTypeInitialization(type) ||
            _calls != null && _calls.MayRunUnknownInitializer(type) && HasNoUncheckedBeforeFieldInitBase(type);
    }

    private TotalBodyValue? LowerOpaqueImplicitBaseConstructor(IInvocationOperation invocation, IMethodSymbol constructor, IrBlockId block)
    {
        if (!_expressions.AllowOpaqueCalls || _calls == null ||
            !HasAdmittedConstructionTypeInitialization(constructor.ContainingType))
        { return null; }
        var depth = 0;
        for (var current = constructor.ContainingType; current is { SpecialType: not SpecialType.System_Object }; current = current.BaseType)
        {
            SpendRegion();
            if (++depth > 16)
            { return null; }
            var parameterless = current.InstanceConstructors.FirstOrDefault(static candidate => candidate.Parameters.IsEmpty);
            if (!SymbolEqualityComparer.Default.Equals(current.ContainingAssembly, _context.Target.ContainingAssembly))
            {
                if (!current.DeclaringSyntaxReferences.IsEmpty)
                { return null; }
                if (parameterless != null && _expressions.MetadataCallee?.Invoke(parameterless) != null)
                { return null; }
                break;
            }
            if (parameterless == null || !parameterless.IsImplicitlyDeclared)
            {
                if (parameterless == null || !_calls.HasNoPreconditions(_context, parameterless))
                { return null; }
                if (current.BaseType is { SpecialType: not SpecialType.System_Object })
                { return null; }
                break;
            }
        }
        return _expressions.EmitOpaqueCall(invocation, constructor, [], block, null, IrOpaqueCallEffects.All);
    }

    private TotalBodyValue? LowerSynthesizedRecordCopyBaseCall(IInvocationOperation invocation, IMethodSymbol constructor,
        IrBlockId block, int depth)
    {
        for (var type = constructor.ContainingType; type is { IsRecord: true }; type = type.BaseType)
        {
            SpendRegion();
            foreach (var candidate in type.InstanceConstructors)
            {
                if (!CSharpOperationSemantics.IsUserDefinedRecordCopyConstructor(candidate))
                { continue; }
                if (SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, _context.Target.ContainingAssembly))
                {
                    if (_calls?.HasNoPreconditions(_context, candidate) != true)
                    { return null; }
                }
                else if (_expressions.MetadataCallee?.Invoke(candidate) != null)
                { return null; }
            }
        }
        var argument = _expressions.LowerBodyValue(invocation.Arguments[0].Value, block, depth + 1);
        if (!argument.Classification.IsExact)
        { return argument; }
        return _expressions.EmitOpaqueCall(invocation, constructor, [argument.Value], argument.Continuation, null,
            IrOpaqueCallEffects.All);
    }

    private ImmutableArray<IFieldSymbol> PositionalFields(IMethodSymbol method)
    {
        // Delegated struct construction must account for every storage slot.
        if (method.ContainingType.TypeKind == TypeKind.Struct &&
            method.ContainingType.GetMembers().Count(static member => member is IFieldSymbol { IsStatic: false }) != method.Parameters.Length)
        { return default; }
        var fields = ImmutableArray.CreateBuilder<IFieldSymbol>(method.Parameters.Length);
        foreach (var parameter in method.Parameters)
        {
            SpendRegion();
            var members = method.ContainingType.GetMembers(parameter.Name);
            if (members.Length != 1 || members[0] is not IPropertySymbol property ||
                property.DeclaringSyntaxReferences.Length != 1 ||
                property.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken) is not Microsoft.CodeAnalysis.CSharp.Syntax.ParameterSyntax ||
                CSharpOperationSemantics.GetterField(property) is not { } field || !_expressions.CanStoreInitializer(field))
            { return default; }
            fields.Add(field);
        }
        return fields.MoveToImmutable();
    }

    private TotalBodyValue? InlineImplicitConstruction(IOperation site, INamedTypeSymbol type, Func<IrTerm?> constructedReceiver,
        IrBlockId block, int depth, bool fresh, Func<IrBlockId, IrBlockId>? allocate = null,
        ImmutableArray<(IFieldSymbol Field, IOperation Value)> derivedInitializers = default)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var allowMetadataBase = allocate == null && _expressions.AllowOpaqueCalls;
        var levels = ImmutableArray.CreateBuilder<ImmutableArray<(IFieldSymbol Field, IOperation Value)>>();
        IMethodSymbol? declaredBase = null;
        IMethodSymbol? opaqueBase = null;
        IMethodSymbol? metadataBase = null;
        for (var current = type; ;)
        {
            SpendRegion();
            var implicitConstructor = current.InstanceConstructors.FirstOrDefault(static candidate => candidate.IsImplicitlyDeclared && candidate.Parameters.IsEmpty);
            var hasNoTypeInitialization = _calls != null && _calls.HasNoTypeInitialization(current);
            // A level whose statics need an (unchecked) initializer still
            // admits the chain when its implicit constructor can run without
            // static access; the allocation alone triggers no initializer.
            // Only for allocation chains: a chained implicit base call keeps
            // its opaque boundary at the caller.
            var uncheckedLevel = allocate != null && !hasNoTypeInitialization && _calls != null && implicitConstructor != null &&
                _calls.CanConstructWithoutStaticAccess(implicitConstructor) &&
                _calls.MarkUncheckedBeforeFieldInit(current);
            if (levels.Count >= 16 || _calls == null || implicitConstructor == null ||
                !hasNoTypeInitialization && !uncheckedLevel ||
                !TryConstructionInitializers(implicitConstructor, out var initializers, allowMetadataBase: allowMetadataBase) ||
                !CSharpOperationSemantics.TryImplicitBaseConstructor(current, _cancellationToken, out var next, allowMetadataBase: allowMetadataBase))
            { return null; }
            levels.Add(initializers);
            if (next == null)
            { break; }
            if (!SymbolEqualityComparer.Default.Equals(next.ContainingAssembly, _context.Target.ContainingAssembly))
            {
                if (!allowMetadataBase || !next.DeclaringSyntaxReferences.IsEmpty)
                { return null; }
                metadataBase = next;
                break;
            }
            if (CSharpOperationSemantics.IsPrimaryConstructor(next, _cancellationToken))
            {
                if (!allowMetadataBase)
                { return null; }
                opaqueBase = next;
                break;
            }
            if (!next.IsImplicitlyDeclared)
            {
                declaredBase = next;
                break;
            }
            current = next.ContainingType;
        }
        var baseInitializers = ImmutableArray<(IFieldSymbol Field, IOperation Value)>.Empty;
        if (metadataBase != null)
        {
            var preconditions = _expressions.MetadataCallee?.Invoke(metadataBase);
            var initialized = Initialize(block);
            if (preconditions != null)
            { RecordMetadataCallPreconditions(site, preconditions, [], initialized); }
            return _expressions.EmitOpaqueCall(site, metadataBase, [], initialized, null,
                _calls?.OpaqueEffects?.Invoke(metadataBase) ?? IrOpaqueCallEffects.All);
        }
        if (opaqueBase != null)
        {
            return InlineSourceMember(site, opaqueBase, null, [], block, depth,
                prelude: Initialize, constructedReceiver: constructedReceiver, opaqueConstructor: true);
        }
        var opaqueDeclaredBase = false;
        if (declaredBase != null && !TryDeclaredBaseInitializers(declaredBase, out baseInitializers, allowMetadataBase: allowMetadataBase))
        {
            if (!allowMetadataBase ||
                !CSharpOperationSemantics.IsDirectObjectConstructor(declaredBase, true, _cancellationToken, allowMetadataBase: true))
            { return null; }
            opaqueDeclaredBase = true;
        }
        if (allocate != null && _expressions.AllowOpaqueCalls && site is IObjectCreationOperation { Initializer: null } creationSite &&
            (declaredBase == null || _calls.HasNoPreconditions(_context, declaredBase)))
        {
            var receiverType = creationSite.Type!;
            if (!derivedInitializers.IsDefault && !CanLowerConstructionInitializers(derivedInitializers, receiverType, depth) ||
                !CanLowerConstructionInitializers(baseInitializers, receiverType, depth))
            { return null; }
            foreach (var level in levels)
            {
                if (!CanLowerConstructionInitializers(level, receiverType, depth))
                { return null; }
            }
        }
        if (declaredBase == null)
        { return new(_context.Factory.Boolean(false), Initialize(block), FrontendSubsetClassification.Exact); }
        return InlineSourceMember(site, declaredBase, null, [], block, depth,
            prelude: Initialize, constructedReceiver: constructedReceiver, opaqueConstructor: opaqueDeclaredBase);

        IrBlockId Initialize(IrBlockId current)
        {
            if (allocate != null)
            { current = allocate(current); }
            var receiver = constructedReceiver()!;
            foreach (var initializers in levels)
            { current = StoreConstructionInitializers(initializers, receiver, current, depth, fresh); }
            return StoreConstructionInitializers(baseInitializers, receiver, current, depth, fresh);
        }
    }

    private bool TryDeclaredBaseInitializers(IMethodSymbol constructor, out ImmutableArray<(IFieldSymbol Field, IOperation Value)> initializers,
        bool allowMetadataBase = false)
    {
        initializers = [];
        return CSharpOperationSemantics.IsDirectObjectConstructor(constructor, true, _cancellationToken, allowMetadataBase: allowMetadataBase) &&
            !CSharpOperationSemantics.ConstructorDispatchesOnThis(constructor, _context.Compilation, _cancellationToken) &&
            TryConstructionInitializers(constructor, out initializers, allowMetadataBase: allowMetadataBase);
    }

    // An argument that reads static storage is still static-free for the
    // allocation when the read (or call) is the leading (or deferred)
    // initialization: its initializer is emitted in the caller in source
    // order, before the constructor. Argument reads without a takeable
    // initializer (for example framework statics) keep the allocation refused.
    private bool HasLeadingStaticArgument(IOperation value)
    {
        return HasLeadingStaticAccessIn(value, includeDeferred: true, owner: null);
    }

    private bool HasLeadingStaticReadOf(IOperation value, INamedTypeSymbol owner)
    {
        return HasLeadingStaticAccessIn(value, includeDeferred: false, owner);
    }

    // Allocation gates also use the leading-self, first-observed, and
    // alternative-owner modes: a leading allocation itself, or an owner whose
    // initializer was taken on a guarded path, needs no descendant scan.
    private bool HasLeadingStaticAccessIn(IOperation value, bool includeDeferred, INamedTypeSymbol? owner,
        bool includeLeadingSelf = false, bool firstObservedOnly = false, bool scanDescendants = true,
        bool includeAlternativeOwner = false, INamedTypeSymbol? alternativeOwner = null)
    {
        if (includeLeadingSelf && value == _expressions.LeadingInitialization)
        { return true; }
        if (includeAlternativeOwner &&
            (alternativeOwner == null ? owner == null : owner != null &&
                SymbolEqualityComparer.Default.Equals(alternativeOwner, owner)))
        { return true; }
        if (firstObservedOnly)
        {
            // The first observed input alone decides: its leading candidate's
            // static owner, compared by original definition, is the type whose
            // initializer the evaluation runs first.
            if (owner == null)
            { return false; }
            var observed = FirstObservedInput(value);
            if (observed == null || LeadingInitialization(observed) is not { } candidate ||
                !_expressions.IsLeadingInitialization(candidate))
            { return false; }
            var accessOwner = candidate switch
            {
                IFieldReferenceOperation { Field: { IsStatic: true } field } => field.ContainingType,
                IPropertyReferenceOperation { Property: { IsStatic: true } property } => property.ContainingType,
                IInvocationOperation { Instance: null, TargetMethod: { IsStatic: true } target } => target.ContainingType,
                _ => null
            };
            return accessOwner != null &&
                SymbolEqualityComparer.Default.Equals(accessOwner.OriginalDefinition, owner.OriginalDefinition);
        }
        if (!scanDescendants)
        { return false; }
        foreach (var operation in value.DescendantsAndSelf())
        {
            SpendRegion();
            if (!_expressions.IsLeadingInitialization(operation) &&
                !(includeDeferred && _expressions.IsDeferredInitialization(operation)))
            { continue; }
            if (operation is IFieldReferenceOperation { Field.IsStatic: true } field &&
                (owner == null
                    ? _calls?.CanTakeLeadingInitializer(field.Field.ContainingType) == true ||
                      _calls?.MayRunUnknownInitializer(field.Field.ContainingType) == true
                    : SymbolEqualityComparer.Default.Equals(field.Field.ContainingType, owner)) ||
                operation is IPropertyReferenceOperation { Property.IsStatic: true } property &&
                (owner == null
                    ? _calls?.CanTakeLeadingInitializer(property.Property.ContainingType) == true
                    : SymbolEqualityComparer.Default.Equals(property.Property.ContainingType, owner)) ||
                owner == null &&
                operation is IInvocationOperation { TargetMethod.IsStatic: true } call &&
                _calls?.MayRunLeadingCallInitializer(call.TargetMethod.ContainingType) == true)
            { return true; }
        }
        return false;
    }

    private bool CanLowerConstructionInitializers(ImmutableArray<(IFieldSymbol Field, IOperation Value)> initializers,
        ITypeSymbol receiverType, int depth)
    {
        if (initializers.IsEmpty)
        { return true; }
        foreach (var (field, _) in initializers)
        {
            if (!_expressions.CanStoreInitializer(field))
            { return false; }
        }
        var calls = _calls!;
        var poolMark = calls.ExpansionMark();
        var trialFrame = _context.CreateFrame(_context.Target);
        trialFrame.Compilation = _context.Compilation;
        var trial = new RoslynTotalProgramLowerer(trialFrame, _cancellationToken, calls,
            shadowAncestry: _shadowAncestry, captureShadowCallAncestry: _captureShadowCallAncestry)
        {
            StopAtFirstAbstention = true
        };
        trial._initializedCallOwner = _initializedCallOwner ?? _expressions.InitializedAtEntry;
        bool ok;
        using (calls.ChargeCallee())
        { ok = trial.TryStoreConstructionInitializers(initializers, receiverType, depth, _expressions.HasNoPreconditions); }
        calls.DiscardExpansion(poolMark);
        return ok;
    }

    private bool TryStoreConstructionInitializers(ImmutableArray<(IFieldSymbol Field, IOperation Value)> initializers,
        ITypeSymbol receiverType, int depth, Func<IMethodSymbol, TotalLoweringContext, bool>? hasNoPreconditions)
    {
        try
        {
            var entry = _builder.CreateBlock("entry");
            _builder.SetEntry(entry);
            var exceptionalExit = _builder.CreateBlock("exceptional:exit");
            _ordinaryExceptionalExit = exceptionalExit;
            _builder.ExceptionalExit(exceptionalExit, _context.Factory.CreateOperation("candidate:cfg"));
            var calls = _calls!;
            _expressions = new(_context, _builder, exceptionalExit)
            {
                Spend = SpendRegion,
                Calls = calls,
                PrepareEmptyArray = calls.PrepareEmptyArray,
                SourceCall = InlineSourceCall,
                AwaitedSourceCall = InlineAwaitedSourceCall,
                SourceOperator = InlineSourceOperator,
                SourceConvertedOperator = InlineSourceConvertedOperator,
                TypeInitializationFree = calls.HasNoTypeInitialization,
                AdmitsArrayWidening = calls.UnknownInitializerCalls,
                RootBody = IsRootBody,
                InConstructionInitializer = InConstructionInitializer,
                SourceGetter = InlineSourceGetter,
                InitializedStatic = InitializedStaticValue,
                ImmutableStatic = HoldsImmutableStatic,
                SourceConstruction = InlineSourceConstruction,
                SourceSetter = InlineSourceSetter,
                AllowObjectWidening = calls.MetadataRequiresEnabled,
                AllowOpaqueCalls = true,
                OpaqueEffects = calls.OpaqueEffects,
                MetadataCallee = PrepareMetadataCallee,
                HasNoPreconditions = hasNoPreconditions,
                MetadataPreconditions = RecordMetadataCallPreconditions,
                OutArgumentStorage = ReferenceArguments,
                ReceiverAfterArguments = ReceiverAfterArguments,
                ApproximateElementReads = calls.ApproximateElementReads,
                PinElementReads = calls.PinElementReads,
                DelegateBinding = calls.CanBindDelegate,
                InitializedAtEntry = _initializedCallOwner
            };
            var receiver = _context.Factory.Variable(_context.Temporary(_context.Type(receiverType)));
            _ = StoreConstructionInitializers(initializers, receiver, entry, depth, fresh: true);
            return true;
        }
        catch (RegionIncompleteException)
        { return false; }
    }

    private IrBlockId LowerRootConstructionInitializers(IrBlockId entry, IOperation body)
    {
        RepositoryParameterGuard.ThrowIfInvalid(entry.IsDefault, nameof(entry));
        body = RepositoryParameterGuard.NotNull(body, nameof(body));
        var target = _context.Target;
        if (target.MethodKind == MethodKind.StaticConstructor && IsRootBody())
        { return LowerStaticInitializers(target.ContainingType, entry); }
        if (target.MethodKind != MethodKind.Constructor || !IsRootBody())
        { return entry; }
        if (!CSharpOperationSemantics.CanLowerOpenStructConstructor(target) &&
            CSharpOperationSemantics.IsUnmodeledStructConstructor(target, _cancellationToken))
        { return LowerUnmodeledStructInitializers(target, entry); }
        if (!TryConstructionInitializers(target, out var initializers, allowMetadataBase: true, allowRootInventory: true))
        { throw new RegionIncompleteException(detail: "field initializer inventory"); }
        if (initializers.IsEmpty)
        { return entry; }
        if (_context.ReceiverValue() is not { } receiver)
        { throw new RegionIncompleteException(detail: "field initializer receiver"); }
        if (target.ContainingType.TypeKind == TypeKind.Struct)
        { StoreConstructionDefaults(target.ContainingType, receiver, body, entry); }
        // Instance initializers run before the base call and constructor body.
        // Only the first initializer of a root class constructor can lead.
        else if (_calls?.UnknownInitializerCalls == true)
        { _expressions.LeadingInitialization = LeadingInitialization(initializers[0].Value); }
        return StoreConstructionInitializers(initializers, receiver, entry, 0, _expressions.FreshReceiver, isRootInitializer: true);
    }

    private IrBlockId LowerUnmodeledStructInitializers(IMethodSymbol constructor, IrBlockId current)
    {
        if (CSharpOperationSemantics.ChainsToThis(constructor, _cancellationToken) ||
            !CSharpOperationSemantics.HasInstanceMemberInitializer(constructor.ContainingType, _cancellationToken))
        { return current; }
        if (!TryHarvestConstructionInitializers(constructor, rejectPrimaryParameterList: true, out var initializers))
        { throw new RegionIncompleteException(detail: "field initializer inventory"); }
        foreach (var (field, initializer) in initializers)
        {
            SpendRegion();
            if (field is not { IsStatic: false, IsConst: false, IsVolatile: false, IsFixedSizeBuffer: false, RefKind: RefKind.None } ||
                !CSharpOperationSemantics.IsValueDomain(field.Type))
            { throw new RegionIncompleteException(detail: "field initializer store"); }
            var lowered = LowerConstructionValue(initializer, current, 0);
            var site = _expressions.FreshReceiver ? _context.FreshWriteSite(initializer) : _context.Site(initializer);
            _builder.Write(lowered.Continuation, site, IrWriteRegion.Field);
            current = lowered.Continuation;
        }
        return current;
    }

    private IrBlockId LowerStaticInitializers(INamedTypeSymbol owner, IrBlockId block)
    {
        var clauses = SourceBodyGraphs.StaticInitializerClauses(owner, _cancellationToken);
        if (clauses.IsDefault)
        { throw new RegionIncompleteException(detail: "static initializer inventory"); }
        foreach (var (property, clause) in clauses)
        {
            SpendRegion();
            if (_context.Compilation is not { } compilation)
            { throw new RegionIncompleteException(detail: "static initializer model"); }
            var model = CompilationModelProvider.GetSemanticModel(compilation, clause.SyntaxTree);
            var operation = model.GetOperation(clause, _cancellationToken);
            var candidate = (property == null, operation, property);
            if (!TryConstructionInitializerValue(owner, candidate, _cancellationToken, out var initializer) &&
                (property?.PartialImplementationPart is not { } implementation ||
                 !TryConstructionInitializerValue(owner, (false, operation, implementation), _cancellationToken, out initializer)) ||
                !CSharpOperationSemantics.IsStaticFieldReadAfterInitialization(initializer.Field))
            { throw new RegionIncompleteException(detail: "static initializer storage"); }
            var value = LowerConstructionValue(initializer.Value, block, 0, isRootInitializer: true);
            block = value.Continuation;
            _builder.Write(block, _context.Site(initializer.Value), IrWriteRegion.Static);
        }
        return block;
    }

    private TotalBodyValue LowerConstructionValue(IOperation initializer, IrBlockId current, int depth, bool isRootInitializer = false)
    {
        if (isRootInitializer)
        { _rootConstructionInitializers++; }
        else
        { _constructionInitializers++; }
        TotalBodyValue lowered;
        try
        { lowered = _expressions.LowerBodyValue(initializer, current, depth + 1); }
        finally
        {
            if (isRootInitializer)
            { _rootConstructionInitializers--; }
            else
            { _constructionInitializers--; }
        }
        if (!lowered.Classification.IsExact)
        { throw new RegionIncompleteException(detail: "field initializer " + lowered.Classification.Abstention); }
        return lowered;
    }

    private void StoreConstructionDefaults(INamedTypeSymbol owner, IrTerm receiver, IOperation site, IrBlockId block)
    {
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        receiver = RepositoryParameterGuard.NotNull(receiver, nameof(receiver));
        site = RepositoryParameterGuard.NotNull(site, nameof(site));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        foreach (var member in owner.GetMembers())
        {
            if (member is not IFieldSymbol { IsStatic: false, IsConst: false } field)
            { continue; }
            SpendRegion();
            var value = CSharpOperationSemantics.DefaultValue(_context.Factory, _context.Type(field.Type));
            if (!_expressions.StoreInitializer(field, receiver, site, value, block, zeroInitialization: true))
            { throw new RegionIncompleteException(); }
        }
    }

    private IrBlockId StoreConstructionInitializers(ImmutableArray<(IFieldSymbol Field, IOperation Value)> initializers, IrTerm receiver,
        IrBlockId current, int depth, bool fresh, bool isRootInitializer = false)
    {
        RepositoryParameterGuard.ThrowIfInvalid(current.IsDefault, nameof(current));
        receiver = RepositoryParameterGuard.NotNull(receiver, nameof(receiver));
        foreach (var (field, initializer) in initializers)
        {
            SpendRegion();
            var lowered = LowerConstructionValue(initializer, current, depth, isRootInitializer);
            if (!_expressions.StoreInitializer(field, receiver, initializer, lowered.Value, lowered.Continuation, fresh: fresh))
            { throw new RegionIncompleteException(detail: "field initializer store"); }
            current = lowered.Continuation;
        }
        return current;
    }

    private bool TryConstructionInitializers(IMethodSymbol constructor, out ImmutableArray<(IFieldSymbol Field, IOperation Value)> initializers,
        bool allowMetadataBase = false, bool allowRootInventory = false)
    {
        initializers = [];
        // A user-defined record copy constructor runs its base call and body without member initializers.
        if (CSharpOperationSemantics.IsUserDefinedRecordCopyConstructor(constructor))
        { return true; }
        var openStruct = IsRootBody() && SymbolEqualityComparer.Default.Equals(constructor, _context.Target) &&
            CSharpOperationSemantics.CanLowerOpenStructConstructor(constructor);
        // This inventory covers only the current type. The base call is
        // lowered separately, even when this level has no initializers.
        if (CSharpOperationSemantics.ChainsToThis(constructor, _cancellationToken) ||
            !openStruct && (CSharpOperationSemantics.IsDirectObjectConstructor(constructor, false, _cancellationToken, allowSourceBase: true, allowMetadataBase: allowMetadataBase) ||
            !CSharpOperationSemantics.IsDirectObjectConstructor(constructor, true, _cancellationToken, allowMetadataBase: allowMetadataBase)))
        { return true; }
        return TryHarvestConstructionInitializers(constructor, openStruct, out initializers, allowRootInventory);
    }

    private bool TryHarvestConstructionInitializers(IMethodSymbol constructor, bool rejectPrimaryParameterList,
        out ImmutableArray<(IFieldSymbol Field, IOperation Value)> initializers, bool allowRootInventory = false)
    {
        initializers = [];
        var type = constructor.ContainingType;
        // In the generic declaration itself, initializer operations and the
        // receiver use the same open symbols. A constructed invocation would
        // also need the caller's type substitutions.
        if (_calls is not { } calls || _context.Compilation is not { } compilation || type.DeclaringSyntaxReferences.IsEmpty ||
            type.IsGenericType && (!IsRootBody() || !type.IsDefinition ||
                !SymbolEqualityComparer.Default.Equals(type, _context.Target.ContainingType)))
        { return false; }
        return TryConsumeConstructionInitializerValues(type, Harvest(), _cancellationToken, out initializers);

        IEnumerable<(bool IsField, IOperation? Operation, IPropertySymbol? Property)> Harvest()
        {
            // C# defines initializer order within a part, but leaves the
            // relative order of different parts unspecified. Allow multiple
            // parts when at most one part has non-constant/non-default initializers,
            // since pure constant/default stores to distinct fields commute.
            // Mixing an effectful part with pure parts is only admitted for a
            // root class constructor, preserving the effectful part's order.
            // Multiple pure parts are admitted in a root inventory of any
            // type kind; construction-site harvests keep the single-part rule.
            if (type.DeclaringSyntaxReferences.Length == 1)
            {
                if (type.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken) is not Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax single ||
                    !compilation.ContainsSyntaxTree(single.SyntaxTree))
                { throw new ConstructionInitializerHarvestRejectedException(); }
                foreach (var candidate in HarvestPart(single))
                { yield return candidate; }
                yield break;
            }
            List<(bool IsField, IOperation? Operation, IPropertySymbol? Property)>? effectfulPart = null;
            List<(bool IsField, IOperation? Operation, IPropertySymbol? Property)>? pureParts = null;
            foreach (var reference in type.DeclaringSyntaxReferences)
            {
                if (!calls.Spend() ||
                    reference.GetSyntax(_cancellationToken) is not Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax declaration ||
                    !compilation.ContainsSyntaxTree(declaration.SyntaxTree) ||
                    rejectPrimaryParameterList && declaration.ParameterList != null)
                { throw new ConstructionInitializerHarvestRejectedException(); }
                List<(bool IsField, IOperation? Operation, IPropertySymbol? Property)>? part = null;
                var partEffectful = false;
                foreach (var candidate in HarvestPart(declaration))
                {
                    part ??= [];
                    part.Add(candidate);
                    if (!IsOrderIndependentInitializer(candidate.Operation))
                    { partEffectful = true; }
                }
                if (part == null)
                { continue; }
                if (partEffectful)
                {
                    if (effectfulPart != null)
                    { throw new ConstructionInitializerHarvestRejectedException(); }
                    effectfulPart = part;
                }
                else if (!allowRootInventory && (effectfulPart != null || pureParts != null))
                {
                    // Outside a root inventory a second part cannot be proven
                    // to run after the first, so keep the single-part rule.
                    throw new ConstructionInitializerHarvestRejectedException();
                }
                else
                {
                    pureParts ??= [];
                    pureParts.AddRange(part);
                }
            }
            if (effectfulPart != null && pureParts != null && (!allowRootInventory || type.TypeKind != TypeKind.Class))
            { throw new ConstructionInitializerHarvestRejectedException(); }
            if (effectfulPart != null)
            {
                foreach (var candidate in effectfulPart)
                { yield return candidate; }
            }
            if (pureParts != null)
            {
                foreach (var candidate in pureParts)
                { yield return candidate; }
            }
        }

        static bool IsOrderIndependentInitializer(IOperation? operation)
        {
            var value = operation switch
            {
                IFieldInitializerOperation { InitializedFields.Length: 1 } field => field.Value,
                IPropertyInitializerOperation property => property.Value,
                _ => null
            };
            while (value is IConversionOperation
                {
                    OperatorMethod: null, IsTryCast: false, IsChecked: false,
                    Conversion: { Exists: true, IsImplicit: true, IsUserDefined: false }
                } conversion && !Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetConversion(conversion).IsBoxing)
            { value = conversion.Operand; }
            return value is IDefaultValueOperation || value?.ConstantValue.HasValue == true;
        }

        IEnumerable<(bool IsField, IOperation? Operation, IPropertySymbol? Property)> HarvestPart(
            Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax declaration)
        {
            var model = CompilationModelProvider.GetSemanticModel(compilation, declaration.SyntaxTree);
            foreach (var member in declaration.Members)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (!calls.Spend())
                { throw new ConstructionInitializerHarvestRejectedException(); }
                if (member is Microsoft.CodeAnalysis.CSharp.Syntax.FieldDeclarationSyntax field &&
                    !field.Modifiers.Any(static modifier => modifier.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StaticKeyword) || modifier.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.ConstKeyword)))
                {
                    foreach (var variable in field.Declaration.Variables)
                    {
                        if (!calls.Spend())
                        { throw new ConstructionInitializerHarvestRejectedException(); }
                        if (variable.Initializer == null)
                        { continue; }
                        yield return (true, model.GetOperation(variable.Initializer, _cancellationToken), null);
                    }
                }
                else if (member is Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax { Initializer: { } value } property &&
                    !property.Modifiers.Any(static modifier => modifier.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StaticKeyword)))
                {
                    var symbol = model.GetDeclaredSymbol(property, _cancellationToken) as IPropertySymbol;
                    var operation = symbol == null ? null : model.GetOperation(value, _cancellationToken);
                    yield return (false, operation, symbol);
                }
                else if (member is Microsoft.CodeAnalysis.CSharp.Syntax.EventFieldDeclarationSyntax eventField &&
                    !eventField.Modifiers.Any(static modifier => modifier.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StaticKeyword)))
                {
                    foreach (var variable in eventField.Declaration.Variables)
                    {
                        if (!calls.Spend())
                        { throw new ConstructionInitializerHarvestRejectedException(); }
                        if (variable.Initializer == null)
                        { continue; }
                        if (!allowRootInventory)
                        { throw new ConstructionInitializerHarvestRejectedException(); }
                        yield return (true, model.GetOperation(variable.Initializer, _cancellationToken), null);
                    }
                }
            }
        }
    }

    internal static bool TryConstructionInitializerValues(INamedTypeSymbol type,
        ImmutableArray<(bool IsField, IOperation? Operation, IPropertySymbol? Property)> candidates,
        CancellationToken cancellationToken, out ImmutableArray<(IFieldSymbol Field, IOperation Value)> initializers)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        RepositoryParameterGuard.RequireInitialized(candidates.IsDefault, nameof(candidates), "Array must be initialized.");
        return TryConsumeConstructionInitializerValues(type, candidates, cancellationToken, out initializers);
    }

    internal static bool TryConsumeConstructionInitializerValues(INamedTypeSymbol type,
        IEnumerable<(bool IsField, IOperation? Operation, IPropertySymbol? Property)> candidates,
        CancellationToken cancellationToken, out ImmutableArray<(IFieldSymbol Field, IOperation Value)> initializers)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        candidates = RepositoryParameterGuard.NotNull(candidates, nameof(candidates));
        cancellationToken.ThrowIfCancellationRequested();
        initializers = [];
        var values = ImmutableArray.CreateBuilder<(IFieldSymbol Field, IOperation Value)>();
        try
        {
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryConstructionInitializerValue(type, candidate, cancellationToken, out var initializer))
                { return false; }
                values.Add(initializer);
            }
        }
        catch (ConstructionInitializerHarvestRejectedException)
        { return false; }
        initializers = values.ToImmutable();
        return true;
    }

    private sealed class ConstructionInitializerHarvestRejectedException : Exception;

    private static bool TryConstructionInitializerValue(INamedTypeSymbol type,
        (bool IsField, IOperation? Operation, IPropertySymbol? Property) candidate,
        CancellationToken cancellationToken, out (IFieldSymbol Field, IOperation Value) value)
    {
        cancellationToken.ThrowIfCancellationRequested();
        value = default;
        if (candidate.IsField)
        {
            if (candidate.Operation is not IFieldInitializerOperation { InitializedFields.Length: 1 } initializer)
            { return false; }
            value = (initializer.InitializedFields[0], initializer.Value);
        }
        else
        {
            if (candidate.Property is not { } symbol || candidate.Operation is not IPropertyInitializerOperation initializer ||
                type.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(field => SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, symbol)) is not { } backing)
            { return false; }
            value = (backing, initializer.Value);
        }
        return true;
    }
    private InitializedValue? InitializedStaticValue(IFieldSymbol field)
    {
        if (_preserveSourceCall != null || _calls == null || _context.Compilation is not Microsoft.CodeAnalysis.CSharp.CSharpCompilation compilation ||
            !_calls.HasNoTypeInitialization(field.ContainingType) ||
            TypeInitialization.InitializedStatic(compilation, field, _cancellationToken) is not { } initialized ||
            _calls.Root is not { } root || initialized.Runs.Contains(root.OriginalDefinition))
        { return null; }
        return initialized.Value;
    }

    private bool HoldsImmutableStatic(IFieldSymbol field)
    {
        return _preserveSourceCall == null && _calls != null &&
            _context.Compilation is Microsoft.CodeAnalysis.CSharp.CSharpCompilation compilation &&
            TypeInitialization.HoldsImmutableValue(compilation, field, _cancellationToken) &&
            _calls.HasNoTypeInitialization(field.ContainingType);
    }

    private bool IsAnonymousInitializerCall(IOperation operation, IMethodSymbol method)
    {
        if (!IsRootBody() || _context.Target.MethodKind != MethodKind.AnonymousFunction ||
            method.IsAsync || method.ContainingType.TypeKind != TypeKind.Class)
        { return false; }
        if (!method.IsStatic)
        {
            // A direct construction is the allocation-side counterpart of a
            // direct instance call: both are the first access that runs an
            // explicitly initialized class's initializer on this path.
            return method.MethodKind == MethodKind.Ordinary && operation is IInvocationOperation { IsVirtual: false } ||
                method.MethodKind == MethodKind.Constructor && operation is IObjectCreationOperation creation &&
                    SymbolEqualityComparer.Default.Equals(creation.Constructor, method);
        }

        // A foreach can obtain its collection from an explicitly initialized
        // type and call back into that type on the matching iteration. Keep
        // each operation at its own site, including the empty sequence path.
        if (_context.Compilation is not { } compilation ||
            operation.Syntax.Ancestors().TakeWhile(static node => node is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
                .OfType<CommonForEachStatementSyntax>().FirstOrDefault() is not { AwaitKeyword.RawKind: 0 } loop)
        { return false; }
        var model = CompilationModelProvider.GetSemanticModel(compilation, loop.SyntaxTree);
        return model.GetSymbolInfo(loop.Expression, _cancellationToken).Symbol is IPropertySymbol { IsStatic: true } collection &&
            SymbolEqualityComparer.Default.Equals(collection.ContainingType, method.ContainingType) &&
            (operation is IPropertyReferenceOperation && operation.Syntax == loop.Expression ||
                operation is IInvocationOperation { IsVirtual: false } && method.MethodKind == MethodKind.Ordinary &&
                loop.Statement.Span.Contains(operation.Syntax.Span));
    }

    private TotalBodyValue? InlineSourceGetter(IPropertyReferenceOperation property, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (_preserveSourceCall != null || property.Property.GetMethod is not { } getter)
        { return null; }
        var leading = _expressions.IsLeadingInitialization(property) || _expressions.IsConsumedDeferredInitialization(property);
        var lowered = ExactVirtualTarget(getter, property.Instance, baseCall: property.Instance?.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.BaseExpressionSyntax) is { } exact
            ? InlineSourceMember(property, exact, property.Instance, property.Arguments, block, depth, exactTarget: true, leadingStatic: leading)
            : InlineSourceMember(property, getter, property.Instance, property.Arguments, block, depth, leadingStatic: leading);
        if (property.Property.IsStatic && lowered is { Classification.IsExact: true } && leading && _expressions.InitializedAtEntry == null &&
            (property == _expressions.LeadingInitialization || property == _guardedEntryProperty) &&
            ReadsOuterStorageThroughCache(property.Property))
        { _expressions.InitializedAtEntry = property.Property.ContainingType; }
        return lowered;
    }

    private TotalBodyValue? InlineSourceSetter(IOperation store, IPropertyReferenceOperation property, IOperation assigned, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (_preserveSourceCall != null || property.Property.SetMethod is not { } setter)
        { return null; }
        var leading = property.Property.IsStatic && property == _expressions.LeadingInitialization;
        return ExactVirtualTarget(setter, property.Instance, baseCall: property.Instance?.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.BaseExpressionSyntax) is { } exact
            ? InlineSourceMember(store, exact, property.Instance, property.Arguments, block, depth, assigned, exactTarget: true, leadingStatic: leading)
            : InlineSourceMember(store, setter, property.Instance, property.Arguments, block, depth, assigned, leadingStatic: leading);
    }

    private TotalBodyValue? InlineReferenceReturnMember(IOperation operation, IMethodSymbol method, IOperation? instance,
        ImmutableArray<IArgumentOperation> arguments, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (_preserveSourceCall != null)
        { return null; }
        if (operation is IInvocationOperation invocation && InlineMetadataReferenceCall(invocation, block, depth, allowReferenceReturn: true) is { } metadata)
        { return metadata; }
        var baseCall = operation is IInvocationOperation call
            ? !call.IsVirtual
            : instance?.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.BaseExpressionSyntax;
        return ExactVirtualTarget(method, instance, baseCall) is { } exact
            ? InlineSourceMember(operation, exact, instance, arguments, block, depth, exactTarget: true, projectReferenceReturn: true)
            : InlineSourceMember(operation, method, instance, arguments, block, depth, projectReferenceReturn: true);
    }

    // The receiver or an argument can be the first access to the callee type's
    // static storage. Evaluating it runs that initializer before the call, so
    // the call may take the leading initializer like a leading call itself.
    private bool HasLeadingStaticReceiverOrArgument(IOperation invocation, IMethodSymbol method)
    {
        return invocation is IInvocationOperation { IsVirtual: false } call &&
            method is { IsStatic: false, ContainingType: { TypeKind: TypeKind.Class } owner } &&
            _calls?.MayRunLeadingCallInitializer(owner) == true &&
            HasLeadingStaticAccessIn(call, includeDeferred: false, owner: owner, firstObservedOnly: true);
    }

    private TotalBodyValue? BindSourceMember(IOperation invocation, IMethodSymbol method, IOperation? instance,
        ImmutableArray<IArgumentOperation> callArguments, IrBlockId block, int depth, IOperation? assigned,
        Func<IrBlockId, IrBlockId>? prelude, Func<IrTerm?>? constructedReceiver, OperatorOperands operatorOperands,
        bool exactTarget, bool opaqueConstructor, bool awaited, bool expansionFailed, bool opaqueTask = false,
        bool projectReferenceReturn = false, bool leadingStatic = false)
    {
        var operands = operatorOperands.Operations;
        var implementation = method.PartialImplementationPart ?? method;
        awaited = awaited && implementation.IsAsync;
        // An async iterator returns its state machine before any await in the body can run.
        var detached = !awaited && implementation.IsAsync && !TotalLoweringContext.IsStaticLocalAsyncIterator(implementation);
        var shared = new HashSet<int>();
        List<IrVarId>? mutatedStorage = null;
        var allowSourceOpaqueRefs = _expressions.AllowOpaqueCalls &&
            method.MethodKind is MethodKind.Ordinary or MethodKind.LocalFunction &&
            !method.DeclaringSyntaxReferences.IsEmpty;
        var references = ReferenceArguments(callArguments, shared, allowOpaqueStorage: _expressions.AllowOpaqueCalls,
            includeReadOnly: false, allowStaticStorage: false, allowImmutableArrayStorage: false,
            allowHeapOutputs: allowSourceOpaqueRefs,
            allowSourceExtendedOutputs: allowSourceOpaqueRefs,
            mutatedStorage: ref mutatedStorage,
            requiresUnexpanded: out var opaqueReferences,
            allowHeapFieldReferences: _expressions.AllowOpaqueCalls &&
                method.MethodKind is MethodKind.Ordinary or MethodKind.Constructor);
        var protectedOutputs = references != null && !OutsideProtectedRegions();
        var opaqueReadOnly = false;
        var readOnly = method.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion && !operands.IsDefault
            ? ReadOnlyOperatorOperands(invocation, method, operands, operatorOperands.Adapt != null,
                allowHeapStorage: expansionFailed && _expressions.AllowOpaqueCalls)
            : ReadOnlyArguments(callArguments, references, shared, allowOpaqueStorage: allowSourceOpaqueRefs,
                mutatedStorage: ref mutatedStorage, requiresUnexpanded: out opaqueReadOnly);
        var protectedInputs = readOnly != null && !OutsideProtectedRegions();
        IrVarId? liveReceiver = null;
        IrVarId? writeBack = null;
        IrVarId? mutatedReceiver = null;
        var copiesReceiver = false;
        if (constructedReceiver == null)
        {
            if (expansionFailed)
            {
                if (!TryOpaqueStructReceiver(method, instance, out mutatedReceiver))
                { return null; }
                copiesReceiver = instance != null && _expressions.IsCopiedStructReceiver(instance);
                if (instance != null && _expressions.IsImplicitThis(instance) && _context.Receiver is { } selfReceiver &&
                    CSharpOperationSemantics.IsModeledStruct(method.ContainingType))
                { liveReceiver = selfReceiver.Current; }
            }
            else if (!TryStructReceiver(method, instance, references == null && readOnly == null ? null : [.. references ?? [], .. readOnly ?? []],
                out liveReceiver, out writeBack, out copiesReceiver))
            {
                return _expressions.AllowOpaqueCalls && TryOpaqueStructReceiver(method, instance, out _)
                    ? BindSourceMember(invocation, method, instance, callArguments, block, depth, assigned, prelude,
                        constructedReceiver, operatorOperands, exactTarget, opaqueConstructor, awaited, expansionFailed: true,
                        projectReferenceReturn: projectReferenceReturn)
                    : null;
            }
            else
            { mutatedReceiver = UnmodeledMutatedReceiverStorage(method, instance); }
        }
        var dispatchedReferences = (!exactTarget || method.MethodKind == MethodKind.DelegateInvoke) &&
            (references != null || readOnly != null) &&
            invocation is IInvocationOperation { IsVirtual: true } &&
            (instance?.Type?.IsReferenceType == true ||
                method.ContainingType.TypeKind == TypeKind.Interface &&
                instance is IFieldReferenceOperation
                {
                    Field.IsStatic: false, Type: ITypeParameterSymbol { AllowsRefLikeType: false }
                } fieldReceiver &&
                (fieldReceiver.Field is { IsReadOnly: true, ContainingType.TypeKind: TypeKind.Class } && IsUnchangingPlace(instance) ||
                    fieldReceiver.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } &&
                    CSharpOperationSemantics.UnmodeledStructReadReceiver(fieldReceiver) != null &&
                    _context.Target.MethodKind == MethodKind.Ordinary && SymbolEqualityComparer.Default.Equals(_context.Target, _calls?.Root)));
        var unexpanded = writeBack == null && _expressions.AllowOpaqueCalls && _calls != null &&
            (!protectedInputs || references == null && !method.IsExtern) &&
            (expansionFailed
                ? _calls.RunsUnexpandedAfterFailure(method, invocation, _context, instance, callArguments, references != null, readOnly != null, dispatchedReferences, opaqueTask) ||
                    readOnly == null && method.MethodKind == MethodKind.PropertyGet && CSharpOperationSemantics.IsComputingFieldGetter(method)
                : _calls.RunsUnexpanded(method, invocation, _context, instance, callArguments, references != null, readOnly != null, dispatchedReferences));
        if (expansionFailed && !unexpanded)
        { return null; }
        if (protectedOutputs && (!unexpanded || method.IsExtern && HasRefParameter(method.Parameters)))
        { return null; }
        var referencesHeap = references != null && HasHeapReferenceArgument(callArguments);
        if ((referencesHeap || opaqueReferences || opaqueReadOnly) && (!unexpanded || dispatchedReferences || method.IsExtern))
        { return null; }
        if (!unexpanded && (references != null && HasCapturedReferenceArgument(callArguments, invocation) ||
            liveReceiver != null && IsCapturedVariable(instance, invocation)))
        { return null; }
        if (unexpanded && dispatchedReferences)
        {
            var sameType = TotalSourceCallSession.IsCallerContainingType(
                _context.UncheckedTypeInitialization, _context.Target.ContainingType, method);
            if (!sameType && method.ContainingType.TypeKind is not (TypeKind.Interface or TypeKind.Delegate) &&
                !_calls!.HasNoTypeInitialization(method.ContainingType))
            {
                if (!_calls.MayRunUnknownInitializer(method.ContainingType))
                { return null; }
                _calls.TryTakeUnknownInitializer(method.ContainingType);
            }
            return _expressions.LowerDispatchedReferenceCall((IInvocationOperation)invocation, references ?? readOnly!.Value, block, depth,
                allowReferenceReturn: projectReferenceReturn);
        }
        ImmutableArray<(int Ordinal, IrVarId Storage)> sharedArguments =
            references == null && readOnly == null || shared.Count == 0
                ? []
                : CollectSharedArguments(references, readOnly, shared);
        var unknownConstructorReads = constructedReceiver != null && readOnly != null && !protectedInputs;
        ImmutableArray<IFieldSymbol> positional = default;
        if (constructedReceiver != null && !opaqueConstructor && method.ContainingType.IsRecord &&
            method.DeclaringSyntaxReferences.Length == 1 &&
            method.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken) is Microsoft.CodeAnalysis.CSharp.Syntax.RecordDeclarationSyntax &&
            CSharpOperationSemantics.IsDirectObjectConstructor(method, true, _cancellationToken) &&
            _calls?.HasNoTypeInitialization(method.ContainingType) == true)
        {
            positional = PositionalFields(method);
            if (positional.IsDefault)
            { return null; }
        }
        TotalLoweringContext? frame;
        ControlFlowGraph? graph;
        var copyResult = assigned == null && !projectReferenceReturn &&
            (_expressions.IsValueCopyUse(invocation) ||
                invocation is IPropertyReferenceOperation { Parent: null } &&
                invocation.Syntax.Parent is not Microsoft.CodeAnalysis.CSharp.Syntax.RefExpressionSyntax &&
                !_context.Target.ReturnsByRef && !_context.Target.ReturnsByRefReadonly);
        var leadingBeforeFieldInitCall = constructedReceiver == null &&
            (method.MethodKind == MethodKind.Ordinary && (awaited ? ReferenceEquals(invocation, _leadingAwaitedCall)
                : !detached && (_expressions.IsLeadingInitialization(invocation) ||
                    ReferenceEquals(invocation, _leadingVirtualArgumentCall) || ReferenceEquals(invocation, _leadingReceiverCall?.Call) ||
                    HasLeadingStaticReceiverOrArgument(invocation, method) ||
                    instance is IObjectCreationOperation temporary && CanInitializeTemporaryStruct(temporary))) ||
                unexpanded && ReferenceEquals(invocation, _leadingRefCall) && OutsideProtectedRegions()) &&
            _calls?.MayRunLeadingCallInitializer(method.ContainingType) == true &&
            (!IsWithinCallerTypeInitialization(method.ContainingType) ||
                method is { MethodKind: MethodKind.Ordinary, IsStatic: true, IsGenericMethod: true, ContainingType.TypeKind: TypeKind.Class } &&
                SymbolEqualityComparer.Default.Equals(method.ContainingType, _context.Target.ContainingType.ContainingType) &&
                _calls.CanTakeLeadingInitializer(method.ContainingType) && _calls.ReadsOwnStaticStorageWithoutRecursion(method));
        var laterStraightlineBeforeFieldInitCall = constructedReceiver == null && !awaited && !detached &&
            _regionGraph == null &&
            method is { MethodKind: MethodKind.Ordinary, IsStatic: true } &&
            _calls?.MayRunLeadingCallInitializer(method.ContainingType) == true &&
            !IsWithinCallerTypeInitialization(method.ContainingType) &&
            OutsideProtectedRegions() &&
            IsStraightlineStaticCall(invocation);
        var initializedOwner = _initializedCallOwner ?? _expressions.InitializedAtEntry;
        // Allocation arguments are lowered after admission is decided, so a
        // leading static read of the allocated type in an argument has not
        // marked its owner initialized yet. The read takes the leading
        // initializer when the argument is evaluated, before the constructor.
        if (initializedOwner == null && invocation is IObjectCreationOperation leadingAllocation &&
            method.MethodKind == MethodKind.Constructor &&
            _calls?.CanTakeLeadingInitializer(method.ContainingType) == true &&
            leadingAllocation.Arguments.Any(argument => HasLeadingStaticReadOf(argument.Value, method.ContainingType)))
        { initializedOwner = method.ContainingType; }
        // A nested struct without a constructor can be reached through the
        // caller's initialized type. Its getter still has to lower normally.
        if (method is
            {
                IsStatic: true, MethodKind: MethodKind.PropertyGet,
                ContainingType: { TypeKind: TypeKind.Struct, IsRefLikeType: false, ContainingType: not null, StaticConstructors.IsEmpty: true } owner
            } && IsWithinCallerTypeInitialization(owner))
        { initializedOwner = owner; }
        var usedUnknownInitializer = false;
        var poolMark = _calls?.ExpansionMark() ?? 0;
        var usedLeadingInitializer = false;
        using (expansionFailed ? default : _calls?.ChargeCallee() ?? default)
        {
            if (_calls == null || opaqueConstructor && references != null ||
                !_calls.TryPrepare(_context, method, instance, callArguments, out frame, out graph, assigned != null,
                    constructorInitializers: constructedReceiver != null, operands: operands, referenceArguments: references != null,
                    exactTarget: exactTarget, contractOnly: opaqueConstructor || !positional.IsDefault || unexpanded, unexpanded: unexpanded,
                    readOnlyArguments: opaqueConstructor ? unknownConstructorReads : readOnly != null,
                    copyResult: copyResult, projectReferenceReturn: projectReferenceReturn,
                    sharedReferences: opaqueConstructor && !unknownConstructorReads ? default : sharedArguments, awaited: awaited,
                    detached: detached, opaqueTask: opaqueTask, chainedConstructor: constructedReceiver != null && invocation is IInvocationOperation,
                    initializedOwner: initializedOwner,
                    staticFreeConstruction: invocation is IObjectCreationOperation allocation &&
                        allocation.Arguments.All(argument => argument.Parameter?.RefKind == RefKind.None &&
                            (IsEntryInput(argument.Value) || HasLeadingStaticArgument(argument.Value)))) &&
                !(_expressions.AllowOpaqueCalls && writeBack == null && (
                    !opaqueConstructor && !awaited && references == null &&
                    _calls.TryPrepare(_context, method, instance, callArguments, out frame, out graph, assigned != null, contractOnly: true,
                        constructorInitializers: constructedReceiver != null, operands: operands, exactTarget: exactTarget,
                        readOnlyArguments: unknownConstructorReads, projectReferenceReturn: projectReferenceReturn,
                        sharedReferences: unknownConstructorReads ? sharedArguments : default) ||
                    references != null && !opaqueConstructor && !awaited && !detached && _calls.IsActive(method) &&
                    _calls.TryPrepare(_context, method, instance, callArguments, out frame, out graph, assigned != null,
                        contractOnly: true, constructorInitializers: constructedReceiver != null, operands: operands,
                        referenceArguments: true, exactTarget: exactTarget, readOnlyArguments: readOnly != null,
                        copyResult: copyResult, projectReferenceReturn: projectReferenceReturn,
                        sharedReferences: sharedArguments, awaited: awaited, detached: detached, opaqueTask: opaqueTask) ||
                    // Constructions feed through MayConstructWithUnknownInitializer
                    // below, which also applies the unchecked-base allocation gate.
                    (usedUnknownInitializer = _calls.MayRunUnknownInitializer(method.ContainingType,
                        anonymousCall: references == null && readOnly == null && method.MethodKind != MethodKind.Constructor &&
                            IsAnonymousInitializerCall(invocation, method)) ||
                        invocation is not IObjectCreationOperation && !OutsideProtectedRegions() &&
                        _calls.MayAdmitStorageInitializerCall(method) ||
                        opaqueConstructor && invocation is IObjectCreationOperation creation && MayConstructWithUnknownInitializer(creation, method,
                            anonymousCall: references == null && IsAnonymousInitializerCall(creation, method)) ||
                        leadingBeforeFieldInitCall || laterStraightlineBeforeFieldInitCall) && (
                        constructedReceiver != null
                            ? opaqueConstructor && references == null && !awaited &&
                                _calls.TryPrepare(_context, method, instance, callArguments, out frame, out graph, assigned != null,
                                    contractOnly: true, constructorInitializers: true, operands: operands, exactTarget: exactTarget,
                                    readOnlyArguments: unknownConstructorReads, sharedReferences: unknownConstructorReads ? sharedArguments : default,
                                    unknownInitializer: true)
                            : unexpanded
                                ? _calls.TryPrepare(_context, method, instance, callArguments, out frame, out graph, assigned != null,
                                    contractOnly: true, unexpanded: true, operands: operands, referenceArguments: references != null,
                                    exactTarget: exactTarget, readOnlyArguments: readOnly != null, copyResult: copyResult,
                                    projectReferenceReturn: projectReferenceReturn,
                                    sharedReferences: sharedArguments, awaited: awaited, detached: detached, opaqueTask: opaqueTask,
                                    unknownInitializer: true)
                                : references == null && readOnly == null && (!awaited || TotalLoweringContext.IsAdmittedAsync(method.OriginalDefinition)) &&
                                    _calls.TryPrepare(_context, method, instance, callArguments, out frame, out graph, assigned != null,
                                        contractOnly: true, operands: operands, exactTarget: exactTarget, awaited: awaited,
                                        detached: detached, unknownInitializer: true, projectReferenceReturn: projectReferenceReturn)) ||
                    leadingStatic && constructedReceiver == null && references == null && readOnly == null && !awaited && !detached &&
                        method.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet &&
                        _calls.CanTakeLeadingInitializer(method.ContainingType) &&
                        _calls.TryPrepare(_context, method, instance, callArguments, out frame, out graph, assigned != null,
                            contractOnly: true, unexpanded: unexpanded, operands: operands, exactTarget: exactTarget,
                            unknownInitializer: true, projectReferenceReturn: projectReferenceReturn) && (usedLeadingInitializer = true))))
            {
                if (!expansionFailed && writeBack != null && _expressions.AllowOpaqueCalls &&
                    TryOpaqueStructReceiver(method, instance, out _))
                {
                    return BindSourceMember(invocation, method, instance, callArguments, block, depth, assigned, prelude,
                        constructedReceiver, operatorOperands, exactTarget, opaqueConstructor, awaited, expansionFailed: true,
                        projectReferenceReturn: projectReferenceReturn);
                }
                return null;
            }
        }
        if (usedLeadingInitializer)
        { _ = _calls!.TryTakeLeadingInitializer(method.ContainingType); }
        // A leading static call on a beforefieldinit type whose body reaches
        // its own storage has already taken the initializer boundary through
        // the unknown-initializer path above, just as a leading read does in
        // the expression lowerer. Later accesses to the same type in this
        // body may rely on that establishment instead of refusing every
        // write after the call. Safe-body, detached, awaited, guarded and
        // generic leading calls (whose accesses may be conditional, throw
        // before reaching storage, or reach a differently constructed type)
        // do not establish it.
        if (usedUnknownInitializer && leadingBeforeFieldInitCall &&
            method.IsStatic && !method.IsGenericMethod && !awaited && !detached &&
            FirstObservableIsOwnStatic(method))
        { _expressions.InitializedAtEntry = method.ContainingType; }
        var callee = frame!;
        if ((referencesHeap || opaqueReferences || opaqueReadOnly) && !callee.SourceCallPreconditions.IsEmpty)
        { return null; }
        callee.CopiesReceiver = copiesReceiver;
        var site = _context.Site(invocation);
        var callerRegion = _regionGraph == null ? null : _regionSource.EnclosingRegion;
        var callerFilter = callerRegion == null ? null : EnclosingRegionFilter(callerRegion);
        var externalFilterSearch = _externalFilterSearch || callerFilter != null || HasEnclosingCatchFilter(callerRegion);
        var detachedSuspends = detached && graph != null && MaySuspend(callee.Target.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken));
        if (callee.UncheckedTypeInitialization && graph != null && (detachedSuspends || externalFilterSearch && awaited) &&
            (!_expressions.AllowOpaqueCalls || !_calls.HasNoBeforeFieldInitStaticAccess(callee.Target, callee.Target.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken))))
        { return null; }
        var returned = callee.Result is { } result
            ? _context.Temporary(unexpanded || graph == null ? _context.Type(method.ReturnType) : _context.Factory.GetVariableInfo(result).Type)
            : (IrVarId?)null;
        var awaitedType = awaited ? TotalLoweringContext.ReturnedType(implementation) : null;
        IrTerm marker = (detached || awaited && (unexpanded || graph == null)) && !method.ReturnsVoid ? _context.Factory.Null(_context.Type(method.ReturnType))
            : returned is { } resultStorage
            ? Bridge(_context.Factory.Variable(resultStorage), _context.Type(awaited ? awaitedType : method.ReturnType))
            : _context.Factory.Boolean(false);
        ImmutableArray<TotalShadowCallHop> callAncestry = [];
        if (_captureShadowCallAncestry || _context.CaptureCallFrames)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var callSpan = _context.Factory.GetOperationInfo(site).SourceSpan!;
            callAncestry = _shadowAncestry.Add(new(CompilerIdentityBridge.CreateSymbolDisplay(_context.Target),
                CompilerIdentityBridge.CreateSymbolDisplay(callee.Target), callSpan));
        }
        (RoslynTotalProgramLowerer Lowerer, FrontendProgramLoweringResult Result, IrInstructionMap Copy)? trial = null;
        if (!expansionFailed && graph != null &&
            (writeBack == null || _calls.UnknownInitializerCalls || _calls.Root?.MethodKind == MethodKind.AnonymousFunction) &&
            _expressions.AllowOpaqueCalls && !(externalFilterSearch && awaited) && !detachedSuspends)
        {
            var canMemoizeUnlowerable = !callee.HasCallerSpecialization &&
                callee.CaptureOwner == null &&
                callee.Target.MethodKind is not (MethodKind.LocalFunction or MethodKind.Constructor) &&
                !callee.Target.ContainingType.IsExtension &&
                !callee.CopiesReceiver && !callee.WritesBackReferences && !callee.ForgetsReferenceOutputs &&
                !callee.UsesCallSiteArguments && !callee.AwaitsAsync && !callee.DetachesAsync &&
                !callee.BindsOpaqueAsyncCall && !callee.CopiesReferenceResult && !callee.ProjectsReferenceAddress &&
                !callee.UncheckedTypeInitialization &&
                !externalFilterSearch && !detached && !awaited &&
                references == null && readOnly == null && writeBack == null;
            if (canMemoizeUnlowerable && _calls.IsKnownUnlowerable(callee.Target, callee.Receiver != null))
            {
                _calls.DiscardExpansion(poolMark);
                if (BindSourceMember(invocation, method, instance, callArguments, block, depth, assigned, prelude,
                    constructedReceiver, operatorOperands, exactTarget, opaqueConstructor, awaited, expansionFailed: true,
                    projectReferenceReturn: projectReferenceReturn) is { } knownUnknown)
                { return knownUnknown; }
            }
            var totalBefore = _calls.TotalSpent;
            var savedRecursion = _calls.SawActiveRecursion;
            _calls.SawActiveRecursion = false;
            trial = Expand(callee, graph, externalFilterSearch, callAncestry);
            var sawRecursion = _calls.SawActiveRecursion;
            _calls.SawActiveRecursion = savedRecursion || sawRecursion;
            if (canMemoizeUnlowerable && !trial.Value.Result.IsExact &&
                trial.Value.Lowerer.FirstAbstentionWithinBudget &&
                !trial.Value.Result.ConstructionLimitExceeded &&
                !_calls.CalleeRanOut && !_calls.ConstructionLimitExceeded && !sawRecursion)
            {
                _calls.MarkKnownUnlowerable(callee.Target, callee.Receiver != null);
                _calls.RestoreTotalSpent(totalBefore);
            }
            var discarded = externalFilterSearch && detached || !trial.Value.Result.IsExact || !HasRoomFor(trial.Value.Result.Program);
            if (canMemoizeUnlowerable && discarded && !sawRecursion &&
                (trial.Value.Result.ConstructionLimitExceeded || _calls.CalleeRanOut || !HasRoomFor(trial.Value.Result.Program)))
            {
                _calls.MarkSessionUnexpandable(callee.Target, callee.Receiver != null);
            }
            if (discarded || externalFilterSearch)
            { _calls.DiscardExpansion(poolMark); }
            if (discarded &&
                BindSourceMember(invocation, method, instance, callArguments, block, depth, assigned, prelude,
                    constructedReceiver, operatorOperands, exactTarget, opaqueConstructor, awaited, expansionFailed: true,
                    projectReferenceReturn: projectReferenceReturn) is { } unknown)
            { return unknown; }
            if (discarded && callee.UncheckedTypeInitialization)
            { return null; }
            // A shared frame cannot replay an abstaining constructor under a
            // catch filter, and ref/out constructors cannot fall back inline.
            // Let the construction fallback check the complete call before any
            // arguments or initializers have been emitted.
            if ((externalFilterSearch || references != null) && !trial.Value.Result.IsExact &&
                invocation is IObjectCreationOperation { Constructor: { IsImplicitlyDeclared: false } constructor, Type.TypeKind: TypeKind.Class } &&
                SymbolEqualityComparer.Default.Equals(method, constructor))
            { return null; }
        }
        IrTerm? receiver = null;
        var opaqueStructReceiver = instance != null && method.ContainingType.TypeKind == TypeKind.Struct && callee.Receiver == null;
        if (instance != null && !_expressions.IsImplicitThis(instance) && liveReceiver == null &&
            !(opaqueStructReceiver && (instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } ||
                _expressions.IsUnmodeledStructThis(instance))))
        {
            // The initializer may have changed a mutable receiver on either
            // side of the read. Forget just this read when the call is opaque.
            var previous = _expressions.UnorderedInitializerReceiver;
            if (usedUnknownInitializer && _leadingReceiverCall is { } leading &&
                ReferenceEquals(invocation, leading.Call) && !leading.Field.IsReadOnly)
            { _expressions.UnorderedInitializerReceiver = leading.Field.OriginalDefinition; }
            var lowered = _expressions.LowerBodyValue(instance, block, depth + 1);
            _expressions.UnorderedInitializerReceiver = previous;
            if (!lowered.Classification.IsExact)
            { return new(marker, lowered.Continuation, lowered.Classification); }
            receiver = lowered.Value;
            block = lowered.Continuation;
        }
        if (constructedReceiver == null && liveReceiver == null && callee.Receiver is { } self)
        {
            if ((receiver ?? _context.ReceiverValue()) is { } value)
            { _builder.Assign(block, site, self.Entry, Bridge(value, _context.Factory.GetVariableInfo(self.Entry).Type)); }
            else
            { _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, self.Entry); }
        }
        if (returned is { } initialized)
        {
            var type = _context.Factory.GetVariableInfo(initialized).Type;
            _builder.Assign(block, site, initialized, CSharpOperationSemantics.DefaultValue(_context.Factory, type));
        }
        var argumentBuffer = ImmutableArray.CreateBuilder<IrTerm>(callee.Parameters.Length);
        argumentBuffer.Count = callee.Parameters.Length;
        var opaqueParams = false;
        for (var ordinal = 0; !operands.IsDefault && ordinal < operands.Length; ordinal++)
        {
            SpendRegion();
            if (HasLocalReference(readOnly, ordinal))
            { continue; }
            if (!operatorOperands.Lifted.IsDefault)
            {
                argumentBuffer[ordinal] = operatorOperands.Lifted[ordinal];
                continue;
            }
            var value = _expressions.LowerReceiverValue(operands[ordinal], block, depth + 1);
            block = value.Continuation;
            if (!value.Classification.IsExact)
            { return new(marker, block, value.Classification); }
            if (operatorOperands.Adapt != null)
            {
                value = operatorOperands.Adapt(value.Value, block);
                block = value.Continuation;
                if (!value.Classification.IsExact)
                { return new(marker, block, value.Classification); }
            }
            argumentBuffer[ordinal] = callee.UsesCallSiteArguments
                ? value.Value : Bridge(value.Value, _context.Factory.GetVariableInfo(callee.Parameters[ordinal].Entry).Type);
        }
        foreach (var argument in callArguments)
        {
            SpendRegion();
            var parameter = argument.Parameter!;
            if (referencesHeap && parameter.RefKind is RefKind.Ref or RefKind.Out &&
                _expressions.HeapArgumentAddress(argument.Value, block, depth + 1) is { } address)
            {
                if (!address.Classification.IsExact)
                { return address; }
                block = address.Continuation;
            }
            if (parameter.RefKind == RefKind.Out && !shared.Contains(parameter.Ordinal))
            {
                argumentBuffer[parameter.Ordinal] = CSharpOperationSemantics.DefaultValue(_context.Factory,
                    _context.Factory.GetVariableInfo(callee.Parameters[parameter.Ordinal].Entry).Type);
                continue;
            }
            if (parameter.RefKind is RefKind.Ref or RefKind.Out && references != null ||
                parameter.RefKind.IsReadOnlyParameter() && HasLocalReference(readOnly, parameter.Ordinal))
            { continue; }
            if (TotalSourceCallSession.IsOmittedNullDynamic(parameter, argument))
            {
                argumentBuffer[parameter.Ordinal] = _context.Factory.Null(_context.Factory.ObjectType);
                continue;
            }
            if (TotalSourceCallSession.IsOmittedNullArray(parameter, argument))
            {
                argumentBuffer[parameter.Ordinal] = _context.Factory.Null(callee.UsesCallSiteArguments
                    ? _context.Factory.ObjectType
                    : _context.Factory.GetVariableInfo(callee.Parameters[parameter.Ordinal].Entry).Type);
                continue;
            }
            if (TotalSourceCallSession.IsEmptyParamsArray(argument))
            {
                if (_calls.PrepareEmptyParamsArray(argument, _context) is not { } prepared ||
                    !TotalSourceCallSession.IsExactWithNoThrows(prepared.Model, out var empty))
                { return new(marker, block, FrontendSubsetClassification.Abstain(FrontendAbstention.UnsupportedInvocationShape)); }
                _expressions.RecordScalarEffects(argument, prepared.Method, prepared.Model, [], block);
                argumentBuffer[parameter.Ordinal] = empty.Value;
                continue;
            }
            if (argument.ArgumentKind == ArgumentKind.ParamArray && callee.SourceCallPreconditions.IsEmpty &&
                (!callee.UncheckedTypeInitialization || _calls.HasNoBeforeFieldInitStaticAccess(callee.Target, callee.Target.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken))) &&
                argument.Value is IArrayCreationOperation { IsImplicit: true, Type: IArrayTypeSymbol { IsSZArray: true }, Initializer.ElementValues.IsEmpty: false } array &&
                _calls.RunsWithOpaqueParams(method, array))
            {
                var expandedArray = _expressions.LowerExpandedArray(array, block, depth + 1);
                block = expandedArray.Continuation;
                if (!expandedArray.Classification.IsExact)
                { return new(marker, block, expandedArray.Classification); }
                argumentBuffer[parameter.Ordinal] = expandedArray.Value;
                opaqueParams = true;
                continue;
            }
            var explicitReferenceArray = method.MethodKind is MethodKind.Ordinary or MethodKind.Constructor &&
                parameter.Type is IArrayTypeSymbol { IsSZArray: true } &&
                argument is { ArgumentKind: ArgumentKind.Explicit, Value: IArrayCreationOperation or ICollectionExpressionOperation };
            var explicitNestedVectorArray = graph != null &&
                (CSharpOperationSemantics.IsJaggedArrayInput(parameter) ||
                    parameter.RefKind.IsReadOnlyParameter() && CSharpOperationSemantics.IsAdmittedArray(parameter.Type)) &&
                argument is { ArgumentKind: ArgumentKind.Explicit, Value: IArrayCreationOperation };
            var argumentValue = callee.UsesCallSiteArguments && parameter.Type.TypeKind == TypeKind.Dynamic &&
                argument.Value is IConversionOperation
                {
                    OperatorMethod: null, IsTryCast: false, Type.TypeKind: TypeKind.Dynamic,
                    Conversion: { Exists: true, IsUserDefined: false, IsImplicit: true },
                    Operand.Type.IsReferenceType: true
                } dynamicRef
                ? dynamicRef.Operand : argument.Value;
            var value = (callee.SourceCallPreconditions.IsEmpty &&
                (graph == null && (!parameter.IsParams || argument.ArgumentKind == ArgumentKind.Explicit) || explicitReferenceArray || explicitNestedVectorArray)
                ? _expressions.TryLowerReferenceArrayArgument(argument, block, depth + 1, allowNestedVector: explicitNestedVectorArray)
                : null) ?? _expressions.LowerReceiverValue(argumentValue, block, depth + 1);
            block = value.Continuation;
            if (!value.Classification.IsExact)
            { return new(marker, block, value.Classification); }
            argumentBuffer[parameter.Ordinal] = callee.UsesCallSiteArguments
                ? value.Value : Bridge(value.Value, _context.Factory.GetVariableInfo(callee.Parameters[parameter.Ordinal].Entry).Type);
            if (constructedReceiver != null)
            {
                var pinned = _context.Temporary(argumentBuffer[parameter.Ordinal].Type);
                _builder.Assign(block, site, pinned, argumentBuffer[parameter.Ordinal]);
                argumentBuffer[parameter.Ordinal] = _context.Factory.Variable(pinned);
            }
        }
        if (assigned != null)
        {
            var value = _expressions.LowerBodyValue(assigned, block, depth + 1);
            block = value.Continuation;
            if (!value.Classification.IsExact)
            { return new(marker, block, value.Classification); }
            argumentBuffer[argumentBuffer.Count - 1] = callee.UsesCallSiteArguments
                ? value.Value
                : Bridge(value.Value,
                    _context.Factory.GetVariableInfo(callee.Parameters[callee.Parameters.Length - 1].Entry).Type);
            marker = value.Value;
        }
        foreach (var (ordinal, local) in references ?? [])
        {
            if (local == null && method.Parameters[ordinal].RefKind == RefKind.Ref)
            {
                var input = _context.Temporary(_context.Type(method.Parameters[ordinal].Type));
                _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, input);
                argumentBuffer[ordinal] = _context.Factory.Variable(input);
            }
            else if (local is { } storage && (method.Parameters[ordinal].RefKind == RefKind.Ref || shared.Contains(ordinal)))
            {
                var input = _context.Factory.Variable(storage);
                argumentBuffer[ordinal] = callee.UsesCallSiteArguments
                    ? input : Bridge(input, _context.Factory.GetVariableInfo(callee.Parameters[ordinal].Entry).Type);
            }
        }
        foreach (var (ordinal, local) in readOnly ?? [])
        {
            if (local is { } storage)
            {
                var input = _context.Factory.Variable(storage);
                argumentBuffer[ordinal] = callee.UsesCallSiteArguments
                    ? input : Bridge(input, _context.Factory.GetVariableInfo(callee.Parameters[ordinal].Entry).Type);
            }
        }
        var arguments = argumentBuffer.ToImmutable();
        if (receiver != null && !copiesReceiver && callee.Receiver is { } early &&
            CSharpOperationSemantics.IsModeledStruct(method.ContainingType) && !IsUnchangingPlace(instance!) &&
            !(AllArgumentsCannotStore(callArguments) && (assigned == null || CannotStore(assigned))))
        { _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, early.Entry); }
        if (liveReceiver is { } variable && callee.Receiver is { } entered)
        {
            _builder.Assign(block, site, entered.Entry, Bridge(_context.Factory.Variable(variable),
                _context.Factory.GetVariableInfo(entered.Entry).Type));
        }
        if (receiver != null && method.ContainingType.IsReferenceType && !method.ContainingType.IsExtension)
        { block = _expressions.CheckReceiver(invocation, receiver, block); }
        if (prelude != null)
        { block = prelude(block); }
        var freshReceiver = constructedReceiver?.Invoke();
        if (freshReceiver != null && callee.Receiver is { } constructorReceiver)
        { _builder.Assign(block, site, constructorReceiver.Entry, Bridge(freshReceiver, _context.Factory.GetVariableInfo(constructorReceiver.Entry).Type)); }
        RecordCallPreconditions(callee, arguments, block, site, callAncestry);
        if (opaqueParams)
        { return Opaque(); }
        if (!positional.IsDefault && freshReceiver != null)
        {
            for (var i = 0; i < positional.Length; i++)
            {
                if (!_expressions.StoreInitializer(positional[i], freshReceiver, invocation, arguments[i], block,
                        fresh: invocation is IObjectCreationOperation || _expressions.FreshReceiver))
                { throw new RegionIncompleteException(); }
            }
            return new(marker, block, FrontendSubsetClassification.Exact);
        }
        if (graph == null)
        {
            var localCaptures = unexpanded && method.MethodKind == MethodKind.LocalFunction && !method.IsStatic
                ? CapturedCells() : default;
            var exposed = CombineExposedOutputs(references, readOnly, mutatedReceiver, mutatedStorage, localCaptures);
            if (!exposed.IsEmpty && (protectedOutputs || (unexpanded || usedUnknownInitializer) && !OutsideProtectedRegions()))
            {
                return _expressions.EmitOpaqueCall(invocation, method, arguments, block, null, IrOpaqueCallEffects.All,
                    exposedOutputs: exposed);
            }
            if ((unexpanded || unknownConstructorReads || usedUnknownInitializer) && !exposed.IsEmpty)
            {
                var called = Opaque();
                _expressions.ForgetOutputs(invocation, called.Continuation, exposed);
                return called;
            }
            // A recursive re-entry cannot be expanded again, but its ref/out
            // arguments still denote caller storage an opaque call can forget.
            if (references != null && writeBack == null && !awaited && !detached && !externalFilterSearch &&
                _calls != null && _calls.IsActive(method) && !exposed.IsEmpty &&
                exposed.All(static output => output.Local != null))
            {
                var called = Opaque();
                _expressions.ForgetOutputs(invocation, called.Continuation, exposed);
                return called;
            }
            return references != null || writeBack != null || awaited && !_expressions.AllowOpaqueCalls
                ? new(marker, block, FrontendSubsetClassification.Abstain(FrontendAbstention.UnsupportedInvocationShape))
                : Opaque(inductiveRoot: !opaqueStructReceiver && method.MethodKind != MethodKind.Conversion && !callee.BindsOpaqueAsyncCall && !callee.UsesCallSiteArguments &&
                    callee.SourceCallPreconditions.IsEmpty && _calls.IsRecursiveRootCall(method));
        }
        if (detachedSuspends)
        { return _expressions.AllowOpaqueCalls ? Opaque() : new(marker, block, FrontendSubsetClassification.Abstain(FrontendAbstention.UnsupportedInvocationShape)); }
        if (externalFilterSearch && detached)
        { return new(marker, block, FrontendSubsetClassification.Abstain(FrontendAbstention.UnsupportedInvocationShape)); }
        if (externalFilterSearch && awaited)
        { return _expressions.AllowOpaqueCalls ? Opaque() : new(marker, block, FrontendSubsetClassification.Abstain(FrontendAbstention.UnsupportedInvocationShape)); }
        if (externalFilterSearch)
        {
            if (!_calls.Spend(callee.Parameters.Length + 2))
            { throw new RegionIncompleteException(); }
            var continued = _builder.CreateCallContinuedBlock();
            var composed = new RoslynTotalProgramLowerer(callee, _cancellationToken, _calls, externalFilterSearch, shadowAncestry: callAncestry, captureShadowCallAncestry: _captureShadowCallAncestry)
            {
                _builder = _builder
            };
            if (trial is { } decided)
            { _inlinedInstructions += decided.Result.Program.Blocks.Sum(static source => source.Instructions.Length); }
            using var sharedCharge = _calls.ChargeCallee();
            composed.LowerSharedFrame(graph!, entry => new SourceCallFrame(entry.IsDefault ? throw new ArgumentOutOfRangeException(nameof(entry)) : entry, (source, operation, value) =>
                {
                    RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
                    RepositoryParameterGuard.ThrowIfInvalid(source.IsDefault, nameof(source));
                    if (returned is { } storage && value != null)
                    { _builder.Assign(source, operation, storage, value); }
                    _builder.Goto(source, operation, continued);
                }, (kind, operation, unwind) =>
                {
                    RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
                    unwind = RepositoryParameterGuard.NotNull(unwind, nameof(unwind));
                    ImportExplicitThrowTypes(composed, IrInstructionMap.Identity);
                    return ContinueSourceException(callerRegion, callerFilter, kind, operation, unwind);
                }));
            foreach (var binding in callee.Variables)
            {
                SpendRegion();
                if (callee.HasForgottenCell(binding.Symbol))
                { AddSharedCapturedCell(binding.Variable); }
            }
            if (composed._sharedCapturedCells != null)
            {
                foreach (var capturedCell in composed._sharedCapturedCells)
                { SpendRegion(); AddSharedCapturedCell(capturedCell); }
            }
            if (composed._callPreconditions != null)
            {
                foreach (var obligation in composed._callPreconditions)
                { AddCallPrecondition(obligation.Key, obligation.Value); }
            }
            foreach (var parameter in callee.Parameters)
            { _builder.Assign(block, site, parameter.Entry, arguments[parameter.Parameter.Ordinal]); }
            _builder.Goto(block, site, composed._frame!.Entry);
            WriteBack(continued);
            Resumed(continued);
            return new(marker, continued, FrontendSubsetClassification.Exact);
        }
        var fallback = _expressions.AllowOpaqueCalls && references == null && writeBack == null && !protectedInputs;
        var mark = _calls.Mark();
        var (expanded, lowering, copy) = trial ?? Expand(callee, graph!, externalFilterSearch, callAncestry);
        if (!lowering.IsExact || fallback && !HasRoomFor(lowering.Program))
        {
            if (fallback)
            {
                _calls.Refund(mark);
                return Opaque();
            }
            if (lowering.ConstructionLimitExceeded)
            {
                _constructionLimitExceeded = true;
                throw new RegionIncompleteException();
            }
            return new(marker, block, lowering.Classification);
        }
        var program = lowering.Program;
        var instructionCount = 0;
        foreach (var source in program.Blocks)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            instructionCount += source.Instructions.Length;
        }
        _inlinedInstructions += instructionCount;
        if (!SpendOnCallee(2 * program.Blocks.Length + instructionCount + callee.Parameters.Length + 2))
        {
            if (fallback)
            {
                _calls.Refund(mark);
                return Opaque();
            }
            _constructionLimitExceeded = true;
            throw new RegionIncompleteException();
        }
        _expressions.ConfirmConstructorObservation(invocation, program);
        ImportExplicitThrowTypes(expanded, copy);
        var continuation = _builder.CreateCallContinuedBlock();
        var blocks = new IrBlockId[program.Blocks.Length];
        for (var index = 0; index < program.Blocks.Length; index++)
        {
            var sourceBlock = program.Blocks[index];
            var capacity = sourceBlock.Instructions.Length +
                (returned != null && sourceBlock.Terminator is IrReturnInstruction { Value: not null } ? 1 : 0);
            blocks[sourceBlock.Id.Value] = _builder.CreateCallBodyBlock(capacity);
        }
        foreach (var parameter in callee.Parameters)
        { _builder.Assign(block, site, parameter.Entry, arguments[parameter.Parameter.Ordinal]); }
        _builder.Goto(block, site, blocks[program.Entry.Value]);
        var hasCallPreconditions = !lowering.CallPreconditions.IsEmpty;
        foreach (var source in program.Blocks)
        {
            var destination = blocks[source.Id.Value];
            foreach (var instruction in source.Instructions)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                switch (instruction)
                {
                    case IrAllocationInstruction:
                    case IrLockInstruction:
                    case IrWriteInstruction:
                    case IrHavocInstruction { Origin: IrHavocOrigin.Approximation }:
                    case IrCallInstruction { Receiver: null, Target: null }:
                    case IrExceptionalExitInstruction:
                        _builder.CloneValidatedInstruction(destination, instruction, copy: copy);
                        break;
                    case IrAssignInstruction assign:
                        var copied = _builder.CloneValidatedAssign(destination, copy.Site(assign.Operation), copy.Variable(assign.Target), copy.Term(assign.Value));
                        if (hasCallPreconditions && lowering.CallPreconditions.TryGetValue(assign, out var obligation))
                        { AddCallPrecondition(copied, obligation); }
                        break;
                    case IrBranchInstruction branch:
                        _builder.CloneValidatedInstruction(destination, branch, blocks[branch.WhenTrue.Value], blocks[branch.WhenFalse.Value], copy);
                        break;
                    case IrGotoInstruction go:
                        _builder.CloneValidatedInstruction(destination, go, blocks[go.Target.Value], copy: copy);
                        break;
                    case IrThrowInstruction thrown:
                        var exceptionTarget = program.GetBlock(thrown.Target).Terminator is IrExceptionalExitInstruction
                            ? callerFilter != null ? callerFilter.Rejected : callerRegion == null ? _ordinaryExceptionalExit
                                : RegionExceptionTarget(callerRegion, Token(thrown.ExceptionKind, copy.Site(thrown.Operation)))
                            : blocks[thrown.Target.Value];
                        _builder.CloneValidatedInstruction(destination, thrown, exceptionTarget, copy: copy);
                        break;
                    case IrReturnInstruction normal:
                        if (returned is { } resultTarget && normal.Value != null)
                        { _builder.Assign(destination, copy.Site(normal.Operation), resultTarget, copy.Term(normal.Value)); }
                        _builder.Goto(destination, copy.Site(normal.Operation), continuation);
                        break;
                    default:
                        throw new RegionIncompleteException();
                }
            }
        }
        WriteBack(continuation);
        Resumed(continuation);
        return new(detached ? DetachedTask(continuation) : marker, continuation, FrontendSubsetClassification.Exact);

        IrTerm DetachedTask(IrBlockId continued)
        {
            var task = _context.Temporary(_context.Type(method.ReturnType));
            _builder.Havoc(continued, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, task);
            return _context.Factory.Variable(task);
        }

        void Resumed(IrBlockId continued)
        {
            if ((awaited || detached) && MaySuspend(callee.Target.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken)))
            { EmitAsyncResume(continued, invocation); }
        }

        void WriteBack(IrBlockId continued)
        {
            foreach (var (ordinal, local) in references ?? [])
            {
                if (local is not { } storage || shared.Contains(ordinal))
                { continue; }
                var value = Bridge(_context.Factory.Variable(callee.Parameters[ordinal].Input.Current),
                    _context.Factory.GetVariableInfo(storage).Type);
                var write = _builder.Assign(continued, site, storage, value);
                _builder.Write(continued, write.Operation, IrWriteRegion.Local);
            }
            if (writeBack is { } receiverStorage && callee.Receiver is { } mutated)
            {
                var write = _builder.Assign(continued, site, receiverStorage,
                    Bridge(_context.Factory.Variable(mutated.Current), _context.Factory.GetVariableInfo(receiverStorage).Type));
                _builder.Write(continued, write.Operation, IrWriteRegion.Local);
            }
        }

        TotalBodyValue Opaque(bool inductiveRoot = false)
        {
            var called = _expressions.EmitOpaqueCall(invocation, method, arguments, block, assigned != null ? marker : null,
                IrOpaqueCallEffects.All, inductiveRoot,
                exposedOutputs: callee.BindsOpaqueAsyncCall && method.MethodKind == MethodKind.LocalFunction
                    ? CapturedCells() : graph != null && readOnly != null ? readOnly.Value : default);
            if (awaited)
            { return _expressions.EmitUnknownAwait(invocation, called.Value, awaitedType, called.Continuation); }
            return method.ReturnsVoid && assigned == null ? new(marker, called.Continuation, called.Classification) : called;
        }

        ImmutableArray<(int Ordinal, IrVarId? Local)> CapturedCells()
        {
            var captured = _context.OwnerCapturedStorage(null, _calls);
            return captured.IsDefault ? default : [.. _context.Variables
                .Where(binding => captured.Contains(binding.Symbol, SymbolEqualityComparer.Default))
                .Select(static binding => (-1, (IrVarId?)binding.Variable))];
        }
    }

    // The callee's first observable evaluation is an access to its own
    // containing type's static storage: no earlier call, branch, throw or
    // other-type access can complete (or escape) before that access, so
    // taking the initializer boundary at this call is sound for the
    // constructed containing type. Generic methods are excluded by the
    // caller because definition operations cannot establish which
    // constructed type's storage a method type argument selects.
    private bool FirstObservableIsOwnStatic(IMethodSymbol method)
    {
        if (method.DeclaringSyntaxReferences.Length != 1 || _context.Compilation is not { } compilation)
        { return false; }
        var syntax = method.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken);
        if (!compilation.ContainsSyntaxTree(syntax.SyntaxTree))
        { return false; }
        var model = CompilationModelProvider.GetSemanticModel(compilation, syntax.SyntaxTree);
        var body = model.GetOperation(syntax, _cancellationToken);
        return body != null && Check(body) == FirstObservable.OwnStatic;

        FirstObservable Check(IOperation operation)
        {
            SpendRegion();
            switch (operation)
            {
                case IMethodBodyOperation methodBody:
                    return methodBody.BlockBody != null ? Check(methodBody.BlockBody)
                        : methodBody.ExpressionBody != null ? Check(methodBody.ExpressionBody) : FirstObservable.Other;
                case IBlockOperation block:
                    foreach (var statement in block.Operations)
                    {
                        if (Check(statement) is { } first and not FirstObservable.None)
                        { return first; }
                    }
                    return FirstObservable.None;
                case IExpressionStatementOperation statement:
                    return Check(statement.Operation);
                case IReturnOperation { ReturnedValue: { } returned }:
                    return Check(returned);
                case IInvocationOperation invocation:
                    if (invocation.Instance != null && Check(invocation.Instance) is { } receiver and not FirstObservable.None)
                    { return receiver; }
                    foreach (var argument in invocation.Arguments)
                    {
                        if (Check(argument.Value) is { } argumentFirst and not FirstObservable.None)
                        { return argumentFirst; }
                    }
                    return FirstObservable.Other;
                case IObjectCreationOperation creation:
                    foreach (var argument in creation.Arguments)
                    {
                        if (Check(argument.Value) is { } createdFirst and not FirstObservable.None)
                        { return createdFirst; }
                    }
                    return FirstObservable.Other;
                case IFieldReferenceOperation field when field.Field.IsStatic &&
                    SymbolEqualityComparer.Default.Equals(field.Field.ContainingType?.OriginalDefinition, method.ContainingType.OriginalDefinition):
                    return FirstObservable.OwnStatic;
                case IPropertyReferenceOperation property when property.Property.IsStatic &&
                    SymbolEqualityComparer.Default.Equals(property.Property.ContainingType?.OriginalDefinition, method.ContainingType.OriginalDefinition):
                    return FirstObservable.OwnStatic;
                case ISimpleAssignmentOperation assignment:
                    if (Check(assignment.Value) is { } assignedValue and not FirstObservable.None)
                    { return assignedValue; }
                    return IsOwnStaticTarget(assignment.Target) ? FirstObservable.OwnStatic : FirstObservable.Other;
                case ICompoundAssignmentOperation compound:
                    if (Check(compound.Value) is { } valueFirst and not FirstObservable.None)
                    { return valueFirst; }
                    return IsOwnStaticTarget(compound.Target) ? FirstObservable.OwnStatic : FirstObservable.Other;
                case IIncrementOrDecrementOperation increment:
                    return IsOwnStaticTarget(increment.Target) ? FirstObservable.OwnStatic : FirstObservable.Other;
                case IBinaryOperation { OperatorKind: not (BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr) } binary:
                    if (Check(binary.LeftOperand) is { } left and not FirstObservable.None)
                    { return left; }
                    return Check(binary.RightOperand);
                case IParenthesizedOperation parenthesized:
                    return Check(parenthesized.Operand);
                case IConversionOperation { OperatorMethod: null } conversion:
                    return Check(conversion.Operand);
                case IVariableDeclarationGroupOperation group:
                    foreach (var declaration in group.Declarations)
                    {
                        if (Check(declaration) is { } declared and not FirstObservable.None)
                        { return declared; }
                    }
                    return FirstObservable.None;
                case IVariableDeclaratorOperation { Initializer.Value: { } initializer }:
                    return Check(initializer);
                case ILocalReferenceOperation or IParameterReferenceOperation or ILiteralOperation or
                    IDiscardOperation or IInstanceReferenceOperation or IFlowCaptureReferenceOperation:
                    return FirstObservable.None;
                default:
                    return FirstObservable.Other;
            }

            bool IsOwnStaticTarget(IOperation target)
            {
                return target switch
                {
                    IFieldReferenceOperation field => field.Field.IsStatic &&
                        SymbolEqualityComparer.Default.Equals(field.Field.ContainingType?.OriginalDefinition, method.ContainingType.OriginalDefinition),
                    IPropertyReferenceOperation property => property.Property.IsStatic &&
                        SymbolEqualityComparer.Default.Equals(property.Property.ContainingType?.OriginalDefinition, method.ContainingType.OriginalDefinition),
                    _ => false,
                };
            }
        }

    }

    private enum FirstObservable { None, OwnStatic, Other }

    private bool OutsideProtectedRegions()
    {
        return IsUnprotectedRegion(_regionGraph == null ? null : _regionSource.EnclosingRegion);
    }

    private bool IsCapturedVariable(IOperation? value, IOperation call)
    {
        ISymbol? symbol = (value is IDeclarationExpressionOperation { Expression: var declared } ? declared : value) switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation parameter => parameter.Parameter,
            IFlowCaptureReferenceOperation capture => _context.StorageCaptureSymbol(capture.Id),
            _ => null
        };
        return symbol != null && _calls?.MayBeCaptured(symbol, call.Syntax, SpendRegion) != false;
    }

    private ImmutableArray<(int Ordinal, IrVarId? Local)>? ReferenceArguments(ImmutableArray<IArgumentOperation> arguments)
    {
        return ReferenceArguments(arguments, null);
    }

    private ImmutableArray<(int Ordinal, IrVarId? Local)>? ReferenceArguments(ImmutableArray<IArgumentOperation> arguments, HashSet<int>? shared,
        bool allowOpaqueStorage = false, bool includeReadOnly = false, bool allowStaticStorage = false, bool allowImmutableArrayStorage = false,
        bool allowHeapOutputs = false, bool allowHeapFieldReferences = false)
    {
        List<IrVarId>? mutatedStorage = null;
        return ReferenceArguments(arguments, shared, allowOpaqueStorage, includeReadOnly, allowStaticStorage,
            allowImmutableArrayStorage, allowHeapOutputs, allowSourceExtendedOutputs: false, ref mutatedStorage, out _,
            allowHeapFieldReferences: allowHeapFieldReferences);
    }

    private ImmutableArray<(int Ordinal, IrVarId? Local)>? ReferenceArguments(ImmutableArray<IArgumentOperation> arguments, HashSet<int>? shared,
        bool allowOpaqueStorage, bool includeReadOnly, bool allowStaticStorage, bool allowImmutableArrayStorage,
        bool allowHeapOutputs, bool allowSourceExtendedOutputs, ref List<IrVarId>? mutatedStorage, out bool requiresUnexpanded,
        bool allowHeapFieldReferences = false)
    {
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");
        requiresUnexpanded = false;
        ImmutableArray<(int Ordinal, IrVarId? Local)>.Builder? references = null;
        ImmutableHashSet<ISymbol>.Builder? variables = null;
        foreach (var argument in arguments)
        {
            if (argument.Parameter is not { } parameter ||
                parameter.RefKind is not (RefKind.Ref or RefKind.Out) && !(includeReadOnly && parameter.RefKind is RefKind.In or RefKind.RefReadOnlyParameter))
            { continue; }
            if (!allowOpaqueStorage && !OutsideProtectedRegions())
            { return null; }
            var value = argument.Value is IDeclarationExpressionOperation { Expression: var declared } ? declared : argument.Value;
            if (value is IDiscardOperation && parameter.RefKind == RefKind.Out)
            {
                (references ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, null));
                continue;
            }
            if (allowSourceExtendedOutputs && SymbolEqualityComparer.Default.Equals(_context.Target, _calls?.Root) &&
                CSharpOperationSemantics.IsValueDomain(parameter.Type))
            {
                if (value is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } selfInstance &&
                    !_context.Target.IsStatic && _context.Target.ContainingType.TypeKind == TypeKind.Struct &&
                    SymbolEqualityComparer.Default.Equals(selfInstance.Type, _context.Target.ContainingType) &&
                    (_context.Target.MethodKind == MethodKind.Constructor || !_context.Target.IsReadOnly && !_context.Target.ContainingType.IsReadOnly) &&
                    (variables ??= EmptySymbolSet.Default.ToBuilder()).Add(_context.Target.ContainingType))
                {
                    requiresUnexpanded = true;
                    if (_context.Receiver is { } selfReceiver)
                    { (mutatedStorage ??= []).Add(selfReceiver.Current); }
                    (references ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, null));
                    continue;
                }
                if (value is IFieldReferenceOperation fieldReference &&
                    ModeledFieldStorage(fieldReference) is { } containingStorage &&
                    (variables ??= EmptySymbolSet.Default.ToBuilder()).Add(fieldReference.Field))
                {
                    // A ref to a component aliases the complete value in the caller's slot.
                    requiresUnexpanded = true;
                    (mutatedStorage ??= []).Add(containingStorage);
                    (references ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, null));
                    continue;
                }
                if (parameter.RefKind == RefKind.Out &&
                    (value is IArrayElementReferenceOperation outElement &&
                        CSharpOperationSemantics.IsModeledVectorElementAccess(outElement) ||
                     value is IFieldReferenceOperation
                     {
                         Instance: ILocalReferenceOperation or IParameterReferenceOperation,
                         Field: { IsStatic: false, IsReadOnly: false, IsVolatile: false, IsFixedSizeBuffer: false, RefKind: RefKind.None } outField
                     } && outField.ContainingType.IsReferenceType && CSharpOperationSemantics.HasIndependentFieldStorage(outField) &&
                        (variables ??= EmptySymbolSet.Default.ToBuilder()).Add(outField)))
                {
                    requiresUnexpanded = true;
                    (references ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, null));
                    continue;
                }
                if (value is IFieldReferenceOperation
                    {
                        Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance },
                        Field: { IsStatic: false, IsVolatile: false, IsFixedSizeBuffer: false, RefKind: RefKind.None } ctorField
                    } && _context.Target.MethodKind == MethodKind.Constructor && !_context.Target.IsStatic &&
                    SymbolEqualityComparer.Default.Equals(_context.Target.ContainingType, ctorField.ContainingType) &&
                    ctorField.ContainingType.TypeKind == TypeKind.Class &&
                    CSharpOperationSemantics.HasIndependentFieldStorage(ctorField) &&
                    (variables ??= EmptySymbolSet.Default.ToBuilder()).Add(ctorField))
                {
                    requiresUnexpanded = true;
                    (references ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, null));
                    continue;
                }
            }
            if (allowHeapOutputs && parameter.RefKind == RefKind.Out && CSharpOperationSemantics.IsScalar(parameter.Type) &&
                SymbolEqualityComparer.Default.Equals(_context.Target, _calls?.Root) &&
                (value is IArrayElementReferenceOperation element &&
                    CSharpOperationSemantics.IsModeledVectorElementAccess(element) ||
                 value is IFieldReferenceOperation
                 {
                     Instance: ILocalReferenceOperation or IParameterReferenceOperation,
                     Field: { IsStatic: false, RefKind: RefKind.None } destination
                 } && CSharpOperationSemantics.IsSupportedFieldRead(destination) &&
                    CSharpOperationSemantics.IsSupportedFieldWrite(destination, _context.Target.ContainingAssembly)))
            {
                (references ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, null));
                continue;
            }
            if (allowHeapFieldReferences && parameter.RefKind is RefKind.Ref or RefKind.Out &&
                _context.Target.IsStatic &&
                SymbolEqualityComparer.Default.Equals(_context.Target, _calls?.Root) &&
                CSharpOperationSemantics.IsValueDomain(parameter.Type) &&
                value is IFieldReferenceOperation heapField &&
                IsClassInstanceFieldPlace(heapField))
            {
                (references ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, null));
                continue;
            }
            if (allowOpaqueStorage && parameter.RefKind == RefKind.Ref &&
                SymbolEqualityComparer.Default.Equals(_context.Target, _calls?.Root) &&
                (parameter.Type.TypeKind is TypeKind.Class or TypeKind.Interface &&
                    value is IArrayElementReferenceOperation access &&
                    CSharpOperationSemantics.IsModeledVectorElementAccess(access) ||
                 value is IFieldReferenceOperation reference && CanAddressOpaqueField(reference, allowImmutableArrayStorage) &&
                    (variables ??= EmptySymbolSet.Default.ToBuilder()).Add(reference.Field)))
            {
                (references ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, null));
                continue;
            }
            if (allowOpaqueStorage &&
                value is IFieldReferenceOperation
                {
                    Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance },
                    Field: { IsStatic: false, IsReadOnly: false, IsVolatile: false, IsFixedSizeBuffer: false, RefKind: RefKind.None } field
                } && _context.Target.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet &&
                !_context.Target.IsStatic && !_context.Target.IsInitOnly &&
                SymbolEqualityComparer.Default.Equals(_context.Target, _calls?.Root) &&
                SymbolEqualityComparer.Default.Equals(_context.Target.ContainingType, field.ContainingType) &&
                (field.ContainingType.TypeKind == TypeKind.Class || CSharpOperationSemantics.UnmodeledStructReadReceiver(value) != null) &&
                (variables ??= EmptySymbolSet.Default.ToBuilder()).Add(field))
            {
                (references ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, null));
                continue;
            }
            // A struct field reached through this storage aliases the same
            // receiver storage as a direct field of this.
            if (allowOpaqueStorage && parameter.RefKind is RefKind.Ref or RefKind.Out &&
                value is IFieldReferenceOperation chain &&
                OwnStructFieldAddressRoot(chain, parameter.RefKind) == OwnStorageKind.This &&
                _context.Target.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet &&
                !_context.Target.IsStatic && !_context.Target.IsInitOnly &&
                SymbolEqualityComparer.Default.Equals(_context.Target, _calls?.Root) &&
                (variables ??= EmptySymbolSet.Default.ToBuilder()).Add(chain.Field))
            {
                (references ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, null));
                continue;
            }
            if (allowStaticStorage &&
                value is IFieldReferenceOperation { Instance: null, Field: { IsStatic: true } stored } &&
                SymbolEqualityComparer.Default.Equals(_context.Target, _calls?.Root) &&
                _expressions.IsInitializedStaticWrite(stored) &&
                (variables ??= EmptySymbolSet.Default.ToBuilder()).Add(stored))
            {
                (references ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, null));
                continue;
            }
            ISymbol? symbol = value switch
            {
                ILocalReferenceOperation local => local.Local,
                IParameterReferenceOperation owned => owned.Parameter,
                _ => null
            };
            if (symbol == null || !(variables ??= EmptySymbolSet.Default.ToBuilder()).Add(symbol) || !_expressions.TryReferenceArgumentStorage(value, out var storage))
            { return null; }
            if (symbol is IParameterSymbol callerReference && _context.IsCallerStorageReference(callerReference))
            {
                if (shared == null)
                { return null; }
                _ = shared.Add(parameter.Ordinal);
            }
            (references ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, storage));
        }
        return references?.ToImmutable();
    }

    private IrVarId? ModeledFieldStorage(IFieldReferenceOperation field)
    {
        var root = StructFieldChainRoot(field, static reference =>
            reference.Field is { IsReadOnly: false, RefKind: RefKind.None } component &&
            (CSharpOperationSemantics.IsMutableModeledStruct(component.ContainingType) ||
                IsUnmodeledStructComponent(component)));
        if (root is IInstanceReferenceOperation && (_context.Target.IsReadOnly || _context.Target.MethodKind == MethodKind.Constructor))
        { return null; }
        return root is ILocalReferenceOperation or IParameterReferenceOperation or IInstanceReferenceOperation
            ? OpaqueStructStorage(root) : null;
    }

    // A field of an unmodeled (for example generic) struct still aliases
    // its owner's storage slot. Stepping to the owner is sound for the
    // opaque-call invalidation in the extended-outputs path when the
    // component has independent storage; the final root check in
    // ModeledFieldStorage rejects heap receivers.
    private static bool IsUnmodeledStructComponent(IFieldSymbol field)
    {
        return field.ContainingType is { TypeKind: TypeKind.Struct, IsRefLikeType: false } &&
            !field.IsVolatile && !field.IsFixedSizeBuffer &&
            CSharpOperationSemantics.HasIndependentFieldStorage(field);
    }

    private bool CanAddressOpaqueField(IFieldReferenceOperation reference, bool allowImmutableArrayStorage)
    {
        if (reference is not
            {
                Instance.Type.TypeKind: TypeKind.Class,
                Field: { IsStatic: false, IsReadOnly: false, IsFixedSizeBuffer: false, RefKind: RefKind.None } field
            } || !CSharpOperationSemantics.IsSupportedFieldRead(field))
        { return false; }
        if (field.Type.TypeKind is TypeKind.Class or TypeKind.Interface)
        { return reference.Instance is ILocalReferenceOperation or IParameterReferenceOperation; }
        // One further field hop through a local/parameter owner
        // (other.owner.observers) addresses the same slot kind as the
        // direct and through-this forms: forming the address evaluates
        // the same modelled field hops, and the immutable callee only
        // reads/writes the slot through the reference.
        return allowImmutableArrayStorage &&
            reference.Instance is ILocalReferenceOperation or IParameterReferenceOperation or
                IFieldReferenceOperation
                {
                    Instance: IInstanceReferenceOperation or ILocalReferenceOperation or IParameterReferenceOperation
                } &&
            CSharpOperationSemantics.IsBoundImmutableType(field.Type, "System.Collections.Immutable.ImmutableArray`1", _context.Compilation);
    }

    private ImmutableArray<(int Ordinal, IrVarId? Local)>? ReadOnlyArguments(ImmutableArray<IArgumentOperation> arguments,
        ImmutableArray<(int Ordinal, IrVarId? Local)>? references, HashSet<int> shared, bool allowOpaqueReceiverField = false)
    {
        List<IrVarId>? mutatedStorage = null;
        return ReadOnlyArguments(arguments, references, shared, allowOpaqueStorage: false, ref mutatedStorage, out _, allowOpaqueReceiverField);
    }

    private ImmutableArray<(int Ordinal, IrVarId? Local)>? ReadOnlyArguments(ImmutableArray<IArgumentOperation> arguments,
        ImmutableArray<(int Ordinal, IrVarId? Local)>? references, HashSet<int> shared, bool allowOpaqueStorage,
        ref List<IrVarId>? mutatedStorage, out bool requiresUnexpanded, bool allowOpaqueReceiverField = false)
    {
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");
        requiresUnexpanded = false;
        ImmutableArray<(int Ordinal, IrVarId? Local)>.Builder? admitted = null;
        foreach (var argument in arguments)
        {
            if (argument.Parameter is not { } parameter || !parameter.RefKind.IsReadOnlyParameter())
            { continue; }
            switch (argument.Value)
            {
                case ILocalReferenceOperation or IParameterReferenceOperation:
                    var owned = (argument.Value as IParameterReferenceOperation)?.Parameter;
                    var sharing = owned is { RefKind: not RefKind.None };
                    if (sharing && !(owned!.RefKind.IsReadOnlyParameter() && _context.OwnsParameter(owned) || _context.IsCallerStorageReference(owned)) ||
                        !_expressions.TryReferenceArgumentStorage(argument.Value, out var storage))
                    { return null; }
                    if (references?.Any(reference => reference.Local == storage) == true)
                    {
                        // A write through ref/out can change a subsequent read through in.
                        // Only an opaque call can forget this slot without assuming independent values.
                        if (!allowOpaqueStorage || sharing || !CSharpOperationSemantics.IsValueDomain(parameter.Type) ||
                            parameter.ContainingSymbol is not IMethodSymbol
                            {
                                MethodKind: MethodKind.Ordinary, ContainingType.TypeKind: TypeKind.Class
                            } target || !SymbolEqualityComparer.Default.Equals(target.ContainingType, _context.Target.ContainingType))
                        { return null; }
                        requiresUnexpanded = true;
                    }
                    if (sharing && admitted?.Any(other => other.Local == storage) == true)
                    {
                        if (!allowOpaqueStorage)
                        { return null; }
                        requiresUnexpanded = true;
                    }
                    else if (sharing)
                    { _ = shared.Add(parameter.Ordinal); }
                    (admitted ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, storage));
                    break;
                case IInstanceReferenceOperation instance when _expressions.IsImplicitThis(instance) &&
                    _context.Receiver is { } receiver && _context.Target.ContainingType.IsReadOnly &&
                    CSharpOperationSemantics.IsModeledStruct(_context.Target.ContainingType) &&
                    SymbolEqualityComparer.Default.Equals(parameter.Type, instance.Type) &&
                    references?.Any(reference => reference.Local == receiver.Current) != true:
                    (admitted ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, receiver.Current));
                    break;
                case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } selfInstance
                    when allowOpaqueStorage && !_context.Target.IsStatic &&
                    _context.Target.ContainingType.TypeKind == TypeKind.Struct &&
                    SymbolEqualityComparer.Default.Equals(parameter.Type, selfInstance.Type) &&
                    (_context.Receiver != null || _context.Target.MethodKind != MethodKind.Constructor):
                    if (_context.Receiver is { } selfReceiver)
                    {
                        if (references?.Any(reference => reference.Local == selfReceiver.Current) == true)
                        { return null; }
                        requiresUnexpanded = true;
                        (admitted ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, selfReceiver.Current));
                    }
                    else
                    {
                        requiresUnexpanded = true;
                        (admitted ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, null));
                    }
                    break;
                // A readonly field of this unmodeled receiver has no tracked storage to invalidate.
                // Only an opaque constructor can use the sampled value without binding a field alias.
                case IFieldReferenceOperation { Field: { IsReadOnly: true, IsStatic: false, RefKind: RefKind.None }, Instance: { } fieldOwner }
                    when allowOpaqueReceiverField &&
                        _context.Target is { MethodKind: MethodKind.Ordinary, IsReadOnly: true,
                            ContainingType: { IsReadOnly: true, IsRefLikeType: false } } &&
                        _expressions.IsUnmodeledStructThis(fieldOwner):
                case var value when IsUnchangingPlace(value):
                    (admitted ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, null));
                    break;
                case IFieldReferenceOperation or IArrayElementReferenceOperation when allowOpaqueStorage &&
                    CSharpOperationSemantics.IsValueDomain(parameter.Type):
                    requiresUnexpanded = true;
                    if (argument.Value is IFieldReferenceOperation { Field.IsStatic: false } fieldInput)
                    {
                        var root = StructFieldChainRoot(fieldInput, static reference => HasStructOwner(reference));
                        if (_expressions.TryStructStorage(root, out var structStorage))
                        { (mutatedStorage ??= []).Add(structStorage); }
                    }
                    (admitted ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, null));
                    break;
                default:
                    return null;
            }
        }
        return admitted?.ToImmutable();
    }

    private ImmutableArray<(int Ordinal, IrVarId? Local)>? ReadOnlyOperatorOperands(IOperation invocation,
        IMethodSymbol method, ImmutableArray<IOperation> operands, bool adapted, bool allowHeapStorage)
    {
        if (method.Parameters.Length != operands.Length)
        { return null; }
        ImmutableArray<(int Ordinal, IrVarId? Local)>.Builder? admitted = null;
        for (var ordinal = 0; ordinal < operands.Length; ordinal++)
        {
            var parameter = method.Parameters[ordinal];
            if (parameter.RefKind == RefKind.None)
            { continue; }
            var operand = operands[ordinal];
            if (invocation is IBinaryOperation { IsLifted: true } && parameter.RefKind.IsReadOnlyParameter())
            {
                (admitted ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((ordinal, null));
                continue;
            }
            if (!parameter.RefKind.IsReadOnlyParameter() || parameter.Type.IsRefLikeType)
            { return null; }
            if (adapted)
            {
                (admitted ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((ordinal, null));
                continue;
            }
            if (!SymbolEqualityComparer.Default.Equals(parameter.Type, operand.Type))
            { return null; }
            IrVarId? local = null;
            if (operand is ILocalReferenceOperation or IParameterReferenceOperation)
            {
                if (!_expressions.TryReferenceArgumentStorage(operand, out var storage) || IsCapturedVariable(operand, invocation))
                { return null; }
                local = storage;
            }
            else if (operand is IInstanceReferenceOperation && _expressions.IsImplicitThis(operand) && _context.Receiver is { } receiver)
            { local = receiver.Current; }
            else if (allowHeapStorage && operand is IFlowCaptureReferenceOperation capture && !capture.IsInitialization)
            {
                if (_context.CapturedHeapStorage(capture) is { } capturedStorage)
                { local = capturedStorage; }
                else
                { return null; }
            }
            else if (!IsUnchangingPlace(operand) &&
                !(allowHeapStorage && operand is IFieldReferenceOperation { Field: { IsStatic: true } or { ContainingType.IsReferenceType: true } } or
                    IArrayElementReferenceOperation))
            { return null; }
            (admitted ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((ordinal, local));
        }
        return admitted?.ToImmutable();
    }

    private bool IsUnchangingPlace(IOperation value)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        return value is IFieldReferenceOperation { Field: { IsReadOnly: true } field } &&
            (field.IsStatic || field.ContainingType.IsReferenceType) &&
            _context.Target.MethodKind is not (MethodKind.Constructor or MethodKind.StaticConstructor) && !_context.Target.IsInitOnly ||
            !IsVariable(value);

        static bool IsVariable(IOperation value)
        {
            return value.Kind == OperationKind.None || value is ILocalReferenceOperation or IParameterReferenceOperation or
                IFieldReferenceOperation or IArrayElementReferenceOperation or IInstanceReferenceOperation or
                IInlineArrayAccessOperation or IImplicitIndexerReferenceOperation or
                IDynamicMemberReferenceOperation or IDynamicIndexerAccessOperation or IFlowCaptureReferenceOperation or
                IInvocationOperation { TargetMethod.RefKind: not RefKind.None } or
                IPropertyReferenceOperation { Property.RefKind: not RefKind.None } or
                IConditionalOperation { IsRef: true } or ISimpleAssignmentOperation { IsRef: true } ||
                value is IConversionOperation { Conversion.IsIdentity: true, Operand: var operand } && IsVariable(operand);
        }
    }

    private (IOperation? Variable, bool Unchanged) ReceiverAfterArguments(IInvocationOperation invocation)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        SpendRegion();
        var written = _context.Compilation is { } compilation
            ? CompilationModelProvider.GetSemanticModel(compilation, invocation.Syntax.SyntaxTree)
                .GetOperation(invocation.Syntax, _cancellationToken) as IInvocationOperation
            : null;
        return written is not { Instance: { } receiver } ? default
            : receiver is IParameterReferenceOperation or ILocalReferenceOperation { Local.RefKind: RefKind.None }
            ? (receiver, false)
            : (null, IsUnchangingPlace(receiver) || written.Arguments.All(argument => CannotStore(argument.Value)));
    }

    private bool CannotStore(IOperation value)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        SpendRegion();
        if (value is IFlowCaptureReferenceOperation)
        {
            var written = _context.Compilation is { } compilation
                ? CompilationModelProvider.GetSemanticModel(compilation, value.Syntax.SyntaxTree).GetOperation(value.Syntax, _cancellationToken)
                : null;
            var applied = written?.Parent as IConversionOperation;
            while (applied is { OperatorMethod: null })
            { applied = applied.Parent as IConversionOperation; }
            return written is not (null or IFlowCaptureReferenceOperation) && applied == null && CannotStore(written);
        }
        if (value.ConstantValue.HasValue)
        { return true; }
        var reads = value.Type?.TypeKind != TypeKind.Dynamic && value switch
        {
            ILocalReferenceOperation or IParameterReferenceOperation or IInstanceReferenceOperation or
                IFieldReferenceOperation or IArrayElementReferenceOperation or IArrayCreationOperation or
                IArrayInitializerOperation or IDefaultValueOperation or IDeclarationExpressionOperation or
                IDiscardOperation or ITupleOperation or IConditionalOperation => true,
            IPropertyReferenceOperation read => OnlyReadsStorage(read.Property),
            IConversionOperation conversion => conversion.OperatorMethod == null,
            IUnaryOperation unary => unary.OperatorMethod == null,
            IBinaryOperation binary => binary.OperatorMethod == null && binary.Type?.SpecialType != SpecialType.System_String,
            ICoalesceOperation coalesce => coalesce.ValueConversion.MethodSymbol == null,
            _ => false
        };
        return reads && value.ChildOperations.All(CannotStore);

        bool OnlyReadsStorage(IPropertySymbol property)
        {
            property = RepositoryParameterGuard.NotNull(property, nameof(property));
            return property.Name == "Length" && property.ContainingType.SpecialType is SpecialType.System_String or SpecialType.System_Array ||
                !property.IsVirtual && !property.IsOverride && !property.IsAbstract && !property.IsExtern &&
                property.GetMethod is { } getter && getter.DeclaringSyntaxReferences.Length == 1 &&
                getter.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken) is
                    Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax { Body: null, ExpressionBody: null };
        }
    }

    private bool TryStructReceiver(IMethodSymbol method, IOperation? instance, ImmutableArray<(int Ordinal, IrVarId? Local)>? references,
        out IrVarId? live, out IrVarId? writeBack, out bool copies)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        live = null;
        writeBack = null;
        copies = false;
        if (instance == null || method.IsStatic || method.MethodKind == MethodKind.Constructor ||
            !CSharpOperationSemantics.IsModeledStruct(method.ContainingType) ||
            !SymbolEqualityComparer.Default.Equals(instance.Type, method.ContainingType))
        { return true; }
        var mutating = CSharpOperationSemantics.IsMutableModeledStruct(method.ContainingType) && !method.IsReadOnly;
        if (_expressions.TryStructStorage(instance, out var storage))
        {
            var writesBack = mutating && !method.IsAsync;
            if (references?.Any(reference => reference.Local == storage) == true ||
                writesBack && !OutsideProtectedRegions())
            { return false; }
            live = storage;
            writeBack = writesBack ? storage : null;
            copies = true;
            return true;
        }
        var named = instance;
        ISymbol? namedSymbol = named switch
        {
            IParameterReferenceOperation reference => reference.Parameter,
            IFlowCaptureReferenceOperation capture => _context.StorageCaptureSymbol(capture.Id),
            _ => null
        };
        if (namedSymbol is IParameterSymbol caller && _context.IsCallerStorageReference(caller))
        { return false; }
        if (namedSymbol is IParameterSymbol readOnly && readOnly.RefKind.IsReadOnlyParameter())
        { return false; }
        var copied = _expressions.IsCopiedStructReceiver(instance);
        copies = copied && (mutating || !_expressions.IsImplicitThis(instance));
        if (!mutating && _expressions.IsImplicitThis(instance) && _context.Receiver is { } self)
        { live = self.Current; }
        return copied || !mutating;
    }

    private IrVarId? UnmodeledMutatedReceiverStorage(IMethodSymbol method, IOperation? instance)
    {
        // An async state machine mutates its own copy, never the caller's slot.
        if (instance == null || method.IsStatic || method.IsAsync || method.MethodKind == MethodKind.Constructor ||
            method.ContainingType.TypeKind != TypeKind.Struct ||
            CSharpOperationSemantics.IsModeledStruct(method.ContainingType) ||
            method.ContainingType.IsReadOnly || method.IsReadOnly ||
            _expressions.IsCopiedStructReceiver(instance))
        { return null; }
        var root = StructFieldChainRoot(instance,
            static reference => reference.Field.RefKind == RefKind.None && HasStructOwner(reference));
        if (_context.CapturedRefStructReceiver(root) is { } parameter)
        { return _context.Variable(parameter); }
        if (_expressions.TryStructStorage(root, out var storage))
        { return storage; }
        if (root is IParameterReferenceOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } &&
            _expressions.TryReferenceArgumentStorage(root, out var refStorage))
        { return refStorage; }
        return null;
    }

    private bool TryOpaqueStructReceiver(IMethodSymbol method, IOperation? instance, out IrVarId? mutatedReceiver)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        mutatedReceiver = null;
        if (instance == null || method.IsStatic || method.MethodKind == MethodKind.Constructor ||
            method.ContainingType.TypeKind != TypeKind.Struct ||
            !SymbolEqualityComparer.Default.Equals(instance.Type, method.ContainingType))
        { return true; }
        if (!CSharpOperationSemantics.IsModeledStruct(method.ContainingType))
        {
            mutatedReceiver = UnmodeledMutatedReceiverStorage(method, instance);
            return true;
        }
        var lambdaAllowed = _calls?.Root?.MethodKind == MethodKind.AnonymousFunction && !method.ContainingType.IsRefLikeType;
        if (method.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertyGet) ||
            _calls is not { UnknownInitializerCalls: true } && !lambdaAllowed)
        { return false; }
        var mutating = !method.IsAsync && CSharpOperationSemantics.IsMutableModeledStruct(method.ContainingType) && !method.IsReadOnly;
        if (!mutating || _expressions.IsCopiedStructReceiver(instance))
        { return true; }
        var root = StructFieldChainRoot(instance,
            static reference => reference.Field.RefKind == RefKind.None && HasStructOwner(reference));
        mutatedReceiver = OpaqueStructStorage(root);
        return mutatedReceiver != null || root is IFieldReferenceOperation { Field.RefKind: RefKind.None } or
            IArrayElementReferenceOperation { ArrayReference.Type: IArrayTypeSymbol } ||
            _expressions.IsImplicitThis(root) ||
            root is IParameterReferenceOperation { Parameter.RefKind: RefKind.In or RefKind.RefReadOnlyParameter } ||
            _expressions.IsCopiedStructReceiver(root);
    }

    private IrVarId? OpaqueStructStorage(IOperation root)
    {
        if (_expressions.TryStructStorage(root, out var storage))
        { return storage; }
        if (root is IParameterReferenceOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } &&
            _expressions.TryReferenceArgumentStorage(root, out var refStorage))
        { return refStorage; }
        return _expressions.IsImplicitThis(root) ? _context.Receiver?.Current : null;
    }

    private static ImmutableArray<(int Ordinal, IrVarId? Local)> CombineExposedOutputs(
        ImmutableArray<(int Ordinal, IrVarId? Local)>? references,
        ImmutableArray<(int Ordinal, IrVarId? Local)>? readOnly,
        IrVarId? mutatedReceiver,
        List<IrVarId>? mutatedStorage = null,
        ImmutableArray<(int Ordinal, IrVarId? Local)> extra = default)
    {
        var extraCount = extra.IsDefault ? 0 : extra.Length;
        var storageCount = mutatedStorage?.Count ?? 0;
        if (references == null && readOnly == null && mutatedReceiver == null && storageCount == 0 && extraCount == 0)
        { return []; }
        var builder = ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>(
            (references?.Length ?? 0) + (readOnly?.Length ?? 0) + (mutatedReceiver == null ? 0 : 1) + storageCount + extraCount);
        if (references is { } refs)
        { builder.AddRange(refs); }
        if (readOnly is { } ins)
        {
            foreach (var input in ins)
            {
                if (input.Local is { } storage && references?.Any(reference => reference.Local == storage) == true)
                { continue; }
                builder.Add(input);
            }
        }
        if (mutatedReceiver is { } receiverStorage)
        { builder.Add((-1, receiverStorage)); }
        if (mutatedStorage != null)
        {
            for (var index = 0; index < mutatedStorage.Count; index++)
            { builder.Add((-1, mutatedStorage[index])); }
        }
        if (extraCount > 0)
        { builder.AddRange(extra); }
        return builder.Count == builder.Capacity ? builder.MoveToImmutable() : builder.ToImmutable();
    }

    private IrTerm Bridge(IrTerm value, IrTypeId type)
    { RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type)); return _context.BridgeValue(value, type); }

    private void RecordCallPreconditions(TotalLoweringContext callee, ImmutableArray<IrTerm> arguments, IrBlockId block, OperationId site, ImmutableArray<TotalShadowCallHop> ancestry)
    {

        RepositoryParameterGuard.RequireInitialized(ancestry.IsDefault, nameof(ancestry), "Array must be initialized.");
        RepositoryParameterGuard.ThrowIfInvalid(arguments.IsDefault, nameof(arguments));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (callee.SourceCallPreconditions.IsEmpty)
        { return; }
        var replacements = ImmutableDictionaryCapture.Create(callee.Parameters, parameter => parameter.Entry,
            parameter => arguments[parameter.Parameter.Ordinal]);
        for (var ordinal = 0; ordinal < callee.SourceCallPreconditions.Length; ordinal++)
        {
            SpendRegion();
            if (!_calls!.Spend())
            { throw new RegionIncompleteException(); }
            var clause = callee.SourceCallPreconditions[ordinal];
            var safe = IrSubstitution.Substitute(_context.Factory, clause.Safe, replacements);
            var value = IrSubstitution.Substitute(_context.Factory, clause.Value, replacements);
            var identity = CompilerIdentityBridge.CreateSymbolDisplay(callee.Target);
            if (!IrCallPreconditionMarker.TryCreateName(identity, ordinal,
                _context.Factory.GetOperationInfo(site).SourceSpan,
                _context.Factory.GetOperationInfo(clause.ClauseSite).SourceSpan, out var name))
            { throw new RegionIncompleteException(); }
            var marker = _builder.Assign(block, site, _context.Temporary(_context.Factory.BooleanType, name),
                _context.Factory.Binary(IrBinaryOperator.AndAlso, safe, value));
            AddCallPrecondition(marker, new(identity, ordinal, clause.ClauseSite, value, safe, ancestry: ancestry));
        }
    }

    private void LowerSharedFrame(ControlFlowGraph graph, Func<IrBlockId, SourceCallFrame> createFrame)
    {
        if (_calls == null || !_calls.Enter(_context.Target))
        { throw new RegionIncompleteException(); }
        try
        {
            _ = RemainingStack.Run(() => { LowerCore(graph, createFrame); return true; });
            if (_abstentions.Count != 0)
            { throw new RegionIncompleteException(detail: "callee frame abstained"); }
        }
        finally
        { _calls.Leave(_context.Target); }
    }

    internal bool CanBeCopied(FrontendProgramLoweringResult result, TotalLoweringContext frame)
    {
        result = RepositoryParameterGuard.NotNull(result, nameof(result));
        frame = RepositoryParameterGuard.NotNull(frame, nameof(frame));
        return _frame == null && _sharedCapturedCells is not { Count: > 0 } && _callPreconditions is not { Count: > 0 } &&
            result.CallPreconditions.IsEmpty && !frame.Variables.Any(binding => frame.HasForgottenCell(binding.Symbol));
    }

    private void ImportExplicitThrowTypes(RoslynTotalProgramLowerer callee, IrInstructionMap copy)
    {
        if (callee._explicitThrowTypes == null || callee._explicitThrowTypes.Count == 0)
        { return; }
        foreach (var entry in callee._explicitThrowTypes)
        {
            SpendRegion();
            if (CompilerIdentityBridge.IsClosedReferenceType(entry.Value.Type, _cancellationToken))
            { (_explicitThrowTypes ??= [])[copy.Site(entry.Key)] = entry.Value; }
        }
    }

    private IrBlockId ContinueSourceException(ControlFlowRegion? callerRegion, RegionFilter? callerFilter,
        IrExceptionKind kind, OperationId site, Func<IrBlockId, IrBlockId> unwind)
    {
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        SpendRegion();
        if (callerFilter != null)
        { return unwind(callerFilter.Rejected); }
        if (callerRegion != null)
        { return RegionExceptionSearch(callerRegion, Token(kind, site), unwind); }
        return _frame != null ? _frame.Search(kind, site, unwind) : unwind(_ordinaryExceptionalExit);
    }

    private bool HasEnclosingCatchFilter(ControlFlowRegion? region)
    {
        for (; region != null; region = region.EnclosingRegion)
        {
            SpendRegion();
            if (region.Kind != ControlFlowRegionKind.Try || region.EnclosingRegion is not { Kind: ControlFlowRegionKind.TryAndCatch } parent)
            { continue; }
            foreach (var handler in parent.NestedRegions)
            {
                SpendRegion();
                if (handler.Kind == ControlFlowRegionKind.FilterAndHandler)
                { return true; }
            }
        }
        return false;
    }

    private static bool HasRefParameter(ImmutableArray<IParameterSymbol> parameters)
    {
        for (var index = 0; index < parameters.Length; index++)
        {
            if (parameters[index].RefKind == RefKind.Ref)
            { return true; }
        }
        return false;
    }

    // A field place rooted in modeled struct storage has a tracked slot the
    // opaque call cannot forget, so only class-instance field chains qualify.
    // The shared walk stops at the first field its predicate rejects, so
    // reaching a non-field root means every field in the chain qualified.
    private static bool IsClassInstanceFieldPlace(IFieldReferenceOperation field)
    {
        return StructFieldChainRoot(field, static reference =>
            reference.Field is { IsStatic: false, IsVolatile: false, RefKind: RefKind.None, ContainingType.TypeKind: TypeKind.Class })
            is not IFieldReferenceOperation;
    }

    private static bool HasHeapReferenceArgument(ImmutableArray<IArgumentOperation> arguments)
    {
        for (var index = 0; index < arguments.Length; index++)
        {
            var argument = arguments[index];
            if (argument.Parameter?.RefKind is RefKind.Ref or RefKind.Out &&
                argument.Value is IFieldReferenceOperation or IArrayElementReferenceOperation)
            { return true; }
        }
        return false;
    }

    private bool HasCapturedReferenceArgument(ImmutableArray<IArgumentOperation> arguments, IOperation invocation)
    {
        for (var index = 0; index < arguments.Length; index++)
        {
            var argument = arguments[index];
            if (argument.Parameter?.RefKind is RefKind.Ref or RefKind.Out &&
                IsCapturedVariable(argument.Value, invocation))
            { return true; }
        }
        return false;
    }

    private static ImmutableArray<(int Ordinal, IrVarId Storage)> CollectSharedArguments(
        ImmutableArray<(int Ordinal, IrVarId? Local)>? references,
        ImmutableArray<(int Ordinal, IrVarId? Local)>? readOnly,
        HashSet<int> shared)
    {
        var builder = ImmutableArray.CreateBuilder<(int Ordinal, IrVarId Storage)>();
        if (references is { } refs)
        {
            for (var index = 0; index < refs.Length; index++)
            {
                var item = refs[index];
                if (shared.Contains(item.Ordinal))
                { builder.Add((item.Ordinal, item.Local!.Value)); }
            }
        }
        if (readOnly is { } ins)
        {
            for (var index = 0; index < ins.Length; index++)
            {
                var item = ins[index];
                if (shared.Contains(item.Ordinal))
                { builder.Add((item.Ordinal, item.Local!.Value)); }
            }
        }
        return builder.ToImmutable();
    }

    private static bool HasLocalReference(ImmutableArray<(int Ordinal, IrVarId? Local)>? readOnly, int ordinal)
    {
        var found = false;
        if (readOnly is { } items)
        {
            for (var index = 0; index < items.Length; index++)
            {
                var item = items[index];
                if (item.Ordinal == ordinal && item.Local != null)
                {
                    found = true;
                    break;
                }
            }
        }
        return found;
    }

    private bool AllArgumentsCannotStore(ImmutableArray<IArgumentOperation> arguments)
    {
        for (var index = 0; index < arguments.Length; index++)
        {
            if (!CannotStore(arguments[index].Value))
            { return false; }
        }
        return true;
    }
}
