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
        if (awaited.Type?.TypeKind == TypeKind.Dynamic)
        {
            return LowerDynamicDispatchAwait(operation, block, depth);
        }
        if (operation.Type.SpecialType != SpecialType.System_Void && !CSharpOperationSemantics.IsAdmittedReferenceReturnType(operation.Type))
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
        if (!AllowOpaqueCalls || _context.Compilation is not { } compilation ||
            operation.Parent is not IExpressionStatementOperation ||
            operation.Operation is not IDynamicInvocationOperation
            {
                Operation: IDynamicMemberReferenceOperation { TypeArguments.IsEmpty: true } member,
                Arguments.Length: 1,
                Syntax: Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax { ArgumentList.Arguments.Count: 1 } syntax
            } call || syntax.ArgumentList.Arguments[0].RefKindKeyword.RawKind != 0)
        { return null; }

        var owner = member.Instance == null ? member.ContainingType as INamedTypeSymbol : _context.Target.ContainingType;
        var receiver = member.Instance == null ? null : _context.ThisValue();
        if (owner is not { TypeKind: TypeKind.Class, IsGenericType: false } || owner.GetMembers(member.MemberName).IsEmpty ||
            member.Instance != null && (receiver == null || member.Instance is not IInstanceReferenceOperation
                { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }))
        { return null; }

        var argument = call.Arguments[0];
        if (argument is IConversionOperation
            {
                OperatorMethod: null, IsTryCast: false, Type.TypeKind: TypeKind.Dynamic,
                Conversion: { Exists: true, IsUserDefined: false, IsImplicit: true }
            } cast)
        { argument = cast.Operand; }
        if (argument is not (ILocalReferenceOperation { Local.RefKind: RefKind.None } or
                IParameterReferenceOperation { Parameter.RefKind: RefKind.None }) || argument.Type?.IsReferenceType != true ||
            argument is IParameterReferenceOperation parameter && !_context.OwnsParameter(parameter.Parameter) ||
            Reject(argument, depth + 1) != FrontendAbstention.None || !TryLeaf(argument, TotalParameterState.Current, out var input))
        { return null; }

        // The binder may select any applicable overload. Every candidate must admit this call without a precondition.
        for (var current = owner; current != null; current = current.BaseType)
        {
            foreach (var candidate in current.GetMembers(member.MemberName))
            {
                if (candidate is not IMethodSymbol
                    {
                        MethodKind: MethodKind.Ordinary, IsExtern: false, IsVirtual: false, IsOverride: false, IsAbstract: false,
                        DeclaringSyntaxReferences.Length: 1, Parameters.Length: 1, ReturnType: INamedTypeSymbol task
                    } method || member.Instance == null && !method.IsStatic || !TotalLoweringContext.IsTaskType(task) ||
                    method.Parameters[0] is not { RefKind: RefKind.None, IsParams: false, Type.IsReferenceType: true } ||
                    method.IsGenericMethod && (method.Arity != 1 || task.Arity != 1 ||
                        !SymbolEqualityComparer.Default.Equals(method.TypeParameters[0], task.TypeArguments[0])) ||
                    HasNoPreconditions?.Invoke(method, _context) != true)
                { return null; }
            }
        }
        var dispatched = EmitUnknownRuntimeCall(call, input!, compilation.ObjectType, block, "dynamic-dispatch", receiver);
        return EmitUnknownAwait(operation, dispatched.Value, null, dispatched.Continuation);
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
        if (awaited.Type is not INamedTypeSymbol task || !TotalLoweringContext.IsTaskType(task))
        { return null; }
        var result = operation.Type!;
        if (awaited is IPropertyReferenceOperation { Instance: null, Property: { IsStatic: true, Name: "CompletedTask" } property } &&
                TotalLoweringContext.IsTaskType(property.ContainingType) ||
            task.Name == "ValueTask" && awaited is IDefaultValueOperation or
                IObjectCreationOperation { Constructor.Parameters.IsEmpty: true, Arguments.IsEmpty: true, Initializer: null })
        {
            if (result.SpecialType != SpecialType.System_Void && CSharpOperationSemantics.IsOpaqueDomain(result))
            { return null; }
            var empty = result.SpecialType == SpecialType.System_Void
                ? _factory.Boolean(false) : CSharpOperationSemantics.DefaultValue(_factory, _context.Type(result));
            return new(empty, block, FrontendSubsetClassification.Exact);
        }
        var payload = awaited switch
        {
            IInvocationOperation { TargetMethod: { Name: "FromResult", IsStatic: true, ContainingType: { Arity: 0 } owner }, Arguments.Length: 1 } call
                when TotalLoweringContext.IsTaskType(owner) => call.Arguments[0],
            IObjectCreationOperation { Constructor.Parameters.Length: 1, Arguments.Length: 1, Initializer: null } creation
                when task.Name == "ValueTask" => creation.Arguments[0],
            _ => null
        };
        if (payload?.Parameter is not { } parameter || !SymbolEqualityComparer.Default.Equals(parameter.Type, result))
        { return null; }
        if (LowerAwaitedExactValue(operation, payload.Value, block, depth, out var value) is { } approximate)
        { return approximate; }
        if (task.Name == "Task")
        {
            var member = _factory.GetOrCreateMember(_factory.CreateIdentity(), _factory.ObjectType,
                IrOpaqueCallSite.MemberName(FromResultMember), _factory.BooleanType, true);
            _builder!.Call(value.Continuation, _context.OpaqueCallSite(operation, IrOpaqueCallEffects.Allocates, FromResultMember), null, member, null);
        }
        return new(_context.BridgeValue(value.Value, _context.Type(result)), value.Continuation, FrontendSubsetClassification.Exact);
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
