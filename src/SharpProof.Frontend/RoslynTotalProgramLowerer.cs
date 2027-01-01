namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalProgramLowerer(TotalLoweringContext context, CancellationToken cancellationToken,
    TotalSourceCallSession? calls = null, bool externalFilterSearch = false,
    Func<IMethodSymbol, bool>? preserveSourceCall = null, ImmutableArray<TotalShadowCallHop> shadowAncestry = default, bool? captureShadowCallAncestry = null)
{
    private static readonly string[] s_cfgBlockNames = CreateCfgBlockNames();

    private static string[] CreateCfgBlockNames()
    {
        var names = new string[64];
        for (var i = 0; i < names.Length; i++)
        { names[i] = "cfg:" + i.ToString(CultureInfo.InvariantCulture); }
        return names;
    }

    private static string CfgBlockName(int ordinal)
    {
        return (uint)ordinal < (uint)s_cfgBlockNames.Length
            ? s_cfgBlockNames[ordinal]
            : "cfg:" + ordinal.ToString(CultureInfo.InvariantCulture);
    }

    private readonly TotalLoweringContext _context = context ?? throw new ArgumentNullException(nameof(context));
    private readonly ImmutableArray<TotalShadowCallHop> _shadowAncestry = shadowAncestry.IsDefault ? [] : shadowAncestry;
    private readonly bool _captureShadowCallAncestry = captureShadowCallAncestry ?? context.CaptureShadowCallAncestry;
    private IrProgramBuilder _builder = new(context.Factory);
    private readonly ImmutableArray<FrontendProgramAbstention>.Builder _abstentions = ImmutableArray.CreateBuilder<FrontendProgramAbstention>(0);
    private Dictionary<BasicBlock, IrBlockId> _blocks = null!;
    private RoslynTotalExpressionLowerer _expressions = null!;
    private readonly CancellationToken _cancellationToken = cancellationToken;
    private readonly TotalSourceCallSession? _calls = calls;
    private readonly bool _externalFilterSearch = externalFilterSearch;
    private readonly Func<IMethodSymbol, bool>? _preserveSourceCall = preserveSourceCall;
    private ImmutableDictionary<IrCallInstruction, IMethodSymbol>.Builder? _preservedSourceCalls;
    private ImmutableDictionary<IrAssignInstruction, TotalCallPrecondition>.Builder? _callPreconditions;
    private HashSet<IrVarId>? _sharedCapturedCells;
    private HashSet<CaptureId>? _mergedCaptures;

    private void AddPreservedSourceCall(IrCallInstruction call, IMethodSymbol method)
    { (_preservedSourceCalls ??= ImmutableDictionary.CreateBuilder<IrCallInstruction, IMethodSymbol>()).AddUnique(call, method); }

    private void AddCallPrecondition(IrAssignInstruction marker, TotalCallPrecondition obligation)
    { (_callPreconditions ??= ImmutableDictionary.CreateBuilder<IrAssignInstruction, TotalCallPrecondition>()).AddUnique(marker, obligation); }

    private void AddSharedCapturedCell(IrVarId variable)
    { (_sharedCapturedCells ??= []).Add(variable); }
    private SourceCallFrame? _frame;
    private OperationId? _regionStructural;
    private IrBlockId _ordinaryExceptionalExit;
    private bool _constructionLimitExceeded;
    private CSharpInvocationEmissionPolicy? _emission;
    private Compilation? _emissionCompilation;
    private CompilerElisionContinuationPlanner _compilerElision = null!;
    private readonly TotalRegionWork _regionWork = new(cancellationToken, calls);

    internal bool StopAtFirstAbstention { get; init; }
    internal bool CompactIr { get; init; }

    private static bool IsCoalescingArrayElement(ITypeSymbol? type)
    {
        var underlying = CompilerIdentityBridge.GetNullableUnderlyingType(type);
        return type?.TypeKind == TypeKind.Dynamic ||
            type is { TypeKind: TypeKind.Class or TypeKind.Interface, SpecialType: not SpecialType.System_Object } ||
            type is ITypeParameterSymbol { IsReferenceType: true, AllowsRefLikeType: false } ||
            CSharpOperationSemantics.IsScalar(underlying) || underlying?.SpecialType == SpecialType.System_Double;
    }

    private static bool IsBranchingArrayStore(IArrayElementReferenceOperation element)
    {
        element = RepositoryParameterGuard.NotNull(element, nameof(element));
        var vector = element.ArrayReference.Type is IArrayTypeSymbol { IsSZArray: true };
        var parent = element.Syntax.Parent;
        while (parent is Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax)
        { parent = parent.Parent; }
        if (parent?.RawKind == (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.CoalesceAssignmentExpression)
        { return vector && IsCoalescingArrayElement(element.Type); }
        return parent?.RawKind == (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.SimpleAssignmentExpression &&
            element.Type is { } valueType &&
            (CSharpOperationSemantics.IsValueDomain(valueType) || CSharpOperationSemantics.IsNestedVector(valueType) ||
                vector && (CSharpOperationSemantics.IsMixedArrayType(valueType) || valueType.TypeKind == TypeKind.Dynamic));
    }

    // Compound-assignment counterpart of IsBranchingArrayStore: the same
    // branching-RHS capture shape, but the parent is a compound assignment
    // expression and the element type matches the compound dispatch gate
    // (value type or string) in TryLowerPropertyAndElement.
    private static bool IsBranchingArrayCompound(IArrayElementReferenceOperation element)
    {
        element = RepositoryParameterGuard.NotNull(element, nameof(element));
        var parent = element.Syntax.Parent;
        while (parent is Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax)
        { parent = parent.Parent; }
        return parent is Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax assignment &&
            assignment.Kind() is not (Microsoft.CodeAnalysis.CSharp.SyntaxKind.SimpleAssignmentExpression or
                Microsoft.CodeAnalysis.CSharp.SyntaxKind.CoalesceAssignmentExpression) &&
            element.Type is { } valueType &&
            (CSharpOperationSemantics.IsValueDomain(valueType) || CSharpOperationSemantics.IsNestedVector(valueType) ||
                valueType.SpecialType == SpecialType.System_String);
    }

    private bool IsRootBody()
    {
        return _calls?.IsRoot(_context.Target) != false;
    }

    private IInvocationOperation? _leadingAwaitedCall;
    private IOperation? _leadingRefCall;

    private static bool IsProtectedRegionKind(ControlFlowRegionKind kind)
    {
        return kind is not (ControlFlowRegionKind.Root or ControlFlowRegionKind.LocalLifetime);
    }

    private static bool IsUnprotectedRegion(ControlFlowRegion? region)
    {
        for (; region != null; region = region.EnclosingRegion)
        {
            if (IsProtectedRegionKind(region.Kind))
            { return false; }
        }
        return true;
    }

    // A beforefieldinit initializer can run at any point up to the first
    // access. Only move its unknown effects to the first observable evaluation.
    // This runs on the entry path, outside protected regions and inlined callees.
    private IOperation? LeadingOperation(ControlFlowGraph graph)
    {
        // Anonymous-function roots cannot take unknown initializers through the
        // session flag, but their leading operation still identifies the first
        // access for the leading-initializer allowance.
        if ((_calls?.UnknownInitializerCalls != true &&
                _context.Target.MethodKind != MethodKind.AnonymousFunction) || !IsRootBody() ||
            CSharpOperationSemantics.HasSynchronizedEntry(_context.Target) ||
            _context.Target.MethodKind == MethodKind.StaticConstructor ||
            _context.Target.MethodKind == MethodKind.Constructor &&
                !CSharpOperationSemantics.ChainsToThis(_context.Target, _cancellationToken) &&
                (_context.Target.ContainingType.TypeKind != TypeKind.Class ||
                    !CSharpOperationSemantics.IsPlainConstructor(_context.Target, _cancellationToken)) ||
            graph.Blocks[0].FallThroughSuccessor is not { FinallyRegions.IsEmpty: true, Destination: { Predecessors.Length: 1 } first } ||
            !IsUnprotectedRegion(first.EnclosingRegion))
        { return null; }
        var current = FirstObservation(first);
        // Entry stores in straight-line blocks before the first observation do
        // not observe state; the leading operation is in a successor block.
        var block = first;
        for (var remaining = graph.Blocks.Length; current == null && remaining > 0 &&
            block.FallThroughSuccessor is
            {
                Semantics: ControlFlowBranchSemantics.Regular, FinallyRegions.IsEmpty: true, Destination: { } next
            } && next.Predecessors.Length == 1 && !ReferenceEquals(next, block) &&
            IsUnprotectedRegion(next.EnclosingRegion); remaining--)
        {
            block = next;
            current = FirstObservation(block);
        }
        // Evaluating this as a simple store target cannot observe state. A
        // setter runs after the RHS. Ref getters and index arguments do not.
        if (current is ISimpleAssignmentOperation
            {
                IsRef: false,
                Target: IMemberReferenceOperation
                {
                    Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance },
                    Member: IFieldSymbol { RefKind: RefKind.None } or
                        IPropertySymbol { IsIndexer: false, ReturnsByRef: false, ReturnsByRefReadonly: false }
                }
            } assignment && (_context.Target.MethodKind == MethodKind.Constructor ||
                assignment.Target is IFieldReferenceOperation { Instance.Type.IsReferenceType: true }))
        { current = assignment.Value; }
        if (_context.Target is { MethodKind: MethodKind.Ordinary, IsStatic: false, IsAsync: false } &&
            current is IInvocationOperation
            {
                IsVirtual: false,
                TargetMethod: { MethodKind: MethodKind.Ordinary, IsStatic: false, IsAsync: false, ContainingType.TypeKind: TypeKind.Class }
            } call && EntryReceiverStorage(call.Instance) is { } field &&
            call.Arguments.All(static argument => IsIdentityByValueArgument(argument) &&
                IsEntryInput(argument.Value)) &&
            _emission?.IsElided(call) == false)
        { _leadingReceiverCall = (call, field); }
        return current;
    }

    private (IInvocationOperation Call, IFieldSymbol Field)? _leadingReceiverCall;

    private ImmutableArray<IInvocationOperation> _straightlineStaticCalls = [];

    private bool IsStraightlineStaticCall(IOperation invocation)
    {
        foreach (var call in _straightlineStaticCalls)
        {
            if (ReferenceEquals(call, invocation))
            { return true; }
        }
        return false;
    }

    // A beforefieldinit initializer may run before the first access to its
    // type, which need not be the first observation in the body. On the
    // straightline entry path (single-predecessor blocks before the first
    // branch, outside protected regions), a later static call on such a type
    // can therefore keep the unknown-initializer boundary at the call site,
    // like a leading call. Branch joins, loops and protected regions are not
    // straightline and keep their existing abstentions.
    private ImmutableArray<IInvocationOperation> StraightlineStaticCalls(ControlFlowGraph graph)
    {
        if (_calls?.UnknownInitializerCalls != true || !IsRootBody() ||
            CSharpOperationSemantics.HasSynchronizedEntry(_context.Target) ||
            _context.Target.MethodKind == MethodKind.StaticConstructor || _context.Target.IsAsync)
        { return []; }
        var calls = ImmutableArray.CreateBuilder<IInvocationOperation>();
        var visited = new HashSet<BasicBlock>();
        var block = graph.Blocks[0];
        var expectedPredecessors = 0;
        while (block != null && visited.Add(block))
        {
            if (block.Predecessors.Length != expectedPredecessors ||
                block.ConditionKind != ControlFlowConditionKind.None ||
                !IsUnprotectedRegion(block.EnclosingRegion))
            { break; }
            foreach (var operation in block.Operations)
            { Collect(operation); }
            if (block.BranchValue != null)
            { Collect(block.BranchValue); }
            var fallThrough = block.FallThroughSuccessor;
            if (fallThrough == null || fallThrough.Semantics != ControlFlowBranchSemantics.Regular)
            { break; }
            block = fallThrough.Destination;
            expectedPredecessors = 1;
        }
        return calls.ToImmutable();

        // `preceding` carries the receiver and earlier argument values of
        // every enclosing invocation or object creation, in evaluation
        // order. A nested call is evaluated only after all of them, so
        // IsQualifying tests them like the call's own arguments.
        void Collect(IOperation node, ImmutableArray<IOperation> preceding = default)
        {
            if (preceding.IsDefault)
            { preceding = ImmutableArray<IOperation>.Empty; }
            // Only the guaranteed operand executes on every path; the other
            // arms are not straightline observations. See GuaranteedOperand.
            if (GuaranteedOperand(node) is { } guaranteed)
            {
                Collect(guaranteed, preceding);
                return;
            }
            switch (node)
            {
                case IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr } binary:
                    Collect(binary.LeftOperand, preceding);
                    return;
                case ISwitchExpressionOperation:
                    return;
            }
            if (node is IInvocationOperation qualifying && IsQualifying(qualifying, preceding))
            { calls.Add(qualifying); }
            if (node is IInvocationOperation or IObjectCreationOperation)
            {
                var prior = preceding;
                foreach (var child in node.ChildOperations)
                {
                    Collect(child, prior);
                    prior = prior.Add(child is IArgumentOperation argument ? argument.Value : child);
                }
            }
            else
            {
                foreach (var child in node.ChildOperations)
                { Collect(child, preceding); }
            }
        }

        bool IsQualifying(IInvocationOperation call, ImmutableArray<IOperation> preceding)
        {
            var method = call.TargetMethod;
            return method is { MethodKind: MethodKind.Ordinary, IsStatic: true, IsAsync: false, IsVirtual: false, IsAbstract: false, IsExtern: false } &&
                !method.ContainingType.IsGenericType &&
                !call.IsVirtual &&
                !_context.IsSpecificationOperation(call) &&
                // Arguments (and every enclosing receiver or earlier argument
                // of a nested call) are evaluated before the call. A
                // beforefieldinit initializer may run at or sometime before
                // the first access to its type (ECMA-335 II 10.5.3.2), and
                // the entry cover-call already relies on that timing, so an
                // argument keeps the leading-call ordering when it is an
                // entry input or a plain field read rooted at one on some
                // other type. Dispatch (invocations, virtual getters) and
                // reads of the callee type's own storage do not.
                call.Arguments.All(argument => IsIdentityByValueArgument(argument) &&
                    IsEntryRootedRead(argument.Value, method.ContainingType)) &&
                preceding.All(precedingValue => IsEntryRootedRead(precedingValue, method.ContainingType)) &&
                _calls!.MayRunLeadingCallInitializer(method.ContainingType) &&
                _calls.CanTakeLeadingInitializer(method.ContainingType) &&
                !IsWithinCallerTypeInitialization(method.ContainingType);
        }

        // An entry input, or a non-static field / getter-field property read
        // rooted at one, on a type other than the callee's. The read resolves
        // to a plain field value: no dispatch executes in the argument.
        static bool IsEntryRootedRead(IOperation value, INamedTypeSymbol calleeType, int depth = 0)
        {
            if (depth > 8)
            { return false; }
            if (IsEntryInput(value))
            { return true; }
            return value switch
            {
                IParenthesizedOperation parenthesized =>
                    IsEntryRootedRead(parenthesized.Operand, calleeType, depth + 1),
                IConversionOperation { OperatorMethod: null, Conversion.IsImplicit: true } conversion =>
                    IsEntryRootedRead(conversion.Operand, calleeType, depth + 1),
                IFieldReferenceOperation { Field: { IsStatic: false, IsVolatile: false, RefKind: RefKind.None } field, Instance: { } instance }
                    when !SymbolEqualityComparer.Default.Equals(field.ContainingType.OriginalDefinition, calleeType.OriginalDefinition) =>
                    IsEntryRootedRead(instance, calleeType, depth + 1),
                IPropertyReferenceOperation { Property: { IsStatic: false, RefKind: RefKind.None } property, Arguments.IsEmpty: true, Instance: { } instance }
                    when !SymbolEqualityComparer.Default.Equals(property.ContainingType.OriginalDefinition, calleeType.OriginalDefinition) &&
                        CSharpOperationSemantics.GetterField(property, admits: static field => !field.IsVolatile && field.RefKind == RefKind.None) is { IsReadOnly: true, AssociatedSymbol: IPropertySymbol } =>
                    IsEntryRootedRead(instance, calleeType, depth + 1),
                IArrayElementReferenceOperation element =>
                    IsEntryRootedRead(element.ArrayReference, calleeType, depth + 1) &&
                    element.Indices.All(index => IsEntryRootedRead(index, calleeType, depth + 1)),
                _ => false
            };
        }
    }

    // The initializer may run before any earlier observation, so cover it at
    // entry (like a leading call) rather than only at a later call site: an
    // observation stored before the call must not keep its pre-initializer
    // value. Pure callees keep the existing unchecked-inline path.
    private IrBlockId InitializeLaterStraightlineCalls(IrBlockId entry)
    {
        if (_straightlineStaticCalls.IsEmpty || _calls?.UnknownInitializerCalls != true ||
            !_expressions.AllowOpaqueCalls || !IsRootBody() || _context.Target.IsAsync)
        { return entry; }
        var emitted = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        if (_initializedCallOwner is { } initialized)
        { emitted.Add(initialized); }
        foreach (var call in _straightlineStaticCalls)
        {
            var method = call.TargetMethod;
            var owner = method.ContainingType;
            if (emitted.Contains(owner) || !TouchesStaticStorage(method))
            { continue; }
            if (_calls.TryTakeLeadingInitializer(owner) is { } initializer)
            {
                emitted.Add(owner);
                SpendRegion();
                entry = _expressions.EmitOpaqueCall(call, initializer, [], entry, null, IrOpaqueCallEffects.All).Continuation;
            }
        }
        return entry;

        bool TouchesStaticStorage(IMethodSymbol target)
        {
            target = target.PartialImplementationPart ?? target;
            return target.DeclaringSyntaxReferences.Length != 1 ||
                !_calls!.HasNoBeforeFieldInitStaticAccess(target, target.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken));
        }
    }

    private static IFieldSymbol? EntryReceiverStorage(IOperation? receiver)
    {
        if (receiver is not IMemberReferenceOperation
            {
                Type.IsReferenceType: true,
                Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance, Type.IsReferenceType: true }
            } member)
        { return null; }
        var field = member switch
        {
            IFieldReferenceOperation direct => direct.Field,
            IPropertyReferenceOperation { Arguments.IsEmpty: true, Property.RefKind: RefKind.None } property =>
                CSharpOperationSemantics.GetterField(property.Property),
            _ => null
        };
        return field is { IsStatic: false, IsVolatile: false, RefKind: RefKind.None, Type.IsReferenceType: true }
            ? field : null;
    }

    private IOperation? FirstObservation(BasicBlock block, bool skipEntryGuards = false)
    {
        foreach (var operation in block.Operations)
        {
            var expression = operation is IExpressionStatementOperation statement ? statement.Operation : operation;
            // A plain class constructor has no earlier instance initializer or
            // user base call. The parameterless object constructor is inert.
            if (_context.IsSpecificationOperation(expression) ||
                _context.Target.MethodKind == MethodKind.Constructor && CSharpOperationSemantics.IsObjectConstructorCall(expression) ||
                skipEntryGuards && (IsEntryCapture(operation, static value => IsEntryStringRead(value)) || IsEntryCapture(operation, static value => IsEntrySelectorRead(value)) ||
                    IsEntryCapture(operation, static value => IsEntryInput(value)) ||
                    operation is IExpressionStatementOperation { Operation: IInvocationOperation guard } && IsEntryNullGuard(guard)) ||
                expression is ISimpleAssignmentOperation { IsRef: false } assignment && IsEntryStore(assignment, skipEntryGuards))
            { continue; }
            return expression;
        }
        return block.BranchValue;
    }

    private static bool IsEntryStore(ISimpleAssignmentOperation assignment, bool guarded)
    {
        if (assignment.Target is not ILocalReferenceOperation { Local.RefKind: RefKind.None } &&
            !(guarded && assignment.Target is IParameterReferenceOperation { Parameter.RefKind: RefKind.None }))
        { return false; }

        // A readonly field of the current class instance is stable across an
        // initializer. Another receiver could be null, and a struct can change.
        // Reading an element of an entry array cannot trigger another type's
        // initializer either; the copied local is then an entry value.
        return IsEntryInput(assignment.Value) || guarded && assignment.Value is IFieldReferenceOperation
        {
            Field: { IsStatic: false, IsReadOnly: true, RefKind: RefKind.None },
            Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance, Type.IsReferenceType: true }
        } || guarded && assignment.Value is IArrayElementReferenceOperation element &&
            IsEntryArrayElementRead(element);
    }

    // An array element read from an entry array with entry indices cannot
    // trigger another type's initializer; callers that copy it into a local
    // or consume it as a single observation hold an entry value afterwards.
    private static bool IsEntryArrayElementRead(IArrayElementReferenceOperation element)
    {
        return IsEntryInput(element.ArrayReference) &&
            element.Indices.All(static index => IsEntryInput(index));
    }

    // A by-value argument passed through without conversion: the value the
    // callee receives is exactly the value the caller evaluated.
    private static bool IsIdentityByValueArgument(IArgumentOperation argument)
    {
        return argument.Parameter is { RefKind: RefKind.None } && argument.InConversion.IsIdentity;
    }

    // On the successful path a null guard only inspects arguments. The
    // throw path cannot reach a later read. Recognize the body, not a name
    // or attribute, and still lower the original invocation and exception.
    private bool IsEntryNullGuard(IInvocationOperation call)
    {
        var method = call.TargetMethod;
        if (_context.Compilation is not { } compilation || call.Instance != null || !method.IsStatic ||
            method.MethodKind != MethodKind.Ordinary || method.IsAsync || method.IsExtern ||
            call.Arguments.Length != method.Parameters.Length ||
            CSharpOperationSemantics.HasSynchronizedEntry(method) ||
            call.Arguments.Any(static argument => !IsIdentityByValueArgument(argument) ||
                !IsEntryInput(argument.Value)))
        { return false; }
        if (TryMatchBclGuard(method, compilation) == BclGuardKind.ThrowIfNull)
        { return IsReferenceGuardArgument(call); }
        if (method.DeclaringSyntaxReferences.Length != 1 || !method.ContainingType.StaticConstructors.IsEmpty ||
            !SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, compilation.Assembly))
        { return false; }
        var syntax = method.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken);
        var model = Host.CompilationModelProvider.GetSemanticModel(compilation, syntax.SyntaxTree);
        if (model.GetOperation(syntax, _cancellationToken) is not IMethodBodyOperation bodyOperation)
        { return false; }
        var body = (bodyOperation.BlockBody ?? bodyOperation.ExpressionBody)?.Operations ?? default;
        if (body.Length == 2 &&
            body[0] is IConditionalOperation
            {
                Condition: IIsPatternOperation
                {
                    Value: IParameterReferenceOperation checkedValue,
                    Pattern: IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } }
                },
                WhenTrue: var failure,
                WhenFalse: null
            } &&
            body[1] is IReturnOperation { ReturnedValue: IParameterReferenceOperation returned })
        {
            return IsThrowOnly(failure) &&
                SymbolEqualityComparer.Default.Equals(checkedValue.Parameter, returned.Parameter) &&
                _calls?.HasNoPreconditions(_context, method) == true;
        }
        // The coalesce form of the same guard: return the parameter unless
        // it is null, in which case the fallback throws.
        var result = body.Length == 1 && body[0] is IReturnOperation { ReturnedValue: var returnedValue }
            ? returnedValue : body.Length == 1 ? body[0] : null;
        return Unwrap(result) is ICoalesceOperation coalesce &&
            Unwrap(coalesce.Value) is IParameterReferenceOperation && IsThrowOnly(coalesce.WhenNull) &&
            _calls?.HasNoPreconditions(_context, method) == true;

        static IOperation? Unwrap(IOperation? operation) =>
            operation is IConversionOperation { OperatorMethod: null } conversion ? conversion.Operand :
            operation is IParenthesizedOperation parenthesized ? parenthesized.Operand : operation;

        static bool IsThrowOnly(IOperation operation) =>
            Unwrap(operation) is IThrowOperation ||
            operation is IBlockOperation { Operations.Length: 1 } block && block.Operations[0] is IThrowOperation;
    }

    // An overloaded comparison can be an entry guard when all it does is
    // compare fields of value copies. Check the actual source body and trap
    // any calls or storage reads that can observe initializer effects.
    private bool IsEntryValueComparison(IOperation value, int depth = 0)
    {
        if (depth > 8)
        { return false; }
        if (IsEntryInput(value))
        { return true; }
        if (value is IPropertyReferenceOperation { Property.IsStatic: true } property &&
            CSharpOperationSemantics.StaticGetOnlyAutoPropertyField(property.Property) is
                { IsReadOnly: true, Type.IsValueType: true } field &&
            CSharpOperationSemantics.IsStaticFieldReadAfterInitialization(field))
        {
            return SymbolEqualityComparer.Default.Equals(field.ContainingType, _context.Target.ContainingType) ||
                _calls?.HasNoTypeInitialization(field.ContainingType) == true;
        }
        if (value is IFieldReferenceOperation
            {
                Field: { IsStatic: false, IsReadOnly: true, IsVolatile: false, RefKind: RefKind.None, Type.IsValueType: true },
                Instance: { Type.IsValueType: true } receiver
            })
        { return IsEntryValueComparison(receiver, depth + 1); }
        if (value is IBinaryOperation
            {
                OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals or
                    BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr,
                IsChecked: false
            } binary)
        {
            return IsEntryValueComparison(binary.LeftOperand, depth + 1) &&
                IsEntryValueComparison(binary.RightOperand, depth + 1) &&
                (binary.OperatorMethod == null || IsComparisonMethod(binary.OperatorMethod));
        }
        return value is IInvocationOperation
            {
                IsVirtual: false, Instance: { Type.IsValueType: true } instance,
                TargetMethod: { IsReadOnly: true } target,
                Arguments.Length: 1
            } call && IsEntryValueComparison(instance, depth + 1) &&
            IsEntryValueComparison(call.Arguments[0].Value, depth + 1) && IsComparisonMethod(target);

        bool IsComparisonMethod(IMethodSymbol method)
        {
            if (_context.Compilation is not { } compilation || method.ContainingType.TypeKind != TypeKind.Struct ||
                !CSharpOperationSemantics.IsModeledStruct(method.ContainingType) ||
                method.ReturnType.SpecialType != SpecialType.System_Boolean || method.DeclaringSyntaxReferences.Length != 1 ||
                method.Parameters.Any(static parameter => parameter.RefKind != RefKind.None) ||
                CSharpOperationSemantics.HasSynchronizedEntry(method) ||
                !SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, compilation.Assembly) ||
                _calls?.HasNoTypeInitialization(method.ContainingType) != true)
            { return false; }
            var syntax = method.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken);
            var model = Host.CompilationModelProvider.GetSemanticModel(compilation, syntax.SyntaxTree);
            return model.GetOperation(syntax, _cancellationToken) is IMethodBodyOperation body &&
                (body.BlockBody ?? body.ExpressionBody) is { Operations.Length: 1 } block &&
                block.Operations[0] is IReturnOperation { ReturnedValue: { } returned } &&
                _calls.HasNoPreconditions(_context, method) && IsEntryValueComparison(returned, depth + 1);
        }
    }

    private IPropertyReferenceOperation? _guardedEntryProperty;

    // The single captured-entry rule: a capture of an entry input (a
    // conditional-access receiver or a switch governing value). The guarded
    // prefix and the entry-guard skip in FirstObservation share it.
    private static CaptureId? CapturedEntryId(IOperation? operation) =>
        operation is IFlowCaptureOperation capture && IsEntryInput(capture.Value) ? capture.Id : null;

    // A branch on entry values cannot observe an implicit initializer. Keep
    // the effects on the path that reaches the first read or call. A guarded
    // operation cannot establish initialization on another path or at a join.
    private ImmutableArray<IOperation> GuardedInitializations(ControlFlowGraph graph, IOperation? leading)
    {
        if (_context.Target.IsAsync ||
            _context.Target.MethodKind is not (MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation) ||
            graph.Blocks[0].FallThroughSuccessor?.Destination is not { } first)
        { return []; }
        // Entry stores before the first branch leave no leading operation in
        // the first block. Seed the prefix from that fallthrough block when
        // nothing observable precedes the branch the traversal then checks.
        var entryOnlyFallthrough = leading == null && first.ConditionKind == ControlFlowConditionKind.None &&
            first.BranchValue == null && FirstObservation(first, skipEntryGuards: true) == null &&
            _calls?.UnknownInitializerCalls == true && IsRootBody() &&
            !CSharpOperationSemantics.HasSynchronizedEntry(_context.Target);
        if (leading == null && !entryOnlyFallthrough)
        { return []; }

        // An instance method can first copy an element of an entry array or a
        // readonly field of this into a local. Neither read can trigger the
        // callee type's initializer, so a later this/base call can still take it.
        var benignStore = !_context.Target.IsStatic && leading is ISimpleAssignmentOperation benign &&
            IsEntryStore(benign, guarded: true);

        // A conditional-access receiver or switch governing value is captured
        // from an entry input before any branch can observe an initializer.
        // Only this capture can stand in for an entry value on the guarded path.
        CaptureId? capturedEntry = CapturedEntryId(leading);
        // A switch discriminant is captured once before the case tests. Resolve
        // those references to their definitions so a test on an entry value is
        // recognized below even though the capture reference itself is not one.
        var captureValues = new Dictionary<CaptureId, IOperation>();
        foreach (var block in graph.Blocks)
        {
            foreach (var captured in block.Operations.OfType<IFlowCaptureOperation>())
            { captureValues[captured.Id] = captured.Value; }
        }

        // A local assigned exactly once from a by-value parameter carries
        // that entry input: its Nullable<T>.HasValue/Value accesses guard
        // and cover exactly like the parameter's own. Any second assignment
        // disqualifies it.
        var localComparer = (IEqualityComparer<ILocalSymbol>)SymbolEqualityComparer.Default;
        var nullableLocalInputs = graph.Blocks.SelectMany(static block => block.Operations)
            .SelectMany(static operation => operation.DescendantsAndSelf().OfType<ISimpleAssignmentOperation>())
            .Where(static assignment => assignment is { IsRef: false, Target: ILocalReferenceOperation { Local.RefKind: RefKind.None } })
            .GroupBy(static assignment => ((ILocalReferenceOperation)assignment.Target).Local, localComparer)
            .Where(static stores => stores.Count() == 1 &&
                stores.First().Value is IParameterReferenceOperation { Parameter.RefKind: RefKind.None })
            .ToDictionary(static stores => stores.Key,
                static stores => ((IParameterReferenceOperation)stores.First().Value).Parameter, localComparer);

        // Transparent wrappers keep the identity of the parameter or its copy.
        IParameterSymbol? NullableInputOf(IOperation instance) => UnwrapEntryTransparentWrappers(instance) switch
        {
            IParameterReferenceOperation { Parameter.RefKind: RefKind.None } parameter => parameter.Parameter,
            ILocalReferenceOperation { Local.RefKind: RefKind.None } local when
                nullableLocalInputs.TryGetValue(local.Local, out var copied) => copied,
            _ => null
        };

        if (!entryOnlyFallthrough && capturedEntry == null && !benignStore && !IsGuardOperation(leading!) && !IsEntryCapture(leading!, static value => IsEntryStringRead(value)) &&
            !IsEntryCapture(leading!, static value => IsEntrySelectorRead(value)) && leading is not IInvocationOperation { Parent: IExpressionStatementOperation })
        { return []; }

        var prefix = new HashSet<BasicBlock> { graph.Blocks[0] };
        var pending = new HashSet<BasicBlock> { first };
        var guarded = ImmutableArray.CreateBuilder<IOperation>();
        foreach (var block in graph.Blocks)
        {
            if (!block.IsReachable || block.Predecessors.IsEmpty || !IsUnprotectedRegion(block.EnclosingRegion) ||
                block.Predecessors.Any(edge => !prefix.Contains(edge.Source) || !edge.FinallyRegions.IsEmpty ||
                    edge.Semantics != ControlFlowBranchSemantics.Regular))
            { continue; }

            var (operation, isPrefix, candidate) = FirstCandidate(block, leading, capturedFirst: block == first && capturedEntry != null);
            if (isPrefix)
            { ExtendPrefix(block); }
            else if (operation is IInvocationOperation benignCall && IsBenignGuardedCall(benignCall) && BlockIsBenignCallOnly(block) &&
                (block != first || block.BranchValue is IBinaryOperation or IUnaryOperation or IIsPatternOperation or IIsNullOperation))
            {
                // A branch-local call on an entry-held receiver with only
                // entry/selector arguments cannot trigger a source type
                // initializer, so the join after it stays on the guarded path.
                ExtendPrefix(block);
                ScanForGuardedRead(block.BranchValue);
            }
            else if (candidate != null)
            {
                if (candidate is IFieldReferenceOperation fieldRead &&
                    CSharpOperationSemantics.IsStaticFieldReadAfterInitialization(fieldRead.Field) &&
                    _calls?.CanTakeLeadingInitializer(fieldRead.Field.ContainingType) == true)
                {
                    guarded.Add(fieldRead);
                    if (operation != null && operation == block.BranchValue && IsOtherwiseBenign(operation, fieldRead))
                    { ExtendPrefix(block); }
                }
                else if (candidate is IPropertyReferenceOperation property &&
                    _calls?.CanTakeLeadingInitializer(property.Property.ContainingType) == true &&
                    !IsThreadStaticBacked(property.Property))
                {
                    guarded.Add(property);
                    if (operation != null && operation == block.BranchValue && IsOtherwiseBenign(operation, property))
                    { ExtendPrefix(block); }
                    // A read immediately after entry guards dominates all subsequent
                    // statements. Reads found on individual branches do not.
                    if (property.Property.IsStatic && block == first && operation is ISimpleAssignmentOperation
                        {
                            IsRef: false, Target: ILocalReferenceOperation { Local.RefKind: RefKind.None }, Value: var value
                        } && ReferenceEquals(value, property))
                    { _guardedEntryProperty = property; }
                }
                else if (candidate is IInvocationOperation call &&
                    IsInitializerCoverCall(call, call.TargetMethod.ContainingType, requireStatic: false,
                        requireClass: true, mayRunInitializer: true, argumentIsCovered: null) &&
                    // After benign stores only a this/base receiver establishes the
                    // boundary; a parameter receiver keeps the earlier refusal.
                    (!benignStore || call.Instance is IInstanceReferenceOperation) &&
                    // Only the implementation selected by the receiver can establish
                    // an initialization boundary for the declaring type.
                    (!call.IsVirtual || SymbolEqualityComparer.Default.Equals(call.TargetMethod,
                        ExactVirtualTarget(call.TargetMethod, call.Instance, baseCall: false).Method)) &&
                    // Static calls normally require joined entry paths; the nullable
                    // branch special case covers the eager initializer before the split,
                    // and a split whose every path first observes the same type
                    // establishes initialization on each arm and at the join.
                    (!call.TargetMethod.IsStatic || pending.Count == 1 && pending.Contains(block) ||
                        TryCoverNullableBranch(first, leading!, block, call, NullableInputOf) ||
                        TryCoverBranchCalls(first, call.TargetMethod.ContainingType)))
                {
                    guarded.Add(call);
                    if (call.TargetMethod.IsStatic && pending.Count > 1)
                    { ExtendPrefix(block); }
                }
            }
            else if (operation == block.BranchValue &&
                operation is IBinaryOperation
                    {
                        OperatorMethod: null,
                        OperatorKind: not (BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr)
                    } or IUnaryOperation { OperatorMethod: null } or IIsNullOperation or IFlowCaptureReferenceOperation)
            {
                // A dispatch branch whose comparison observes nothing beyond
                // entry inputs (and the captured entry, skipped above) is
                // still on the guarded prefix.
                ExtendPrefix(block);
                ScanForGuardedRead(operation);
            }
        }
        return guarded.ToImmutable();

        void ExtendPrefix(BasicBlock block)
        {
            prefix.Add(block);
            pending.Remove(block);
            if (block.FallThroughSuccessor?.Destination is { } next)
            { pending.Add(next); }
            if (block.ConditionalSuccessor?.Destination is { } branch)
            { pending.Add(branch); }
        }

        (IOperation? Observation, bool IsPrefix, IOperation? Candidate) FirstCandidate(
            BasicBlock block, IOperation? excludedObservation = null, bool capturedFirst = false)
        {
            var operation = FirstObservation(block, skipEntryGuards: true);
            var isPrefix = IsPrefixObservation(block, operation) || capturedFirst;
            var candidate = isPrefix || operation == excludedObservation ? null : GuardedCandidate(operation);
            return (operation, isPrefix, candidate);
        }

        bool IsPrefixObservation(BasicBlock block, IOperation? operation) =>
            operation == null || IsEntryGuard(block, operation);

        IOperation? GuardedCandidate(IOperation? operation) =>
            LeadingInitialization(operation, includeInstanceGetter: true, capturedReceiver: capturedEntry);

        bool IsEntryGuard(BasicBlock block, IOperation operation)
        {
            return block.ConditionKind != ControlFlowConditionKind.None && block.BranchValue == operation &&
                IsGuardOperation(operation);
        }

        bool IsGuardOperation(IOperation operation)
        {
            return IsEntryInput(operation) || IsEntrySelectorGuard(operation) ||
                operation is IBinaryOperation { OperatorMethod: not null } && IsEntryValueComparison(operation) ||
                operation is IIsNullOperation test && IsEntryInput(test.Operand) ||
                operation is IInvocationOperation { Arguments.Length: 1 } call && IsIdentityByValueArgument(call.Arguments[0]) &&
                    CSharpOperationSemantics.IsStringNullOrEmptyCall(call.TargetMethod) && IsEntryInput(call.Arguments[0].Value) ||
                operation is IIsPatternOperation pattern &&
                    RoslynTotalExpressionLowerer.NullPatternPolarity(pattern.Pattern) != null && IsEntryInput(pattern.Value) ||
                NullableAccessorInput(operation, "HasValue", NullableInputOf) != null ||
                operation is ISwitchOperation switchOperation && ResolvesToEntryInput(switchOperation.Value) ||
                operation is IBinaryOperation
                {
                    OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals, OperatorMethod: null
                } equality && ResolvesToEntryInput(equality.LeftOperand) &&
                    ResolvesToEntryInput(equality.RightOperand) ||
                operation is IIsPatternOperation capturedPattern &&
                    capturedPattern.Pattern is IConstantPatternOperation or IDiscardPatternOperation &&
                    ResolvesToEntryInput(capturedPattern.Value);
        }

        bool ResolvesToEntryInput(IOperation value)
        {
            var depth = 0;
            while (value is IFlowCaptureReferenceOperation captureReference && depth++ < 8)
            {
                if (!captureValues.TryGetValue(captureReference.Id, out var definition))
                { return false; }
                value = definition;
            }
            return IsEntryInput(value);
        }

        bool IsThreadStaticBacked(IPropertySymbol property) =>
            property.ContainingType.GetMembers().OfType<IFieldSymbol>().Any(field =>
                SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, property) &&
                CSharpOperationSemantics.HasThreadStaticAttribute(field));

        // A value that cannot observe an implicit initializer: an entry
        // input, a capture of one, or a pure selector read (instance field
        // or single-field getter) on such a value.
        bool IsBenignGuardedValue(IOperation value, int depth = 0)
        {
            if (depth > 8)
            { return false; }
            if (IsEntryInput(value) || ResolvesToEntryInput(value))
            { return true; }
            return value switch
            {
                IFlowCaptureReferenceOperation captureReference =>
                    captureValues.TryGetValue(captureReference.Id, out var definition) &&
                        IsBenignGuardedValue(definition, depth + 1),
                IParenthesizedOperation parenthesized => IsBenignGuardedValue(parenthesized.Operand, depth + 1),
                IConversionOperation conversion when conversion.OperatorMethod == null =>
                    IsBenignGuardedValue(conversion.Operand, depth + 1),
                IFieldReferenceOperation field when !field.Field.IsVolatile && field.Instance is { } receiver =>
                    IsBenignGuardedValue(receiver, depth + 1),
                IPropertyReferenceOperation property when property.Arguments.IsEmpty &&
                    property.Property.RefKind == RefKind.None &&
                    (CSharpOperationSemantics.HasPureBackingField(property.Property) ||
                        IsSingleMemberReturnProperty(property.Property)) &&
                    property.Instance is { } propertyReceiver =>
                    IsBenignGuardedValue(propertyReceiver, depth + 1),
                _ => false
            };
        }

        // A metadata call on an entry-held receiver with only benign values:
        // it cannot trigger a source type initializer, so a branch containing
        // only such a call stays on the guarded path to its join.
        bool IsBenignGuardedCall(IInvocationOperation call)
        {
            var method = call.TargetMethod;
            return !method.IsAsync && method.RefKind == RefKind.None && method.MethodKind == MethodKind.Ordinary &&
                !CSharpOperationSemantics.HasSynchronizedEntry(method) &&
                _context.Compilation is { } compilation &&
                !SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, compilation.Assembly) &&
                (call.Instance == null || IsBenignGuardedValue(call.Instance)) &&
                call.Arguments.All(argument => IsIdentityByValueArgument(argument) &&
                    IsBenignGuardedValue(argument.Value));
        }

        bool BlockIsBenignCallOnly(BasicBlock block)
        {
            var calls = 0;
            foreach (var blockOperation in block.Operations)
            {
                var expression = blockOperation is IExpressionStatementOperation statement ? statement.Operation : blockOperation;
                if (expression is IInvocationOperation call && IsBenignGuardedCall(call))
                {
                    if (++calls > 1) { return false; }
                    continue;
                }
                if (_context.IsSpecificationOperation(expression) ||
                    IsEntryCapture(blockOperation, static value => IsEntryStringRead(value)) ||
                    expression is ISimpleAssignmentOperation { IsRef: false } assignment && IsEntryStore(assignment, guarded: true) ||
                    blockOperation is IFlowCaptureOperation { Value: var capturedValue } && IsBenignGuardedValue(capturedValue) ||
                    blockOperation is IExpressionStatementOperation { Operation: IInvocationOperation guard } && IsEntryNullGuard(guard))
                { continue; }
                return false;
            }
            return calls == 1 && (block.BranchValue == null || IsBenignGuardedValue(block.BranchValue) ||
                FirstBenignStaticRead(block.BranchValue, 0) != null);
        }

        void ScanForGuardedRead(IOperation? root)
        {
            if (root == null || FirstBenignStaticRead(root, 0) is not IMemberReferenceOperation read)
            { return; }
            if (read is IFieldReferenceOperation { Field: var field } &&
                    CSharpOperationSemantics.HasThreadStaticAttribute(field) ||
                read is IPropertyReferenceOperation propertyRead &&
                    IsThreadStaticBacked(propertyRead.Property))
            { return; }
            if (_calls?.CanTakeLeadingInitializer(read.Member.ContainingType) == true)
            { guarded.Add(read); }
        }

        // The first static read in evaluation order that is preceded only by
        // benign values inside structural operations (a selector comparison
        // against a static property, for example).
        IOperation? FirstBenignStaticRead(IOperation value, int depth)
        {
            if (depth > 16 || IsBenignGuardedValue(value))
            { return null; }
            if (value is IMemberReferenceOperation { Member.IsStatic: true } staticRead)
            { return staticRead; }
            if (value is IBinaryOperation or IUnaryOperation or IConversionOperation or
                IParenthesizedOperation or IIsPatternOperation or IIsNullOperation)
            {
                foreach (var child in value.ChildOperations)
                {
                    if (FirstBenignStaticRead(child, depth + 1) is { } found)
                    { return found; }
                    if (!IsBenignGuardedValue(child) &&
                        child is not (IBinaryOperation or IUnaryOperation or IConversionOperation or
                            IParenthesizedOperation or IIsPatternOperation or IIsNullOperation or
                            IPatternOperation or ILiteralOperation))
                    { return null; }
                }
            }
            return null;
        }

        // Exactly the candidate read plus benign values: a dispatch block
        // whose condition is otherwise benign stays on the guarded path to
        // its successors.
        bool IsOtherwiseBenign(IOperation value, IOperation candidate, int depth = 0)
        {
            if (depth > 16)
            { return false; }
            if (ReferenceEquals(value, candidate) || IsBenignGuardedValue(value))
            { return true; }
            // A user-defined operator body is not structural: it can observe
            // initializers itself, so it never keeps a dispatch on the prefix.
            if (value is IBinaryOperation { OperatorMethod: not null } or IUnaryOperation { OperatorMethod: not null })
            { return false; }
            if (value is IMemberReferenceOperation { Member.IsStatic: true } ||
                value is not (IBinaryOperation or IUnaryOperation or IConversionOperation or
                    IParenthesizedOperation or IIsPatternOperation or IIsNullOperation))
            { return false; }
            foreach (var child in value.ChildOperations)
            {
                if (!IsOtherwiseBenign(child, candidate, depth + 1))
                { return false; }
            }
            return true;
        }

        // Every path from the entry split must reach a static call to the
        // same type as its first observation. Such a call establishes the
        // initializer on its path, so a later call at the join is guarded
        // for every path. A path that exits or first observes anything else
        // keeps the call unguarded.
        bool TryCoverBranchCalls(BasicBlock first, INamedTypeSymbol owner)
        {
            if (first.BranchValue == null || !IsEntryGuard(first, first.BranchValue) ||
                !CanCoverInitializerOwner(owner))
            { return false; }
            var visited = new HashSet<BasicBlock>();
            var pendingBlocks = new Stack<BasicBlock>();
            PushSuccessors(first);
            while (pendingBlocks.Count != 0)
            {
                var current = pendingBlocks.Pop();
                if (!visited.Add(current))
                { continue; }
                // A rejoin reached without a covering call keeps the call
                // unguarded: the join call alone cannot cover this arm.
                if (!current.IsReachable || current.Predecessors.Length > 1 ||
                    !IsUnprotectedRegion(current.EnclosingRegion))
                { return false; }
                var (_, isPrefix, candidate) = FirstCandidate(current);
                if (!isPrefix)
                {
                    if (candidate is IInvocationOperation covering &&
                        IsInitializerCoverCall(covering, owner, requireStatic: true, requireClass: true,
                            mayRunInitializer: true, argumentIsCovered: IsIdentityByValueArgument))
                    { continue; }
                    return false;
                }
                if (!PushSuccessors(current))
                { return false; }
            }
            return visited.Count != 0;

            bool PushSuccessors(BasicBlock from)
            {
                var pushed = false;
                foreach (var successor in new[] { from.FallThroughSuccessor, from.ConditionalSuccessor })
                {
                    if (successor == null)
                    { continue; }
                    if (successor.Semantics != ControlFlowBranchSemantics.Regular || !successor.FinallyRegions.IsEmpty ||
                        successor.Destination is not { } destination)
                    { return false; }
                    pendingBlocks.Push(destination);
                    pushed = true;
                }
                return pushed;
            }
        }
    }

    // Parentheses and implicit identity/nullable conversions (for example
    // ((int?)x).HasValue) are transparent wrappers around the entry
    // parameter or its copy: they run no user code and cannot observe
    // initializers, so the underlying input keeps its identity through them.
    private static IOperation UnwrapEntryTransparentWrappers(IOperation instance)
    {
        var depth = 0;
        while (true)
        {
            if (instance is IParenthesizedOperation parenthesized)
            {
                if (++depth > 8) { return instance; }
                instance = parenthesized.Operand;
            }
            else if (instance is IConversionOperation
            {
                OperatorMethod: null, IsTryCast: false, IsChecked: false,
                Conversion: { IsUserDefined: false, IsImplicit: true, IsIdentity: true }
            } identity)
            {
                if (++depth > 8) { return instance; }
                instance = identity.Operand;
            }
            else if (instance is IConversionOperation
            {
                OperatorMethod: null, IsTryCast: false, IsChecked: false,
                Conversion: { IsUserDefined: false, IsImplicit: true, IsNullable: true }
            } nullable && nullable.Type is { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T })
            {
                if (++depth > 8) { return instance; }
                instance = nullable.Operand;
            }
            else
            { return instance; }
        }
    }

    // The entry parameter whose Nullable<T> accessor of this name is read,
    // directly or through a copy the resolver recognizes.
    private static IParameterSymbol? NullableAccessorInput(IOperation? operation, string accessor,
        Func<IOperation, IParameterSymbol?> nullableInputOf)
    {
        return operation is IPropertyReferenceOperation { Instance: { } instance } property &&
            property.Property.Name == accessor && IsNullableSelectorProperty(property.Property)
            ? nullableInputOf(instance) : null;
    }

    private (IOperation Guard, INamedTypeSymbol Owner)? _nullableInitializer;

    // The shared cover-call core: an ordinary, non-async call the emission
    // has not elided, to the owner type, whose initializer may run at the
    // call. Call sites add their per-arm conditions (benign-store/virtual
    // and the static-coverage alternatives on the main walk, the join-owner
    // check on the nullable arm); the flags select the exact conjuncts each
    // arm checks today. All checks are pure, so their order cannot matter.
    private bool IsInitializerCoverCall(
        IInvocationOperation call,
        INamedTypeSymbol owner,
        bool requireStatic,
        bool requireClass,
        bool mayRunInitializer,
        Func<IArgumentOperation, bool>? argumentIsCovered)
    {
        var method = call.TargetMethod;
        return !method.IsAsync && method.MethodKind == MethodKind.Ordinary &&
            (!requireStatic || method.IsStatic && !method.IsExtern) &&
            (!requireClass || method.ContainingType.TypeKind == TypeKind.Class) &&
            SymbolEqualityComparer.Default.Equals(method.ContainingType, owner) &&
            _emission?.IsElided(call) == false &&
            (!mayRunInitializer || _calls?.MayRunLeadingCallInitializer(owner) == true) &&
            (argumentIsCovered == null || call.Arguments.All(argumentIsCovered));
    }

    // The value arm can observe an eager initializer in the caller's own helper.
    // Cover that possibility before the split, without marking the owner initialized
    // on either arm. A plain return or a prior observation still blocks the call.
    private bool TryCoverNullableBranch(BasicBlock first, IOperation guard, BasicBlock block, IInvocationOperation call,
        Func<IOperation, IParameterSymbol?> nullableInputOf)
    {
        // Entry stores are never the leading operation, so the guard is the
        // branch itself even when it reads a copy of the parameter.
        if (_regionGraph != null || _frame != null || _preserveSourceCall != null ||
            _context.Target.MethodKind != MethodKind.Ordinary ||
            NullableAccessorInput(guard, "HasValue", nullableInputOf) is not { } input ||
            first.BranchValue != guard || !block.Operations.IsEmpty ||
            block.FallThroughSuccessor?.Semantics != ControlFlowBranchSemantics.Return ||
            block.BranchValue is not IInvocationOperation || _calls == null)
        { return false; }

        var whenTrue = first.ConditionKind == ControlFlowConditionKind.WhenTrue;
        var absent = whenTrue ? first.FallThroughSuccessor : first.ConditionalSuccessor;
        var present = whenTrue ? first.ConditionalSuccessor : first.FallThroughSuccessor;
        if (absent?.Destination != block || present?.Destination is not { } sibling ||
            !sibling.IsReachable || sibling.Predecessors.Length != 1 || !IsUnprotectedRegion(sibling.EnclosingRegion) ||
            !sibling.Operations.IsEmpty || sibling.FallThroughSuccessor?.Semantics != ControlFlowBranchSemantics.Return ||
            sibling.BranchValue is not IInvocationOperation own ||
            !IsInitializerCoverCall(own, _context.Target.ContainingType, requireStatic: true, requireClass: false,
                mayRunInitializer: false, argumentIsCovered: argument => IsIdentityByValueArgument(argument) &&
                (IsEntryInput(argument.Value) || SymbolEqualityComparer.Default.Equals(
                    NullableAccessorInput(argument.Value, "Value", nullableInputOf), input))))
        { return false; }

        var owner = call.TargetMethod.ContainingType;
        if (!CanCoverInitializerOwner(owner))
        { return false; }
        _nullableInitializer = (guard, owner);
        return true;
    }

    // An eager initializer outside the caller's own type can be taken when
    // the type has an implicit initializer with effects to model.
    private bool CanCoverInitializerOwner(INamedTypeSymbol owner)
    {
        return _calls != null &&
            !SymbolEqualityComparer.Default.Equals(owner, _context.Target.ContainingType) &&
            _calls.CanTakeLeadingInitializer(owner) && !_calls.HasNoTypeInitialization(owner);
    }

    // A string's length and characters are immutable. Keep the original
    // null and bounds checks, but allow successful reads to select an arm.
    private static bool IsEntryCapture(IOperation operation, Func<IOperation, bool> read)
    {
        return operation is IFlowCaptureOperation capture && read(capture.Value);
    }

    private static bool IsEntryStringRead(IOperation operation)
    {
        return operation is IPropertyReferenceOperation { Instance: { } receiver } property &&
            IsEntryInput(receiver) &&
            (CSharpOperationSemantics.IsIntrinsicStringLength(property) ||
                CSharpOperationSemantics.IsStringCharsIndexer(property.Property) &&
                    property.Arguments.Length == 1 && IsEntryInput(property.Arguments[0].Value));
    }

    // A by-value receiver held at entry is a copy a beforefieldinit initializer
    // cannot reach, an array length never changes, and nullable accessors are
    // intrinsic. Only pure field and backing-field reads qualify as selectors;
    // user getters and heap element reads can observe initializer effects.
    private static bool IsEntrySelectorRead(IOperation value, int depth = 0)
    {
        if (depth > 8)
        { return false; }
        if (value is IParenthesizedOperation parenthesized)
        { return IsEntrySelectorRead(parenthesized.Operand, depth + 1); }
        return value switch
        {
            IFieldReferenceOperation
            {
                Field: { IsStatic: false, IsVolatile: false, RefKind: RefKind.None },
                Instance: { } receiver
            } => receiver.Type is { IsValueType: true } && IsEntryHeldValue(receiver, depth),
            IPropertyReferenceOperation
            {
                Property: { IsStatic: false, IsIndexer: false, GetMethod: not null },
                Arguments.IsEmpty: true, Instance: { } receiver
            } property => IsEntryInput(receiver) &&
                    CSharpOperationSemantics.IsIntrinsicArrayLength(property) ||
                receiver.Type is { IsValueType: true } && IsEntryHeldValue(receiver, depth) &&
                    (IsNullableSelectorProperty(property.Property) ||
                        CSharpOperationSemantics.HasPureBackingField(property.Property) ||
                        IsSingleMemberReturnProperty(property.Property)),
            _ => false
        };
    }

    private static bool IsEntryHeldValue(IOperation receiver, int depth)
    {
        return IsEntryInput(receiver) ||
            receiver is IParenthesizedOperation parenthesized && IsEntryHeldValue(parenthesized.Operand, depth + 1) ||
            IsEntrySelectorRead(receiver, depth + 1);
    }

    // A getter whose whole body returns one instance field or pure property of
    // the same receiver cannot run user code beyond that member read. The
    // returned syntax has no locals that could shadow the member name.
    private static bool IsSingleMemberReturnProperty(IPropertySymbol property, int depth = 0)
    {
        if (depth > 8 ||
            property.GetMethod is not { } getter || property.IsStatic || property.IsIndexer ||
            property.IsVirtual || property.IsOverride ||
            property.IsAbstract || property.IsExtern || CSharpOperationSemantics.HasSynchronizedEntry(getter) ||
            getter.DeclaringSyntaxReferences.Length != 1)
        { return false; }
        var returned = CSharpOperationSemantics.ReturnedExpression(getter.DeclaringSyntaxReferences[0].GetSyntax());
        var name = returned switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax
            {
                Expression: Microsoft.CodeAnalysis.CSharp.Syntax.ThisExpressionSyntax, Name: { } member
            } => member.Identifier.ValueText,
            _ => null
        };
        if (name == null || property.ContainingType is not { } owner)
        { return false; }
        foreach (var member in owner.GetMembers(name))
        {
            switch (member)
            {
                case IFieldSymbol field
                    when !field.IsStatic && !field.IsVolatile && field.RefKind == RefKind.None &&
                        SymbolEqualityComparer.Default.Equals(field.Type, property.Type):
                    return true;
                case IPropertySymbol inner
                    when !inner.IsStatic && !SymbolEqualityComparer.Default.Equals(inner, property) &&
                        SymbolEqualityComparer.Default.Equals(inner.Type, property.Type) &&
                        (CSharpOperationSemantics.HasPureBackingField(inner) ||
                            IsSingleMemberReturnProperty(inner, depth + 1)):
                    return true;
            }
        }
        return false;
    }

    private static bool IsNullableSelectorProperty(IPropertySymbol property)
    {
        // Nullable<T> has exactly two instance properties: HasValue (bool)
        // and Value (T). Identify them by type, not name; for Nullable<bool>
        // both are bool and both qualify.
        return property.ContainingType is { } containing &&
            containing.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T &&
            (property.Type.SpecialType == SpecialType.System_Boolean ||
                containing.TypeArguments is { Length: 1 } typeArguments &&
                SymbolEqualityComparer.Default.Equals(property.Type, typeArguments[0]));
    }

    // Every predecessor must be in the entry prefix, where the only captures
    // allowed by FirstObservation are immutable string reads and entry
    // selector reads, so a value-typed or string capture reference is already
    // admitted entry state.
    private static bool IsAdmittedEntryCaptureReference(IOperation operation)
    {
        return operation is IFlowCaptureReferenceOperation { Type: { } captureType } &&
            (captureType.IsValueType || captureType.SpecialType == SpecialType.System_String);
    }

    private static bool IsEntrySelectorGuard(IOperation operation)
    {
        static bool Selector(IOperation value)
        {
            while (value is IConversionOperation
                { IsImplicit: true, OperatorMethod: null, Conversion.IsNumeric: true } promotion)
            { value = promotion.Operand; }
            return IsEntryStringRead(value) || IsEntrySelectorRead(value) ||
                IsAdmittedEntryCaptureReference(value);
        }

        return IsEntrySelectorRead(operation) ||
            IsAdmittedEntryCaptureReference(operation) ||
            operation is IBinaryOperation
            {
                OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals or
                    BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual or
                    BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual,
                OperatorMethod: null
            } comparison &&
            (Selector(comparison.LeftOperand) && IsEntryInput(comparison.RightOperand) ||
                Selector(comparison.RightOperand) && IsEntryInput(comparison.LeftOperand)) ||
            operation is IIsPatternOperation { Pattern: IConstantPatternOperation } pattern && Selector(pattern.Value);
    }

    // A directly awaited opaque call can include the initializer's effects
    // when receiver and argument evaluation only uses values already held at entry.
    private static IInvocationOperation? LeadingAwaitedCall(IOperation? current)
    {
        while (current != null)
        {
            if (current is IAwaitOperation awaited)
            {
                return RoslynTotalExpressionLowerer.WithoutConfigureAwait(awaited.Operation) is IInvocationOperation
                    {
                        TargetMethod.MethodKind: MethodKind.Ordinary
                    } call && (call.TargetMethod.PartialImplementationPart ?? call.TargetMethod).IsAsync &&
                    FirstObservedInput(call) == null
                    ? call : null;
            }
            current = current switch
            {
                ISimpleAssignmentOperation
                {
                    IsRef: false, Target: ILocalReferenceOperation { Local.RefKind: RefKind.None } or IDiscardOperation
                } assignment => assignment.Value,
                IFlowCaptureOperation capture => capture.Value,
                IParenthesizedOperation parenthesized => parenthesized.Operand,
                IConversionOperation { OperatorMethod: null } conversion => conversion.Operand,
                IUnaryOperation { OperatorMethod: null } unary => unary.Operand,
                IBinaryOperation binary => binary.LeftOperand,
                IIsNullOperation test => test.Operand,
                IIsTypeOperation isType => isType.ValueOperand,
                IIsPatternOperation pattern => pattern.Value,
                IMemberReferenceOperation member => member.Instance,
                _ => null
            };
        }
        return null;
    }

    // A leading ref/out/in call can include a beforefieldinit type's
    // initializer when nothing observable precedes it and it is outside try/catch.
    private IOperation? LeadingBeforeFieldInitRefCall(IOperation? leading)
    {
        if (_context.Target.IsAsync || _context.Target.MethodKind is MethodKind.StaticConstructor or MethodKind.Constructor)
        { return null; }
        var candidate = LeadingInitialization(leading, includeReferenceCalls: true);
        return candidate switch
        {
            IInvocationOperation invocation when IsLeadingBeforeFieldInitRefCall(invocation) => invocation,
            IBinaryOperation or IUnaryOperation or IConversionOperation => candidate,
            _ => null
        };
    }

    private static bool IsLeadingBeforeFieldInitRefCall(IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod;
        if (method.MethodKind != MethodKind.Ordinary || method.IsAsync ||
            method.ContainingType.TypeKind is not (TypeKind.Class or TypeKind.Struct) ||
            !method.Parameters.Any(static parameter => parameter.RefKind != RefKind.None))
        { return false; }
        // A class receiver held at entry needs no heap access. Its null check
        // remains on the original call path, after evaluation of the arguments.
        if (method.IsStatic ? invocation.Instance != null :
            method.ContainingType.TypeKind != TypeKind.Class || invocation.IsVirtual ||
            invocation.Instance is not { Type.IsReferenceType: true } receiver || !IsEntryInput(receiver))
        { return false; }
        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter is not { } parameter)
            { return false; }
            var value = argument.Value is IDeclarationExpressionOperation { Expression: var declared } ? declared : argument.Value;
            if (parameter.RefKind == RefKind.None)
            {
                if (!IsEntryInput(value))
                { return false; }
                continue;
            }
            // Taking a local or parameter address does not read its contents.
            if (value is IParameterReferenceOperation or ILocalReferenceOperation { Local.RefKind: RefKind.None } or
                    IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } ||
                parameter.RefKind == RefKind.Out && value is IDiscardOperation ||
                parameter.RefKind.IsReadOnlyParameter() && IsEntryInput(value))
            { continue; }
            // The address of a field on this class instance cannot fault. Other
            // receivers and array elements can be null or require bounds checks.
            if (parameter.RefKind is RefKind.Ref or RefKind.Out && value is IFieldReferenceOperation
                {
                    Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance, Type.IsReferenceType: true },
                    Field: { IsStatic: false, IsVolatile: false, IsReadOnly: false, RefKind: RefKind.None, IsFixedSizeBuffer: false }
                })
            { continue; }
            // The address of a field chain rooted in an own struct value (a
            // local, parameter or this storage) likewise reads no contents
            // and cannot fault: every step past the root is a struct field.
            if (OwnStructFieldAddressRoot(value, parameter.RefKind) != OwnStorageKind.None)
            { continue; }
            return false;
        }
        return true;
    }

    private enum OwnStorageKind { None, Local, Parameter, This }

    // Classifies the root of a field chain rooted in own struct storage:
    // every step past the root is a struct field, so taking the address
    // reads no contents and cannot fault.
    private static OwnStorageKind OwnStructFieldAddressRoot(IOperation value, RefKind refKind)
    {
        while (value is IParenthesizedOperation parenthesized)
        { value = parenthesized.Operand; }
        if (value is not IFieldReferenceOperation fieldReference)
        { return OwnStorageKind.None; }
        // Only the outermost field is the address taken, so only its
        // readonly-ness rejects a ref/out address. A this instance can only
        // be the innermost field's owner, so the predicate's this exception
        // applies exactly to that innermost field; a rejected field stops
        // the walk at itself and classifies as None below.
        if (refKind is RefKind.Ref or RefKind.Out && fieldReference.Field.IsReadOnly)
        { return OwnStorageKind.None; }
        var root = StructFieldChainRoot(fieldReference, static reference =>
            reference.Field is { RefKind: RefKind.None, IsFixedSizeBuffer: false, IsVolatile: false } &&
            (reference.Field.ContainingType.TypeKind == TypeKind.Struct ||
                reference.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }));
        // The root holds the struct value itself, or is this storage
        // whose innermost field was just checked above.
        return root switch
        {
            ILocalReferenceOperation { Local.RefKind: RefKind.None } when root.Type?.IsValueType == true =>
                OwnStorageKind.Local,
            IParameterReferenceOperation when root.Type?.IsValueType == true =>
                OwnStorageKind.Parameter,
            IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } =>
                OwnStorageKind.This,
            _ => OwnStorageKind.None
        };
    }

    // The storage operation at the head of a field chain: steps through
    // field references the caller's predicate admits. Each caller keeps
    // its own per-field guards (owner kind included) as the predicate;
    // the walk itself is shared.
    private static IOperation StructFieldChainRoot(IOperation value, Func<IFieldReferenceOperation, bool> canStep)
    {
        var root = value;
        while (root is IFieldReferenceOperation { Field.IsStatic: false, Instance: { } owner } reference &&
            canStep(reference))
        { root = owner; }
        return root;
    }

    private static bool HasStructOwner(IFieldReferenceOperation reference)
    {
        return reference.Instance?.Type?.TypeKind == TypeKind.Struct;
    }

    private static bool IsLeadingBeforeFieldInitRefOperator(IOperation operation)
    {
        var method = operation switch
        {
            IBinaryOperation { IsLifted: false, OperatorKind: not (BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr) } binary
                => binary.OperatorMethod,
            IUnaryOperation { IsLifted: false } unary => unary.OperatorMethod,
            IConversionOperation conversion => conversion.OperatorMethod,
            _ => null
        };
        if (method is not { IsStatic: true, ContainingType.TypeKind: TypeKind.Struct } ||
            method.Parameters.Length != operation.ChildOperations.Count ||
            !method.Parameters.Any(static parameter => parameter.RefKind.IsReadOnlyParameter()))
        { return false; }
        var ordinal = 0;
        foreach (var operand in operation.ChildOperations)
        {
            var parameter = method.Parameters[ordinal++];
            // Forwarding a managed address does not yet read the value stored there.
            if (parameter.RefKind.IsReadOnlyParameter() && operand is IParameterReferenceOperation &&
                SymbolEqualityComparer.Default.Equals(parameter.Type, operand.Type))
            { continue; }
            if (!IsEntryInput(operand))
            { return false; }
        }
        return true;
    }

    // The operand evaluated on every path through a conditional or a
    // coalesce: the condition, resp. the left value. The other arms run on
    // one path only, so the entry traversals (LeadingInitialization and
    // straightline static-call collection) descend here, never into an arm.
    // Conditional-and/or is deliberately excluded: the traversals classify
    // its left operand differently (see StraightlineStaticCalls).
    private static IOperation? GuaranteedOperand(IOperation operation) =>
        operation switch
        {
            IConditionalOperation conditional => conditional.Condition,
            ICoalesceOperation coalesce => coalesce.Value,
            // A coalesce assignment evaluates its target on every path
            // (the null test); the assigned value runs only when the
            // target is null, so only the target is guaranteed, like the
            // left operand of a coalesce expression above.
            ICoalesceAssignmentOperation coalesceAssign => coalesceAssign.Target,
            _ => null
        };

    private static IOperation? LeadingInitialization(
        IOperation? current,
        bool includeInstanceGetter = false,
        bool includeReferenceCalls = false,
        CaptureId? capturedReceiver = null)
    {
        while (current != null)
        {
            if (current is IMemberReferenceOperation { Member.IsStatic: true } ||
                includeReferenceCalls && IsLeadingBeforeFieldInitRefOperator(current))
            { return current; }
            if (includeInstanceGetter && current is IPropertyReferenceOperation
                {
                    Property: { IsStatic: false, IsVirtual: false, IsOverride: false, IsAbstract: false, RefKind: RefKind.None,
                        ContainingType.TypeKind: TypeKind.Class, GetMethod: not null },
                    Arguments.IsEmpty: true, Instance: { } receiver
                } && IsEntryInput(receiver))
            { return current; }
            // The arguments run before the constructor or call. Anything they read
            // could already see the initializer's effects.
            if (current is IObjectCreationOperation creation)
            {
                if (FirstObservedInput(creation) is { } observed)
                { current = observed; continue; }
                return creation;
            }
            if (current is IInvocationOperation invocation)
            {
                if (includeReferenceCalls && invocation.TargetMethod.Parameters.Any(static parameter => parameter.RefKind != RefKind.None))
                { return invocation; }
                if (FirstObservedInput(invocation, capturedReceiver) is { } observed)
                { current = observed; continue; }
                return invocation;
            }
            if (GuaranteedOperand(current) is { } guaranteed)
            { current = guaranteed; continue; }
            current = current switch
            {
                ISimpleAssignmentOperation
                {
                    IsRef: false, Target: ILocalReferenceOperation { Local.RefKind: RefKind.None } or IDiscardOperation
                } store => store.Value,
                ISimpleAssignmentOperation { IsRef: false, Target: IMemberReferenceOperation { Member.IsStatic: true } staticTarget } store =>
                    IsEntryInput(store.Value) ? staticTarget : store.Value,
                IIncrementOrDecrementOperation { Target: IMemberReferenceOperation { Member.IsStatic: true } staticTarget } => staticTarget,
                ICompoundAssignmentOperation { Target: IMemberReferenceOperation { Member.IsStatic: true } staticTarget } => staticTarget,
                IFlowCaptureOperation capture => capture.Value,
                IParenthesizedOperation parenthesized => parenthesized.Operand,
                IConversionOperation { OperatorMethod: null } conversion => conversion.Operand,
                IBinaryOperation { OperatorKind: not (BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr) } binary =>
                    FirstObservedInput(binary),
                IUnaryOperation { OperatorMethod: null } unary => unary.Operand,
                IIsNullOperation test => test.Operand,
                IIsPatternOperation pattern => pattern.Value,
                ITupleOperation tuple => FirstObservedInput(tuple),
                IArrayElementReferenceOperation element => IsEntryInput(element.ArrayReference)
                    ? FirstObservedInput(element) : element.ArrayReference,
                IMemberReferenceOperation member => member.Instance,
                _ => null
            };
        }
        return null;
    }

    // A value argument already held by the caller needs no heap read.
    // In particular, a cache may be the second argument of a call.
    private static IOperation? FirstObservedInput(IOperation operation, CaptureId? receiver = null)
    {
        foreach (var input in operation.ChildOperations)
        {
            if (receiver is { } id && input is IFlowCaptureReferenceOperation capture && capture.Id.Equals(id))
            { continue; }
            if (input is IArgumentOperation argument)
            {
                if (argument.Parameter is not { RefKind: RefKind.None })
                {
                    if (argument.Parameter?.RefKind == RefKind.Out &&
                        argument.Value is IDiscardOperation or IDeclarationExpressionOperation { Expression: ILocalReferenceOperation { Local.RefKind: RefKind.None } })
                    { continue; }
                    // Passing the address of a value parameter to a constructor reads nothing.
                    if (operation is IObjectCreationOperation && argument.Parameter?.RefKind == RefKind.Ref &&
                        argument.Value is IParameterReferenceOperation { Parameter.RefKind: RefKind.None })
                    { continue; }
                    return argument.Value;
                }
                if (IsEntryInput(argument.Value) ||
                    IsIdentityByValueArgument(argument) && IsStableReceiverProperty(argument.Value))
                { continue; }
                return argument.Value;
            }
            if (IsEntryInput(input))
            { continue; }
            return input;
        }
        return null;
    }

    // A get-only auto-property on this reads immutable storage. Its value
    // cannot change when a later argument triggers a beforefieldinit constructor.
    private static bool IsStableReceiverProperty(IOperation value)
    {
        return value is IPropertyReferenceOperation
        {
            Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance, Type.IsReferenceType: true },
            Property: { IsStatic: false, IsExtern: false, RefKind: RefKind.None, SetMethod: null, GetMethod: { } getter } property
        } && property.GetAttributes().IsEmpty && getter.GetAttributes().IsEmpty &&
            CSharpOperationSemantics.GetterField(property) is { IsReadOnly: true, AssociatedSymbol: IPropertySymbol };
    }

    private static bool IsEntryInput(IOperation value, int depth = 0)
    {
        if (depth > 8)
        { return false; }
        // A reference "as" test only inspects the input's runtime type.
        if (value is IConversionOperation
            {
                IsTryCast: true, OperatorMethod: null, Conversion.IsReference: true,
                Type.IsReferenceType: true, Operand.Type.IsReferenceType: true
            } test)
        { return IsEntryInput(test.Operand, depth + 1); }
        while (value is IConversionOperation { OperatorMethod: null, IsTryCast: false, IsChecked: false } conversion &&
            conversion.Conversion is { IsUserDefined: false } &&
            (conversion.Conversion.IsImplicit && (conversion.Conversion.IsIdentity || conversion.Conversion.IsReference ||
                    conversion.Conversion.IsNumeric || conversion.Conversion.IsNullable || conversion.Operand is IDefaultValueOperation) ||
                conversion.Conversion.IsNumeric &&
                    conversion.Type?.SpecialType is not (SpecialType.System_Decimal or SpecialType.None) &&
                    conversion.Operand.Type?.SpecialType is not (SpecialType.System_Decimal or SpecialType.None)))
        {
            if (++depth > 8)
            { return false; }
            value = conversion.Operand;
        }
        if (value.ConstantValue.HasValue ||
            value is IDefaultValueOperation ||
            value is IParameterReferenceOperation { Parameter.RefKind: RefKind.None } ||
            // Only stores of entry inputs to locals can precede the leading operation.
            value is ILocalReferenceOperation { Local.RefKind: RefKind.None } ||
            value is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
        { return true; }
        return value switch
        {
            IParenthesizedOperation parenthesized => IsEntryInput(parenthesized.Operand, depth + 1),
            IUnaryOperation
            {
                OperatorMethod: null, IsChecked: false,
                OperatorKind: UnaryOperatorKind.Not or UnaryOperatorKind.BitwiseNegation or UnaryOperatorKind.Plus or UnaryOperatorKind.Minus,
                Type.SpecialType: not SpecialType.System_Decimal
            } unary => IsEntryInput(unary.Operand, depth + 1),
            IBinaryOperation
            {
                OperatorMethod: null, IsChecked: false,
                OperatorKind: not (BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder),
                Type.SpecialType: not (SpecialType.System_String or SpecialType.System_Decimal),
                LeftOperand.Type.SpecialType: not SpecialType.System_Decimal,
                RightOperand.Type.SpecialType: not SpecialType.System_Decimal
            } binary => IsEntryInput(binary.LeftOperand, depth + 1) && IsEntryInput(binary.RightOperand, depth + 1),
            ICoalesceOperation { ValueConversion.MethodSymbol: null } coalesce =>
                IsEntryInput(coalesce.Value, depth + 1) && IsEntryInput(coalesce.WhenNull, depth + 1),
            IConditionalOperation conditional =>
                IsEntryInput(conditional.Condition, depth + 1) &&
                IsEntryInput(conditional.WhenTrue, depth + 1) &&
                conditional.WhenFalse is not null &&
                IsEntryInput(conditional.WhenFalse, depth + 1),
            _ => false
        };
    }

    private INamedTypeSymbol? _guardedTemporaryStructOwner;

    // Entry planning takes a beforefieldinit initializer only for a type that
    // is not classification-free; the HasNoTypeInitialization check short-
    // circuits before TryTakeLeadingInitializer's session side effects. The
    // virtual-argument and nullable-eager sites take directly: their gates
    // run on a different (outer/planning-time) owner, so they cannot share
    // the gated form without changing which initializer is taken.
    private bool TryTakeEntryInitializer(INamedTypeSymbol owner, out IMethodSymbol? initializer)
    {
        initializer = null;
        return !_calls!.HasNoTypeInitialization(owner) &&
            (initializer = _calls.TryTakeLeadingInitializer(owner)) != null;
    }

    // A beforefieldinit initializer may run before an observed condition,
    // even when the branch constructing the receiver is skipped. On the
    // selected path the opaque constructor and member cover later execution.
    private IrBlockId InitializeGuardedTemporaryStruct(IConditionalOperation conditional, IrBlockId entry)
    {
        var call = conditional.WhenTrue as IInvocationOperation ?? conditional.WhenFalse as IInvocationOperation;
        var other = call == conditional.WhenTrue ? conditional.WhenFalse : conditional.WhenTrue;
        if (call?.Instance is not IObjectCreationOperation creation || other == null || !IsEntryInput(other) ||
            FirstObservedInput(creation) != null || !TotalSourceCallSession.IsTemporaryStructReceiver(call.TargetMethod, creation))
        { return entry; }
        var owner = call.TargetMethod.ContainingType;
        if (IsWithinCallerTypeInitialization(owner) || !_calls!.MayRunLeadingCallInitializer(owner) ||
            !TryTakeEntryInitializer(owner, out var initializer))
        { return entry; }
        _guardedTemporaryStructOwner = owner;
        if (IsEntryInput(conditional.Condition))
        { return entry; }

        var site = _context.Site(creation);
        var choice = _context.Temporary(_context.Factory.BooleanType);
        _builder.Havoc(entry, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, choice);
        var run = _builder.CreateBlock("receiver:initialize");
        var done = _builder.CreateBlock("receiver:ready");
        _builder.Branch(entry, site, _context.Factory.Variable(choice), run, done);
        var initialized = _expressions.EmitOpaqueCall(creation, initializer, [], run, null, IrOpaqueCallEffects.All);
        _builder.Goto(initialized.Continuation, site, done);
        return done;
    }

    private INamedTypeSymbol? _initializedCallOwner;
    private IInvocationOperation? _leadingVirtualArgumentCall;

    // The initializer may run before dispatch or after the key has been computed.
    // Keep the dispatch in its ordinary lowering path and cover both orders.
    private IInvocationOperation? LeadingVirtualArgumentCall()
    {
        if (_expressions.LeadingInitialization is not IInvocationOperation
            {
                IsVirtual: true,
                Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance, Type.IsReferenceType: true },
                TargetMethod: { MethodKind: MethodKind.Ordinary, IsAsync: false, RefKind: RefKind.None, ContainingType.TypeKind: TypeKind.Class },
                Parent: IArgumentOperation { Parent: IInvocationOperation outer } firstArgument
            } dispatch || outer.TargetMethod is not
            {
                IsStatic: true, MethodKind: MethodKind.Ordinary, IsAsync: false, IsExtern: false, RefKind: RefKind.None,
                ContainingType.TypeKind: TypeKind.Class, DeclaringSyntaxReferences.Length: 1
            } method || outer.Arguments[0] != firstArgument ||
            _emission?.IsElided(dispatch) != false || _emission.IsElided(outer) ||
            !dispatch.Arguments.All(static argument => IsIdentityByValueArgument(argument) &&
                IsEntryInput(argument.Value)) ||
            !outer.Arguments.All(argument => IsIdentityByValueArgument(argument) &&
                (argument == firstArgument || IsEntryInput(argument.Value) || argument.Value is IFieldReferenceOperation
                {
                    Field: { IsStatic: false, IsReadOnly: true, IsVolatile: false, RefKind: RefKind.None },
                    Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance, Type.IsReferenceType: true }
                })) ||
            IsWithinCallerTypeInitialization(method.ContainingType) ||
            _calls?.MayRunLeadingCallInitializer(method.ContainingType) != true || _calls.HasNoTypeInitialization(method.ContainingType))
        { return null; }
        return outer;
    }

    private IrBlockId? InitializeVirtualArgumentCall(IrBlockId entry)
    {
        if (!_expressions.AllowOpaqueCalls || _context.Target.MethodKind != MethodKind.Ordinary ||
            LeadingVirtualArgumentCall() is not { } dispatchCall ||
            _calls?.TryTakeLeadingInitializer(dispatchCall.TargetMethod.ContainingType) is not { } eagerInitializer)
        { return null; }

        _leadingVirtualArgumentCall = dispatchCall;
        return _expressions.EmitOpaqueCall(dispatchCall, eagerInitializer, [], entry, null, IrOpaqueCallEffects.All).Continuation;
    }

    // An expression that always selects storage on the same type has a single
    // initialization boundary. Never move it across an observable effect.
    // Keep the call itself in the ordinary source lowering path.
    private IrBlockId InitializeLeadingCall(IOperation operation, IrBlockId entry)
    {
        if (_calls?.UnknownInitializerCalls != true || !_expressions.AllowOpaqueCalls || !IsRootBody() ||
            CSharpOperationSemantics.HasSynchronizedEntry(_context.Target) ||
            _context.Target.MethodKind != MethodKind.Ordinary || _context.Target.IsAsync ||
            _context.Compilation is not { } compilation)
        { return entry; }
        if (_nullableInitializer is { } nullable && _calls.TryTakeLeadingInitializer(nullable.Owner) is { } eager)
        {
            return _expressions.EmitOpaqueCall(nullable.Guard, eager, [], entry, null, IrOpaqueCallEffects.All).Continuation;
        }
        if (InitializeVirtualArgumentCall(entry) is { } initialized)
        { return initialized; }
        var returned = SingleExpression(operation);
        if (returned is IConditionalOperation conditional)
        { entry = InitializeGuardedTemporaryStruct(conditional, entry); }
        IInvocationOperation? leading = returned as IInvocationOperation;
        IInvocationOperation? alternate = null;
        IFieldSymbol? unorderedReceiver = null;
        if (leading is { Arguments.IsEmpty: false } outer &&
            outer.Arguments[0] is { ArgumentKind: ArgumentKind.Explicit, Value: IInvocationOperation argument })
        {
            if (outer.TargetMethod.MethodKind != MethodKind.Ordinary || _emission?.IsInvocationElided(outer) != false ||
                !AdmitReceiver(outer.Instance, out unorderedReceiver))
            { return entry; }
            leading = argument;
        }
        var firstExpression = returned is IBinaryOperation { LeftOperand: IConditionalOperation branch } ? branch : returned;
        if (firstExpression is IConditionalOperation { WhenTrue: IInvocationOperation left, WhenFalse: IInvocationOperation right } choice &&
            EntryInput(choice.Condition) && SymbolEqualityComparer.Default.Equals(left.TargetMethod.ContainingType, right.TargetMethod.ContainingType))
        { leading = left; alternate = right; }
        // A field-reading call at the first observable evaluation also covers
        // later calls in a larger expression or subsequent statements.
        if (leading == null && _expressions.LeadingInitialization is IInvocationOperation first &&
            _emission?.IsElided(first) == false)
        { leading = first; }
        if (leading?.TargetMethod.ContainingType is not { TypeKind: TypeKind.Class } owner ||
            owner.StaticConstructors.Length != 1 || !owner.StaticConstructors[0].IsImplicitlyDeclared ||
            SymbolEqualityComparer.Default.Equals(owner, _context.Target.ContainingType) ||
            !SelectsStorage(leading) || alternate != null && !SelectsStorage(alternate) ||
            !TryTakeEntryInitializer(owner, out var initializer))
        { return entry; }
        _initializedCallOwner = owner;
        _expressions.UnorderedInitializerReceiver = unorderedReceiver;
        return _expressions.EmitOpaqueCall(returned ?? leading, initializer, [], entry, null, IrOpaqueCallEffects.All).Continuation;

        static bool AdmitReceiver(IOperation? receiver, out IFieldSymbol? unordered)
        {
            unordered = null;
            if (receiver == null || receiver is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance, Type.IsReferenceType: true } ||
                receiver is IParameterReferenceOperation { Parameter.RefKind: RefKind.None, Type.IsReferenceType: true })
            { return true; }
            if (EntryReceiverStorage(receiver) is not { } field)
            { return false; }
            // Reading this field has no effects, but a mutable receiver may
            // have been read on either side of the implicit initializer.
            if (!field.IsReadOnly)
            { unordered = field.OriginalDefinition; }
            return true;
        }

        bool SelectsStorage(IInvocationOperation call)
        {
            var method = call.TargetMethod;
            if (!method.IsStatic)
            {
                if (call.Instance == null || !AdmitReceiver(call.Instance, out var receiver) ||
                    receiver != null && (alternate != null || unorderedReceiver != null))
                { return false; }
                unorderedReceiver ??= receiver;
            }
            return ReadsStaticStorage(call, compilation);
        }
    }

    private bool ReadsStaticStorage(IInvocationOperation call, Compilation compilation)
    {
        var method = call.TargetMethod;
        if (method is not { MethodKind: MethodKind.Ordinary, IsAsync: false, RefKind: RefKind.None } ||
            method.ReturnsVoid || call.IsVirtual || method.IsVirtual || method.IsOverride || method.IsAbstract || method.IsExtern ||
            method.ContainingType.TypeKind == TypeKind.Struct && (method.IsGenericMethod || method.ContainingType.IsGenericType) ||
            method.PartialDefinitionPart != null || method.PartialImplementationPart != null ||
            method.DeclaringSyntaxReferences.Length != 1 || CSharpOperationSemantics.HasSynchronizedEntry(method) ||
            !method.GetAttributes().IsEmpty || call.Arguments.Any(argument =>
                !IsIdentityByValueArgument(argument) ||
                !(method.ContainingType.TypeKind == TypeKind.Struct
                    ? IsEntryInput(argument.Value) : EntryInput(argument.Value))))
        { return false; }
        var syntax = method.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken);
        if (!compilation.ContainsSyntaxTree(syntax.SyntaxTree))
        { return false; }
        var model = Host.CompilationModelProvider.GetSemanticModel(compilation, syntax.SyntaxTree);
        var body = model.GetOperation(syntax, _cancellationToken);
        var value = SingleExpression(body);
        if (method.IsStatic && method.IsGenericMethod)
        {
            // Only the normal return reaches later calls. A failed guard
            // must throw before it can observe another source of state.
            if (body is IMethodBodyOperation { BlockBody.Operations: { Length: 2 } operations } &&
                operations[0] is IConditionalOperation { WhenFalse: null } guard && IsEntryInput(guard.Condition) &&
                IsInitializerGuardThrow(guard.WhenTrue) && operations[1] is IReturnOperation result)
            { value = result.ReturnedValue; }
            else if (value is IConditionalOperation branch && IsEntryInput(branch.Condition))
            {
                if (IsInitializerGuardThrow(branch.WhenTrue))
                { value = branch.WhenFalse; }
                else if (IsInitializerGuardThrow(branch.WhenFalse))
                { value = branch.WhenTrue; }
            }
        }
        return ReadsOwnStorage(value) ||
            method.ContainingType.TypeKind == TypeKind.Struct && value is IBinaryOperation
            {
                OperatorMethod: null, OperatorKind: not (BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr)
            } binary && ReadsOwnValue(binary.LeftOperand) && ReadsOwnStorage(binary.RightOperand) ||
            value is IConditionalOperation conditional && EntryInput(conditional.Condition) &&
                ReadsOwnStorage(conditional.WhenTrue) && ReadsOwnStorage(conditional.WhenFalse);

        // A readonly value stored in the receiver is independent of the
        // initializer. A getter with its own behavior is an observation.
        static bool ReadsOwnValue(IOperation input)
        {
            if (input is not IMemberReferenceOperation
                {
                    Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }
                })
            { return false; }
            var field = input switch
            {
                IFieldReferenceOperation direct => direct.Field,
                IPropertyReferenceOperation { Property: { IsExtern: false, RefKind: RefKind.None, GetMethod: { IsExtern: false } getter } property }
                    when property.GetAttributes().IsEmpty && getter.GetAttributes().IsEmpty =>
                    CSharpOperationSemantics.GetterField(property),
                _ => null
            };
            return field is { IsReadOnly: true, IsStatic: false, RefKind: RefKind.None } &&
                CSharpOperationSemantics.IsSupportedFieldRead(field);
        }

        // The semantic model gives the declaration's type parameters here.
        // The caller tracks initialization for the constructed owner.
        bool ReadsOwnStorage(IOperation? expression)
        {
            var first = !method.IsStatic || method.IsGenericMethod || method.ContainingType.IsGenericType ||
                SymbolEqualityComparer.Default.Equals(method.ContainingType, _context.Target.ContainingType.ContainingType)
                ? LeadingInitialization(expression)
                : expression;
            return first is IFieldReferenceOperation { Field: { IsStatic: true, IsConst: false } storage } &&
                SymbolEqualityComparer.Default.Equals(storage.ContainingType, method.OriginalDefinition.ContainingType) &&
                CSharpOperationSemantics.IsStaticFieldReadAfterInitialization(storage);
        }
    }

    private static IOperation? SingleExpression(IOperation? body)
    {
        if (body is not IMethodBodyOperation method || (method.BlockBody ?? method.ExpressionBody) is not
            { Operations.Length: 1 } block)
        { return null; }
        return block.Operations[0] switch
        {
            IReturnOperation result => result.ReturnedValue,
            IExpressionStatementOperation statement => statement.Operation,
            _ => null
        };
    }

    private static bool EntryInput(IOperation value)
    {
        if (value is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not, OperatorMethod: null, Type.SpecialType: SpecialType.System_Boolean } negate)
        { value = negate.Operand; }
        return value.ConstantValue.HasValue || value is IParameterReferenceOperation { Parameter.RefKind: RefKind.None } or
            IFieldReferenceOperation
            {
                Field: { IsReadOnly: true, IsVolatile: false, RefKind: RefKind.None, IsStatic: false },
                Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance, Type.IsReferenceType: true }
            };
    }

    private static bool IsInitializerGuardThrow(IOperation? branch)
    {
        if (branch is IBlockOperation { Operations.Length: 1 } block)
        { branch = block.Operations[0]; }
        if (branch is IConversionOperation { IsImplicit: true, OperatorMethod: null, Operand: IThrowOperation thrown })
        { branch = thrown; }
        if (branch is not IThrowOperation { Exception: { } exception })
        { return false; }
        if (exception is IConversionOperation { IsImplicit: true, OperatorMethod: null, Conversion.IsReference: true } conversion)
        { exception = conversion.Operand; }
        return exception is IObjectCreationOperation creation && CSharpOperationSemantics.IsCoreExceptionCreation(creation) &&
            creation.Arguments.All(static argument => IsEntryInput(argument.Value));
    }

    private int _constructionInitializers;
    private int _rootConstructionInitializers;

    private bool InConstructionInitializer()
    {
        return _constructionInitializers != 0;
    }

    private bool InRootConstructionInitializer()
    {
        return _rootConstructionInitializers != 0;
    }

    internal bool FirstAbstentionWithinBudget { get; private set; }

    internal bool AbstainedBeforeExpansion { get; private set; }

    private void Abstain(FrontendProgramAbstention abstention)
    {
        if (_abstentions.Count == 0)
        {
            FirstAbstentionWithinBudget = !_constructionLimitExceeded && !_regionWork.ConstructionLimitExceeded &&
                _calls?.ConstructionLimitExceeded != true;
            AbstainedBeforeExpansion = FirstAbstentionWithinBudget && _calls?.BoundExpansion == false && _inlinedInstructions == 0;
        }
        _abstentions.Add(abstention);
    }

    private void StopIfAbstained()
    {
        if (StopAtFirstAbstention && _abstentions.Count != 0)
        { throw new RegionIncompleteException(_abstentions[0].Reason); }
    }

    internal FrontendProgramLoweringResult Lower(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        if (_calls != null && !_calls.Enter(_context.Target))
        { return IncompleteRegion(_context.Factory.CreateOperation("candidate:cfg"), site: "SourceCallEntry"); }
        try
        {
            LowerCore(graph);
            var result = Result();
            if (_regionGraph != null)
            { SpendRegionOrderBudget(result.Program); }
            return result;
        }
        catch (FrontendLoweringRejectionException incomplete)
        { return IncompleteRegion(_regionStructural ?? _context.Factory.CreateOperation("candidate:cfg"), incomplete.Reason); }
        catch (RegionIncompleteException incomplete)
        { return IncompleteRegion(_regionStructural ?? _context.Factory.CreateOperation("candidate:cfg"), incomplete.Reason, incomplete.Site); }
        finally
        { _calls?.Leave(_context.Target); }
    }

    // Shared by the root and region expression-lowerer constructions: a
    // null session is never type-initialization-free, and the storage
    // initializer is taken only in frames that admit it.
    private bool IsTypeInitializationFree(INamedTypeSymbol type)
    { return _calls?.HasNoTypeInitialization(type) == true; }

    private IMethodSymbol? TakeUnknownStaticInitializer(INamedTypeSymbol type)
    {
        return _context.AdmitsStorageInitializer
            ? _calls?.TryTakeStorageInitializer(type) : _calls?.TryTakeUnknownInitializer(type);
    }

    private void LowerCore(ControlFlowGraph graph, Func<IrBlockId, SourceCallFrame>? createFrame = null)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (_context.Target.MethodKind is MethodKind.LocalFunction or MethodKind.AnonymousFunction &&
            CSharpOperationSemantics.HasSynchronizedEntry(_context.Target) &&
            !_context.Target.IsStatic && _context.Target.ContainingType.IsValueType)
        { throw new RegionIncompleteException(); }
        if (TotalLoweringContext.IsIteratorGraph(graph))
        { LowerIteratorCall(graph.OriginalOperation, createFrame); return; }
        _emissionCompilation = _context.Compilation ??= graph.OriginalOperation.SemanticModel?.Compilation;
        _emission = _emissionCompilation == null ? null : new(_emissionCompilation);
        _compilerElision = new(graph, _context, _emission, _regionWork, _emissionCompilation);
        _context.TrackArrayReceivers(graph);
        _context.TrackDefaultComparers(graph);
        _context.TrackDefaultDictionaries(graph);
        _context.TrackDefaultHashSets(graph);
        _context.TrackFreshLists(graph);
        _context.TrackManagedValueReceivers(graph);
        _context.TrackStoreTargetCaptures(graph);
        _context.TrackReferenceReturnCaptures(graph);
        if (_preserveSourceCall == null && _calls?.OpaqueCalls == true && IsRootBody())
        { _context.TrackStringSliceCaptures(graph); }
        _context.PrepareCapturedReferences(graph, _calls, _cancellationToken);
        ReserveOwnInstructions(graph);
        var freshReceiver = _context.Target.MethodKind == MethodKind.Constructor &&
            KeepsConstructedReceiver(graph.OriginalOperation, _context.Compilation, 0, _cancellationToken);
        Dictionary<CaptureId, (ISymbol? Symbol, bool Conflict)>? storageCaptures = null;
        foreach (var block in graph.Blocks)
        {
            foreach (var operation in block.Operations)
            {
                var expression = operation is IExpressionStatementOperation statement ? statement.Operation : operation;
                if (expression is IInvocationOperation { IsImplicit: true, TargetMethod.Name: "Add" } add &&
                    add.Syntax.Parent?.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax &&
                    _emission?.IsInvocationElided(add) == true)
                { throw new RegionIncompleteException(); }

                if (operation is not IFlowCaptureOperation capture)
                { continue; }
                ISymbol? symbol = capture.Value switch
                {
                    IParameterReferenceOperation parameter when _context.HasParameterStorage(parameter.Parameter) &&
                        (parameter.Parameter.RefKind == RefKind.None || _context.IsWritableRootReference(parameter.Parameter) ||
                         _context.IsManagedValueReceiverCapture(capture.Id) &&
                         parameter.Parameter.RefKind is RefKind.Ref or RefKind.Out or RefKind.In or RefKind.RefReadOnlyParameter) =>
                        parameter.Parameter,
                    ILocalReferenceOperation { Local.RefKind: RefKind.None } local => local.Local,
                    _ => null
                };
                storageCaptures ??= [];
                if (!storageCaptures.TryGetValue(capture.Id, out var existing))
                {
                    storageCaptures[capture.Id] = (symbol, symbol == null);
                }
                else
                {
                    (_mergedCaptures ??= []).Add(capture.Id);
                    if (!existing.Conflict && (symbol == null || !SymbolEqualityComparer.Default.Equals(existing.Symbol, symbol)))
                    { storageCaptures[capture.Id] = (null, true); }
                }
            }
        }
        if (storageCaptures != null)
        {
            foreach (var captureEntry in storageCaptures)
            {
                if (!captureEntry.Value.Conflict && captureEntry.Value.Symbol is { } symbol)
                { _context.RecordStorageCapture(captureEntry.Key, symbol); }
            }
        }
        if (graph.Blocks.Length > MaximumRegionSteps || _context.Parameters.Length > MaximumRegionSteps / 2)
        { _constructionLimitExceeded = true; throw new RegionIncompleteException(); }
        var structural = _context.Factory.CreateOperation("candidate:cfg");
        var entry = _builder.CreateBlock("entry");
        if (createFrame == null)
        { _builder.SetEntry(entry); }
        else
        { _frame = createFrame(entry); }
        if (_context.HasScalarSignature && _context.OwnsBody(graph.OriginalOperation))
        { PrepareBaseFinalizer(graph.OriginalOperation); }
        if (_context.HasScalarSignature && _context.OwnsBody(graph.OriginalOperation) &&
            (HasUnsupportedRegion(graph.Root) || graph.Blocks.Any(block =>
                block.FallThroughSuccessor?.Semantics is ControlFlowBranchSemantics.Throw or ControlFlowBranchSemantics.Rethrow ||
                block.ConditionalSuccessor?.Semantics is ControlFlowBranchSemantics.Throw or ControlFlowBranchSemantics.Rethrow)))
        { _regionStructural = structural; LowerRegions(graph, entry, structural, freshReceiver); return; }
        if (!_context.HasScalarSignature || !_context.OwnsBody(graph.OriginalOperation) ||
            HasUnsupportedRegion(graph.Root) || !TrySelect(graph, out var selected))
        {
            Abstain(new(structural, _context.HasScalarSignature ? FrontendAbstention.UnsupportedControlFlow : FrontendAbstention.UnsupportedType));
            Return(entry, structural);
            return;
        }
        foreach (var binding in _context.Inputs)
        {
            _builder.Assign(entry, structural, binding.Current, _context.Factory.Variable(binding.Entry));
            _builder.Assign(entry, structural, binding.PreState, _context.Factory.Variable(binding.Entry));
        }
        EmitEntrySpecificationAssumptions(entry);
        EmitSynchronizedEntry(entry, graph.OriginalOperation);
        _builder.EnsureBlockCapacity(selected.Length + 2);
        _blocks = new Dictionary<BasicBlock, IrBlockId>(selected.Length);
        foreach (var block in selected)
        {
            _blocks.Add(block, _builder.CreateBlock(CfgBlockName(block.Ordinal)));
        }
        var exceptionalExit = _builder.CreateBlock("exceptional:exit");
        _ordinaryExceptionalExit = exceptionalExit;
        EmitRootExceptionalExit(exceptionalExit, structural, graph.OriginalOperation);
        var closure = RootParameterClosurePlan.TryCreate(_context.Target, _context.Compilation, _cancellationToken);
        IrTerm? rootClosureFrame = null;
        ImmutableArray<IrMemberId> rootClosureFields = [];
        if (closure != null)
        {
            var frameType = _context.Factory.GetOrCreateReferenceType(_context.Factory.CreateIdentity(), "root-parameter-closure-frame");
            _context.Factory.RegisterClosureFrameType(frameType, closure.Fields);
            var frame = _context.Temporary(frameType);
            _builder.Allocate(entry, _context.Factory.CreateOperation(closure.HasLocals ? IrClosureFrameSite.LocalDescription : IrClosureFrameSite.Description), frameType, frame);
            var fields = ImmutableArray.CreateBuilder<IrMemberId>();
            for (var slot = 0; slot < closure.Captures.Length; slot++)
            {
                SpendRegion();
                var capture = closure.Captures[slot];
                IrTerm captured = capture is IParameterSymbol parameter
                    ? _context.Factory.Variable(_context.Parameters[parameter.Ordinal].Current)
                    : CSharpOperationSemantics.DefaultValue(_context.Factory, _context.Type(((ILocalSymbol)capture).Type));
                if (closure.Fields[slot] == ResourceStorageKind.Reference)
                { captured = _context.Factory.Cast(_context.Factory.ObjectType, captured); }
                var member = _context.Factory.GetOrCreateMember(_context.Factory.CreateIdentity(), _context.Factory.ObjectType,
                    IrClosureFrameSite.FieldName(slot), captured.Type, false);
                fields.Add(member);
                _builder.FieldStore(entry, _context.FreshWriteSite(graph.OriginalOperation), IrWriteRegion.Field,
                    _context.Factory.Cast(_context.Factory.ObjectType, _context.Factory.Variable(frame)), member, captured);
            }
            for (var slot = closure.Captures.Length; slot < closure.Fields.Length; slot++)
            {
                SpendRegion();
                var cache = _context.Factory.GetOrCreateMember(_context.Factory.CreateIdentity(), _context.Factory.ObjectType,
                    IrClosureFrameSite.FieldName(slot), _context.Factory.ObjectType, false);
                _builder.FieldStore(entry, _context.FreshWriteSite(graph.OriginalOperation), IrWriteRegion.Field,
                    _context.Factory.Cast(_context.Factory.ObjectType, _context.Factory.Variable(frame)), cache,
                    _context.Factory.Null(_context.Factory.ObjectType));
            }
            rootClosureFrame = _context.Factory.Variable(frame);
            rootClosureFields = fields.ToImmutable();
        }
        var leading = LeadingOperation(graph);
        _leadingAwaitedCall = _context.Target.IsAsync ? LeadingAwaitedCall(leading) : null;
        _leadingRefCall = LeadingBeforeFieldInitRefCall(leading);
        _straightlineStaticCalls = StraightlineStaticCalls(graph);
        _expressions = new(_context, _builder, exceptionalExit)
        {
            RootClosure = closure,
            RootClosureFrame = rootClosureFrame,
            RootClosureFields = rootClosureFields,
            ElementAliasLocals = ElementAliasLocals(graph),
            Spend = SpendRegion,
            Calls = _calls,
            PrepareEmptyArray = _calls == null ? null : _calls.PrepareEmptyArray,
            SourceCall = InlineSourceCall,
            SourceReferenceReturn = InlineReferenceReturnMember,
            AwaitedSourceCall = InlineAwaitedSourceCall,
            SourceOperator = InlineSourceOperator,
            SourceConvertedOperator = InlineSourceConvertedOperator,
            TypeInitializationFree = IsTypeInitializationFree,
            UnknownStaticInitializer = TakeUnknownStaticInitializer,
            LeadingInitialization = _context.Target.IsAsync ? null : LeadingInitialization(leading),
            GuardedInitializations = GuardedInitializations(graph, leading),
            AdmitsArrayWidening = _calls?.UnknownInitializerCalls != false,
            RootBody = IsRootBody,
            InConstructionInitializer = InConstructionInitializer,
            InRootConstructionInitializer = InRootConstructionInitializer,
            SourceGetter = InlineSourceGetter,
            InitializedStatic = InitializedStaticValue,
            ImmutableStatic = HoldsImmutableStatic,
            SourceConstruction = InlineSourceConstruction,
            SourceCollectionConstruction = AdmitsSourceCollectionConstruction,
            SourceCollectionBuilder = AdmitsSourceCollectionBuilder,
            SourceSetter = InlineSourceSetter,
            FreshReceiver = freshReceiver,
            AllowObjectWidening = _calls?.MetadataRequiresEnabled == true,
            AllowOpaqueCalls = _preserveSourceCall == null && _calls?.OpaqueCalls == true,
            CompactIr = CompactIr,
            ShadowCallSkeleton = _preserveSourceCall != null,
            OpaqueEffects = _calls?.OpaqueEffects,
            MetadataCallee = _preserveSourceCall == null ? PrepareMetadataCallee : null,
            HasNoPreconditions = (method, caller) => _calls?.HasNoPreconditions(caller, method) == true,
            MetadataPreconditions = RecordMetadataCallPreconditions,
            OutArgumentStorage = OwnedReferenceArguments,
            ReceiverAfterArguments = ReceiverAfterArguments,
            ApproximateElementReads = _calls?.ApproximateElementReads == true,
            PinElementReads = _calls?.PinElementReads == true,
            DelegateBinding = _calls == null ? null : _calls.CanBindDelegate,
            ExceptionTarget = _frame == null ? null : (kind, site) => site.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(site)) : (_frame.Search(kind, site, static target => target.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(target)) : (target)))
        };
        _expressions.PlanCapturedHoles(graph);
        EmitClosureFrame(entry, graph.OriginalOperation, includeAnonymous: closure == null);
        if (graph.OriginalOperation.Language != LanguageNames.VisualBasic)
        {
            var continuation = LowerRootConstructionInitializers(entry, graph.OriginalOperation);
            continuation = InitializeLeadingCall(graph.OriginalOperation, continuation);
            continuation = InitializeLaterStraightlineCalls(continuation);
            PlanFieldInitialization(graph, continuation);
            _builder.Goto(continuation, structural, _blocks[graph.Blocks[0]]);
        }
        _blocks[graph.Blocks[0]] = EmitAsyncEntry(_blocks[graph.Blocks[0]], graph.OriginalOperation);
        foreach (var source in selected)
        {
            var block = _blocks[source];
            if (!source.IsReachable && !_captureShadowCallAncestry && _preserveSourceCall == null)
            {
                Return(block, structural, ImpossibleResult(source), unreachable: true);
                continue;
            }
            var initializedBefore = _expressions.InitializedAtEntry;
            foreach (var operation in source.Operations)
            {
                block = Statement(operation, block);
                StopIfAbstained();
            }
            var site = source.BranchValue == null ? structural : _context.Site(source.BranchValue);
            var branch = source.FallThroughSuccessor;
            if (source.BranchValue is { } specification && _context.IsSpecificationOperation(specification) &&
                source.ConditionKind != ControlFlowConditionKind.None)
            {
                if (!_compilerElision.TryElidedSpecificationContinuation(source, out var continuation))
                { throw new RegionIncompleteException(); }
                var target = branch?.Destination is { IsReachable: true } reachable ? reachable : continuation;
                _builder.Goto(block, structural, _blocks[target]);
            }
            else if (source.BranchValue is { } elided && _compilerElision.IsElidedSpecificationPart(elided) &&
                branch?.Destination is { } specificationContinuation)
            {
                var target = CompilerElisionContinuationPlanner.ElidedEmissionSuccessor(source,
                    allowUnreachableCompilerElision: _captureShadowCallAncestry).Destination!;
                _builder.Goto(block, structural, _blocks[target]);
            }
            else if (branch?.Semantics == ControlFlowBranchSemantics.Return)
            {
                if (source.BranchValue is { } returnOperation && _context.Result is { } result)
                {
                    var value = Value(returnOperation, block);
                    _builder.Assign(value.Continuation, site, result, Bridge(value.Value, _context.Factory.GetVariableInfo(result).Type));
                    Return(value.Continuation, site, _context.Factory.Variable(result));
                }
                else if (source.BranchValue is { } referenceReturn && _context.ProjectsReferenceAddress)
                {
                    block = LowerReferenceReturn(referenceReturn, block);
                    Return(block, site);
                }
                else
                {
                    Return(block, site);
                }
            }
            else if (source.Kind == BasicBlockKind.Exit)
            {
                IrTerm? filler = _context.Result is { } exitResult && source.Predecessors.Any(predecessor => predecessor.Semantics == ControlFlowBranchSemantics.Regular)
                    ? CSharpOperationSemantics.DefaultValue(_context.Factory, _context.Factory.GetVariableInfo(exitResult).Type)
                    : null;
                Return(block, site, filler);
            }
            else if (source.ConditionKind != ControlFlowConditionKind.None && source.BranchValue is { } condition &&
                branch?.Destination is { } fallThrough && source.ConditionalSuccessor?.Destination is { } conditional)
            {
                var value = Condition(condition, block);
                var whenTrue = source.ConditionKind == ControlFlowConditionKind.WhenTrue;
                site = ResourceLoopSite(condition, site);
                _builder.Branch(value.Continuation, site, value.Value,
                    _blocks[whenTrue ? conditional : fallThrough], _blocks[whenTrue ? fallThrough : conditional]);
            }
            else
            {
                _builder.Goto(block, site, _blocks[branch!.Destination!]);
            }
            // Only this arm ran the initializer; the other arm and the join did not.
            if (source == _conditionalArm)
            { _expressions.InitializedAtEntry = initializedBefore; }
        }
        if (graph.OriginalOperation.Language == LanguageNames.VisualBasic)
        {
            InitializeVisualBasicLocalStorage(graph, entry, structural);
            _builder.Goto(entry, structural, _blocks[graph.Blocks[0]]);
        }
    }

    private void EmitClosureFrame(IrBlockId entry, IOperation body, bool includeAnonymous = true)
    {
        RepositoryParameterGuard.ThrowIfInvalid(entry.IsDefault, nameof(entry));
        var emission = _emission;
        if (_preserveSourceCall != null || AnonymousFunctionCreation.FrameCapture(body, _context.Target,
            emission == null ? null : operation => emission.IsElided(operation), _cancellationToken, SpendRegion, includeAnonymous) is not { } function)
        { return; }
        var member = _context.Factory.GetOrCreateMember(_context.Factory.CreateIdentity(), _context.Factory.ObjectType,
            IrOpaqueCallSite.MemberName("closure-frame"), _context.Factory.BooleanType, true);
        _builder.Call(entry, _context.OpaqueCallSite(function, IrOpaqueCallEffects.Allocates, "closure-frame"), null, member, null);
    }

    private void InitializeVisualBasicLocalStorage(ControlFlowGraph graph, IrBlockId entry, OperationId structural)
    {
        RepositoryParameterGuard.ThrowIfInvalid(entry.IsDefault, nameof(entry));
        RepositoryParameterGuard.ThrowIfInvalid(structural.IsDefault, nameof(structural));
        var bindings = _context.Variables.Where(binding => binding.Symbol is ILocalSymbol).ToImmutableArray();
        if (bindings.Length == 0)
        { return; }
        var owned = EmptySymbolSet.Default.ToBuilder();
        var pending = ImmutableStack<ControlFlowRegion>.Empty;
        pending = pending.Push(graph.Root);
        while (!pending.IsEmpty)
        {
            SpendRegion();
            var region = pending.Peek();
            pending = pending.Pop();
            foreach (var local in region.Locals)
            {
                SpendRegion();
                owned.Add(local);
            }
            foreach (var nested in region.NestedRegions)
            { pending = pending.Push(nested); }
        }
        foreach (var binding in bindings)
        {
            SpendRegion();
            var local = (ILocalSymbol)binding.Symbol;
            if (!owned.Contains(local))
            { throw new RegionIncompleteException(); }
            if (local.IsStatic || local.RefKind != RefKind.None)
            { throw new RegionIncompleteException(FrontendAbstention.UnsupportedMutation); }
            _builder.Assign(entry, structural, binding.Variable,
                RoslynValueTypeValidation.LocalStorageDefault(_context.Factory, local.Type, binding.Variable));
        }
    }

    private void LowerIteratorCall(IOperation root, Func<IrBlockId, SourceCallFrame>? createFrame)
    {
        root = RepositoryParameterGuard.NotNull(root, nameof(root));
        if (!_context.HasScalarSignature || _context.Target.IsAsync && !TotalLoweringContext.IsAsyncIterator(_context.Target) || !_context.OwnsBody(root) ||
            _context.HasSpecifications || _context.Result is not { } result || !_context.Target.ReturnType.IsReferenceType)
        { throw new RegionIncompleteException(FrontendAbstention.UnsupportedStatement); }
        var structural = _context.Factory.CreateOperation("candidate:cfg");
        var entry = _builder.CreateBlock("entry");
        if (createFrame == null)
        { _builder.SetEntry(entry); }
        else
        { _frame = createFrame(entry); }
        foreach (var binding in _context.Inputs)
        {
            _builder.Assign(entry, structural, binding.Current, _context.Factory.Variable(binding.Entry));
            _builder.Assign(entry, structural, binding.PreState, _context.Factory.Variable(binding.Entry));
        }
        EmitSynchronizedEntry(entry, root);
        var site = _context.Site(root);
        _builder.Allocate(entry, site, _context.Factory.GetVariableInfo(result).Type, result);
        Return(entry, site, _context.Factory.Variable(result));
    }

    private void EmitSynchronizedEntry(IrBlockId entry, IOperation body)
    {
        RepositoryParameterGuard.ThrowIfInvalid(entry.IsDefault, nameof(entry));
        body = RepositoryParameterGuard.NotNull(body, nameof(body));
        if (!CSharpOperationSemantics.HasSynchronizedEntry(_context.Target))
        { return; }
        IrTerm receiver = !_context.Target.IsStatic && _context.Receiver is { } instance
            ? _context.Factory.Variable(instance.Current)
            : _context.Factory.Null(_context.Factory.ObjectType);
        _builder.Lock(entry, _context.Site(body), receiver);
    }

    private void Return(IrBlockId block, OperationId site, IrTerm? value = null, bool unreachable = false)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        if (_frame == null)
        {
            if (!unreachable && _baseFinalizerSite is { } finalizerSite && _baseFinalizerMember is { } finalizerMember)
            {
                if (_baseFinalizerNormalExit.IsDefault)
                {
                    SpendRegion();
                    var callBlock = _builder.CreateBlock("base-finalizer:return");
                    var thrown = _builder.CreateBlock("base-finalizer:throw");
                    var returned = _builder.CreateBlock("base-finalizer:done");
                    var rawExit = _builder.CreateBlock("base-finalizer:exceptional-exit");
                    _builder.ExceptionalExit(rawExit, _regionStructural ?? site);
                    _builder.Call(callBlock, finalizerSite, null, finalizerMember, null);
                    var flag = _context.Temporary(_context.Factory.BooleanType);
                    _builder.Havoc(callBlock, finalizerSite, IrHavocKind.Variables, IrHavocOrigin.Approximation, flag);
                    _builder.Branch(callBlock, finalizerSite, _context.Factory.Variable(flag), thrown, returned);
                    _builder.Throw(thrown, finalizerSite, IrExceptionKind.Unknown, rawExit);
                    _builder.Return(returned, site, value);
                    _baseFinalizerNormalExit = callBlock;
                }
                _builder.Goto(block, site, _baseFinalizerNormalExit);
                return;
            }
            if (!unreachable && _asyncVoidCompletion is { } completion)
            { EmitAsyncCall(block, completion, AsyncVoidCompleteMember); }
            if (!unreachable && _taskLikeCompletion is { } builderCompletion)
            {
                EmitTaskLikeExit(block, site, builderCompletion, "async-builder-result");
                return;
            }
            _builder.Return(block, site, value);
        }
        else
        { _frame.Return(block, site, value); }
    }

    private IIncrementOrDecrementOperation? TryDiscardedStaticFieldMutation(IOperation operation)
    {
        var discarded = operation is IExpressionStatementOperation statement ? statement.Operation : operation;
        var conversionAllowed = false;
        if (discarded is ISimpleAssignmentOperation { IsRef: false, Target: IDiscardOperation } assignment)
        {
            discarded = assignment.Value;
            conversionAllowed = true;
        }
        var depth = 0;
        while (discarded is IParenthesizedOperation or IConversionOperation)
        {
            if (++depth >= 256)
            { return null; }
            SpendRegion();
            if (discarded is IParenthesizedOperation parenthesized)
            {
                discarded = parenthesized.Operand;
                continue;
            }
            var conversion = (IConversionOperation)discarded;
            if (!conversionAllowed || conversion.IsChecked || conversion.OperatorMethod != null || !conversion.Conversion.IsNumeric ||
                !CSharpOperationSemantics.TryGetScalarInteger(conversion.Type?.SpecialType ?? SpecialType.None, out _) ||
                !CSharpOperationSemantics.TryGetScalarInteger(conversion.Operand.Type?.SpecialType ?? SpecialType.None, out _))
            { return null; }
            discarded = conversion.Operand;
        }
        return discarded is IIncrementOrDecrementOperation { IsChecked: false, OperatorMethod: null, Target: IFieldReferenceOperation { Field.IsStatic: true, Field.Type.SpecialType: SpecialType.System_Int32, Instance: null } field } increment &&
            (CSharpOperationSemantics.IsSupportedFieldWrite(field.Field, _context.Target.ContainingAssembly) ||
                _expressions.IsInitializedStaticWrite(field.Field)) ? increment : null;
    }

    private IIncrementOrDecrementOperation? TryDiscardedInstanceFieldMutation(IOperation operation)
    {
        var discarded = operation is IExpressionStatementOperation statement ? statement.Operation : operation;
        if (discarded is ISimpleAssignmentOperation { IsRef: false, Target: IDiscardOperation } assignment)
        { discarded = assignment.Value; }
        var depth = 0;
        while (discarded is IParenthesizedOperation parenthesized)
        {
            if (++depth >= 256)
            { return null; }
            SpendRegion();
            discarded = parenthesized.Operand;
        }
        return discarded is IIncrementOrDecrementOperation { IsChecked: false, OperatorMethod: null, Target: IFieldReferenceOperation { Field.IsStatic: false, Field.Type.SpecialType: SpecialType.System_Int32 } field } increment &&
            CSharpOperationSemantics.IsSupportedFieldWrite(field.Field, _context.Target.ContainingAssembly) ? increment : null;
    }
    private void EmitEntrySpecificationAssumptions(IrBlockId entry)
    {
        RepositoryParameterGuard.ThrowIfInvalid(entry.IsDefault, nameof(entry));
        foreach (var assumption in _context.EntrySpecificationAssumptions)
        {
            SpendRegion();
            _builder.Assume(entry, assumption.Site, assumption.Condition);
        }
    }

    private IrBlockId Statement(IOperation operation, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var next = StatementOperation(operation, block);
        return operation is IFlowCaptureOperation capture && _emission?.IsElided(operation) != true
            ? _expressions.AppendCapturedHole(capture.Id, next)
            : next;
    }

    private IrBlockId StatementOperation(IOperation operation, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        SpendRegion();
        if (_context.TryGetSpecificationAssumption(operation, out var assumption, out var site))
        {
            _builder.Assume(block, site, assumption);
            return block;
        }
        if (_context.IsSpecificationOperation(operation))
        {
            return block;
        }
        if (_emission?.IsElided(operation) == true)
        { return block; }
        if (TryDiscardedStaticFieldMutation(operation) is { } discardedMutation)
        {
            _builder.Write(block, _context.Site(discardedMutation), IrWriteRegion.Static);
            return block;
        }
        if (TryDiscardedInstanceFieldMutation(operation) is { } discardedInstanceMutation)
        {
            var value = _expressions.LowerDiscardedInstanceFieldMutation(discardedInstanceMutation, block);
            if (!value.Classification.IsExact)
            { Abstain(new(_context.Site(operation), value.Classification.Abstention)); }
            return value.Continuation;
        }
        switch (operation)
        {
            case IExpressionStatementOperation
            {
                Operation: IObjectCreationOperation
                {
                    Type.SpecialType: SpecialType.System_Object,
                    Constructor.Parameters.Length: 0,
                    Arguments.Length: 0,
                    Initializer: null
                } creation
            }:
                _builder.Allocate(block, _context.Site(creation), _context.Factory.ObjectType);
                return block;
            case IExpressionStatementOperation { Operation: IInvocationOperation invocation } when _context.IsSpecificationOperation(invocation):
                return block;
            case IExpressionStatementOperation expression:
                return Value(expression.Operation, block).Continuation;
            case IInvocationOperation invocation when CSharpOperationSemantics.IsMonitorAttempt(invocation):
                return Value(invocation, block).Continuation;
            case IInvocationOperation { IsImplicit: true } implicitCall:
                return Value(implicitCall, block).Continuation;
            case IAwaitOperation { IsImplicit: true } implicitAwait:
                return Value(implicitAwait, block).Continuation;
            case IDeconstructionAssignmentOperation { IsImplicit: true } implicitDeconstruction:
                return Value(implicitDeconstruction, block).Continuation;
            case ISimpleAssignmentOperation or IIncrementOrDecrementOperation or ICompoundAssignmentOperation:
                return Value(operation, block).Continuation;
            case IFlowCaptureOperation capture when _context.IsDynamicReferenceCapture(capture.Id) &&
                _expressions.AllowOpaqueCalls && IsRootBody() && _mergedCaptures?.Contains(capture.Id) != true:
                {
                    // A later argument branches. Capture the address now, without
                    // reading an out variable or running an index expression twice.
                    if (_context.StorageCaptureSymbol(capture.Id) != null)
                    { return block; }
                    if (_expressions.LowerDynamicHeapAddress(capture.Value, block, 0) is not { } address)
                    {
                        Abstain(new(_context.Site(capture.Value), FrontendAbstention.UnsupportedInvocationShape));
                        return block;
                    }
                    if (!address.Classification.IsExact)
                    { Abstain(new(_context.Site(capture.Value), address.Classification.Abstention)); }
                    if (capture.Value is IArrayElementReferenceOperation element)
                    { _context.RecordArrayElementCapture(capture.Id, element); }
                    else if (capture.Value is IFieldReferenceOperation field)
                    { _context.RecordFieldCapture(capture.Id, field); }
                    return address.Continuation;
                }
            case IFlowCaptureOperation referenceCapture when _context.IsReferenceReturnCapture(referenceCapture.Id):
                return LowerReferenceReturn(referenceCapture.Value, block);
            case IFlowCaptureOperation merged when _mergedCaptures?.Contains(merged.Id) == true &&
                _context.IsStoreTargetCapture(merged.Id) && (merged.Value is IFieldReferenceOperation or IPropertyReferenceOperation ||
                    merged.Value is IArrayElementReferenceOperation arrayElement && IsCoalescingArrayElement(arrayElement.Type)):
                Abstain(new(_context.Site(merged.Value), FrontendAbstention.UnsupportedControlFlow));
                return block;
            case IFlowCaptureOperation { Value: ILocalReferenceOperation { Local.RefKind: not RefKind.None } refLocal } refCapture
                when (_context.IsStoreTargetCapture(refCapture.Id) || _context.IsCompoundTargetCapture(refCapture.Id)) &&
                    _mergedCaptures?.Contains(refCapture.Id) != true &&
                    _expressions.ElementAliasLocals.ContainsKey(refLocal.Local):
                _context.RecordRefLocalCapture(refCapture.Id, refLocal);
                return block;
            case IFlowCaptureOperation { Value: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } } thisCapture
                when (_expressions.IsImplicitThis(thisCapture.Value) || _expressions.IsUnmodeledStructThis(thisCapture.Value)) &&
                    _mergedCaptures?.Contains(thisCapture.Id) != true:
                _context.RecordThisCapture(thisCapture.Id);
                return block;
            case IFlowCaptureOperation { Value: IArrayElementReferenceOperation element } arrayCapture
                when _expressions.AllowOpaqueCalls && IsRootBody() &&
                (element.ArrayReference.Type is IArrayTypeSymbol { IsSZArray: true } && element.Indices.Length == 1 &&
                    element.Type?.SpecialType == SpecialType.System_Byte &&
                    element.Syntax.Parent?.RawKind == (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.OrAssignmentExpression ||
                    _context.IsStoreTargetCapture(arrayCapture.Id) && IsBranchingArrayStore(element) ||
                    _context.IsCompoundTargetCapture(arrayCapture.Id) && IsBranchingArrayCompound(element) &&
                        (element.Type?.IsValueType == true || element.Type?.SpecialType == SpecialType.System_String)) &&
                (CSharpOperationSemantics.IsModeledElementAccess(element) || _expressions.IsAdmittedArrayIndexAccess(element)):
                {
                    var location = _expressions.PinArrayElementTarget(element, block,
                        readOriginal: element.Syntax.Parent?.RawKind == (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.OrAssignmentExpression);
                    if (!location.Classification.IsExact)
                    {
                        Abstain(new(_context.Site(element), location.Classification.Abstention));
                        return location.Continuation;
                    }
                    _context.RecordArrayElementCapture(arrayCapture.Id, element);
                    return location.Continuation;
                }
            case IFlowCaptureOperation { Value: IPropertyReferenceOperation element } spanCapture
                when _context.IsStoreTargetCapture(spanCapture.Id) && _expressions.IsAdmittedSpanElement(element):
                {
                    var target = _expressions.LowerSpanElement(element, block, 0);
                    if (!target.Classification.IsExact)
                    { Abstain(new(_context.Site(element), target.Classification.Abstention)); }
                    _context.RecordPropertyCapture(spanCapture.Id, element);
                    return target.Continuation;
                }
            case IFlowCaptureOperation { Value: IPropertyReferenceOperation { Arguments.Length: 0, Property.IsStatic: false } property } propertyCapture
                when _context.IsStoreTargetCapture(propertyCapture.Id) &&
                    (_expressions.IsImplicitThis(property.Instance) || _expressions.IsUnmodeledStructThis(property.Instance)):
                _context.RecordPropertyCapture(propertyCapture.Id, property);
                return block;
            case IFlowCaptureOperation
            {
                Value: IPropertyReferenceOperation { Arguments.Length: 0, Property.IsStatic: false, Instance: { } propertyReceiver } otherProperty
            } otherPropertyCapture
                when _context.IsStoreTargetCapture(otherPropertyCapture.Id) && IsPinnableStoreReceiver(propertyReceiver):
                {
                    var pinned = _expressions.PinStoreReceiver(propertyReceiver, block);
                    if (!pinned.Classification.IsExact)
                    { Abstain(new(_context.Site(propertyReceiver), pinned.Classification.Abstention)); }
                    _context.RecordPropertyCapture(otherPropertyCapture.Id, otherProperty);
                    return pinned.Continuation;
                }
            case IFlowCaptureOperation { Value: IPropertyReferenceOperation target } spanCompoundCapture
                when IsRootBody() && _context.IsCompoundTargetCapture(spanCompoundCapture.Id) && _mergedCaptures?.Contains(spanCompoundCapture.Id) != true &&
                    (_expressions.IsAdmittedSpanElement(target) ||
                        _expressions.IsAdmittedSpanEnumeratorCurrent(target) && target.Property.GetMethod is { ReturnsByRef: true }):
                {
                    // Compound counterpart of the simple span capture above: read
                    // the old element/current before a branching RHS can run and
                    // hand it to SpanElementUpdate through the capture variable,
                    // mirroring the compound property capture below.
                    var read = _expressions.IsAdmittedSpanElement(target)
                        ? _expressions.LowerSpanElement(target, block, 0)
                        : _expressions.LowerSpanEnumeratorCurrent(target, block, 0);
                    if (!read.Classification.IsExact)
                    { Abstain(new(_context.Site(target), read.Classification.Abstention)); }
                    _context.RecordPropertyCapture(spanCompoundCapture.Id, target);
                    _builder.Assign(read.Continuation, _context.Site(spanCompoundCapture), _context.Capture(spanCompoundCapture.Id, target.Type), read.Value);
                    return read.Continuation;
                }
            case IFlowCaptureOperation { Value: IPropertyReferenceOperation { Property.IsStatic: false } target } compoundCapture
                when IsRootBody() && _context.IsCompoundTargetCapture(compoundCapture.Id) && _mergedCaptures?.Contains(compoundCapture.Id) != true &&
                    _expressions.PinPropertyStoreTarget(target, block, readValue: true) is { } read:
                {
                    if (!read.Classification.IsExact)
                    { Abstain(new(_context.Site(target), read.Classification.Abstention)); }
                    _context.RecordPropertyCapture(compoundCapture.Id, target);
                    _builder.Assign(read.Continuation, _context.Site(compoundCapture), _context.Capture(compoundCapture.Id, target.Type), read.Value);
                    return read.Continuation;
                }
            case IFlowCaptureOperation { Value: IPropertyReferenceOperation { Arguments.Length: > 0 } indexer } indexerCapture
                when IsRootBody() && _context.IsStoreTargetCapture(indexerCapture.Id) &&
                    _expressions.PinPropertyStoreTarget(indexer, block) is { } held:
                {
                    if (!held.Classification.IsExact)
                    { Abstain(new(_context.Site(indexer), held.Classification.Abstention)); }
                    _context.RecordPropertyCapture(indexerCapture.Id, indexer);
                    return held.Continuation;
                }
            case IFlowCaptureOperation
            {
                Value: IFieldReferenceOperation { Field.IsStatic: false, Instance: { } fieldReceiver } otherField
            } otherFieldCapture
                when _context.IsStoreTargetCapture(otherFieldCapture.Id) && IsPinnableStoreReceiver(fieldReceiver):
                {
                    var pinned = _expressions.PinStoreReceiver(fieldReceiver, block);
                    if (!pinned.Classification.IsExact)
                    { Abstain(new(_context.Site(fieldReceiver), pinned.Classification.Abstention)); }
                    _context.RecordFieldCapture(otherFieldCapture.Id, otherField);
                    return pinned.Continuation;
                }
            case IFlowCaptureOperation
            {
                Value: IFieldReferenceOperation { Field.IsStatic: false, Instance: { } compoundFieldReceiver } otherCompoundField
            } otherCompoundFieldCapture
                when _context.IsCompoundTargetCapture(otherCompoundFieldCapture.Id) && IsPinnableStoreReceiver(compoundFieldReceiver):
                {
                    // Pin the receiver and read the old value before the RHS
                    // runs, mirroring the compound property capture above:
                    // FieldMutation must not re-evaluate either afterwards.
                    var pinned = _expressions.PinStoreReceiver(compoundFieldReceiver, block);
                    if (!pinned.Classification.IsExact)
                    { Abstain(new(_context.Site(compoundFieldReceiver), pinned.Classification.Abstention)); }
                    _context.RecordFieldCapture(otherCompoundFieldCapture.Id, otherCompoundField);
                    var read = _expressions.LowerBodyValue(otherCompoundField, pinned.Continuation, 0);
                    if (!read.Classification.IsExact)
                    { Abstain(new(_context.Site(otherCompoundField), read.Classification.Abstention)); }
                    _builder.Assign(read.Continuation, _context.Site(otherCompoundFieldCapture), _context.Capture(otherCompoundFieldCapture.Id, otherCompoundField.Type), read.Value);
                    return read.Continuation;
                }
            case IFlowCaptureOperation { Value: IPropertyReferenceOperation { Arguments.Length: 0, Property.IsStatic: true, Instance: null } staticProperty } staticPropertyCapture
                when _context.IsStoreTargetCapture(staticPropertyCapture.Id) &&
                    _expressions.IsCapturableStaticPropertyStore(staticProperty):
                _context.RecordPropertyCapture(staticPropertyCapture.Id, staticProperty);
                return block;
            case IFlowCaptureOperation { Value: IFieldReferenceOperation { Field.IsStatic: true, Instance: null } staticField } staticFieldCapture
                when _context.IsStoreTargetCapture(staticFieldCapture.Id) &&
                    (CSharpOperationSemantics.IsSupportedFieldWrite(staticField.Field, _context.Target.ContainingAssembly, simpleAssignment: true) ||
                        _expressions.IsInitializedStaticWrite(staticField.Field, simpleAssignment: true) ||
                        _expressions.IsThreadStaticCoalescingStore(staticField) ||
                        (_calls?.MayRunUnknownInitializer(staticField.Field.ContainingType) == true ||
                            staticField == _expressions.LeadingInitialization && _calls?.CanTakeLeadingInitializer(staticField.Field.ContainingType) == true) &&
                            CSharpOperationSemantics.IsStaticFieldWriteAfterInitialization(staticField.Field, _context.Target.ContainingAssembly, simpleAssignment: true) ||
                        _expressions.CanLowerVolatileFieldWrite(staticField.Field)):
                _context.RecordFieldCapture(staticFieldCapture.Id, staticField);
                return block;
            case IFlowCaptureOperation { Value: IFieldReferenceOperation { Field.IsStatic: false } unmodeledField } unmodeledFieldCapture
                when _context.IsStoreTargetCapture(unmodeledFieldCapture.Id) && _expressions.IsUnmodeledStructThis(unmodeledField.Instance):
                _context.RecordFieldCapture(unmodeledFieldCapture.Id, unmodeledField);
                return block;
            case IFlowCaptureOperation { Value: IFieldReferenceOperation field } fieldCapture
                when ((CSharpOperationSemantics.IsSupportedFieldRead(field.Field) ||
                        _expressions.AllowOpaqueCalls && !_expressions.ShadowCallSkeleton &&
                            RoslynTotalExpressionLowerer.IsDynamicInstanceField(field.Field) ||
                        _context.IsStoreTargetCapture(fieldCapture.Id) && _expressions.CanLowerVolatileFieldWrite(field.Field)) &&
                    _expressions.IsImplicitThis(field.Instance) ||
                    _context.IsStoreTargetCapture(fieldCapture.Id) && CSharpOperationSemantics.IsOpenStructConstructor(_context.Target) &&
                    CSharpOperationSemantics.IsConstructorReadOnlyStore(field.Field, field.Instance, _context.Target, _context.Target.ContainingAssembly)) &&
                    !_context.IsManagedValueReceiverCapture(fieldCapture.Id) && _mergedCaptures?.Contains(fieldCapture.Id) != true:
                _context.RecordFieldCapture(fieldCapture.Id, field);
                return block;
            case IFlowCaptureOperation capture:
                {
                    var operand = _context.StringSliceCapture(capture.Id)?.Value ?? capture.Value;
                    var value = _expressions.LowerReceiverValue(operand, block, 0);
                    if (!value.Classification.IsExact)
                    { Abstain(new(_context.Site(capture.Value), value.Classification.Abstention)); }
                    _context.RecordConcatenationOperands(capture.Id, value.ConcatenationOperands);
                    _builder.Assign(value.Continuation, _context.Site(operation), _context.Capture(capture.Id, capture.Value.Type), Bridge(value.Value, _context.Factory.GetVariableInfo(_context.Capture(capture.Id, capture.Value.Type)).Type));
                    return value.Continuation;
                }
            default:
                Abstain(new(_context.Site(operation), FrontendAbstention.UnsupportedStatement));
                return block;
        }
    }

    private bool IsPinnableStoreReceiver(IOperation receiver)
    {
        return receiver is not IInstanceReferenceOperation && !_expressions.IsImplicitThis(receiver) &&
            receiver.Type is { IsReferenceType: true };
    }

    private TotalBodyValue Condition(IOperation operation, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var value = Value(operation, block);
        if (value.Value.Type != _context.Factory.BooleanType)
        { throw new RegionIncompleteException(); }
        return value;
    }

    private TotalBodyValue Value(IOperation operation, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var value = _expressions.LowerBodyValue(operation, block);
        if (!value.Classification.IsExact)
        {
            Abstain(new(_context.Site(operation), value.Classification.Abstention));
        }
        return value;
    }

    private IrBlockId LowerReferenceReturn(IOperation operation, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var value = _expressions.LowerReferenceAddress(operation, block, _context.Target.ReturnsByRefReadonly);
        if (!value.Classification.IsExact)
        {
            Abstain(new(_context.Site(operation), value.Classification.Abstention));
        }
        return value.Continuation;
    }

    private FrontendProgramLoweringResult Result(IrProgram? program = null)
    {
        program ??= _builder.Build();
        program = InvalidateReferenceInputs(program);
        var instructions = 0;
        foreach (var block in program.Blocks)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (block.Instructions.Length > MaximumRegionSteps - instructions)
            {
                _constructionLimitExceeded = true;
                throw new RegionIncompleteException();
            }
            instructions += block.Instructions.Length;
        }
        return new(program, _abstentions.Count == 0 ? FrontendSubsetClassification.Exact : FrontendSubsetClassification.Abstain(_abstentions[0].Reason),
            _context.Variables, _context.Captures, _abstentions.ToImmutable(), _context.Origin)
        {
            HasUncheckedStaticInitializer = _calls?.HasUncheckedStaticInitializer == true,
            SourceInitializationEffectsComplete = _calls?.SourceInitializationEffectsComplete ?? true,
            SourceInitializationAllocates = _calls?.SourceInitializationAllocates ?? false,
            IsShadowCallSkeleton = _preserveSourceCall != null,
            PreservedSourceCalls = _preservedSourceCalls == null ? ImmutableDictionary<IrCallInstruction, IMethodSymbol>.Empty : _preservedSourceCalls.ToImmutable(),
            CallPreconditions = _callPreconditions == null ? ImmutableDictionary<IrAssignInstruction, TotalCallPrecondition>.Empty : _callPreconditions.ToImmutable()
        };
    }

    private ImmutableDictionary<ILocalSymbol, RoslynTotalExpressionLowerer.RefLocalBinding> ElementAliasLocals(ControlFlowGraph graph)
    {
        return _preserveSourceCall == null && _calls?.OpaqueCalls == true
            ? RoslynTotalExpressionLowerer.ElementAliasesOf(graph, _context, SpendRegion)
            : ImmutableDictionary<ILocalSymbol, RoslynTotalExpressionLowerer.RefLocalBinding>.Empty.WithComparers(SymbolEqualityComparer.Default);
    }

    private bool HasUnsupportedRegion(ControlFlowRegion region)
    {
        var pending = ImmutableStack<ControlFlowRegion>.Empty;
        pending = pending.Push(region);
        var remaining = MaximumRegionSteps;
        while (!pending.IsEmpty)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (_calls != null)
            { SpendRegion(); }
            if (--remaining < 0)
            { return true; }
            var current = pending.Peek();
            pending = pending.Pop();
            if (IsProtectedRegionKind(current.Kind))
            { return true; }
            foreach (var child in current.NestedRegions)
            {
                pending = pending.Push(child);
            }
        }
        return false;
    }

    private bool TrySelect(ControlFlowGraph graph, out ImmutableArray<BasicBlock> selected)
    {
        (selected, var steps) = TotalLoweringContext.OrdinaryBlockOrder(graph);
        for (var step = 0; step < steps; step++)
        { SpendRegion(); }
        return !selected.IsDefault;
    }
}
