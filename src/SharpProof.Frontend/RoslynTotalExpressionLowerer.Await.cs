namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    internal Func<IInvocationOperation, IrBlockId, int, TotalBodyValue?>? AwaitedSourceCall { get; init; }

    private TotalBodyValue? LowerAwait(IAwaitOperation operation, IrBlockId block, int depth)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (ShadowCallSkeleton || !_context.Target.IsAsync || operation.Type == null)
        { return null; }
        var awaited = WithoutConfigureAwait(operation.Operation);
        if (operation.Type.TypeKind == TypeKind.Dynamic)
        {
            // A typed task can return a dynamic value without requiring dynamic await dispatch.
            if (awaited.Type is not INamedTypeSymbol { Arity: 1 } task || task.TypeArguments[0].TypeKind != TypeKind.Dynamic ||
                !TotalLoweringContext.IsTaskType(task))
            {
                if (LowerDynamicDispatchAwait(operation, block, depth) is { } dispatched)
                { return dispatched; }
                if (LowerDynamicCommandAwait(operation, block, depth) is { } commanded)
                { return commanded; }
                // Pattern-based await on a statically typed awaitable binds
                // GetAwaiter without the runtime binder; only the dynamic
                // result needs object storage, so it shares the generic path.
                // A dynamic awaited value still requires dynamic dispatch.
                if (awaited.Type?.TypeKind == TypeKind.Dynamic)
                { return null; }
            }
        }
        else if (operation.Type.SpecialType != SpecialType.System_Void && !CSharpOperationSemantics.IsAdmittedReferenceReturnType(operation.Type))
        { return null; }
        if (RoslynVersionCompatibility.CheckDispatch(operation.Operation, _context.Compilation) == CompilerSupport.Unsupported)
        { return Approximate(operation, block, FrontendAbstention.UnsupportedInvocationShape); }
        if (awaited != operation.Operation &&
            RoslynVersionCompatibility.CheckDispatch(awaited, _context.Compilation) == CompilerSupport.Unsupported)
        { return Approximate(operation, block, FrontendAbstention.UnsupportedInvocationShape); }
        if (LowerCompletedAwait(operation, awaited, block, depth) is { } completed)
        { return completed; }
        // A custom task's GetResult can differ from the type passed to its builder's
        // SetResult. Lower the invocation and await separately using the actual await type.
        if (awaited is IInvocationOperation call && (call.TargetMethod.PartialImplementationPart ?? call.TargetMethod) is { IsAsync: true } target &&
            !target.DeclaringSyntaxReferences.IsEmpty && !TotalLoweringContext.IsCustomTaskLike(target))
        {
            // Async source callees need separate result binding for a dynamic return.
            if (operation.Type.TypeKind == TypeKind.Dynamic)
            { return null; }
            var inlined = AwaitedSourceCall?.Invoke(call, block, depth);
            if (inlined != null || !(call.TargetMethod.IsVirtual || call.TargetMethod.IsOverride))
            { return inlined; }
        }
        if (!AllowOpaqueCalls || awaited.Type == null || !CSharpOperationSemantics.IsValueDomain(awaited.Type))
        { return null; }
        if (LowerAwaitedExactValue(operation, awaited, block, depth, out var value) is { } approximate)
        { return approximate; }
        return EmitUnknownAwait(operation, value.Value,
            operation.Type.SpecialType == SpecialType.System_Void ? null : operation.Type, value.Continuation);
    }

    private TotalBodyValue? LowerDynamicDispatchAwait(IAwaitOperation operation, IrBlockId block, int depth)
    {
        // Reflection returns object. An explicit dynamic cast preserves that value,
        // but the runtime binder can run arbitrary code while obtaining the awaiter.
        if (AllowOpaqueCalls && operation.Operation is IConversionOperation
            {
                IsImplicit: false, IsTryCast: false, OperatorMethod: null, Conversion.IsIdentity: true,
                Operand: IInvocationOperation { TargetMethod: { Name: "Invoke", IsStatic: false } reflectionMethod } invocation
            } && CSharpOperationSemantics.IsBoundFrameworkType(reflectionMethod.ContainingType, "System.Reflection.MethodBase", _context.Compilation) &&
            reflectionMethod.GetDocumentationCommentId() == "M:System.Reflection.MethodBase.Invoke(System.Object,System.Object[])")
        {
            if (LowerAwaitedExactValue(operation, invocation, block, depth, out var value) is { } approximate)
            { return approximate; }
            return EmitUnknownAwait(operation, value.Value, operation.Type, value.Continuation);
        }
        if (!AllowOpaqueCalls || _context.Target is not { MethodKind: MethodKind.Ordinary, IsStatic: false, ContainingType: { TypeKind: TypeKind.Class, IsGenericType: false } } ||
            _context.ThisValue() is not { } receiver || _context.Compilation is not { } compilation ||
            operation.Parent is not IExpressionStatementOperation ||
            operation.Operation is not IDynamicInvocationOperation
            {
                Operation: IDynamicMemberReferenceOperation { Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }, TypeArguments.IsEmpty: true } member,
                Arguments.Length: 1,
                Syntax: Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax { Expression: Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax } syntax
            } call || syntax.ArgumentList.Arguments.Count != 1 || syntax.ArgumentList.Arguments[0].RefKindKeyword.RawKind != 0 ||
            call.Arguments[0] is not IConversionOperation
            {
                OperatorMethod: null, IsTryCast: false, Type.TypeKind: TypeKind.Dynamic,
                Conversion: { Exists: true, IsUserDefined: false, IsImplicit: true },
                Operand: IParameterReferenceOperation { Parameter.RefKind: RefKind.None, Type: { IsReferenceType: true, TypeKind: not TypeKind.Dynamic } } argument
            } || !_context.OwnsParameter(argument.Parameter) || _context.Target.ContainingType.GetMembers(member.MemberName).IsEmpty ||
            Reject(argument, depth + 1) != FrontendAbstention.None || !TryLeaf(argument, TotalParameterState.Current, out var input))
        { return null; }
        for (var owner = _context.Target.ContainingType; owner != null; owner = owner.BaseType)
        {
            foreach (var candidate in owner.GetMembers(member.MemberName))
            {
                if (candidate is not IMethodSymbol
                    {
                        MethodKind: MethodKind.Ordinary, IsVirtual: false, IsOverride: false, IsAbstract: false,
                        IsGenericMethod: false, DeclaringSyntaxReferences.IsEmpty: false, Parameters.Length: 1,
                        ReturnType: INamedTypeSymbol
                        {
                            Name: "Task", Arity: 0, ContainingType: null,
                            ContainingNamespace:
                            {
                                Name: "Tasks",
                                ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
                            }
                        } task
                    } method || !TotalLoweringContext.IsTaskType(task) ||
                    !HasPlainReferenceParameter(method) ||
                    HasNoPreconditions?.Invoke(method, _context) != true)
                { return null; }
            }
        }
        return EmitDynamicDispatchAwait(operation, call, input!, compilation, block, receiver);
    }

    private TotalBodyValue? LowerDynamicCommandAwait(IAwaitOperation operation, IrBlockId block, int depth)
    {
        if (!AllowOpaqueCalls || !_context.AdmitsDynamicCommand || _context.Compilation is not { } compilation ||
            operation.Parent is not IExpressionStatementOperation ||
            operation.Operation is not IDynamicInvocationOperation
            {
                Operation: IDynamicMemberReferenceOperation
                {
                    Instance: null, TypeArguments.IsEmpty: true,
                    ContainingType: INamedTypeSymbol { TypeKind: TypeKind.Class, IsStatic: true, IsGenericType: false } owner
                } member,
                Arguments.Length: 1,
                Syntax: Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax
                {
                    Expression: Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax
                    {
                        Expression: Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax,
                        Name: Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax
                    }
                } syntax
            } call || syntax.ArgumentList.Arguments.Count != 1 || syntax.ArgumentList.Arguments[0].RefKindKeyword.RawKind != 0 ||
            call.Arguments[0] is not ILocalReferenceOperation { Local: { RefKind: RefKind.None, Type.TypeKind: TypeKind.Dynamic } } argument ||
            owner.GetMembers(member.MemberName) is not { IsEmpty: false } candidates ||
            Reject(argument, depth + 1) != FrontendAbstention.None || !TryLeaf(argument, TotalParameterState.Current, out var input))
        { return null; }
        foreach (var candidate in candidates)
        {
            if (candidate is not IMethodSymbol
                {
                    IsStatic: true, IsExtern: false, MethodKind: MethodKind.Ordinary,
                    DeclaringSyntaxReferences.Length: 1, Parameters.Length: 1,
                    ReturnType: INamedTypeSymbol
                    {
                        Name: "Task", ContainingType: null,
                        ContainingNamespace:
                        {
                            Name: "Tasks",
                            ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
                        }
                    } task
                } method || !TotalLoweringContext.IsTaskType(task) ||
                !HasPlainReferenceParameter(method) ||
                method.IsGenericMethod && (method.Arity != 1 || task.Arity != 1 ||
                    !SymbolEqualityComparer.Default.Equals(method.TypeParameters[0], task.TypeArguments[0])) ||
                HasNoPreconditions?.Invoke(method, _context) != true)
            { return null; }
        }
        return EmitDynamicDispatchAwait(operation, call, input!, compilation, block);
    }

    private TotalBodyValue EmitDynamicDispatchAwait(IAwaitOperation operation, IOperation call, IrTerm input,
        Compilation compilation, IrBlockId block, IrTerm? receiver = null)
    {
        var dispatched = EmitUnknownRuntimeCall(call, input, compilation.ObjectType, block, "dynamic-dispatch", receiver);
        return EmitUnknownAwait(operation, dispatched.Value, null, dispatched.Continuation);
    }

    private static bool HasPlainReferenceParameter(IMethodSymbol method)
    {
        return method.Parameters[0] is { RefKind: RefKind.None, IsParams: false, Type.IsReferenceType: true };
    }

    private TotalBodyValue? LowerAwaitedExactValue(IOperation operation, IOperation valueOperation, IrBlockId block, int depth, out TotalBodyValue value)
    {
        value = LowerBodyValue(valueOperation, block, depth + 1);
        return value.Classification.IsExact
            ? null
            : Approximate(operation, value.Continuation, value.Classification.Abstention);
    }

    internal TotalBodyValue EmitUnknownAwait(IOperation operation, IrTerm awaited, ITypeSymbol? result, IrBlockId block)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        awaited = RepositoryParameterGuard.NotNull(awaited, nameof(awaited));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        return EmitUnknownRuntimeCall(operation, awaited, result, block, AwaitMember);
    }

    private TotalBodyValue EmitUnknownRuntimeCall(IOperation operation, IrTerm argument, ITypeSymbol? result, IrBlockId block, string boundary, IrTerm? receiver = null)
    {
        return EmitUnknownRuntimeCall(operation, receiver == null ? [argument] : [receiver, argument], result, block, boundary);
    }

    private TotalBodyValue EmitUnknownRuntimeCall(IOperation operation, ImmutableArray<IrTerm> arguments, ITypeSymbol? result,
        IrBlockId block, string boundary, ImmutableArray<(int Ordinal, IrVarId? Local)> exposedOutputs = default)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var site = _context.Site(operation);
        var resultType = result != null ? _context.Type(result) : _factory.BooleanType;
        var member = _factory.GetOrCreateMemberSnapshot(_factory.CreateIdentity(), _factory.ObjectType,
            IrOpaqueCallSite.MemberName(boundary), resultType, true, [.. arguments.Select(static argument => argument.Type)]);
        _builder!.CallSnapshot(block, _context.OpaqueCallSite(operation, IrOpaqueCallEffects.All, boundary), null, member, null, arguments);
        // A dynamic callee can assign a reference argument before throwing.
        if (!exposedOutputs.IsDefaultOrEmpty)
        { ForgetOutputs(operation, block, exposedOutputs); }
        var throws = _context.Temporary(_factory.BooleanType);
        _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, throws);
        IrTerm value = _factory.Boolean(false);
        if (result != null)
        {
            var target = _context.Temporary(resultType);
            _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, target);
            value = _factory.Variable(target);
        }
        return ApplyRule(operation, new TotalScalarRule(value, [new(IrExceptionKind.Unknown, _factory.Variable(throws))],
            FrontendSubsetClassification.Exact), block);
    }

    internal const string AwaitMember = "await";
    private const string FromResultMember = "task-from-result";

    private TotalBodyValue? LowerCompletedAwait(IAwaitOperation operation, IOperation awaited, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        switch (awaited)
        {
            case IPropertyReferenceOperation { Property: { Name: "CompletedTask", IsStatic: true } property, Instance: null }
                when TotalLoweringContext.IsTaskType(property.ContainingType) && operation.Type?.SpecialType == SpecialType.System_Void:
                return new(_factory.Boolean(false), block, FrontendSubsetClassification.Exact);
            case IDefaultValueOperation
            {
                Type: INamedTypeSymbol
                {
                    Name: "ValueTask", Arity: 0, ContainingType: null,
                    ContainingNamespace:
                    {
                        Name: "Tasks",
                        ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
                    }
                } defaultValueTask
            }
                when TotalLoweringContext.IsTaskType(defaultValueTask) && operation.Type?.SpecialType == SpecialType.System_Void:
                return new(_factory.Boolean(false), block, FrontendSubsetClassification.Exact);
            case IObjectCreationOperation
            {
                Constructor:
                {
                    Parameters.Length: 0,
                    ContainingType: INamedTypeSymbol
                    {
                        Name: "ValueTask", Arity: 0, ContainingType: null,
                        ContainingNamespace:
                        {
                            Name: "Tasks",
                            ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
                        }
                    } emptyValueTask
                },
                Arguments.Length: 0, Initializer: null
            }
                when TotalLoweringContext.IsTaskType(emptyValueTask) && operation.Type?.SpecialType == SpecialType.System_Void:
                return new(_factory.Boolean(false), block, FrontendSubsetClassification.Exact);
            case IInvocationOperation { TargetMethod: { Name: "FromResult", IsStatic: true, Parameters.Length: 1 } method, Arguments.Length: 1 } call
                when TotalLoweringContext.IsTaskType(method.ContainingType) && method.ContainingType.Arity == 0 &&
                    TotalLoweringContext.IsTaskType(method.ReturnType) && operation.Type?.SpecialType != SpecialType.System_Void:
                {
                    if (LowerAwaitedExactValue(operation, call.Arguments[0].Value, block, depth, out var value) is { } approximate)
                    { return approximate; }
                    if (method.ContainingType is INamedTypeSymbol
                        {
                            Name: "Task", ContainingType: null,
                            ContainingNamespace:
                            {
                                Name: "Tasks",
                                ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
                            }
                        })
                    {
                        var member = _factory.GetOrCreateMember(_factory.CreateIdentity(), _factory.ObjectType,
                            IrOpaqueCallSite.MemberName(FromResultMember), _factory.BooleanType, true);
                        _builder!.Call(value.Continuation, _context.OpaqueCallSite(operation, IrOpaqueCallEffects.Allocates, FromResultMember), null, member, null);
                    }
                    return new(_context.BridgeValue(value.Value, _context.Type(operation.Type)), value.Continuation, FrontendSubsetClassification.Exact);
                }
            case IObjectCreationOperation { Constructor: { Parameters.Length: 1 } constructor, Arguments.Length: 1, Initializer: null } creation
                when TotalLoweringContext.IsTaskType(constructor.ContainingType) &&
                    constructor.ContainingType is INamedTypeSymbol
                    {
                        Name: "ValueTask", ContainingType: null,
                        ContainingNamespace:
                        {
                            Name: "Tasks",
                            ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
                        }
                    } &&
                    constructor.ContainingType.Arity == 1 &&
                    SymbolEqualityComparer.Default.Equals(constructor.Parameters[0].Type, constructor.ContainingType.TypeArguments[0]):
                {
                    if (LowerAwaitedExactValue(operation, creation.Arguments[0].Value, block, depth, out var value) is { } approximate)
                    { return approximate; }
                    return new(_context.BridgeValue(value.Value, _context.Type(operation.Type)), value.Continuation, FrontendSubsetClassification.Exact);
                }
            default:
                return null;
        }
    }

    internal static IOperation WithoutConfigureAwait(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation is IInvocationOperation
        {
            TargetMethod: { Name: "ConfigureAwait", IsStatic: false, IsExtensionMethod: false, ReducedFrom: null, Parameters.Length: 1 } configure,
            Instance: { } awaited,
            Arguments.Length: 1
        } invocation && configure.Parameters[0].Type.SpecialType == SpecialType.System_Boolean &&
            invocation.Arguments[0].Value.ConstantValue.HasValue &&
            TotalLoweringContext.IsTaskType(configure.ContainingType) ? awaited : operation;
    }
}
