namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalProgramLowerer
{
    // A nested read-only cache may have initialized its outer type while
    // evaluating the factory arguments. Require the outer storage read on
    // every normal path through the factory before the cache can be observed.
    private bool ReadsOuterStorageThroughCache(IPropertySymbol property)
    {
        var owner = property.ContainingType;
        if (_context.Compilation is not { } compilation || owner.IsGenericType ||
            _calls?.CanTakeLeadingInitializer(owner) != true ||
            property is not { IsStatic: true, RefKind: RefKind.None, GetMethod: { DeclaringSyntaxReferences.Length: 1 } getter } ||
            CSharpOperationSemantics.ReturnedExpression(getter.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken)) is not { } returned ||
            !compilation.ContainsSyntaxTree(returned.SyntaxTree))
        { return false; }
        var model = Host.CompilationModelProvider.GetSemanticModel(compilation, returned.SyntaxTree);
        if (model.GetOperation(returned, _cancellationToken) is not IPropertyReferenceOperation { Property: var cache } ||
            !SymbolEqualityComparer.Default.Equals(cache.ContainingType.ContainingType, owner) ||
            !cache.ContainingType.IsStatic || _calls.CanTakeLeadingInitializer(cache.ContainingType) != true ||
            !IsReadOnlyStorage(cache) || cache.DeclaringSyntaxReferences.Length != 1 ||
            cache.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken) is not Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax
            {
                Initializer: { } initializer
            } || !compilation.ContainsSyntaxTree(initializer.SyntaxTree))
        { return false; }

        model = Host.CompilationModelProvider.GetSemanticModel(compilation, initializer.SyntaxTree);
        if (model.GetOperation(initializer, _cancellationToken) is not IPropertyInitializerOperation
            {
                Value: IInvocationOperation { TargetMethod: var factory } creation
            } ||
            !SymbolEqualityComparer.Default.Equals(factory.ContainingType, owner) ||
            factory is not { IsStatic: true, IsAsync: false, IsGenericMethod: false, MethodKind: MethodKind.Ordinary,
                DeclaringSyntaxReferences.Length: 1 } || CSharpOperationSemantics.HasSynchronizedEntry(factory) ||
            _emission?.IsElided(creation) != false ||
            factory.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken) is not Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax
            {
                ExpressionBody.Expression: { } expression
            } || !compilation.ContainsSyntaxTree(expression.SyntaxTree))
        { return false; }

        model = Host.CompilationModelProvider.GetSemanticModel(compilation, expression.SyntaxTree);
        return model.GetOperation(expression, _cancellationToken) is IInvocationOperation call &&
            _emission?.IsElided(call) == false && call.Arguments.Any(argument =>
                IsIdentityByValueArgument(argument) &&
                argument.Value is IPropertyReferenceOperation { Property: var storage } &&
                SymbolEqualityComparer.Default.Equals(storage.ContainingType, owner) && IsReadOnlyStorage(storage));

        static bool IsReadOnlyStorage(IPropertySymbol property) =>
            CSharpOperationSemantics.StaticGetOnlyAutoPropertyField(property) is { IsReadOnly: true } field &&
            CSharpOperationSemantics.IsStaticFieldReadAfterInitialization(field);
    }

    // A beforefieldinit constructor may run before any earlier observation.
    // Only consider a straight-line prefix ending at a mandatory static read.
    private void PlanFieldInitialization(ControlFlowGraph graph, IrBlockId entry)
    {
        if (_calls?.UnknownInitializerCalls != true || !_expressions.AllowOpaqueCalls || !IsRootBody() ||
            _context.Target is not { MethodKind: MethodKind.Ordinary, IsAsync: false, RefKind: RefKind.None } ||
            CSharpOperationSemantics.HasSynchronizedEntry(_context.Target) || _initializedCallOwner != null ||
            graph.Blocks[0].FallThroughSuccessor is not { FinallyRegions.IsEmpty: true, Destination: { Predecessors.Length: 1 } first } ||
            !IsUnprotectedRegion(first.EnclosingRegion))
        { return; }

        HashSet<IOperation>? observations = null;
        var valuePrefix = false;
        for (var i = 0; i <= first.Operations.Length; i++)
        {
            SpendRegion();
            var operation = i == first.Operations.Length ? first.BranchValue : first.Operations[i];
            if (operation == null)
            { break; }
            if (operation is IExpressionStatementOperation statement)
            { operation = statement.Operation; }
            if (_context.IsSpecificationOperation(operation))
            { continue; }
            if (operation is ISimpleAssignmentOperation
                {
                    IsRef: false, Target: ILocalReferenceOperation { Local.RefKind: RefKind.None } or IDiscardOperation
                } assignment)
            { operation = assignment.Value; }
            if (IsEntryInput(operation))
            { continue; }

            if (operation is IObjectCreationOperation { Type: { TypeKind: TypeKind.Struct, IsReadOnly: true } } creation &&
                (observations == null || valuePrefix))
            {
                var preceding = observations ?? [];
                if (i == first.Operations.Length)
                {
                    PlanValueArguments(creation, preceding, entry);
                    return;
                }
                if (!IsValuePrefix(creation, preceding, 0))
                { return; }
                observations = preceding;
                valuePrefix = true;
                continue;
            }
            if (valuePrefix)
            { return; }
            // A following argument can trigger initialization before the first
            // property read. Keep argument evaluation in source order.
            if (observations == null && operation is IInvocationOperation { Instance: null, TargetMethod.IsStatic: true } call)
            { PlanPropertyArguments(call, entry); }
            if (i < first.Operations.Length && operation is IObjectCreationOperation allocCreation && FirstObservedInput(allocCreation) == null)
            { (observations ??= []).Add(operation); continue; }
            // An establishing member read is planned below, not consumed as
            // an observation. Earlier observations are deferred until after it.
            if (i < first.Operations.Length && SingleObservation(operation) &&
                !(operation is IMemberReferenceOperation && LeadingInitialization(operation) == operation))
            { (observations ??= []).Add(operation); continue; }
            // In a left-associative chain, the first observation and the read
            // can both occur in the innermost binary expression.
            while (operation is IBinaryOperation
                {
                    OperatorMethod: null, OperatorKind: not (BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr)
                } binary)
            {
                SpendRegion();
                if (SingleObservation(binary.LeftOperand))
                {
                    (observations ??= []).Add(binary.LeftOperand);
                    operation = binary.RightOperand;
                    break;
                }
                if (binary.LeftOperand is not IBinaryOperation || IsEntryInput(binary.LeftOperand))
                { break; }
                operation = binary.LeftOperand;
            }
            if (observations != null && LeadingInitialization(operation) is { } read && read != _expressions.LeadingInitialization)
            {
                if (read is IMemberReferenceOperation member)
                { _expressions.PlanFieldInitialization(member, observations, entry); }
                else if (read is IInvocationOperation structCall &&
                    IsStructCallOnParameterOrLocalReceiver(structCall) && IsDeferredEstablishingCall(structCall))
                { _expressions.PlanDeferredInitialization(structCall, structCall.TargetMethod.ContainingType, observations, entry); }
                else if (read is IInvocationOperation { TargetMethod: { } targetMethod } establishingCall &&
                    // A beforefieldinit initializer may run before a heap-field
                    // observation, so only array-element observations of entry
                    // inputs may precede the deferred initializer here.
                    observations.All(static observation => observation is IArrayElementReferenceOperation) &&
                    IsAssignedToDiscard(establishingCall) &&
                    IsDeferredEstablishingCall(establishingCall))
                { _expressions.PlanDeferredInitialization(establishingCall, targetMethod.ContainingType, observations, entry); }
            }
            break;
        }
    }

    // Shared admission for a call that establishes its owner's initialization
    // for later calls: a non-elided call on an entry receiver (or static)
    // whose body reads the owner's static storage.
    private bool IsDeferredEstablishingCall(IInvocationOperation call)
    {
        return (call.Instance == null || IsParameterOrLocalByValueReceiver(call.Instance)) &&
            IsEmittedInvocation(call) &&
            ReadsOwnStaticStorage(call);
    }

    private IInvocationOperation? _valuePrefixHelper;

    private void PlanValueArguments(IObjectCreationOperation creation, HashSet<IOperation> observations, IrBlockId entry)
    {
        foreach (var argument in creation.Arguments)
        {
            if (!IsIdentityByValueArgument(argument))
            { return; }
            if (argument.Value is IPropertyReferenceOperation
                {
                    Property: { IsStatic: true, ContainingType.TypeKind: TypeKind.Class },
                    Arguments.IsEmpty: true
                } property && property != _expressions.LeadingInitialization)
            {
                _expressions.PlanFieldInitialization(property, observations, entry, _valuePrefixHelper);
                return;
            }
            if (!IsValuePrefix(argument.Value, observations, 0))
            { return; }
        }
    }

    private bool IsValuePrefix(IOperation value, HashSet<IOperation> observations, int depth)
    {
        if (depth > 8)
        { return false; }
        if (IsEntryInput(value))
        { return true; }
        if (value is IFieldReferenceOperation
            {
                Field: { IsStatic: false, IsReadOnly: true, RefKind: RefKind.None, ContainingType.IsValueType: true },
                Instance: { } receiver
            })
        {
            // Even a readonly field may be read through a struct receiver
            // backed by caller storage. Preserve that observation.
            return IsValuePrefix(receiver, observations, depth + 1) && observations.Add(value);
        }
        if (value is IPropertyReferenceOperation { Instance: { } instance, Arguments.IsEmpty: true } property &&
            CSharpOperationSemantics.GetterField(property.Property) is { IsStatic: false, IsReadOnly: true, ContainingType.IsValueType: true })
        { return IsValuePrefix(instance, observations, depth + 1) && observations.Add(value); }
        if (value is not IObjectCreationOperation
            {
                Initializer: null, Type: INamedTypeSymbol { TypeKind: TypeKind.Struct, IsReadOnly: true, StaticConstructors.IsEmpty: true } type,
                Constructor: { DeclaringSyntaxReferences.Length: 1 } constructor
            } creation || _context.Compilation is not { } compilation ||
            !SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly) ||
            !CSharpOperationSemantics.IsModeledStruct(type) || CSharpOperationSemantics.HasSynchronizedEntry(constructor) ||
            CSharpOperationSemantics.HasInstanceMemberInitializer(type, _cancellationToken) ||
            creation.Arguments.Any(argument => !IsIdentityByValueArgument(argument) ||
                !IsValuePrefix(argument.Value, observations, depth + 1)))
        { return false; }

        var syntax = constructor.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken);
        var model = Host.CompilationModelProvider.GetSemanticModel(compilation, syntax.SyntaxTree);
        if (model.GetOperation(syntax, _cancellationToken) is not IConstructorBodyOperation { Initializer: null, BlockBody: { } body })
        { return false; }
        foreach (var operation in body.Operations)
        {
            if (operation is IExpressionStatementOperation { Operation: IInvocationOperation call } &&
                _emission?.IsInvocationElided(call) == true)
            { continue; }
            if (operation is not IExpressionStatementOperation
                {
                    Operation: ISimpleAssignmentOperation
                    {
                        IsRef: false, Target: IFieldReferenceOperation
                        {
                            Field: { IsStatic: false, IsReadOnly: true, RefKind: RefKind.None },
                            Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }
                        },
                        Value: var assigned
                    }
                })
            { return false; }
            if (IsEntryInput(assigned))
            { continue; }

            // A field initialized by one helper can still be a single
            // observation. Verify that lowering actually retains it as an
            // opaque call before admitting the later property read.
            if (_valuePrefixHelper != null || assigned is not IInvocationOperation
                {
                    Instance: null, TargetMethod: { IsStatic: true, MethodKind: MethodKind.Ordinary, RefKind: RefKind.None } helper
                } invocation || FirstObservedInput(invocation) != null ||
                _calls?.HasNoPreconditions(_context, helper) != true)
            { return false; }
            _valuePrefixHelper = invocation;
            observations.Add(creation);
        }
        return true;
    }

    private void PlanPropertyArguments(IInvocationOperation call, IrBlockId entry)
    {
        IPropertyReferenceOperation? first = null;
        foreach (var argument in call.Arguments)
        {
            if (!IsIdentityByValueArgument(argument))
            { return; }
            if (IsEntryInput(argument.Value))
            { continue; }
            if (argument.Value is not IPropertyReferenceOperation
                {
                    Property: { IsStatic: true, ContainingType.TypeKind: TypeKind.Class, RefKind: RefKind.None },
                    Arguments.IsEmpty: true
                } property)
            { return; }
            if (first == null)
            {
                if (property != _expressions.LeadingInitialization || !IsSinglePropertyObservation(property))
                { return; }
                first = property;
                continue;
            }
            if (!SymbolEqualityComparer.Default.Equals(first.Property.ContainingType, property.Property.ContainingType))
            { _expressions.PlanFieldInitialization(property, [first], entry); }
            return;
        }
    }

    private bool IsSinglePropertyObservation(IPropertyReferenceOperation property)
    {
        var owner = property.Property.ContainingType;
        if (_calls == null || !_calls.CanTakeLeadingInitializer(owner) ||
            SymbolEqualityComparer.Default.Equals(owner, _context.Target.ContainingType) ||
            property.Property.GetMethod is not { DeclaringSyntaxReferences.Length: 1 } getter ||
            !property.Property.GetAttributes().IsEmpty || !getter.GetAttributes().IsEmpty)
        { return false; }
        if (CSharpOperationSemantics.GetterField(property.Property,
            admits: CSharpOperationSemantics.IsStaticFieldReadAfterInitialization) != null)
        { return true; }

        // A getter that can reach static storage on an unchecked owner must
        // use the opaque call boundary. An inline body may observe the other
        // initializer between its own reads.
        return !_calls.HasNoTypeInitialization(owner) &&
            !_calls.HasNoBeforeFieldInitStaticAccess(getter, getter.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken)) &&
            _calls.HasNoPreconditions(_context, getter);
    }

    private bool SingleObservation(IOperation operation)
    {
        return operation switch
        {
            IArrayElementReferenceOperation element => IsEntryArrayElementRead(element),
            IFieldReferenceOperation field when CSharpOperationSemantics.IsSupportedFieldRead(field.Field) =>
                IsNullOrEntryInput(field.Instance),
            IPropertyReferenceOperation { Property.IsStatic: true, Property.GetMethod: { } getter, Arguments.IsEmpty: true } =>
                getter.DeclaringSyntaxReferences.IsEmpty && getter.RefKind == RefKind.None,
            IPropertyReferenceOperation { Property.IsStatic: false, Property.RefKind: RefKind.None, Property.GetMethod: not null } property =>
                property.Instance != null && IsEntryInput(property.Instance) &&
                // An indexer/parameterized property access evaluates its
                // receiver and arguments before invoking the getter, exactly
                // as an invocation evaluates its receiver and arguments
                // before invoking the method. Mirror IsObservationInvocation:
                // an argument may itself be a single observation, optionally
                // behind a non-user-defined conversion (which runs no user
                // code), and the whole access is then the observation the
                // deferred initializer is planned after.
                property.Arguments.All(argument => IsByValueArgument(argument) &&
                    (IsEntryInput(argument.Value) || SingleObservation(UnwrapConversion(argument.Value)))),
            IInvocationOperation invocation => IsObservationInvocation(invocation),
            _ => false
        };
    }

    // A call in the straight-line prefix may observe state before a deferred
    // beforefieldinit read, whatever kind of call it is, as long as every
    // value it consumes is already held by the caller or is itself a single
    // observation. The deferred guard covers evaluating the call.
    private bool IsObservationInvocation(IInvocationOperation invocation)
    {
        // An instance call on a struct that reads its own static storage is
        // planned by the deferred struct-call path below, not as an observation.
        if (IsStructCallOnParameterOrLocalReceiver(invocation) && ReadsOwnStaticStorage(invocation))
        { return false; }
        // A discarded establishing call that reads its owner's own storage
        // is planned by the deferred establishing-call path, not consumed here.
        if (IsAssignedToDiscard(invocation) && ReadsOwnStaticStorage(invocation))
        { return false; }
        return invocation.TargetMethod is { MethodKind: MethodKind.Ordinary, IsAsync: false, RefKind: RefKind.None } &&
            IsEmittedInvocation(invocation) &&
            IsNullOrEntryInput(invocation.Instance) &&
            invocation.Arguments.All(argument => IsByValueArgument(argument) &&
                (IsEntryInput(argument.Value) || SingleObservation(UnwrapConversion(argument.Value))));
    }

    private bool ReadsOwnStaticStorage(IInvocationOperation invocation)
    {
        return _context.Compilation is { } compilation && ReadsStaticStorage(invocation, compilation);
    }

    // True only when an emission session exists and does not elide the
    // call. With no session this and an elided check are both false, so
    // this is not the negation of an elided check.
    private bool IsEmittedInvocation(IInvocationOperation invocation)
    {
        return _emission?.IsInvocationElided(invocation) == false;
    }

    // An instance call on a non-ref-like struct held directly by the caller.
    private static bool IsStructCallOnParameterOrLocalReceiver(IInvocationOperation invocation)
    {
        return invocation.TargetMethod is
            { IsStatic: false, ContainingType: { TypeKind: TypeKind.Struct, IsRefLikeType: false } } &&
            IsParameterOrLocalByValueReceiver(invocation.Instance);
    }

    // A by-value parameter or local held directly by the caller. This is
    // stricter than an entry input, which also admits constants, this, and
    // conversions the caller did not simply hold.
    private static bool IsParameterOrLocalByValueReceiver(IOperation? receiver)
    {
        return receiver is IParameterReferenceOperation { Parameter.RefKind: RefKind.None } or
            ILocalReferenceOperation { Local.RefKind: RefKind.None };
    }

    private static bool IsAssignedToDiscard(IInvocationOperation call)
    {
        return call.Parent is ISimpleAssignmentOperation { IsRef: false, Target: IDiscardOperation };
    }

    private static bool IsNullOrEntryInput(IOperation? receiver)
    {
        return receiver == null || IsEntryInput(receiver);
    }

    private static bool IsByValueArgument(IArgumentOperation argument)
    {
        return argument.Parameter?.RefKind == RefKind.None;
    }

    private static IOperation UnwrapConversion(IOperation operation)
    {
        while (operation is IConversionOperation { OperatorMethod: null } conversion)
        { operation = conversion.Operand; }
        return operation;
    }
}
