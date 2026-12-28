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

    // A shadow call records an effect boundary, not executable Total semantics.
    // In particular, it supplies no exception edge or completion guarantee.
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
                    prepared.Model.Apply([]) is not { Classification.IsExact: true, Throws.IsEmpty: true } empty)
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
        if (CSharpOperationSemantics.IsChainedConstructorCall(invocation, _context.Target))
        { return InlineChainedConstruction(invocation, block, depth); }
        if (InlineBclGuardCall(invocation, block, depth) is { } guard)
        { return guard; }
        if (_calls?.PrepareScalarCall(invocation, _context) is { } model)
        { return _expressions.LowerScalarCall(invocation, model, block, depth); }
        if (_preserveSourceCall != null)
        { return PreserveSourceCall(invocation, block, depth); }
        // Claim lowering takes a metadata body it cannot expand as an opaque
        // call, rather than giving up on the caller's whole body.
        if (invocation.TargetMethod.DeclaringSyntaxReferences.IsEmpty && _calls?.PrepareIl(invocation.TargetMethod) is { } body &&
            (!_expressions.AllowOpaqueCalls || TotalIlStack.TryValidate(body, _calls.Spend, out _)))
        { return InlineMetadataCall(invocation, body, block, depth); }
        if (InlineFrameworkReferenceCall(invocation, block, depth) is { } framework)
        { return framework; }
        if (ExactVirtualTarget(invocation.TargetMethod, invocation.Instance, baseCall: !invocation.IsVirtual) is { } exact)
        { return InlineSourceMember(invocation, exact, invocation.Instance, invocation.Arguments, block, depth, exactTarget: true); }
        return InlineSourceMember(invocation, invocation.TargetMethod, invocation.Instance, invocation.Arguments, block, depth);
    }

    // A method of the framework that takes writable arguments and keeps none
    // of their addresses runs as an unknown call: it may throw and change
    // memory and shared references, its result is unknown, and every variable
    // it was given is forgotten before either exit. Two kinds qualify: a
    // static framework method that reads and writes variables passed by
    // `ref`, and any method whose writable parameters are
    // all `out`, when the plain out retry cannot take the call because it is
    // inside a protected region or passes the root's own `ref` or `out`
    // parameter. The argument rules are those of a source call that takes
    // writable arguments, and a framework ref call may also take a mutable static
    // field that the root body may store into. A readonly JsonElement method
    // has an opaque value receiver and follows the same output rules as a
    // class method.
    // Preconditions are bound only to a metadata method
    // without by-reference parameters, so these methods have none; should one
    // ever be bound, the call stays refused rather than dropping it.
    private TotalBodyValue? InlineFrameworkReferenceCall(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var method = invocation.TargetMethod;
        var brotli = IsBrotliEncoderCall(method);
        var sequenceRead = IsReadOnlySequenceCall(method) || IsSequenceEncodingCall(method);
        var readerCall = IsSequenceReaderCall(method);
        var jsonReader = IsJsonReaderCall(method);
        var memoryWrite = IsMemoryWrite(method);
        var timestampFormat = IsTimestampFormat(method);
        if (!_expressions.AllowOpaqueCalls || _calls == null || !method.DeclaringSyntaxReferences.IsEmpty || method is not
            {
                MethodKind: MethodKind.Ordinary, ReturnsByRef: false, ReturnsByRefReadonly: false
            } ||
            method.ReturnType.IsRefLikeType || !timestampFormat &&
            !readerCall && !jsonReader && !sequenceRead && !IsBinaryPrimitiveRead(method) && !IsUtf8NumberParser(method) &&
            !IsUtf8Formatter(method) && !IsBase64Codec(method) && !brotli &&
            !IsHexDecoder(method) &&
            !IsSpanNumberParser(method) && !IsDateOnlyParser(method) && !IsDateTimeParser(method) &&
            !IsDateTimeOffsetParser(method) && !IsEnumSpanParser(method) && !memoryWrite && !IsBase64Conversion(method) &&
            method.Parameters.Any(static parameter =>
                parameter.Type.IsRefLikeType || parameter.Type is ITypeParameterSymbol { AllowsRefLikeType: true }) &&
            !IsTextConverter(method) ||
            invocation.Instance is { } receiver && receiver.Type is not { IsReferenceType: true } && !brotli &&
                !(method.IsReadOnly && SymbolEqualityComparer.Default.Equals(receiver.Type, method.ContainingType) &&
                  (CSharpOperationSemantics.IsBoundFrameworkType(receiver.Type, "System.Text.Json.JsonElement", _context.Compilation) ||
                   IsSequenceReaderPeek(method) || timestampFormat)) ||
            invocation.Instance == null != method.IsStatic)
        { return null; }
        // The sequence is a readonly input. The call may change the underlying
        // buffers, but it cannot replace the caller's sequence variable.
        if (sequenceRead)
        {
            return _expressions.MetadataCallee?.Invoke(method) == null
                ? _expressions.LowerDispatchedReferenceCall(invocation, [], block, depth) : null;
        }
        if (brotli && invocation.Instance is { } encoder)
        {
            if (!SymbolEqualityComparer.Default.Equals(_context.Target, _calls.Root) ||
                !_expressions.TryReferenceArgumentStorage(encoder, out var storage) ||
                _expressions.MetadataCallee?.Invoke(method) != null ||
                ReferenceArguments(invocation.Arguments, new HashSet<int>(), allowOpaqueStorage: true) is not { } outputs)
            { return null; }
            return _expressions.LowerDispatchedReferenceCall(invocation, CombineExposedOutputs(outputs, null, storage), block, depth);
        }
        var immutable = CSharpOperationSemantics.IsBoundImmutableType(method.ContainingType,
            "System.Collections.Immutable.ImmutableInterlocked", _context.Compilation);
        var frameworkRef = method.IsStatic && !invocation.IsVirtual &&
            (readerCall || jsonReader || memoryWrite || immutable ||
                CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Threading.Interlocked", _context.Compilation) ||
                CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Threading.Volatile", _context.Compilation) ||
                method.Name is "VolatileRead" or "VolatileWrite" &&
                CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Threading.Thread", _context.Compilation) ||
                method is { Name: "EnsureInitialized", Arity: 1 } &&
                CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Threading.LazyInitializer", _context.Compilation) ||
                !invocation.IsImplicit && method is { Name: "Enter" or "TryEnter", ReturnsVoid: true, Parameters.Length: >= 2 } &&
                method.Parameters[method.Parameters.Length - 1] is { RefKind: RefKind.Ref, Type.SpecialType: SpecialType.System_Boolean } &&
                CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Threading.Monitor", _context.Compilation));
        if (!frameworkRef && !(method.Parameters.Any(static parameter => parameter.RefKind == RefKind.Out) &&
            method.Parameters.All(static parameter => parameter.RefKind is RefKind.None or RefKind.Out)))
        { return null; }
        // The plain out retry already lowers a call outside every protected
        // region whose out arguments are isolated variables or discards. A
        // callee that is inlined keeps the plain retry: a call it cannot lower
        // there runs as an unknown call, where lowering it further can stop at
        // a later call that no retry recovers.
        if (!frameworkRef && (!SymbolEqualityComparer.Default.Equals(_context.Target, _calls.Root) ||
            OutsideProtectedRegions() && ReferenceArguments(invocation.Arguments) != null))
        { return null; }
        return _expressions.MetadataCallee?.Invoke(method) == null &&
            ReferenceArguments(invocation.Arguments, new HashSet<int>(), allowOpaqueStorage: true, includeReadOnly: true,
                allowStaticStorage: frameworkRef, allowImmutableArrayStorage: immutable) is { } references
            ? _expressions.LowerDispatchedReferenceCall(invocation, references, block, depth) : null;
    }

    // The reader is the only ref-like input. Its position and current token
    // may change before either exit, so keep the full by-reference effects.
    private bool IsJsonReaderCall(IMethodSymbol method)
    {
        return method is { IsStatic: true, Parameters.Length: >= 1 } &&
            method.Parameters[0] is { RefKind: RefKind.Ref, Type.IsRefLikeType: true } reader &&
            CSharpOperationSemantics.IsBoundFrameworkType(reader.Type, "System.Text.Json.Utf8JsonReader", _context.Compilation) &&
            (method.Name == "Deserialize" &&
                CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Text.Json.JsonSerializer", _context.Compilation) ||
                method.Name == "Parse" &&
                CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Text.Json.Nodes.JsonNode", _context.Compilation) ||
                method.Name is "ParseValue" or "TryParseValue" &&
                (CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Text.Json.JsonDocument", _context.Compilation) ||
                    CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Text.Json.JsonElement", _context.Compilation)));
    }

    // DateTime parsing takes a character span by value and, for the exact
    // overloads, a format span or a vector of format strings.
    private bool IsDateTimeParser(IMethodSymbol method)
    {
        if (method is not
            {
                IsStatic: true, Arity: 0, ReturnType.SpecialType: SpecialType.System_Boolean,
                ContainingType.SpecialType: SpecialType.System_DateTime
            } || method is not ({ Name: "TryParse", Parameters.Length: 4 } or { Name: "TryParseExact", Parameters.Length: 5 }) ||
            method.Parameters[0] is not { RefKind: RefKind.None, Type: INamedTypeSymbol { Arity: 1 } span } ||
            span.TypeArguments[0].SpecialType != SpecialType.System_Char ||
            !CSharpOperationSemantics.IsBoundFrameworkType(span, "System.ReadOnlySpan`1", _context.Compilation))
        { return false; }
        var providerOrdinal = method.Parameters.Length - 3;
        return (providerOrdinal == 1 || method.Parameters[1] is { RefKind: RefKind.None } format &&
                (SymbolEqualityComparer.Default.Equals(format.Type, span) ||
                 format.Type is IArrayTypeSymbol { IsSZArray: true, ElementType.SpecialType: SpecialType.System_String })) &&
            method.Parameters[providerOrdinal] is { RefKind: RefKind.None } provider &&
            CSharpOperationSemantics.IsBoundFrameworkType(provider.Type, "System.IFormatProvider", _context.Compilation) &&
            method.Parameters[providerOrdinal + 1] is { RefKind: RefKind.None } styles &&
            CSharpOperationSemantics.IsBoundFrameworkType(styles.Type, "System.Globalization.DateTimeStyles", _context.Compilation) &&
            method.Parameters[providerOrdinal + 2] is { RefKind: RefKind.Out, Type.SpecialType: SpecialType.System_DateTime };
    }

    // The exact-date parser takes both the input and its format by value.
    // The output is a DateOnly value and cannot retain either span.
    private bool IsDateOnlyParser(IMethodSymbol method)
    {
        return method is
        {
            Name: "TryParseExact", IsStatic: true, Arity: 0, ReturnType.SpecialType: SpecialType.System_Boolean,
            Parameters.Length: 5
        } && CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.DateOnly", _context.Compilation) &&
            method.Parameters[0] is { RefKind: RefKind.None, Type: INamedTypeSymbol { Arity: 1 } span } &&
            span.TypeArguments[0].SpecialType == SpecialType.System_Char &&
            CSharpOperationSemantics.IsBoundFrameworkType(span, "System.ReadOnlySpan`1", _context.Compilation) &&
            method.Parameters[1] is { RefKind: RefKind.None } format &&
            SymbolEqualityComparer.Default.Equals(format.Type, span) &&
            method.Parameters[2] is { RefKind: RefKind.None } provider &&
            CSharpOperationSemantics.IsBoundFrameworkType(provider.Type, "System.IFormatProvider", _context.Compilation) &&
            method.Parameters[3] is { RefKind: RefKind.None } styles &&
            CSharpOperationSemantics.IsBoundFrameworkType(styles.Type, "System.Globalization.DateTimeStyles", _context.Compilation) &&
            method.Parameters[4] is { RefKind: RefKind.Out } result &&
            SymbolEqualityComparer.Default.Equals(result.Type, method.ContainingType);
    }

    // A virtual conversion can change the receiver and destination. The
    // two counts and the completion flag cannot carry a reference to either span.
    private bool IsTextConverter(IMethodSymbol method)
    {
        if (method is not { Name: "Convert", IsStatic: false, IsVirtual: true, ReturnsVoid: true, Arity: 0, Parameters.Length: 6 } ||
            method.Parameters[0] is not { RefKind: RefKind.None, Type: INamedTypeSymbol { Arity: 1 } input } ||
            method.Parameters[1] is not { RefKind: RefKind.None, Type: INamedTypeSymbol { Arity: 1 } output } ||
            !CSharpOperationSemantics.IsBoundFrameworkType(input, "System.ReadOnlySpan`1", _context.Compilation) ||
            !CSharpOperationSemantics.IsBoundFrameworkType(output, "System.Span`1", _context.Compilation) ||
            method.Parameters[2] is not { RefKind: RefKind.None, Type.SpecialType: SpecialType.System_Boolean } ||
            method.Parameters[3] is not { RefKind: RefKind.Out, Type.SpecialType: SpecialType.System_Int32 } ||
            method.Parameters[4] is not { RefKind: RefKind.Out, Type.SpecialType: SpecialType.System_Int32 } ||
            method.Parameters[5] is not { RefKind: RefKind.Out, Type.SpecialType: SpecialType.System_Boolean })
        { return false; }
        var source = input.TypeArguments[0].SpecialType;
        var destination = output.TypeArguments[0].SpecialType;
        return source == SpecialType.System_Char && destination == SpecialType.System_Byte &&
            CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Text.Encoder", _context.Compilation) ||
            source == SpecialType.System_Byte && destination == SpecialType.System_Char &&
            CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Text.Decoder", _context.Compilation);
    }

    // Enum.TryParse reads its span by value. A concrete enum or a type
    // parameter constrained to enum values cannot retain the input span.
    private bool IsEnumSpanParser(IMethodSymbol method)
    {
        if (method is not
            {
                Name: "TryParse", IsStatic: true, Arity: 1, ReturnType.SpecialType: SpecialType.System_Boolean,
                ContainingType.SpecialType: SpecialType.System_Enum, Parameters.Length: 2 or 3
            } || method.Parameters[0] is not { RefKind: RefKind.None, Type: INamedTypeSymbol { Arity: 1 } span } ||
            span.TypeArguments[0].SpecialType != SpecialType.System_Char ||
            !CSharpOperationSemantics.IsBoundFrameworkType(span, "System.ReadOnlySpan`1", _context.Compilation))
        { return false; }
        var type = method.TypeArguments[0];
        var output = method.Parameters[method.Parameters.Length - 1];
        return (type.TypeKind == TypeKind.Enum ||
                type is ITypeParameterSymbol { HasValueTypeConstraint: true } parameter &&
                parameter.ConstraintTypes.Any(static constraint => constraint.SpecialType == SpecialType.System_Enum)) &&
            (method.Parameters.Length == 2 || method.Parameters[1] is { RefKind: RefKind.None, Type.SpecialType: SpecialType.System_Boolean }) &&
            output.RefKind == RefKind.Out && SymbolEqualityComparer.Default.Equals(output.Type, type);
    }

    // The four-argument DateTimeOffset parser reads its span by value and
    // returns only a Boolean and the parsed value.
    private bool IsDateTimeOffsetParser(IMethodSymbol method)
    {
        return method is
        {
            Name: "TryParse", IsStatic: true, Arity: 0, ReturnType.SpecialType: SpecialType.System_Boolean,
            Parameters.Length: 4
        } && CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.DateTimeOffset", _context.Compilation) &&
            method.Parameters[0] is { RefKind: RefKind.None, Type: INamedTypeSymbol { Arity: 1 } span } &&
            span.TypeArguments[0].SpecialType == SpecialType.System_Char &&
            CSharpOperationSemantics.IsBoundFrameworkType(span, "System.ReadOnlySpan`1", _context.Compilation) &&
            method.Parameters[1] is { RefKind: RefKind.None } provider &&
            CSharpOperationSemantics.IsBoundFrameworkType(provider.Type, "System.IFormatProvider", _context.Compilation) &&
            method.Parameters[2] is { RefKind: RefKind.None } styles &&
            CSharpOperationSemantics.IsBoundFrameworkType(styles.Type, "System.Globalization.DateTimeStyles", _context.Compilation) &&
            method.Parameters[3] is { RefKind: RefKind.Out } result &&
            SymbolEqualityComparer.Default.Equals(result.Type, method.ContainingType);
    }

    // The primitive's TryParse accepts a character span by value, optional
    // formatting inputs and one output of the same primitive type.
    private bool IsSpanNumberParser(IMethodSymbol method)
    {
        if (method is not
            {
                Name: "TryParse", IsStatic: true, Arity: 0, ReturnType.SpecialType: SpecialType.System_Boolean,
                Parameters.Length: >= 2 and <= 4
            } || !IsNumber(method.ContainingType.SpecialType) ||
            method.Parameters[0] is not { RefKind: RefKind.None, Type: INamedTypeSymbol { Arity: 1 } span } ||
            span.TypeArguments[0].SpecialType != SpecialType.System_Char ||
            !CSharpOperationSemantics.IsBoundFrameworkType(span, "System.ReadOnlySpan`1", _context.Compilation))
        { return false; }
        var output = method.Parameters[method.Parameters.Length - 1];
        return output.RefKind == RefKind.Out && SymbolEqualityComparer.Default.Equals(output.Type, method.ContainingType) &&
            (method.Parameters.Length == 2 ||
             method.Parameters[method.Parameters.Length - 2] is { RefKind: RefKind.None } provider &&
             CSharpOperationSemantics.IsBoundFrameworkType(provider.Type, "System.IFormatProvider", _context.Compilation) &&
             (method.Parameters.Length == 3 || method.Parameters[1].RefKind == RefKind.None &&
              CSharpOperationSemantics.IsBoundFrameworkType(method.Parameters[1].Type, "System.Globalization.NumberStyles", _context.Compilation)));
    }

    private static bool IsNumber(SpecialType type)
    {
        return type is SpecialType.System_SByte or SpecialType.System_Byte or
            SpecialType.System_Int16 or SpecialType.System_UInt16 or
            SpecialType.System_Int32 or SpecialType.System_UInt32 or
            SpecialType.System_Int64 or SpecialType.System_UInt64 or
            SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal;
    }

    // The readonly timestamp may write to the destination and report a count.
    // A custom provider can run user code, so the call still has unknown effects.
    private bool IsTimestampFormat(IMethodSymbol method)
    {
        return method is
        {
            Name: "TryFormat", IsStatic: false, IsReadOnly: true, Arity: 0,
            ReturnType.SpecialType: SpecialType.System_Boolean, Parameters.Length: 4
        } && (CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.DateTime", _context.Compilation) ||
            CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.DateTimeOffset", _context.Compilation)) &&
            method.Parameters[0] is { RefKind: RefKind.None, Type: INamedTypeSymbol { Arity: 1 } span } &&
            span.TypeArguments[0].SpecialType is SpecialType.System_Char or SpecialType.System_Byte &&
            CSharpOperationSemantics.IsBoundFrameworkType(span, "System.Span`1", _context.Compilation) &&
            method.Parameters[1] is { RefKind: RefKind.Out, Type.SpecialType: SpecialType.System_Int32 } &&
            method.Parameters[2] is { RefKind: RefKind.None, Type: INamedTypeSymbol { Arity: 1 } format } &&
            format.TypeArguments[0].SpecialType == SpecialType.System_Char &&
            CSharpOperationSemantics.IsBoundFrameworkType(format, "System.ReadOnlySpan`1", _context.Compilation) &&
            method.Parameters[3] is { RefKind: RefKind.None } provider &&
            CSharpOperationSemantics.IsBoundFrameworkType(provider.Type, "System.IFormatProvider", _context.Compilation);
    }

    private bool IsSequenceReaderPeek(IMethodSymbol method)
    {
        return method is
        {
            Name: "TryPeek", Arity: 0, ReturnType.SpecialType: SpecialType.System_Boolean,
            ContainingType.Arity: 1, Parameters.Length: 1
        } && method.ContainingType.TypeArguments[0].SpecialType == SpecialType.System_Byte &&
            CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Buffers.SequenceReader`1", _context.Compilation) &&
            method.Parameters[0] is { RefKind: RefKind.Out, Type.SpecialType: SpecialType.System_Byte };
    }

    // The endian readers take the writable cursor and one signed output.
    // Both may change before either exit, including inside a handler.
    private bool IsSequenceReaderCall(IMethodSymbol method)
    {
        return method is
        {
            Name: "TryReadBigEndian" or "TryReadLittleEndian", IsStatic: true, Arity: 0,
            ReturnType.SpecialType: SpecialType.System_Boolean, Parameters.Length: 2
        } && method.Parameters[0] is { RefKind: RefKind.Ref, Type: INamedTypeSymbol { Arity: 1 } reader } &&
            reader.TypeArguments[0].SpecialType == SpecialType.System_Byte &&
            CSharpOperationSemantics.IsBoundFrameworkType(reader, "System.Buffers.SequenceReader`1", _context.Compilation) &&
            CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Buffers.SequenceReaderExtensions", _context.Compilation) &&
            method.Parameters[1] is
            {
                RefKind: RefKind.Out,
                Type.SpecialType: SpecialType.System_Int16 or SpecialType.System_Int32 or SpecialType.System_Int64
            };
    }

    // The decoder may write through its byte span. The output count and
    // Boolean return cannot retain either the input or the destination.
    private bool IsBase64Conversion(IMethodSymbol method)
    {
        return method is
        {
            IsStatic: true, Arity: 0, ReturnType.SpecialType: SpecialType.System_Boolean, Parameters.Length: 3
        } && CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Convert", _context.Compilation) &&
            method.Parameters[0] is { RefKind: RefKind.None } input &&
            (method.Name == "TryFromBase64String" && input.Type.SpecialType == SpecialType.System_String ||
             method.Name == "TryFromBase64Chars" && input.Type is INamedTypeSymbol { Arity: 1 } chars &&
             chars.TypeArguments[0].SpecialType == SpecialType.System_Char &&
             CSharpOperationSemantics.IsBoundFrameworkType(chars, "System.ReadOnlySpan`1", _context.Compilation)) &&
            method.Parameters[1] is { RefKind: RefKind.None, Type: INamedTypeSymbol { Arity: 1 } bytes } &&
            bytes.TypeArguments[0].SpecialType == SpecialType.System_Byte &&
            CSharpOperationSemantics.IsBoundFrameworkType(bytes, "System.Span`1", _context.Compilation) &&
            method.Parameters[2] is { RefKind: RefKind.Out, Type.SpecialType: SpecialType.System_Int32 };
    }

    // The input is an unmanaged value, passed by reference. The write can
    // affect the bytes behind the span, but no reference escapes in a result.
    private bool IsMemoryWrite(IMethodSymbol method)
    {
        return method is
        {
            IsStatic: true, Arity: 1, Parameters.Length: 2
        } && method is ({ Name: "Write", ReturnsVoid: true } or { Name: "TryWrite", ReturnType.SpecialType: SpecialType.System_Boolean }) &&
            CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Runtime.InteropServices.MemoryMarshal", _context.Compilation) &&
            method.Parameters[0] is { RefKind: RefKind.None, Type: INamedTypeSymbol { Arity: 1 } span } &&
            span.TypeArguments[0].SpecialType == SpecialType.System_Byte &&
            CSharpOperationSemantics.IsBoundFrameworkType(span, "System.Span`1", _context.Compilation) &&
            method.Parameters[1] is { RefKind: RefKind.In or RefKind.Ref, Type: { IsUnmanagedType: true, IsRefLikeType: false } value } &&
            value is not ITypeParameterSymbol { AllowsRefLikeType: true } &&
            SymbolEqualityComparer.Default.Equals(value, method.TypeArguments[0]);
    }

    // Encoding extensions take the sequence by readonly reference after the
    // encoding. A span or writer destination may be modified on either exit.
    private bool IsSequenceEncodingCall(IMethodSymbol method)
    {
        return method is { IsStatic: true, Arity: 0, Name: "GetString" or "GetBytes" or "GetChars", Parameters.Length: 2 or 3 } &&
            method.Parameters[0] is { RefKind: RefKind.None } encoding &&
            method.Parameters[1] is { RefKind: RefKind.In, Type: INamedTypeSymbol { Arity: 1 } sequence } &&
            sequence.TypeArguments[0].SpecialType is SpecialType.System_Byte or SpecialType.System_Char &&
            CSharpOperationSemantics.IsFrameworkEncodingExtensions(method.ContainingType) &&
            CSharpOperationSemantics.IsBoundFrameworkType(encoding.Type, "System.Text.Encoding", _context.Compilation) &&
            CSharpOperationSemantics.IsBoundFrameworkType(sequence, "System.Buffers.ReadOnlySequence`1", _context.Compilation) &&
            (method.Parameters.Length == 2 ||
                method.Parameters[2] is { RefKind: RefKind.None, Type: INamedTypeSymbol destination } &&
                (CSharpOperationSemantics.IsBoundFrameworkType(destination, "System.Span`1", _context.Compilation) ||
                    CSharpOperationSemantics.IsBoundFrameworkType(destination, "System.Buffers.IBufferWriter`1", _context.Compilation)));
    }

    // The decoder writes through its byte span and reports the source
    // and destination counts separately on return.
    private bool IsHexDecoder(IMethodSymbol method)
    {
        return method is { Name: "FromHexString", IsStatic: true, Arity: 0, Parameters.Length: 4 } &&
            CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Convert", _context.Compilation) &&
            CSharpOperationSemantics.IsBoundFrameworkType(method.ReturnType, "System.Buffers.OperationStatus", _context.Compilation) &&
            method.Parameters[0] is { RefKind: RefKind.None, Type: INamedTypeSymbol { Arity: 1 } source } &&
            source.TypeArguments[0].SpecialType is SpecialType.System_Byte or SpecialType.System_Char &&
            CSharpOperationSemantics.IsBoundFrameworkType(source, "System.ReadOnlySpan`1", _context.Compilation) &&
            method.Parameters[1] is { RefKind: RefKind.None, Type: INamedTypeSymbol { Arity: 1 } bytes } &&
            bytes.TypeArguments[0].SpecialType == SpecialType.System_Byte &&
            CSharpOperationSemantics.IsBoundFrameworkType(bytes, "System.Span`1", _context.Compilation) &&
            method.Parameters[2] is { RefKind: RefKind.Out, Type.SpecialType: SpecialType.System_Int32 } &&
            method.Parameters[3] is { RefKind: RefKind.Out, Type.SpecialType: SpecialType.System_Int32 };
    }

    private bool IsReadOnlySequenceCall(IMethodSymbol method)
    {
        return method is { IsStatic: true, Arity: 1, Parameters.Length: >= 1 } &&
            method.Parameters[0] is { RefKind: RefKind.In, Type: INamedTypeSymbol { Arity: 1 } sequence } &&
            CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Buffers.BuffersExtensions", _context.Compilation) &&
            CSharpOperationSemantics.IsBoundFrameworkType(sequence, "System.Buffers.ReadOnlySequence`1", _context.Compilation) &&
            (method is { Name: "ToArray", Parameters.Length: 1, ReturnType: IArrayTypeSymbol } ||
                method is { Name: "PositionOf", Parameters.Length: 2 } &&
                method.Parameters[1] is { RefKind: RefKind.None, Type.IsRefLikeType: false } ||
                method is { Name: "CopyTo", ReturnsVoid: true, Parameters.Length: 2 } &&
                method.Parameters[1] is { RefKind: RefKind.None, Type: INamedTypeSymbol span } &&
                CSharpOperationSemantics.IsBoundFrameworkType(span, "System.Span`1", _context.Compilation));
    }

    // Both spans are passed by value. The instance overloads may advance
    // the encoder, so their receiver is also an output on either exit.
    private bool IsBrotliEncoderCall(IMethodSymbol method)
    {
        return method is { Name: "TryCompress" or "Compress" or "Flush", Arity: 0 } &&
            CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.IO.Compression.BrotliEncoder", _context.Compilation) &&
            method.Parameters.All(p => p is { RefKind: RefKind.Out, Type.SpecialType: SpecialType.System_Int32 } ||
                p.RefKind == RefKind.None && (p.Type.SpecialType is SpecialType.System_Boolean or SpecialType.System_Int32 ||
                    p.Type is INamedTypeSymbol { Arity: 1 } span &&
                    span.TypeArguments[0].SpecialType == SpecialType.System_Byte &&
                    (CSharpOperationSemantics.IsBoundFrameworkType(span, "System.Span`1", _context.Compilation) ||
                        CSharpOperationSemantics.IsBoundFrameworkType(span, "System.ReadOnlySpan`1", _context.Compilation))));
    }

    // The codec may write to a destination span or the input buffer itself.
    // Its counts are ordinary out variables, including on partial progress.
    private bool IsBase64Codec(IMethodSymbol method)
    {
        return method is { IsStatic: true, Arity: 0 } &&
            (CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Buffers.Text.Base64", _context.Compilation) ||
                CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Buffers.Text.Base64Url", _context.Compilation)) &&
            method.Parameters.Any(static p => p.RefKind == RefKind.Out) &&
            method.Parameters.All(p => p is { RefKind: RefKind.Out, Type.SpecialType: SpecialType.System_Int32 } ||
                p.RefKind == RefKind.None && (p.Type.SpecialType is SpecialType.System_Boolean or SpecialType.System_Int32 ||
                    p.Type is INamedTypeSymbol { Arity: 1 } span &&
                    span.TypeArguments[0].SpecialType is SpecialType.System_Byte or SpecialType.System_Char &&
                    (CSharpOperationSemantics.IsBoundFrameworkType(span, "System.Span`1", _context.Compilation) ||
                        CSharpOperationSemantics.IsBoundFrameworkType(span, "System.ReadOnlySpan`1", _context.Compilation))));
    }

    // The formatter can write through the span but cannot retain it in
    // either the Boolean return or the integer byte count.
    private bool IsUtf8Formatter(IMethodSymbol method)
    {
        return method is
        {
            Name: "TryFormat", IsStatic: true, Arity: 0, ReturnType.SpecialType: SpecialType.System_Boolean,
            Parameters.Length: 4
        } && method.Parameters[0] is { RefKind: RefKind.None, Type.IsRefLikeType: false } &&
            method.Parameters[1] is { RefKind: RefKind.None, Type: INamedTypeSymbol { Arity: 1 } span } &&
            span.TypeArguments[0].SpecialType == SpecialType.System_Byte &&
            method.Parameters[2] is { RefKind: RefKind.Out, Type.SpecialType: SpecialType.System_Int32 } &&
            method.Parameters[3] is { RefKind: RefKind.None } format &&
            CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Buffers.Text.Utf8Formatter", _context.Compilation) &&
            CSharpOperationSemantics.IsBoundFrameworkType(span, "System.Span`1", _context.Compilation) &&
            CSharpOperationSemantics.IsBoundFrameworkType(format.Type, "System.Buffers.StandardFormat", _context.Compilation);
    }

    // The numeric parser reads a byte span by value and can return only a
    // Boolean, a number and a count. Neither output can retain the span.
    private bool IsUtf8NumberParser(IMethodSymbol method)
    {
        return method is
        {
            Name: "TryParse", IsStatic: true, Arity: 0, ReturnType.SpecialType: SpecialType.System_Boolean,
            Parameters.Length: 4
        } && method.Parameters[0] is { RefKind: RefKind.None, Type: INamedTypeSymbol { Arity: 1 } span } &&
            span.TypeArguments[0].SpecialType == SpecialType.System_Byte &&
            method.Parameters[1].RefKind == RefKind.Out && IsNumber(method.Parameters[1].Type.SpecialType) &&
            method.Parameters[2] is { RefKind: RefKind.Out, Type.SpecialType: SpecialType.System_Int32 } &&
            method.Parameters[3] is { RefKind: RefKind.None, Type.SpecialType: SpecialType.System_Char } &&
            CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Buffers.Text.Utf8Parser", _context.Compilation) &&
            CSharpOperationSemantics.IsBoundFrameworkType(span, "System.ReadOnlySpan`1", _context.Compilation);
    }

    // The span is a by-value input to this reader. It cannot escape through
    // the Boolean return or the integer output. Keep the same unknown effects
    // and invalidate the output before either exit, including inside a handler.
    private bool IsBinaryPrimitiveRead(IMethodSymbol method)
    {
        return method is
        {
            Name: "TryReadInt32BigEndian" or "TryReadInt32LittleEndian",
            IsStatic: true, Arity: 0, ReturnType.SpecialType: SpecialType.System_Boolean,
            Parameters.Length: 2
        } && method.Parameters[0] is { RefKind: RefKind.None, Type: INamedTypeSymbol { Arity: 1 } span } &&
            span.TypeArguments[0].SpecialType == SpecialType.System_Byte &&
            method.Parameters[1] is { RefKind: RefKind.Out, Type.SpecialType: SpecialType.System_Int32 } &&
            CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Buffers.Binary.BinaryPrimitives", _context.Compilation) &&
            CSharpOperationSemantics.IsBoundFrameworkType(span, "System.ReadOnlySpan`1", _context.Compilation);
    }

    // A constructor body whose `this` is only an unobserved receiver: every
    // use reads or writes one of its fields, calls object's constructor, or
    // chains with `: this(...)` or `: base(...)` to a constructor that does
    // the same. An implicitly declared class constructor runs initializers,
    // which cannot read `this`, then its base class's constructor.
    internal static bool KeepsConstructedReceiver(IOperation body, Compilation? compilation, int depth, CancellationToken cancellationToken)
    {
        body = RepositoryParameterGuard.NotNull(body, nameof(body));
        return body.Descendants().OfType<IInstanceReferenceOperation>().All(receiver =>
            receiver.Parent is IFieldReferenceOperation field && field.Instance == receiver ||
            // A get-only auto-property names its backing field, as an
            // auto-property of a mutable modeled struct does.
            receiver.Parent is IPropertyReferenceOperation property && property.Instance == receiver &&
                (CSharpOperationSemantics.GetOnlyAutoPropertyField(property.Property) != null ||
                    CSharpOperationSemantics.StructAutoPropertyField(property.Property) != null) ||
            CSharpOperationSemantics.IsObjectConstructorCall(receiver.Parent) ||
            receiver.Parent is IInvocationOperation chained && chained.Instance == receiver &&
                (SymbolEqualityComparer.Default.Equals(chained.TargetMethod.ContainingType, receiver.Type) ||
                    CSharpOperationSemantics.IsSourceBaseConstructorCall(chained.TargetMethod, receiver.Type as INamedTypeSymbol)) &&
                Chained(chained.TargetMethod, depth));

        bool Chained(IMethodSymbol target, int level)
        {
            if (target.MethodKind != MethodKind.Constructor || level >= 16)
            { return false; }
            if (target.IsImplicitlyDeclared && target.ContainingType.TypeKind == TypeKind.Class)
            {
                return CSharpOperationSemantics.TryImplicitBaseConstructor(target.ContainingType, cancellationToken, out var implicitBase) &&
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

    // The body a dispatched call runs when the program text fixes it: a base
    // call, a sealed override or a member of a sealed type, or a receiver
    // whose static type is sealed, whose runtime type is then exactly that
    // type (its final override along the base types). Null for any other
    // virtual, abstract or interface member, and for a nonvirtual one, which
    // needs no resolution.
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
        // The receiver's own chain reaches the declaring type, so an override or the method itself is found.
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

    // `left + right` with an operator declared in source calls it like a
    // static method of its parameters, left to right.
    private TotalBodyValue? InlineSourceOperator(IOperation operation, IMethodSymbol method, ImmutableArray<IOperation> operands,
        IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.RequireInitialized(operands.IsDefault, nameof(operands), "Array must be initialized.");
        // No claim checks a precondition at a compound assignment.
        if (_preserveSourceCall != null ||
            operation is ICompoundAssignmentOperation && _calls?.HasNoPreconditions(_context, method) != true)
        { return null; }
        return InlineSourceMember(operation, method, null, [], block, depth, operands: operands);
    }

    // `new C(arguments)` evaluates the arguments, allocates the object and
    // runs instance initializers, the constructor body, then object initializers.
    // A body CFG does not contain the separate field/property initializers.
    // A class with source base classes runs its own initializers before the
    // base constructor, which the body graph calls first. Any other declared
    // class constructor runs as an unknown call after its preconditions. So
    // does a declared constructor of a struct whose fields the IR does not
    // model, and the struct it builds is an unknown value.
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
        var directConstructor = CSharpOperationSemantics.IsDirectObjectConstructor(constructor, true, _cancellationToken);
        var opaqueStruct = _expressions.AllowOpaqueCalls && !constructor.IsImplicitlyDeclared &&
            CSharpOperationSemantics.IsUnmodeledStructConstruction(creation);
        var unknownInitializerConstructor = _expressions.AllowOpaqueCalls && !constructor.IsImplicitlyDeclared &&
            _calls != null && (creation.Initializer?.Initializers ?? []).IsEmpty &&
            (constructor.ContainingType.TypeKind == TypeKind.Struct ||
                constructor.ContainingType.TypeKind == TypeKind.Class && HasNoUncheckedBeforeFieldInitBase(constructor.ContainingType)) &&
            !_calls.HasNoTypeInitialization(constructor.ContainingType) &&
            _calls.MayRunUnknownInitializer(constructor.ContainingType);
        var canCallOpaque = _expressions.AllowOpaqueCalls && !constructor.IsImplicitlyDeclared &&
            (constructor.ContainingType.TypeKind == TypeKind.Class || opaqueStruct || unknownInitializerConstructor);
        var opaqueConstructor = false;
        if (!directConstructor && !canCallOpaque || opaqueStruct && !(creation.Initializer?.Initializers ?? []).IsEmpty)
        { return null; }
        foreach (var initializer in creation.Initializer?.Initializers ?? [])
        {
            SpendRegion();
            if (initializer is not ISimpleAssignmentOperation
                {
                    IsRef: false, Target: IFieldReferenceOperation
                    { Field.IsStatic: false, Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver } }
                })
            { return null; }
        }
        // An unmodeled struct or an unverified explicit-.cctor construction has
        // no pre-allocated fields to initialize before the opaque call runs.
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
            // A declared constructor whose class's instance initializers
            // cannot be separated from its body or lowered in place runs as an
            // unknown call with its initializers.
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
            // CLR zero initialization precedes source initializers and constructor
            // execution. Materialize each certified slot with its scoped field ID.
            if (initializeDefaults && creation.Type is INamedTypeSymbol owner)
            {
                StoreConstructionDefaults(owner, created, creation, current);
            }
            // An object of a class with source base classes starts with every
            // field of every class zeroed too. A field whose storage is not
            // modeled is left unknown, which covers its zero.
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
            // An initializer cannot read `this`, so the object is still unseen.
            return StoreConstructionInitializers(initializers, created, current, depth, fresh: true);
        }
        TotalBodyValue Complete(IrBlockId current)
        {
            RepositoryParameterGuard.ThrowIfInvalid(current.IsDefault, nameof(current));
            foreach (var initializer in creation.Initializer?.Initializers ?? [])
            {
                SpendRegion();
                var assignment = (ISimpleAssignmentOperation)initializer;
                var field = (IFieldReferenceOperation)assignment.Target;
                var lowered = _expressions.LowerBodyValue(assignment.Value, current, depth + 1);
                if (!lowered.Classification.IsExact ||
                    !_expressions.StoreInitializer(field.Field, created!, assignment.Value, lowered.Value, lowered.Continuation))
                { throw new RegionIncompleteException(); }
                current = lowered.Continuation;
            }
            return new(created!, current, FrontendSubsetClassification.Exact);
        }
        if (constructor.IsImplicitlyDeclared)
        {
            if (!creation.Arguments.IsEmpty || _calls == null || !_calls.HasNoTypeInitialization(constructor.ContainingType))
            { return null; }
            if (constructor.ContainingType.BaseType?.SpecialType == SpecialType.System_Object)
            {
                if (_expressions.AllowOpaqueCalls && creation.Initializer == null &&
                    !CanLowerConstructionInitializers(initializers, creation.Type!, depth))
                { return null; }
                block = Allocate(block);
                return Complete(block);
            }
            // The implicit constructor of a class with a source base class runs
            // this class's initializers, then the base class's constructor.
            var baseInitializers = ImmutableArray<(IFieldSymbol Field, IOperation Value)>.Empty;
            if (!CSharpOperationSemantics.TryImplicitBaseConstructor(constructor.ContainingType, _cancellationToken, out var baseConstructor) ||
                baseConstructor == null ||
                !baseConstructor.IsImplicitlyDeclared && !TryDeclaredBaseInitializers(baseConstructor, out baseInitializers))
            { return null; }
            if (!baseConstructor.IsImplicitlyDeclared && _expressions.AllowOpaqueCalls && creation.Initializer == null &&
                _calls.HasNoPreconditions(_context, baseConstructor) &&
                (!CanLowerConstructionInitializers(initializers, creation.Type!, depth) ||
                 !CanLowerConstructionInitializers(baseInitializers, creation.Type!, depth)))
            { return null; }
            var based = baseConstructor.IsImplicitlyDeclared
                ? InlineImplicitConstruction(creation, baseConstructor.ContainingType, () => created, block, depth, fresh: true, allocate: Allocate, derivedInitializers: initializers)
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
            // The constructor abstained before allocating; its value is unknown.
            var unknown = _context.Temporary(_context.Type(creation.Type));
            _builder.Havoc(body.Continuation, _context.Site(creation), IrHavocKind.Variables, IrHavocOrigin.Approximation, unknown);
            created = _context.Factory.Variable(unknown);
        }
        return body.Classification.IsExact ? Complete(body.Continuation) : new(created, body.Continuation, body.Classification);
    }

    // Fallback for constructors that the exact/source-frame path does not lower:
    // 1. Metadata class or non-ref-like struct constructors taking `in` or
    //    `ref readonly` arguments outside protected regions.
    // 2. Declared source struct constructors (including record structs, primary
    //    constructors, generic structs, safe ref structs, `in`/`params` structs,
    //    and modeled structs whose body did not inline) and declared source
    //    class constructors (including nested types inside the caller's own
    //    enclosing type chain) that carry no preconditions.
    private TotalBodyValue? LowerOpaqueConstructionFallback(IObjectCreationOperation creation, IMethodSymbol constructor,
        IrBlockId block, int depth)
    {
        if (!_expressions.AllowOpaqueCalls || creation.Initializer is { Initializers.IsEmpty: false } ||
            creation.Type is not INamedTypeSymbol type)
        { return null; }
        if (constructor.DeclaringSyntaxReferences.IsEmpty)
        {
            if (!type.DeclaringSyntaxReferences.IsEmpty || type.IsRefLikeType ||
                type.TypeKind == TypeKind.Struct && !CSharpOperationSemantics.IsOpaqueStructCreation(creation) ||
                !OutsideProtectedRegions() || _expressions.MetadataCallee?.Invoke(constructor) != null ||
                !constructor.Parameters.Any(static parameter => parameter.RefKind is RefKind.In or RefKind.RefReadOnlyParameter) ||
                constructor.Parameters.Any(static parameter =>
                    parameter.RefKind is not (RefKind.None or RefKind.In or RefKind.RefReadOnlyParameter) ||
                    !CSharpOperationSemantics.IsValueDomain(parameter.Type)))
            { return null; }
            return ReadOnlyArguments(creation.Arguments, null, [], allowRefReadOnly: true) is { } metadataReadOnly
                ? _expressions.LowerOpaqueConstruction(creation, block, depth, allowSource: false, readOnly: metadataReadOnly)
                : null;
        }
        if (_calls == null || constructor.IsImplicitlyDeclared || type.DeclaringSyntaxReferences.IsEmpty ||
            type.TypeKind is not (TypeKind.Struct or TypeKind.Class) ||
            type.TypeKind == TypeKind.Struct &&
                (!CSharpOperationSemantics.IsOpaqueDomain(type) || type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T) ||
            !SymbolEqualityComparer.Default.Equals(constructor.ContainingAssembly, _context.Target.ContainingAssembly) ||
            constructor.DeclaringSyntaxReferences.Length != 1 ||
            !HasAdmittedConstructionTypeInitialization(type))
        { return null; }
        var hasIn = false;
        foreach (var parameter in constructor.Parameters)
        {
            if (!CSharpOperationSemantics.IsValueDomain(parameter.Type) ||
                parameter.RefKind != RefKind.None && (parameter.RefKind != RefKind.In || type.IsRefLikeType))
            { return null; }
            hasIn |= parameter.RefKind == RefKind.In;
        }
        ImmutableArray<(int Ordinal, IrVarId? Local)> readOnly = default;
        if (hasIn)
        {
            if (!OutsideProtectedRegions() || ReadOnlyArguments(creation.Arguments, null, []) is not { } admitted)
            { return null; }
            readOnly = admitted;
        }
        if (!_calls.HasNoPreconditions(_context, constructor))
        { return null; }
        return _expressions.LowerOpaqueConstruction(creation, block, depth, allowSource: true, readOnly: readOnly);
    }

    // The conditions `new T()` meets to run a declared constructor of a class as
    // an unknown call. An implicit constructor stays refused.
    private bool AdmitsSourceCollectionConstruction(IMethodSymbol constructor)
    {
        return _preserveSourceCall == null && _calls != null && !constructor.IsImplicitlyDeclared &&
            SymbolEqualityComparer.Default.Equals(constructor.ContainingAssembly, _context.Target.ContainingAssembly) &&
            constructor.DeclaringSyntaxReferences.Length == 1 &&
            HasAdmittedConstructionTypeInitialization(constructor.ContainingType) &&
            _calls.HasNoPreconditions(_context, constructor);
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

    // Whether constructing `constructedType` runs no type initializer beyond
    // what the caller's own entry classification already covers: walking up from
    // `constructedType` reaches the caller's containing type (or one of its
    // enclosing types, matched as constructed symbols) with no static
    // constructor declared on any type strictly below that point.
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

    // Whether constructing `type` cannot silently reach an unverified
    // beforefieldinit source base class initializer.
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
    // `: this(arguments)` evaluates its arguments, then runs the other
    // constructor on the object under construction: its instance
    // initializers, unless it chains on, and its body. The object was
    // allocated and zeroed when the outermost constructor was entered. The
    // implicit parameterless constructor of a struct only zeroes it.
    //
    // `: base(arguments)`, written or implicit, to a source base class runs
    // the same way: C# has already run this class's initializers, then
    // evaluates the arguments and runs the base constructor on the object:
    // the base class's initializers, its own base constructor, then its
    // body. This constructor's body follows. The object's runtime type may
    // be a more derived class, whose override a virtual call on `this`
    // would run, so a base constructor that makes one is refused.
    private TotalBodyValue? InlineChainedConstruction(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var constructor = invocation.TargetMethod;
        // Without a receiver there is no object for the chained constructor to build.
        var receiver = _preserveSourceCall == null ? _context.ReceiverValue() : null;
        var baseChain = !SymbolEqualityComparer.Default.Equals(constructor.ContainingType, _context.Target.ContainingType);
        if (constructor.IsImplicitlyDeclared)
        {
            if (CSharpOperationSemantics.IsModeledStruct(constructor.ContainingType))
            {
                return receiver != null && invocation.Arguments.IsEmpty
                    ? new(_context.Factory.Boolean(false), block, FrontendSubsetClassification.Exact) : null;
            }
            return receiver != null && baseChain && invocation.Arguments.IsEmpty && constructor.ContainingType.TypeKind == TypeKind.Class
                ? InlineImplicitConstruction(invocation, constructor.ContainingType, () => receiver, block, depth, _expressions.FreshReceiver)
                : null;
        }
        if (receiver == null || !CSharpOperationSemantics.IsDirectObjectConstructor(constructor, true, _cancellationToken) ||
            baseChain && CSharpOperationSemantics.ConstructorDispatchesOnThis(constructor, _context.Compilation, _cancellationToken) ||
            !TryConstructionInitializers(constructor, out var initializers))
        { return null; }
        var fresh = _expressions.FreshReceiver;
        return InlineSourceMember(invocation, constructor, null, invocation.Arguments, block, depth,
            prelude: current => StoreConstructionInitializers(initializers, receiver, current, depth, fresh),
            constructedReceiver: () => receiver);
    }

    // An implicitly declared class constructor runs its class's instance
    // initializers on the object, then its base class's parameterless
    // constructor, down to object's, which does nothing. Every implicit
    // level is checked before any of them emits a store.
    private TotalBodyValue? InlineImplicitConstruction(IOperation site, INamedTypeSymbol type, Func<IrTerm?> constructedReceiver,
        IrBlockId block, int depth, bool fresh, Func<IrBlockId, IrBlockId>? allocate = null,
        ImmutableArray<(IFieldSymbol Field, IOperation Value)> derivedInitializers = default)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var levels = ImmutableArray.CreateBuilder<ImmutableArray<(IFieldSymbol Field, IOperation Value)>>();
        IMethodSymbol? declaredBase = null;
        for (var current = type; ;)
        {
            SpendRegion();
            if (levels.Count >= 16 || _calls == null || !_calls.HasNoTypeInitialization(current) ||
                current.InstanceConstructors.FirstOrDefault(static candidate => candidate.IsImplicitlyDeclared && candidate.Parameters.IsEmpty) is not { } implicitConstructor ||
                !TryConstructionInitializers(implicitConstructor, out var initializers) ||
                !CSharpOperationSemantics.TryImplicitBaseConstructor(current, _cancellationToken, out var next))
            { return null; }
            levels.Add(initializers);
            if (next == null)
            { break; }
            if (!next.IsImplicitlyDeclared)
            {
                declaredBase = next;
                break;
            }
            current = next.ContainingType;
        }
        var baseInitializers = ImmutableArray<(IFieldSymbol Field, IOperation Value)>.Empty;
        if (declaredBase != null && !TryDeclaredBaseInitializers(declaredBase, out baseInitializers))
        { return null; }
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
            prelude: Initialize, constructedReceiver: constructedReceiver);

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

    // A declared base class constructor the lowerer runs on an object of a
    // derived class, and the initializers it runs first.
    private bool TryDeclaredBaseInitializers(IMethodSymbol constructor, out ImmutableArray<(IFieldSymbol Field, IOperation Value)> initializers)
    {
        initializers = [];
        return CSharpOperationSemantics.IsDirectObjectConstructor(constructor, true, _cancellationToken) &&
            !CSharpOperationSemantics.ConstructorDispatchesOnThis(constructor, _context.Compilation, _cancellationToken) &&
            TryConstructionInitializers(constructor, out initializers);
    }

    // Checks whether instance initializers can all be lowered and stored into
    // the object without mutating the caller's builder. Used only when an
    // opaque construction fallback is available.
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
                DelegateBinding = calls.CanBindDelegate
            };
            var receiver = _context.Factory.Variable(_context.Temporary(_context.Type(receiverType)));
            _ = StoreConstructionInitializers(initializers, receiver, entry, depth, fresh: true);
            return true;
        }
        catch (RegionIncompleteException)
        { return false; }
    }

    // Construction and constructor chaining already execute the callee's
    // initializers in the caller. A directly analyzed constructor has no
    // such caller, so run them on its input receiver before the CFG.
    private IrBlockId LowerRootConstructionInitializers(IrBlockId entry, IOperation body)
    {
        RepositoryParameterGuard.ThrowIfInvalid(entry.IsDefault, nameof(entry));
        body = RepositoryParameterGuard.NotNull(body, nameof(body));
        var target = _context.Target;
        if (target.MethodKind != MethodKind.Constructor || !IsRootBody())
        { return entry; }
        // The graph already includes the base call. When the derived type
        // has no initializers, even a partial type needs no separate inventory.
        if (!TryConstructionInitializers(target, out var initializers, allowSourceBase: true))
        { throw new RegionIncompleteException(detail: "field initializer inventory"); }
        if (initializers.IsEmpty)
        { return entry; }
        if (_context.ReceiverValue() is not { } receiver)
        { throw new RegionIncompleteException(detail: "field initializer receiver"); }
        if (target.ContainingType.TypeKind == TypeKind.Struct)
        { StoreConstructionDefaults(target.ContainingType, receiver, body, entry); }
        return StoreConstructionInitializers(initializers, receiver, entry, 0, _expressions.FreshReceiver);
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

    // Instance initializers store into the object in declaration order. They
    // cannot read `this`.
    private IrBlockId StoreConstructionInitializers(ImmutableArray<(IFieldSymbol Field, IOperation Value)> initializers, IrTerm receiver,
        IrBlockId current, int depth, bool fresh)
    {
        RepositoryParameterGuard.ThrowIfInvalid(current.IsDefault, nameof(current));
        receiver = RepositoryParameterGuard.NotNull(receiver, nameof(receiver));
        foreach (var (field, initializer) in initializers)
        {
            SpendRegion();
            _constructionInitializers++;
            TotalBodyValue lowered;
            try
            { lowered = _expressions.LowerBodyValue(initializer, current, depth + 1); }
            finally
            { _constructionInitializers--; }
            if (!lowered.Classification.IsExact ||
                !_expressions.StoreInitializer(field, receiver, initializer, lowered.Value, lowered.Continuation, fresh: fresh))
            {
                throw new RegionIncompleteException(detail: lowered.Classification.IsExact
                    ? "field initializer store" : "field initializer " + lowered.Classification.Abstention);
            }
            current = lowered.Continuation;
        }
        return current;
    }

    private bool TryConstructionInitializers(IMethodSymbol constructor, out ImmutableArray<(IFieldSymbol Field, IOperation Value)> initializers,
        bool allowSourceBase = false)
    {
        initializers = [];
        if (CSharpOperationSemantics.IsPlainConstructor(constructor, _cancellationToken, allowSourceBase) ||
            CSharpOperationSemantics.ChainsToThis(constructor, _cancellationToken) ||
            !CSharpOperationSemantics.IsDirectObjectConstructor(constructor, true, _cancellationToken))
        { return true; }
        var type = constructor.ContainingType;
        if (_calls is not { } calls || _context.Compilation is not { } compilation || type.IsGenericType ||
            type.DeclaringSyntaxReferences.Length != 1 ||
            type.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken) is not Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax declaration)
        { return false; }
        var model = CompilationModelProvider.GetSemanticModel(compilation, declaration.SyntaxTree);
        return TryConsumeConstructionInitializerValues(type, Harvest(), _cancellationToken, out initializers);

        IEnumerable<(bool IsField, IOperation? Operation, IPropertySymbol? Property)> Harvest()
        {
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
                else if (member is Microsoft.CodeAnalysis.CSharp.Syntax.EventFieldDeclarationSyntax)
                { throw new ConstructionInitializerHarvestRejectedException(); }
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

    // Consume one compiler candidate at a time, validating before MoveNext can
    // spend on or query another declaration. Publish only the complete inventory.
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

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1032", Justification = "Private initializer-harvest control flow.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1064", Justification = "Private harvest rejection is caught by the atomic initializer consumer.")]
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
    // A static whose type's initialization ran to completion at analysis
    // time holds the value it left, when that initialization never runs the
    // callable being lowered: the callable, and everything it calls, then
    // reaches the static only after the initialization has finished. A
    // callable the initialization does run may see the static before it is
    // set.
    private InitializedValue? InitializedStaticValue(IFieldSymbol field)
    {
        if (_preserveSourceCall != null || _calls == null || _context.Compilation is not Microsoft.CodeAnalysis.CSharp.CSharpCompilation compilation ||
            !_calls.HasNoTypeInitialization(field.ContainingType) ||
            TypeInitialization.InitializedStatic(compilation, field, _cancellationToken) is not { } initialized ||
            _calls.Root is not { } root || initialized.Runs.Contains(root.OriginalDefinition))
        { return null; }
        return initialized.Value;
    }

    // A readonly static of a type whose initializer is admitted, holding an
    // object no code can change. The read runs that initializer, which has no
    // effect a body can observe, and then always yields the same object.
    private bool HoldsImmutableStatic(IFieldSymbol field)
    {
        return _preserveSourceCall == null && _calls != null &&
            _context.Compilation is Microsoft.CodeAnalysis.CSharp.CSharpCompilation compilation &&
            TypeInitialization.HoldsImmutableValue(compilation, field, _cancellationToken) &&
            _calls.HasNoTypeInitialization(field.ContainingType);
    }

    private TotalBodyValue? InlineSourceGetter(IPropertyReferenceOperation property, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (_preserveSourceCall != null || property.Property.GetMethod is not { } getter)
        { return null; }
        return ExactVirtualTarget(getter, property.Instance, baseCall: property.Instance?.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.BaseExpressionSyntax) is { } exact
            ? InlineSourceMember(property, exact, property.Instance, property.Arguments, block, depth, exactTarget: true)
            : InlineSourceMember(property, getter, property.Instance, property.Arguments, block, depth);
    }

    // `target[arguments] = value` evaluates the receiver, the arguments and the
    // value, then runs the setter; the expression's value is the assigned one.
    // A compound assignment or an increment runs it with the value it computed.
    private TotalBodyValue? InlineSourceSetter(IOperation store, IPropertyReferenceOperation property, IOperation assigned, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (_preserveSourceCall != null || property.Property.SetMethod is not { } setter)
        { return null; }
        return ExactVirtualTarget(setter, property.Instance, baseCall: property.Instance?.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.BaseExpressionSyntax) is { } exact
            ? InlineSourceMember(store, exact, property.Instance, property.Arguments, block, depth, assigned, exactTarget: true)
            : InlineSourceMember(store, setter, property.Instance, property.Arguments, block, depth, assigned);
    }

    private TotalBodyValue? BindSourceMember(IOperation invocation, IMethodSymbol method, IOperation? instance,
        ImmutableArray<IArgumentOperation> callArguments, IrBlockId block, int depth, IOperation? assigned,
        Func<IrBlockId, IrBlockId>? prelude, Func<IrTerm?>? constructedReceiver, ImmutableArray<IOperation> operands,
        bool exactTarget, bool opaqueConstructor, bool awaited, bool expansionFailed, bool opaqueTask = false)
    {
        // An awaited async callee runs its body; its value is the task's result.
        awaited = awaited && method.IsAsync;
        // An async callee whose task is not awaited runs detached from it.
        var detached = !awaited && method.IsAsync;
        var shared = new HashSet<int>();
        var references = ReferenceArguments(callArguments, shared, allowOpaqueStorage: _expressions.AllowOpaqueCalls);
        var protectedOutputs = references != null && !OutsideProtectedRegions();
        var readOnly = ReadOnlyArguments(callArguments, references, shared);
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
                // An inlined body cannot write a change back into a field or
                // an element. An unknown call covers one a getter makes there.
                return IsMutatingGetterOnHeapStruct(method, instance)
                    ? BindSourceMember(invocation, method, instance, callArguments, block, depth, assigned, prelude,
                        constructedReceiver, operands, exactTarget, opaqueConstructor, awaited, expansionFailed: true)
                    : null;
            }
            else
            { mutatedReceiver = UnmodeledMutatedReceiverStorage(method, instance); }
        }
        // For a readonly field on a class, a struct implementation runs
        // on a defensive copy. A reference implementation can change the
        // object, which is covered by the call's unknown heap effects.
        // A delegate type is sealed, but Invoke still calls an unknown
        // list of targets. Never bind it to a single implementation.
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
                    // The call can change a field of an unmodeled struct.
                    // Each read of that field already produces a new unknown.
                    fieldReceiver.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } &&
                    CSharpOperationSemantics.UnmodeledStructReadReceiver(fieldReceiver) != null &&
                    _context.Target.MethodKind == MethodKind.Ordinary && SymbolEqualityComparer.Default.Equals(_context.Target, _calls?.Root)));
        // An awaited ValueTask callee runs its body, and runs as an unknown call whose task is awaited as an unknown call only
        // when that fails.
        var unexpanded = writeBack == null && _expressions.AllowOpaqueCalls && _calls != null &&
            (!protectedInputs || references == null && !method.IsExtern) &&
            (expansionFailed
                ? _calls.RunsUnexpandedAfterFailure(method, invocation, _context, instance, callArguments, references != null, readOnly != null, dispatchedReferences, opaqueTask) ||
                    readOnly == null && method.MethodKind == MethodKind.PropertyGet && CSharpOperationSemantics.IsComputingFieldGetter(method)
                : _calls.RunsUnexpanded(method, invocation, _context, instance, callArguments, references != null, readOnly != null, dispatchedReferences));
        if (expansionFailed && !unexpanded)
        { return null; }
        // Both resolved and dispatched opaque calls forget outputs
        // before a handler can observe a write followed by a throw.
        if (protectedOutputs && (!unexpanded || method.IsExtern && HasRefParameter(method.Parameters)))
        { return null; }
        // Only a resolved opaque source call may take a heap address.
        // It invalidates the storage and possible aliases on both exits.
        var referencesHeap = references != null && HasHeapReferenceArgument(callArguments);
        if (referencesHeap && (!unexpanded || dispatchedReferences || method.IsExtern))
        { return null; }
        // A callee that runs can call a delegate that reads or writes a
        // captured variable. The copy it would work on, and write back, is
        // then not that variable, so only an unknown call, which forgets the
        // variable, may take it by reference.
        if (!unexpanded && (references != null && HasCapturedReferenceArgument(callArguments, invocation) ||
            liveReceiver != null && IsCapturedVariable(instance, invocation)))
        { return null; }
        // Dispatch can select an implementation with a different contract.
        // Keep the call unchecked, with all effects and no inductive premise.
        // Same-type dispatch and types with an explicit static constructor (no
        // beforefieldinit) cannot trigger an earlier beforefieldinit initializer.
        if (unexpanded && dispatchedReferences)
        {
            var sameType = !_context.UncheckedTypeInitialization &&
                SymbolEqualityComparer.Default.Equals(_context.Target.ContainingType, method.ContainingType);
            if (!sameType && method.ContainingType.TypeKind is not (TypeKind.Interface or TypeKind.Delegate) &&
                !_calls!.HasNoTypeInitialization(method.ContainingType))
            {
                if (!_calls.MayRunUnknownInitializer(method.ContainingType))
                { return null; }
                _calls.TryTakeUnknownInitializer(method.ContainingType);
            }
            return _expressions.LowerDispatchedReferenceCall((IInvocationOperation)invocation, references ?? readOnly!.Value, block, depth);
        }
        // An unknown call could change the variable a mutating call is on,
        // so only an expanded body may write it back.
        ImmutableArray<(int Ordinal, IrVarId Storage)> sharedArguments =
            references == null && readOnly == null || shared.Count == 0
                ? []
                : CollectSharedArguments(references, readOnly, shared);
        // A class constructor that is not expanded, such as one of a class with
        // a base class from another assembly, runs as an unknown call with its
        // `in` arguments admitted as an unknown constructor of a generic class
        // admits them: places that nothing writes while the call runs.
        var unknownConstructorReads = constructedReceiver != null && readOnly != null && !protectedInputs;
        TotalLoweringContext? frame;
        ControlFlowGraph? graph;
        // Only consume a reference result where the caller takes a value.
        var copyResult = invocation is IInvocationOperation
        {
            Parent: ISimpleAssignmentOperation
            {
                IsRef: false, Target: ILocalReferenceOperation { IsDeclaration: true, Local.RefKind: RefKind.None }
            } or IArgumentOperation
            {
                ArgumentKind: ArgumentKind.Explicit, Parameter.RefKind: RefKind.None, InConversion.IsIdentity: true
            }
        };
        // The first binding of a call, which may scan the whole callee, is the
        // callees' work.
        var poolMark = _calls?.ExpansionMark() ?? 0;
        using (expansionFailed ? default : _calls?.ChargeCallee() ?? default)
        {
            if (_calls == null || opaqueConstructor && references != null ||
                !_calls.TryPrepare(_context, method, instance, callArguments, out frame, out graph, assigned != null,
                    constructorInitializers: constructedReceiver != null, operands: operands, referenceArguments: references != null,
                    exactTarget: exactTarget, contractOnly: opaqueConstructor || unexpanded, unexpanded: unexpanded,
                    readOnlyArguments: opaqueConstructor ? unknownConstructorReads : readOnly != null,
                    copyResult: copyResult,
                    sharedReferences: opaqueConstructor && !unknownConstructorReads ? default : sharedArguments, awaited: awaited,
                    detached: detached, opaqueTask: opaqueTask) &&
                !(_expressions.AllowOpaqueCalls && writeBack == null && (
                    !opaqueConstructor && !awaited && references == null &&
                    _calls.TryPrepare(_context, method, instance, callArguments, out frame, out graph, assigned != null, contractOnly: true,
                        constructorInitializers: constructedReceiver != null, operands: operands, exactTarget: exactTarget,
                        readOnlyArguments: unknownConstructorReads, sharedReferences: unknownConstructorReads ? sharedArguments : default) ||
                    // The call runs an explicit static constructor that is not
                    // admitted: it is an unknown call, at the point that
                    // constructor runs.
                    _calls.MayRunUnknownInitializer(method.ContainingType) && (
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
                                    sharedReferences: sharedArguments, awaited: awaited, detached: detached, unknownInitializer: true)
                                : references == null && readOnly == null && (!awaited || TotalLoweringContext.IsAdmittedAsync(method.OriginalDefinition)) &&
                                    _calls.TryPrepare(_context, method, instance, callArguments, out frame, out graph, assigned != null,
                                        contractOnly: true, operands: operands, exactTarget: exactTarget, awaited: awaited,
                                        detached: detached, unknownInitializer: true)))))
            { return null; }
        }
        var callee = frame!;
        if (referencesHeap && !callee.SourceCallPreconditions.IsEmpty)
        { return null; }
        callee.CopiesReceiver = copiesReceiver;
        var site = _context.Site(invocation);
        // Nested lowering has its own region state. Capture the caller's lexical
        // search/unwind context before expanding arguments or the callee body.
        var callerRegion = _regionGraph == null ? null : _regionSource.EnclosingRegion;
        var callerFilter = callerRegion == null ? null : EnclosingRegionFilter(callerRegion);
        var externalFilterSearch = _externalFilterSearch || callerFilter != null || HasEnclosingCatchFilter(callerRegion);
        var detachedSuspends = detached && graph != null && MaySuspend(callee.Target.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken));
        // An unexpanded opaque fallback for a beforefieldinit instance call
        // must be decided before emitting receiver checks or arguments into
        // `block`, so refusing it leaves the caller's block untouched.
        if (callee.UncheckedTypeInitialization && graph != null && (detachedSuspends || externalFilterSearch && awaited) &&
            (!_expressions.AllowOpaqueCalls || !_calls.HasNoBeforeFieldInitStaticAccess(callee.Target, callee.Target.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken))))
        { return null; }
        var returned = callee.Result is { } result
            ? _context.Temporary(unexpanded || graph == null ? _context.Type(method.ReturnType) : _context.Factory.GetVariableInfo(result).Type)
            : (IrVarId?)null;
        // A generic container's declaration types bridge to the caller's.
        var awaitedType = awaited ? TotalLoweringContext.ReturnedType(method) : null;
        // A detached call can return a task or have no value at all.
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
        // An isolated call that takes writable arguments is expanded before
        // anything is emitted for it: if that fails, the call is bound again as
        // an unknown call, which needs another frame.
        (RoslynTotalProgramLowerer Lowerer, FrontendProgramLoweringResult Result, CalleeCopy Copy)? trial = null;
        if (!expansionFailed && graph != null && (writeBack == null || _calls.UnknownInitializerCalls) &&
            _expressions.AllowOpaqueCalls && !(externalFilterSearch && awaited) && !detachedSuspends)
        {
            var canMemoizeUnlowerable = !callee.HasCallerSpecialization &&
                callee.CaptureOwner == null &&
                callee.Target.MethodKind is not (MethodKind.LocalFunction or MethodKind.Constructor) &&
                !RoslynVersionCompatibility.IsExtension(callee.Target.ContainingType) &&
                !callee.CopiesReceiver && !callee.WritesBackReferences && !callee.ForgetsReferenceOutputs &&
                !callee.UsesCallSiteArguments && !callee.AwaitsAsync && !callee.DetachesAsync &&
                !callee.BindsOpaqueAsyncCall && !callee.CopiesReferenceResult &&
                !callee.UncheckedTypeInitialization &&
                !externalFilterSearch && !detached && !awaited &&
                references == null && readOnly == null && writeBack == null;
            if (canMemoizeUnlowerable && _calls.IsKnownUnlowerable(callee.Target, callee.Receiver != null))
            {
                _calls.DiscardExpansion(poolMark);
                if (BindSourceMember(invocation, method, instance, callArguments, block, depth, assigned, prelude,
                    constructedReceiver, operands, exactTarget, opaqueConstructor, awaited, expansionFailed: true) is { } knownUnknown)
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
                // Keep total callee budget independent of whether this callee
                // was already memoized by an earlier method or worker thread.
                _calls.RestoreTotalSpent(totalBefore);
            }
            // A callee under a caller's filter shares the caller's builder, so
            // it cannot be discarded there: this trial decides, and the callee
            // is lowered again into that builder. A detached one is refused.
            var discarded = externalFilterSearch && detached || !trial.Value.Result.IsExact || !HasRoomFor(trial.Value.Result.Program);
            if (discarded || externalFilterSearch)
            { _calls.DiscardExpansion(poolMark); }
            if (discarded &&
                BindSourceMember(invocation, method, instance, callArguments, block, depth, assigned, prelude,
                    constructedReceiver, operands, exactTarget, opaqueConstructor, awaited, expansionFailed: true) is { } unknown)
            { return unknown; }
            if (discarded && callee.UncheckedTypeInitialization)
            { return null; }
        }
        IrTerm? receiver = null;
        // An unmodeled struct has no receiver binding. Its own this has no
        // evaluation effects, but an explicit receiver may write or throw.
        var opaqueStructReceiver = instance != null && method.ContainingType.TypeKind == TypeKind.Struct && callee.Receiver == null;
        if (instance != null && !_expressions.IsImplicitThis(instance) && liveReceiver == null &&
            !(opaqueStructReceiver && instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }))
        {
            var lowered = _expressions.LowerBodyValue(instance, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return new(marker, lowered.Continuation, lowered.Classification); }
            receiver = lowered.Value;
            block = lowered.Continuation;
        }
        // The callee's `this` is the receiver as evaluated before the
        // arguments; an unmodeled caller `this` is unknown. A struct variable
        // is passed by reference, so it is read once the arguments ran. A
        // struct held elsewhere may be forgotten after them; see below.
        // Construction binds its fresh receiver after argument evaluation and
        // allocation below; it has no caller receiver to approximate here.
        if (constructedReceiver == null && liveReceiver == null && callee.Receiver is { } self)
        {
            if ((receiver ?? _context.ReceiverValue()) is { } value)
            { _builder.Assign(block, site, self.Entry, Bridge(value, _context.Factory.GetVariableInfo(self.Entry).Type)); }
            else
            { _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, self.Entry); }
        }
        if (returned is { } initialized)
        {
            // A fault never reads a call result. Keeping its internal storage
            // initialized preserves normal-only writes across shared finally.
            var type = _context.Factory.GetVariableInfo(initialized).Type;
            _builder.Assign(block, site, initialized, CSharpOperationSemantics.DefaultValue(_context.Factory, type));
        }
        var argumentBuffer = ImmutableArray.CreateBuilder<IrTerm>(callee.Parameters.Length);
        argumentBuffer.Count = callee.Parameters.Length;
        var opaqueParams = false;
        for (var ordinal = 0; !operands.IsDefault && ordinal < operands.Length; ordinal++)
        {
            SpendRegion();
            var value = _expressions.LowerReceiverValue(operands[ordinal], block, depth + 1);
            block = value.Continuation;
            if (!value.Classification.IsExact)
            { return new(marker, block, value.Classification); }
            argumentBuffer[ordinal] = Bridge(value.Value, _context.Factory.GetVariableInfo(callee.Parameters[ordinal].Entry).Type);
        }
        foreach (var argument in callArguments)
        {
            SpendRegion();
            var parameter = argument.Parameter!;
            // Taking a heap address evaluates the receiver and index
            // now. A fault prevents all later arguments from running.
            if (referencesHeap && parameter.RefKind == RefKind.Ref &&
                argument.Value is IArrayElementReferenceOperation or
                    IFieldReferenceOperation { Instance: ILocalReferenceOperation or IParameterReferenceOperation })
            {
                var address = argument.Value is IArrayElementReferenceOperation access
                    ? _expressions.ElementAddress(access, block, depth + 1)
                    : _expressions.LowerBodyValue(((IFieldReferenceOperation)argument.Value).Instance!, block, depth + 1);
                if (!address.Classification.IsExact)
                { return address; }
                block = argument.Value is IFieldReferenceOperation field
                    ? _expressions.CheckReceiver(field, address.Value, address.Continuation)
                    : address.Continuation;
            }
            // An out argument's value is never read: the callee assigns it
            // first. A ref argument passes the variable itself, so its value
            // is read when the callee is entered, after every argument.
            if (parameter.RefKind == RefKind.Out && !shared.Contains(parameter.Ordinal))
            {
                argumentBuffer[parameter.Ordinal] = CSharpOperationSemantics.DefaultValue(_context.Factory,
                    _context.Factory.GetVariableInfo(callee.Parameters[parameter.Ordinal].Entry).Type);
                continue;
            }
            if (parameter.RefKind is RefKind.Ref or RefKind.Out && references != null ||
                parameter.RefKind == RefKind.In && HasLocalReference(readOnly, parameter.Ordinal))
            { continue; }
            if (callee.UsesCallSiteArguments && (parameter.Type.TypeKind == TypeKind.Dynamic || TotalSourceCallSession.IsOmittedNullArray(parameter, argument)))
            {
                argumentBuffer[parameter.Ordinal] = _context.Factory.Null(_context.Factory.ObjectType);
                continue;
            }
            if (TotalSourceCallSession.IsEmptyParamsArray(argument))
            {
                if (_calls.PrepareEmptyParamsArray(argument, _context) is not { } prepared ||
                    prepared.Model.Apply([]) is not { Classification.IsExact: true, Throws.IsEmpty: true } empty)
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
            // Normal-form params calls supply the array directly. For object[]
            // keep the new path to references and nulls that need no boxing.
            var explicitStringArray = method.MethodKind == MethodKind.Ordinary &&
                parameter.Type is IArrayTypeSymbol { IsSZArray: true, ElementType.SpecialType: SpecialType.System_String } &&
                argument is { ArgumentKind: ArgumentKind.Explicit, Value: IArrayCreationOperation };
            var explicitObjectArray = method.MethodKind == MethodKind.Ordinary && parameter.IsParams &&
                parameter.Type is IArrayTypeSymbol { IsSZArray: true, ElementType.SpecialType: SpecialType.System_Object } &&
                argument is { ArgumentKind: ArgumentKind.Explicit, Value: IArrayCreationOperation { Initializer: { } initializer } } &&
                initializer.ElementValues.All(static element => element is not IConversionOperation || element.ConstantValue is { HasValue: true, Value: null });
            // A composite disposable takes the fresh array as one argument.
            // Lower the calls producing its entries before the constructor runs.
            var explicitDisposableArray = method.MethodKind == MethodKind.Constructor && !parameter.IsParams &&
                parameter.Type is IArrayTypeSymbol { IsSZArray: true, ElementType.SpecialType: SpecialType.System_IDisposable } &&
                argument is { ArgumentKind: ArgumentKind.Explicit, Value: IArrayCreationOperation };
            // Result and options constructors can receive boxed scalar elements.
            // Keep the boxing and store in the existing elementwise lowering.
            var boxedScalarArray = method.MethodKind == MethodKind.Constructor && !parameter.IsParams &&
                parameter.Type is IArrayTypeSymbol { IsSZArray: true, ElementType.SpecialType: SpecialType.System_Object } &&
                argument is { ArgumentKind: ArgumentKind.Explicit, Value: IArrayCreationOperation { Initializer: { } values } } &&
                !values.ElementValues.IsEmpty && values.ElementValues.All(static value =>
                    value is IConversionOperation { IsImplicit: true } boxing && CSharpOperationSemantics.IsScalarBoxing(boxing));
            var value = (callee.SourceCallPreconditions.IsEmpty &&
                (graph == null && !parameter.IsParams || explicitStringArray || explicitObjectArray || explicitDisposableArray || boxedScalarArray)
                ? _expressions.TryLowerReferenceArrayArgument(argument, block, depth + 1)
                : null) ?? _expressions.LowerReceiverValue(argument.Value, block, depth + 1);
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
        // A shared parameter's entry is its reference cell itself.
        foreach (var (ordinal, local) in references ?? [])
        {
            if (local == null && method.Parameters[ordinal].RefKind == RefKind.Ref)
            {
                // Later arguments could have changed the location. No clause
                // reads this input, and the call takes an unknown value.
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
        // A member of a struct that is not called on a copy gets the place that
        // holds it: C# takes the place before the arguments, and the member
        // reads it when it runs. The value read above is stale if an argument
        // stored there, so it is forgotten unless no argument can store.
        if (receiver != null && !copiesReceiver && callee.Receiver is { } early &&
            CSharpOperationSemantics.IsModeledStruct(method.ContainingType) && !IsUnchangingPlace(instance!) &&
            !(AllArgumentsCannotStore(callArguments) && (assigned == null || CannotStore(assigned))))
        { _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, early.Entry); }
        if (liveReceiver is { } variable && callee.Receiver is { } entered)
        {
            _builder.Assign(block, site, entered.Entry, Bridge(_context.Factory.Variable(variable),
                _context.Factory.GetVariableInfo(entered.Entry).Type));
        }
        if (receiver != null && method.ContainingType.IsReferenceType && !RoslynVersionCompatibility.IsExtension(method.ContainingType))
        { block = _expressions.CheckReceiver(invocation, receiver, block); }
        if (prelude != null)
        { block = prelude(block); }
        if (constructedReceiver?.Invoke() is { } freshReceiver && callee.Receiver is { } constructorReceiver)
        { _builder.Assign(block, site, constructorReceiver.Entry, Bridge(freshReceiver, _context.Factory.GetVariableInfo(constructorReceiver.Entry).Type)); }
        RecordCallPreconditions(callee, arguments, block, site, callAncestry);
        // Neither an inlined body nor an inductive call may consume an array
        // whose element values are absent.
        if (opaqueParams)
        { return Opaque(); }
        // A recursive call checks its callee's preconditions, then runs the
        // callee as an unknown call: it may do anything, throw included.
        if (graph == null)
        {
            var exposed = CombineExposedOutputs(references, readOnly, mutatedReceiver);
            // The snapshot reads the inputs before the call changes any
            // output. Forget the outputs before choosing either exit.
            if (!exposed.IsEmpty && (protectedOutputs || unexpanded && (protectedInputs || mutatedReceiver != null && !OutsideProtectedRegions())))
            {
                return _expressions.EmitOpaqueCall(invocation, method, arguments, block, null, IrOpaqueCallEffects.All,
                    exposedOutputs: exposed);
            }
            // No handler can observe a partial write. The opaque call
            // invalidates shared references and their aliases on both exits.
            // Forget exposed variables on normal return too, even for in
            // arguments. Never assume purity by induction here.
            if ((unexpanded || unknownConstructorReads) && !exposed.IsEmpty)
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
        // A detached callee that may suspend lets its caller go on while the
        // rest of its body runs, or never ends: the caller does not wait for
        // it, so its body is not inlined, and the call is an unknown call.
        if (detachedSuspends)
        { return _expressions.AllowOpaqueCalls ? Opaque() : new(marker, block, FrontendSubsetClassification.Abstain(FrontendAbstention.UnsupportedInvocationShape)); }
        // A detached callee's exceptions fault its task, but a shared frame
        // sends them to the caller's handlers.
        if (externalFilterSearch && detached)
        { return new(marker, block, FrontendSubsetClassification.Abstain(FrontendAbstention.UnsupportedInvocationShape)); }
        // A shared frame searches the caller's filters before the callee's own
        // finally blocks run. An awaited callee instead finishes unwinding and
        // faults its task, which the await then rethrows, so it is not shared:
        // the call and its await are unknown calls.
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
                    ImportExplicitThrowTypes(composed, CalleeCopy.None);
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
        // A callee whose expansion runs out of work, or does not fit in what
        // is left, runs as the same unknown call as one whose body does not
        // lower: its preconditions were recorded above, and it may do
        // anything, throw included. The abandoned work is given back, within
        // the session's bounded allowance, so the caller's body can go on.
        // Keep ref/out writebacks precise here. Only the separate reference
        // retry may forget them. A mutating struct call still has no fallback.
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
            // With no unknown call to run it as, a callee out of work leaves
            // the body out of work too.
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
        // Counting the blocks costs one step each, as copying them does.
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
                    case IrAllocationInstruction allocation:
                        _builder.Allocate(destination, copy.Site(allocation.Operation), allocation.AllocatedType, copy.Variable(allocation.Target),
                            copy.Optional(allocation.Length), copy.Terms(allocation.InitialValues));
                        break;
                    case IrLockInstruction synchronization:
                        _builder.Lock(destination, copy.Site(synchronization.Operation), copy.Term(synchronization.Receiver));
                        break;
                    case IrWriteInstruction { Target: { } stored, Field: null, Index: { } index, Value: { } value } write:
                        _builder.ElementStore(destination, copy.Site(write.Operation), copy.Term(stored), copy.Term(index), copy.Term(value), copy.Optional(write.Length));
                        break;
                    case IrWriteInstruction { Target: { } storedReceiver, Field: { } field, Value: { } value } write:
                        _builder.FieldStore(destination, copy.Site(write.Operation), write.Region, copy.Term(storedReceiver), field, copy.Term(value), copy.Optional(write.Index));
                        break;
                    case IrWriteInstruction { Target: { } named, Value: null } write:
                        _builder.Write(destination, copy.Site(write.Operation), write.Region, copy.Term(named));
                        break;
                    case IrWriteInstruction write:
                        _builder.Write(destination, copy.Site(write.Operation), write.Region);
                        break;
                    case IrHavocInstruction { Origin: IrHavocOrigin.Approximation } havoc:
                        _builder.Havoc(destination, copy.Site(havoc.Operation), havoc.HavocKind, havoc.Origin, [.. copy.Variables(havoc.Variables)]);
                        break;
                    case IrCallInstruction { Receiver: null, Target: null } opaque:
                        _builder.CallSnapshot(destination, copy.Site(opaque.Operation), null, opaque.Member, null, copy.Terms(opaque.Arguments));
                        break;
                    case IrAssignInstruction assign:
                        var copied = _builder.Assign(destination, copy.Site(assign.Operation), copy.Variable(assign.Target), copy.Term(assign.Value));
                        if (hasCallPreconditions && lowering.CallPreconditions.TryGetValue(assign, out var obligation))
                        { AddCallPrecondition(copied, obligation); }
                        break;
                    case IrBranchInstruction branch:
                        _builder.Branch(destination, copy.Site(branch.Operation), copy.Term(branch.Condition), blocks[branch.WhenTrue.Value], blocks[branch.WhenFalse.Value]);
                        break;
                    case IrGotoInstruction go:
                        _builder.Goto(destination, copy.Site(go.Operation), blocks[go.Target.Value]);
                        break;
                    case IrThrowInstruction thrown:
                        var exceptionTarget = program.GetBlock(thrown.Target).Terminator is IrExceptionalExitInstruction
                            ? callerFilter != null ? callerFilter.Rejected : callerRegion == null ? _ordinaryExceptionalExit
                                : RegionExceptionTarget(callerRegion, Token(thrown.ExceptionKind, copy.Site(thrown.Operation)))
                            : blocks[thrown.Target.Value];
                        _builder.Throw(destination, copy.Site(thrown.Operation), thrown.ExceptionKind, exceptionTarget);
                        break;
                    case IrExceptionalExitInstruction exceptional:
                        _builder.ExceptionalExit(destination, copy.Site(exceptional.Operation));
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

        // A detached call returns the callee's task, which this model does not
        // represent: an unknown reference.
        IrTerm DetachedTask(IrBlockId continued)
        {
            var task = _context.Temporary(_context.Type(method.ReturnType));
            _builder.Havoc(continued, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, task);
            return _context.Factory.Variable(task);
        }

        // The caller of an awaited callee that may have suspended resumes
        // later; a detached callee that may have suspended runs the rest of its
        // body alongside the caller's.
        void Resumed(IrBlockId continued)
        {
            if ((awaited || detached) && MaySuspend(callee.Target.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken)))
            { EmitAsyncResume(continued, invocation); }
        }

        // On normal return a ref or out local holds what the callee last
        // assigned to the parameter.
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
            // So does the variable a mutating struct member was called on,
            // with the callee's final `this`.
            if (writeBack is { } receiverStorage && callee.Receiver is { } mutated)
            {
                var write = _builder.Assign(continued, site, receiverStorage,
                    Bridge(_context.Factory.Variable(mutated.Current), _context.Factory.GetVariableInfo(receiverStorage).Type));
                _builder.Write(continued, write.Operation, IrWriteRegion.Local);
            }
        }

        // A recursive call into a root without preconditions is marked so
        // that purity alone may assume it by induction; see
        // IrOpaqueCallSite.InductiveRootCall.
        // An awaited callee run as an unknown call returns an unknown task,
        // which the await then awaits as an unknown call.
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

        // A local function that runs unexpanded may replace any variable
        // it captured, and keeps running beside the owner once it suspends.
        // Forget every captured cell on both exits of the call, whatever its
        // type: a postcondition reads a variable's final value. Heap objects
        // reached through them are forgotten by the call's own effects.
        ImmutableArray<(int Ordinal, IrVarId? Local)> CapturedCells()
        {
            var captured = _context.OwnerCapturedStorage(null, _calls);
            return captured.IsDefault ? default : [.. _context.Variables
                .Where(binding => captured.Contains(binding.Symbol, SymbolEqualityComparer.Default))
                .Select(static binding => (-1, (IrVarId?)binding.Variable))];
        }
    }

    private bool OutsideProtectedRegions()
    {
        for (var region = _regionGraph == null ? null : _regionSource.EnclosingRegion; region != null; region = region.EnclosingRegion)
        {
            if (region.Kind is not (ControlFlowRegionKind.Root or ControlFlowRegionKind.LocalLifetime))
            { return false; }
        }
        return true;
    }

    // Whether the operation names a local or parameter that a function could
    // capture while the call runs.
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

    // Each ref or out argument names a caller variable passed once, or
    // an out discard. A writeback on normal return only works when no
    // handler can observe a partial write. A separate source-call retry
    // forgets ref and out variables before either exit. Return null if any
    // argument is inadmissible or there are no reference arguments.
    private ImmutableArray<(int Ordinal, IrVarId? Local)>? ReferenceArguments(ImmutableArray<IArgumentOperation> arguments)
    {
        return ReferenceArguments(arguments, null);
    }

    // With `shared`, a source callee may also take the caller's own ref or
    // out parameter that is the caller's caller's storage (a root's, or one
    // an inlined caller itself shares); its ordinal is added to `shared`.
    // The callee's parameter is then that same reference cell, not a copy:
    // each store the callee makes to it is the caller's store, so the
    // root's alias rules (a store is a write to argument state, and any
    // write forgets every by-reference parameter) apply to it as they do to
    // the root's own body, on every path out of the call. It is not
    // written back.
    private ImmutableArray<(int Ordinal, IrVarId? Local)>? ReferenceArguments(ImmutableArray<IArgumentOperation> arguments, HashSet<int>? shared,
        bool allowOpaqueStorage = false, bool includeReadOnly = false, bool allowStaticStorage = false, bool allowImmutableArrayStorage = false)
    {
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");
        // Built only for the arguments found: most calls have none.
        ImmutableArray<(int Ordinal, IrVarId? Local)>.Builder? references = null;
        ImmutableHashSet<ISymbol>.Builder? variables = null;
        foreach (var argument in arguments)
        {
            // A read-only reference is taken as a writable one: the unknown
            // call that receives it forgets the variable all the same.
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
            if (allowOpaqueStorage && parameter.RefKind == RefKind.Out &&
                argument.Parent is IInvocationOperation { TargetMethod: { Name: "TryParse", IsStatic: true, Arity: 0 } parser } &&
                IsNumber(parser.ContainingType.SpecialType) && CSharpOperationSemantics.IsScalar(parameter.Type) &&
                SymbolEqualityComparer.Default.Equals(parameter.Type, parser.ContainingType) &&
                SymbolEqualityComparer.Default.Equals(_context.Target, _calls?.Root) &&
                (value is IArrayElementReferenceOperation { ArrayReference.Type: IArrayTypeSymbol { IsSZArray: true } } element &&
                    CSharpOperationSemantics.IsModeledElementAccess(element) ||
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
            if (allowOpaqueStorage && parameter.RefKind == RefKind.Ref &&
                SymbolEqualityComparer.Default.Equals(_context.Target, _calls?.Root) &&
                (parameter.Type.TypeKind is TypeKind.Class or TypeKind.Interface &&
                    value is IArrayElementReferenceOperation { ArrayReference.Type: IArrayTypeSymbol { IsSZArray: true } } access &&
                    CSharpOperationSemantics.IsModeledElementAccess(access) ||
                 value is IFieldReferenceOperation reference && CanAddressOpaqueField(reference, allowImmutableArrayStorage) &&
                    (variables ??= EmptySymbolSet.Default.ToBuilder()).Add(reference.Field)))
            {
                (references ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, null));
                continue;
            }
            // The root's own mutable field has no receiver evaluation or
            // null check. A class field is in the heap. Reads of fields
            // on an unmodeled struct already give unrelated unknowns.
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
            // A mutable static field names static state: no variable to
            // forget, since every read of it is already unknown. Its type's
            // initialization must be admitted as for a plain store into it,
            // so taking the address runs no unaccounted code.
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
            // A root's own ref or out parameter may be a field, an element
            // or another parameter's variable; a copy-backed callee would
            // treat it as independent storage.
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
        // An immutable array is a value stored in the heap field. Evaluate the
        // receiver before the callback and invalidate heap reads on both exits.
        return allowImmutableArrayStorage &&
            reference.Instance is ILocalReferenceOperation or IParameterReferenceOperation or
                IFieldReferenceOperation { Instance: IInstanceReferenceOperation } &&
            CSharpOperationSemantics.IsBoundImmutableType(field.Type, "System.Collections.Immutable.ImmutableArray`1", _context.Compilation);
    }

    // The `in` arguments of a call, with the caller variable whose value
    // each one passes (none for a value read where the argument is). C#
    // passes the place itself, which the callee cannot write, so the callee
    // sees the place's value at each read; a copy is the same only for a
    // place nothing can write while the call runs:
    //  - a value that is not a variable, which C# copies into a temporary;
    //  - a local or by-value parameter of the caller, not passed by
    //    reference or as a struct receiver in the same call, which only the
    //    caller writes (no anonymous or local function may write a variable
    //    it captures); its value is read once the arguments ran, as a ref
    //    argument's is;
    //  - a readonly field of a class or a static readonly field, read
    //    outside every constructor and init accessor, which no other code
    //    can store into.
    // The caller's own `in` parameter, or a parameter that is its caller's
    // storage, is not copied but shared, as such a ref argument is (see
    // ReferenceArguments): the context that owns it forgets its current
    // value after any write that may alias it. One such variable is shared
    // with at most one callee parameter. Any other place (a mutable
    // field, an element, a ref local, `this` of a struct) may change through
    // an alias the callee writes. Null when the call has no `in` argument or
    // one is not admitted.
    private ImmutableArray<(int Ordinal, IrVarId? Local)>? ReadOnlyArguments(ImmutableArray<IArgumentOperation> arguments,
        ImmutableArray<(int Ordinal, IrVarId? Local)>? references, HashSet<int> shared, bool allowRefReadOnly = false)
    {
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");
        ImmutableArray<(int Ordinal, IrVarId? Local)>.Builder? admitted = null;
        foreach (var argument in arguments)
        {
            if (argument.Parameter is not { } parameter ||
                parameter.RefKind != RefKind.In && !(allowRefReadOnly && parameter.RefKind == RefKind.RefReadOnlyParameter))
            { continue; }
            switch (argument.Value)
            {
                case ILocalReferenceOperation or IParameterReferenceOperation:
                    var owned = (argument.Value as IParameterReferenceOperation)?.Parameter;
                    var sharing = owned is { RefKind: not RefKind.None };
                    if (sharing && !(owned!.RefKind == RefKind.In && _context.OwnsParameter(owned) || _context.IsCallerStorageReference(owned)) ||
                        !_expressions.TryReferenceArgumentStorage(argument.Value, out var storage) ||
                        references?.Any(reference => reference.Local == storage) == true ||
                        sharing && admitted?.Any(other => other.Local == storage) == true)
                    { return null; }
                    if (sharing)
                    { _ = shared.Add(parameter.Ordinal); }
                    (admitted ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, storage));
                    break;
                case var value when IsUnchangingPlace(value):
                    (admitted ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>()).Add((parameter.Ordinal, null));
                    break;
                default:
                    return null;
            }
        }
        return admitted?.ToImmutable();
    }

    // A place that no code stores into while a call runs, so a copy taken
    // before the call is as good as the place: a value that is not a variable,
    // which C# copies into a temporary, or a readonly field of a class or a
    // static readonly field, read outside every constructor and init accessor.
    private bool IsUnchangingPlace(IOperation value)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        return value is IFieldReferenceOperation { Field: { IsReadOnly: true } field } &&
            (field.IsStatic || field.ContainingType.IsReferenceType) &&
            _context.Target.MethodKind is not (MethodKind.Constructor or MethodKind.StaticConstructor) && !_context.Target.IsInitOnly ||
            !IsVariable(value);

        // An operation that may name storage C# can pass by reference. An
        // operation without a public kind, such as a pointer indirection,
        // counts as one.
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

    // For a call that the lowering models itself on a value-type receiver: a
    // local or parameter is read once the arguments ran. The value read before
    // them still holds when no code can store into its place or no argument can
    // store. A branching argument leaves the receiver in a capture, so this
    // looks at what the source wrote.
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

    // Whether evaluating `value` stores nothing, because it only reads and
    // applies the language's own operators. Anything that may run other code,
    // such as a call or `new`, is taken to store.
    private bool CannotStore(IOperation value)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        SpendRegion();
        // An argument that branches, or precedes one that does, is read from a
        // capture. Look at what the source wrote, with its conversions.
        if (value is IFlowCaptureReferenceOperation)
        {
            var written = _context.Compilation is { } compilation
                ? CompilationModelProvider.GetSemanticModel(compilation, value.Syntax.SyntaxTree).GetOperation(value.Syntax, _cancellationToken)
                : null;
            var applied = written?.Parent as IConversionOperation;
            while (applied is { OperatorMethod: null })
            { applied = applied.Parent as IConversionOperation; }
            // A user-defined conversion around the written value runs its operator.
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
            // Concatenating anything but strings calls ToString.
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

    // How `this` of an instance member of a modeled struct reaches the
    // callee. C# passes a variable by reference, so the callee's `this` is
    // read from it once the arguments ran (live). A member that is not
    // readonly may change it: the callee gets a copy and, on normal return,
    // the caller assigns the callee's final `this` to the variable (write
    // back). Outside every try region an exception leaves the variable
    // unread, as for a ref argument. On a value, such as a call result, a
    // readonly local or `this` of a readonly member, C# itself calls on a
    // copy, which a mutation changes unseen. False for a mutating call on any
    // other place: a field of an object, an element, a ref local, or the
    // caller's storage that a root struct member's `this` is.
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
            // The async state machine reads the receiver after argument
            // evaluation and never writes its private copy back.
            var writesBack = mutating && !method.IsAsync;
            // A ref argument naming the same variable would alias `this`.
            if (references?.Any(reference => reference.Local == storage) == true ||
                writesBack && !OutsideProtectedRegions())
            { return false; }
            live = storage;
            writeBack = writesBack ? storage : null;
            copies = true;
            return true;
        }
        // A `ref` parameter of this root is the caller's storage, which a call
        // inside the member can change through another alias. An inlined member
        // would read a copy taken at the call, so it is not inlined. A readonly
        // member is then an unknown call, and a mutating one is refused.
        // C# has no operation for parentheses, so the instance is the place it names.
        var named = instance;
        ISymbol? namedSymbol = named switch
        {
            IParameterReferenceOperation reference => reference.Parameter,
            IFlowCaptureReferenceOperation capture => _context.StorageCaptureSymbol(capture.Id),
            _ => null
        };
        if (namedSymbol is IParameterSymbol caller && _context.IsCallerStorageReference(caller))
        { return false; }
        // So is an `in` parameter's storage, which a readonly member reads
        // live. C# calls any other member on a copy, which is not modeled.
        if (namedSymbol is IParameterSymbol { RefKind: RefKind.In })
        { return false; }
        // `this` of a readonly member is the caller's storage, which a call
        // C# makes on a copy of it leaves alone.
        var copied = _expressions.IsCopiedStructReceiver(instance);
        copies = copied && (mutating || !_expressions.IsImplicitThis(instance));
        // A member that cannot change `this` gets the caller's `this` by
        // reference too, so it reads it once the arguments ran, which may
        // have changed the storage it names. C# copies `this` for a mutating
        // member before the arguments run.
        if (!mutating && _expressions.IsImplicitThis(instance) && _context.Receiver is { } self)
        { live = self.Current; }
        return copied || !mutating;
    }

    private IrVarId? UnmodeledMutatedReceiverStorage(IMethodSymbol method, IOperation? instance)
    {
        return instance != null && !method.IsStatic && method.MethodKind != MethodKind.Constructor &&
            method.ContainingType.TypeKind == TypeKind.Struct &&
            !CSharpOperationSemantics.IsModeledStruct(method.ContainingType) &&
            !method.ContainingType.IsReadOnly && !method.IsReadOnly &&
            !_expressions.IsCopiedStructReceiver(instance) &&
            _expressions.TryStructStorage(instance, out var storage)
            ? storage : null;
    }

    // For an unexpanded (opaque) struct instance call, determine whether the
    // receiver's storage can be soundly invalidated: a mutable local or
    // by-value parameter (or nested modeled struct field thereof) is returned
    // as `mutatedReceiver` so the caller forgets it on both exits, while heap
    // fields, array elements, `this`, and by-reference parameters are already
    // invalidated by the opaque call's write effects.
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
        if (method.MethodKind == MethodKind.PropertyGet)
        { return IsMutatingGetterOnHeapStruct(method, instance); }
        if (method.MethodKind != MethodKind.Ordinary || _calls is not { UnknownInitializerCalls: true })
        { return false; }
        var mutating = CSharpOperationSemantics.IsMutableModeledStruct(method.ContainingType) && !method.IsReadOnly;
        if (!mutating || _expressions.IsCopiedStructReceiver(instance))
        { return true; }
        var root = instance;
        while (root is IFieldReferenceOperation { Field: { IsStatic: false, RefKind: RefKind.None }, Instance: { } owner } &&
            CSharpOperationSemantics.IsModeledStruct(owner.Type))
        { root = owner; }
        if (_expressions.TryStructStorage(root, out var storage))
        {
            mutatedReceiver = storage;
            return true;
        }
        return root is IFieldReferenceOperation { Field.RefKind: RefKind.None } or IArrayElementReferenceOperation ||
            _expressions.IsImplicitThis(root) ||
            root is IParameterReferenceOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out or RefKind.In } ||
            _expressions.IsCopiedStructReceiver(root);
    }

    // A getter that is not readonly, called on a mutable modeled struct that
    // a field or an array element holds, possibly through nested struct
    // fields. The unknown call's heap writes cover what it can change there.
    // A local, a parameter or `this` holds a value the heap does not, and is
    // not admitted here.
    private bool IsMutatingGetterOnHeapStruct(IMethodSymbol method, IOperation? instance)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        if (_calls is not { UnknownInitializerCalls: true } || instance == null ||
            method.MethodKind != MethodKind.PropertyGet || method.IsReadOnly ||
            !CSharpOperationSemantics.IsMutableModeledStruct(method.ContainingType) ||
            !SymbolEqualityComparer.Default.Equals(instance.Type, method.ContainingType))
        { return false; }
        var root = instance;
        while (root is IFieldReferenceOperation { Field: { IsStatic: false, RefKind: RefKind.None }, Instance: { } owner } &&
            CSharpOperationSemantics.IsModeledStruct(owner.Type))
        { root = owner; }
        return root is IFieldReferenceOperation { Field.RefKind: RefKind.None } or
            IArrayElementReferenceOperation { ArrayReference.Type: IArrayTypeSymbol };
    }

    private static ImmutableArray<(int Ordinal, IrVarId? Local)> CombineExposedOutputs(
        ImmutableArray<(int Ordinal, IrVarId? Local)>? references,
        ImmutableArray<(int Ordinal, IrVarId? Local)>? readOnly,
        IrVarId? mutatedReceiver)
    {
        if (references == null && readOnly == null && mutatedReceiver == null)
        { return []; }
        var builder = ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>(
            (references?.Length ?? 0) + (readOnly?.Length ?? 0) + (mutatedReceiver == null ? 0 : 1));
        if (references is { } refs)
        { builder.AddRange(refs); }
        if (readOnly is { } ins)
        { builder.AddRange(ins); }
        if (mutatedReceiver is { } receiverStorage)
        { builder.Add((-1, receiverStorage)); }
        return builder.MoveToImmutable();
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
            // A false precondition is evidence, not a runtime branch or an
            // imported assumption. The callee still executes normally.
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
            LowerCore(graph, createFrame);
            if (_abstentions.Count != 0)
            { throw new RegionIncompleteException(detail: "callee frame abstained"); }
        }
        finally
        { _calls.Leave(_context.Target); }
    }

    // Whether nothing but the program and its exception types has to be
    // carried into the caller from this callee.
    internal bool CanBeCopied(FrontendProgramLoweringResult result, TotalLoweringContext frame)
    {
        result = RepositoryParameterGuard.NotNull(result, nameof(result));
        frame = RepositoryParameterGuard.NotNull(frame, nameof(frame));
        return _frame == null && _sharedCapturedCells.Count == 0 && _callPreconditions.Count == 0 &&
            result.CallPreconditions.IsEmpty && !frame.Variables.Any(binding => frame.HasForgottenCell(binding.Symbol));
    }

    private void ImportExplicitThrowTypes(RoslynTotalProgramLowerer callee, CalleeCopy copy)
    {
        if (callee._explicitThrowTypes == null || callee._explicitThrowTypes.Count == 0)
        { return; }
        foreach (var entry in callee._explicitThrowTypes)
        {
            SpendRegion();
            // Source frames use declaration symbols. An unresolved generic
            // throw type cannot exclude a caller's constructed catch type.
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
