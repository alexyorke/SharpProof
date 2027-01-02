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
            CSharpOperationSemantics.ReturnedExpression(getter.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken)) is not { } returned)
        { return false; }
        if (Operation(returned) is not IPropertyReferenceOperation { Property: var cache } ||
            !SymbolEqualityComparer.Default.Equals(cache.ContainingType.ContainingType, owner) ||
            !cache.ContainingType.IsStatic || _calls.CanTakeLeadingInitializer(cache.ContainingType) != true ||
            !IsReadOnlyStorage(cache) || cache.DeclaringSyntaxReferences.Length != 1 ||
            cache.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken) is not Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax
            {
                Initializer: { } initializer
            })
        { return false; }
        if (Operation(initializer) is not IPropertyInitializerOperation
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
            })
        { return false; }
        return Operation(expression) is IInvocationOperation call &&
            _emission?.IsElided(call) == false && call.Arguments.Any(argument =>
                IsIdentityByValueArgument(argument) &&
                argument.Value is IPropertyReferenceOperation { Property: var storage } &&
                SymbolEqualityComparer.Default.Equals(storage.ContainingType, owner) && IsReadOnlyStorage(storage));

        IOperation? Operation(SyntaxNode node)
        {
            return compilation.ContainsSyntaxTree(node.SyntaxTree)
                ? Host.CompilationModelProvider.GetSemanticModel(compilation, node.SyntaxTree).GetOperation(node, _cancellationToken) : null;
        }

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

        // Pure entry-guard clauses (e.g. null or range checks that return an
        // entry value or throw a core exception) cannot observe a static
        // initializer. Advance past them to the single continuation block.
        var skipped = new HashSet<BasicBlock>();
        while (skipped.Add(first) && TrySkipPureEntryGuard(first, out var guardedNext))
        {
            SpendRegion();
            first = guardedNext;
        }

        HashSet<IOperation>? observations = null;
        var valuePrefix = false;
        for (var i = 0; i <= first.Operations.Length; i++)
        {
            SpendRegion();
            var operation = i == first.Operations.Length ? first.BranchValue : first.Operations[i];
            if (operation == null)
            {
                if (observations != null)
                { TryPlanConditionalArmRead(graph, first, observations, entry); }
                break;
            }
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
            {
                // The branch value can itself be the condition block of a
                // conditional (statement form), where a pure entry-input
                // condition is flattened into this block instead of
                // falling through to a separate condition block.
                if (i == first.Operations.Length && observations != null)
                { TryPlanConditionalArmRead(graph, first, observations, entry); }
                continue;
            }
            // Statement form with a heap observation in the condition: the
            // branch value is the condition, evaluated before either arm.
            // TryPlanConditionalArmRead collects its observations under the
            // same guards as a prefix observation.
            if (i == first.Operations.Length &&
                TryPlanConditionalArmRead(graph, first, observations ?? [], entry))
            { break; }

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
            var read = LeadingInitialization(operation);
            // A conditional at the head of the value (return or assignment)
            // routes to the arm planner first: LeadingInitialization only
            // descends to its condition, so a heap observation in the
            // condition would otherwise be mistaken for the planned read.
            // The straight-line plan below remains the fallback when the
            // arm planner refuses (e.g. the condition itself carries the
            // mandatory static read).
            var head = operation is IReturnOperation returned ? returned.ReturnedValue : operation;
            if (head is IConditionalOperation &&
                TryPlanConditionalArmRead(graph, first, observations ?? [], entry))
            { /* planned; loop break below */ }
            else if (observations != null && read is { } && read != _expressions.LeadingInitialization)
            {
                if (read is IMemberReferenceOperation member)
                { _expressions.PlanFieldInitialization(member, observations, entry); }
                else if (read is IInvocationOperation establishingCall && IsDeferredEstablishingCall(establishingCall) &&
                    observations.All(static observation => observation is not IObjectCreationOperation))
                { _expressions.PlanDeferredInitialization(establishingCall, establishingCall.TargetMethod.ContainingType, observations, entry); }
            }
            else if (observations != null && read == null)
            { TryPlanConditionalArmRead(graph, first, observations, entry); }
            break;
        }
    }

    // LeadingInitialization descends a conditional to its condition only, so
    // a static read in one arm is never planned after a heap observation.
    // The CFG decomposes conditionals (including &&/|| chains and nested
    // conditionals) into condition blocks and arm blocks, so walk the
    // fallthrough chain from the first block to the first condition block,
    // then descend the decision tree along the single candidate path and
    // plan the arm read through the same deferred mechanism as a
    // straight-line read. Only when the completion cannot leak onto
    // another path: every condition on the candidate path is entry input
    // apart from non-call single observations (collected into the
    // observation set; see IsAdmissibleCondition), exactly one leaf arm
    // leads to an initialized static read, and that read is the body's
    // only access to its owner (DeferredArmAdmissible). Both-arm reads and
    // later same-owner reads therefore stay refused, as do arm reads of
    // another owner, which the deferred plan for this owner cannot cover
    // and which keep their existing refusal. This matches the runtime
    // contract for a beforefieldinit type (ECMA-335, 6th edition, Part I
    // section 8.9.5 and Part II section 10.5.3.2): its initializer runs
    // at, or sometime before, the first access to a static field on each
    // path, so the deferred completion belongs on the arm path only.
    private bool TryPlanConditionalArmRead(ControlFlowGraph graph, BasicBlock first,
        HashSet<IOperation> observations, IrBlockId entry)
    {
        var block = first;
        var prefix = new HashSet<BasicBlock> { first };
        while (block.BranchValue == null &&
            block.FallThroughSuccessor is
            {
                Semantics: ControlFlowBranchSemantics.Regular, FinallyRegions.IsEmpty: true,
                Destination: { Predecessors.Length: 1 } next
            } && IsUnprotectedRegion(next.EnclosingRegion))
        {
            SpendRegion();
            block = next;
            prefix.Add(block);
        }
        // The deferred completion is only admitted after an observation:
        // prefix observations collected by the caller, or observations
        // collected from conditions on the candidate path. The candidate
        // must be a static read in a leaf arm.
        var destinations = new List<BasicBlock>();
        if (!TryDecisionCandidate(block, prefix, observations, destinations, out var candidate, out var candidateArm) ||
            candidate is not { Member.IsStatic: true } || candidateArm == null || observations.Count == 0 ||
            candidate == _expressions.LeadingInitialization ||
            destinations.Any(destination => destination.Predecessors.Any(predecessor => !prefix.Contains(predecessor.Source))) ||
            !DeferredArmAdmissible(graph, prefix, candidateArm, candidate))
        { return false; }
        _expressions.PlanFieldInitialization(candidate, observations, entry);
        _conditionalArm = candidateArm;
        return true;
    }

    private bool TryDecisionCandidate(BasicBlock decision, HashSet<BasicBlock> prefix, HashSet<IOperation> observations,
        List<BasicBlock> destinations, out IMemberReferenceOperation? candidate, out BasicBlock? candidateArm)
    {
        candidate = null;
        candidateArm = null;
        prefix.Add(decision);
        if (decision.BranchValue is not { } condition ||
            decision.ConditionKind is not (ControlFlowConditionKind.WhenTrue or ControlFlowConditionKind.WhenFalse) ||
            !IsAdmissibleCondition(condition, observations) ||
            decision.ConditionalSuccessor is not { Semantics: ControlFlowBranchSemantics.Regular, FinallyRegions.IsEmpty: true, Destination: { } conditionalDestination } ||
            decision.FallThroughSuccessor is not { Semantics: ControlFlowBranchSemantics.Regular, FinallyRegions.IsEmpty: true, Destination: { } fallThroughDestination } ||
            !IsUnprotectedRegion(conditionalDestination.EnclosingRegion) ||
            !IsUnprotectedRegion(fallThroughDestination.EnclosingRegion))
        { return false; }
        destinations.Add(conditionalDestination);
        destinations.Add(fallThroughDestination);
        SpendRegion();
        var whenTrueBlock = decision.ConditionKind == ControlFlowConditionKind.WhenTrue
            ? conditionalDestination : fallThroughDestination;
        var whenFalseBlock = decision.ConditionKind == ControlFlowConditionKind.WhenTrue
            ? fallThroughDestination : conditionalDestination;
        if (!TryArm(whenTrueBlock, prefix, observations, destinations, out var whenTrue, out var trueArm) ||
            !TryArm(whenFalseBlock, prefix, observations, destinations, out var whenFalse, out var falseArm) ||
            whenTrue != null && whenFalse != null && (whenTrue != whenFalse || trueArm != falseArm))
        { return false; }
        candidate = whenTrue ?? whenFalse;
        candidateArm = whenTrue != null ? trueArm : falseArm;
        return true;
    }

    private bool TryArm(BasicBlock arm, HashSet<BasicBlock> prefix, HashSet<IOperation> observations,
        List<BasicBlock> destinations, out IMemberReferenceOperation? candidate, out BasicBlock? candidateArm)
    {
        candidate = null;
        candidateArm = null;
        if (prefix.Contains(arm))
        { return false; }
        if (arm.BranchValue == null || arm.ConditionKind is not (ControlFlowConditionKind.WhenTrue or ControlFlowConditionKind.WhenFalse) ||
            arm.ConditionalSuccessor is not { Semantics: ControlFlowBranchSemantics.Regular, FinallyRegions.IsEmpty: true } ||
            arm.FallThroughSuccessor is not { Semantics: ControlFlowBranchSemantics.Regular, FinallyRegions.IsEmpty: true })
        {
            candidate = ConditionalArmCandidate(arm);
            candidateArm = candidate != null ? arm : null;
            return true;
        }
        var scoped = new HashSet<IOperation>(observations);
        if (!TryDecisionCandidate(arm, prefix, scoped, destinations, out candidate, out candidateArm))
        { return false; }
        if (candidate != null)
        { observations.UnionWith(scoped); }
        return true;
    }

    // The arm whose read completes the deferred initialization. The owner
    // counts as initialized only while this block is lowered: a member of
    // the owner reached some other way later (a user-defined operator or
    // conversion, for example) must not inherit that state.
    private BasicBlock? _conditionalArm;

    // Completing the deferred read in one arm clears the deferred state,
    // and the traversal may visit that arm before the other arm and the
    // join. The owner's initialized state ends with the arm block (see
    // _conditionalArm). One graph walk therefore checks both completion
    // leak restrictions and owner-access uniqueness: only the
    // already-lowered prefix chain (including descended condition blocks)
    // and the candidate arm itself may contain a call or creation, no
    // part of the body outside a pure exit may contain an anonymous
    // function, and the candidate must be the body's only access to its
    // owner.
    private bool DeferredArmAdmissible(ControlFlowGraph graph, HashSet<BasicBlock> prefix, BasicBlock candidateArm,
        IMemberReferenceOperation candidate)
    {
        var owner = candidate.Member.ContainingType;
        if (owner == null)
        { return false; }
        var seen = false;
        foreach (var block in graph.Blocks)
        {
            SpendRegion();
            var pureExit = IsPureExitBlock(block);
            var eligible = prefix.Contains(block) || block == candidateArm;
            foreach (var root in block.Operations.Append(block.BranchValue))
            {
                if (root == null)
                { continue; }
                foreach (var operation in root.DescendantsAndSelf())
                {
                    if (!pureExit && (operation is IAnonymousFunctionOperation ||
                        !eligible && (operation is IInvocationOperation || operation is IObjectCreationOperation)))
                    { return false; }
                    if (!ReferencesOwner(operation, owner))
                    { continue; }
                    if (operation != candidate || seen)
                    { return false; }
                    seen = true;
                }
            }
        }
        return seen;

        static bool ReferencesOwner(IOperation operation, INamedTypeSymbol owner)
        {
            return operation switch
            {
                IMemberReferenceOperation member => ContainsOwner(member.Member.ContainingType, owner),
                IInvocationOperation invocation => ContainsOwner(invocation.TargetMethod.ContainingType, owner),
                IObjectCreationOperation creation => creation.Type is INamedTypeSymbol created && ContainsOwner(created, owner),
                _ => false
            };
        }

        static bool ContainsOwner(INamedTypeSymbol? type, INamedTypeSymbol owner)
        {
            for (var current = type; current != null; current = current.ContainingType)
            {
                if (SymbolEqualityComparer.Default.Equals(current, owner))
                { return true; }
            }
            return false;
        }
    }

    private bool TrySkipPureEntryGuard(BasicBlock block, out BasicBlock continuation)
    {
        continuation = null!;
        if (block.ConditionKind is not (ControlFlowConditionKind.WhenTrue or ControlFlowConditionKind.WhenFalse) ||
            block.BranchValue is not { } condition || !IsEntryInput(condition) ||
            block.ConditionalSuccessor is not { Semantics: ControlFlowBranchSemantics.Regular, FinallyRegions.IsEmpty: true, Destination: { } left } ||
            block.FallThroughSuccessor is not { Semantics: ControlFlowBranchSemantics.Regular, FinallyRegions.IsEmpty: true, Destination: { } right } ||
            !block.Operations.All(op => _context.IsSpecificationOperation(op) ||
                op is IExpressionStatementOperation { Operation: var expr } && _context.IsSpecificationOperation(expr)))
        { return false; }
        BasicBlock? next = IsPureExitBlock(left) ? right : IsPureExitBlock(right) ? left : null;
        if (next == null || next.Predecessors.Length != 1 || !IsUnprotectedRegion(next.EnclosingRegion))
        { return false; }
        continuation = next;
        return true;
    }

    private static bool IsPureExitBlock(BasicBlock block)
    {
        if (!IsUnprotectedRegion(block.EnclosingRegion) || !block.Operations.IsEmpty ||
            block.FallThroughSuccessor is not { FinallyRegions.IsEmpty: true } exit)
        { return false; }
        return exit.Semantics == ControlFlowBranchSemantics.Return &&
                (block.BranchValue == null || IsEntryInput(block.BranchValue)) ||
            exit.Semantics == ControlFlowBranchSemantics.Throw &&
                IsPureCoreExceptionCreation(block.BranchValue);
    }

    private IMemberReferenceOperation? ConditionalArmCandidate(BasicBlock arm)
    {
        foreach (var operation in arm.Operations.Append(arm.BranchValue))
        {
            if (operation == null)
            { continue; }
            SpendRegion();
            var value = operation switch
            {
                IExpressionStatementOperation statement => statement.Operation,
                ISimpleAssignmentOperation
                {
                    IsRef: false, Target: ILocalReferenceOperation { Local.RefKind: RefKind.None } or IDiscardOperation
                } assignment => assignment.Value,
                IFlowCaptureOperation capture => capture.Value,
                _ => operation
            };
            if (IsEntryInput(value))
            { continue; }
            return LeadingInitialization(value) as IMemberReferenceOperation;
        }
        return null;
    }

    // The condition block runs before either arm on every path, so a
    // non-short-circuit condition may carry the same single observations
    // a straight-line prefix may carry: they join the deferred observation
    // set and are consumed (with the optional may-run-before branch)
    // before the mandatory completion at the arm read, exactly as a
    // prefix observation is. Calls stay refused in the condition: an
    // invocation has its own initialization boundary, and a callee that
    // reads the candidate owner is not a value observation. A conditional
    // && / || operation within one condition stays refused because its
    // right operand is not evaluated on every path through the condition
    // block; CFG-decomposed && / || chains are walked block by block by
    // TryDecisionCandidate instead, where each block's condition is
    // evaluated before the next block on the candidate path. ECMA-335,
    // 6th edition, Part II section 10.5.3.2: the
    // beforefieldinit initializer runs at, or sometime before, the first
    // static-field access; the optional branch before each observation
    // covers the "sometime before" timing for condition reads too.
    private bool IsAdmissibleCondition(IOperation condition, HashSet<IOperation> observations)
    {
        foreach (var operation in condition.DescendantsAndSelf())
        {
            SpendRegion();
            if (operation is IBinaryOperation
                {
                    OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr
                })
            { return false; }
            if (operation is IBinaryOperation { OperatorMethod: null } or
                IUnaryOperation { OperatorMethod: null } or
                IConversionOperation { OperatorMethod: null } or
                IParenthesizedOperation or IFlowCaptureReferenceOperation or
                ILocalReferenceOperation { Local.RefKind: RefKind.None } or
                IParameterReferenceOperation { Parameter.RefKind: RefKind.None } or
                ILiteralOperation or IDefaultValueOperation or IInstanceReferenceOperation)
            { continue; }
            if (operation is IInvocationOperation || IsEntryInput(operation) || !SingleObservation(operation))
            { return false; }
            observations.Add(operation);
        }
        return true;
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
                field.Instance == null || IsEntryInput(field.Instance),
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
                property.Arguments.All(argument => argument.Parameter?.RefKind == RefKind.None &&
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
        if ((IsStructCallOnParameterOrLocalReceiver(invocation) ||
                invocation.Parent is ISimpleAssignmentOperation { IsRef: false, Target: IDiscardOperation }) &&
            ReadsOwnStaticStorage(invocation))
        { return false; }
        return invocation.TargetMethod is { MethodKind: MethodKind.Ordinary, IsAsync: false, RefKind: RefKind.None } &&
            IsEmittedInvocation(invocation) &&
            (invocation.Instance == null || IsEntryInput(invocation.Instance)) &&
            invocation.Arguments.All(argument => argument.Parameter?.RefKind == RefKind.None &&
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

    private static IOperation UnwrapConversion(IOperation operation)
    {
        while (operation is IConversionOperation { OperatorMethod: null } conversion)
        { operation = conversion.Operand; }
        return operation;
    }
}
