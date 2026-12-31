namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private const int MaximumFormattedIntegerLength = 64;

    private TotalBodyValue LowerInterpolatedString(IInterpolatedStringOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        if (operation.ConstantValue is { HasValue: true, Value: string text })
        {
            return operation.Type?.SpecialType == SpecialType.System_String && Utf16WellFormedness.IsWellFormed(text)
                ? Capture(operation, new(_factory.String(text), block, FrontendSubsetClassification.Exact))
                : Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind);
        }
        var parts = CSharpOperationSemantics.InterpolationParts(operation);
        if (parts.IsDefault)
        { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
        if (CSharpOperationSemantics.StringOnlyInterpolationOperands(operation) is { IsDefault: false })
        {
            var spliced = CSharpOperationSemantics.IsConcatenationOperand(operation.Syntax) || IsSplicedHole(operation);
            var leaves = ImmutableArray.CreateBuilder<IOperation>();
            var handled = CollectSplicedOperands(operation, depth, leaves);
            var joinedPrefix = operation.Parent is IFlowCaptureOperation capture && _joinedHandlers?.ContainsKey(capture.Id) == true;
            handled |= joinedPrefix;
            var deferred = operation.Parent is IFlowCaptureOperation && (joinedPrefix || spliced && !handled);
            return ConcatenateLeaves(operation, leaves.ToImmutable(), block, depth, deferred, handled);
        }
        return LowerFormattedInterpolation(operation, parts, block, depth);
    }

    private static bool HasSourceHandler(Compilation? compilation)
    {
        return compilation?.GetTypeByMetadataName("System.Runtime.CompilerServices.DefaultInterpolatedStringHandler")
            is { DeclaringSyntaxReferences.IsEmpty: false };
    }

    private bool LacksInterpolationHandler(IInterpolatedStringOperation operation)
    {
        return (_context.Compilation ?? operation.SemanticModel?.Compilation) is Microsoft.CodeAnalysis.CSharp.CSharpCompilation compilation &&
            compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.DefaultInterpolatedStringHandler") == null &&
            !operation.Syntax.DescendantNodes().Any(static node => node is Microsoft.CodeAnalysis.CSharp.Syntax.AwaitExpressionSyntax);
    }

    private static bool HasHoistedValue(IOperation operation)
    {
        return operation.DescendantsAndSelf().Any(static part => part is IFlowCaptureReferenceOperation);
    }

    private TotalBodyValue LowerFormattedInterpolation(IInterpolatedStringOperation operation, ImmutableArray<InterpolationPart> parts,
        IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.RequireInitialized(parts.IsDefault, nameof(parts), "Array must be initialized.");
        var calls = false;
        for (var index = 0; index < parts.Length; index++)
        { calls |= IsFormattingPart(operation, parts, index); }
        if (calls && !AllowOpaqueCalls && !ShadowCallSkeleton)
        { return Approximate(operation, block, FrontendAbstention.UnsupportedInvocationShape); }
        var compilation = _context.Compilation ?? operation.SemanticModel?.Compilation;
        if (HasSourceHandler(compilation))
        { return Approximate(operation, block, FrontendAbstention.UnsupportedInvocationShape); }
        var lastHoisted = LastHoistedPart(operation);
        var appended = NeedsAppendAtCapture(operation, parts, lastHoisted);
        IrTerm?[]? arguments = null;
        if (LacksInterpolationHandler(operation))
        {
            // Composite formatting evaluates arguments (including boxing) before
            // formatting any of them. Freeze each value before evaluating the next.
            arguments = new IrTerm?[parts.Length];
            for (var index = 0; index < parts.Length; index++)
            {
                if (operation.Parts[index] is not IInterpolationOperation hole)
                { continue; }
                var expression = CSharpOperationSemantics.InterpolationValue(hole);
                var value = LowerBodyValue(expression, block, depth + 1);
                if (!value.Classification.IsExact)
                { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
                arguments[index] = Pin(expression, value).Value;
                block = value.Continuation;
                if (!IsAppended(hole))
                { BoxCompositeArgument(expression, block); }
            }
            appended = false;
        }
        if (appended && !operation.Parts.Take(lastHoisted).OfType<IInterpolationOperation>().All(IsAppended))
        { return Approximate(operation, block, FrontendAbstention.UnsupportedControlFlow); }
        var text = new InterpolatedText();
        for (var index = 0; index < parts.Length; index++)
        {
            Spend?.Invoke();
            if (parts[index] == InterpolationPart.Text)
            {
                AppendText(text, operation.Parts[index]);
                continue;
            }
            var hole = (IInterpolationOperation)operation.Parts[index];
            if (!appended || index > lastHoisted)
            { block = CheckPrefix(hole, text, block); }
            var value = AppendHole(text, hole, parts[index], block, depth, !appended || index >= lastHoisted, arguments?[index]);
            if (!value.Classification.IsExact)
            { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
            block = value.Continuation;
        }
        if (text.Unbounded || text.Reserved > MaximumStringLength)
        { block = MayFault(operation, _factory.Boolean(true), "interpolation:beyond-maximum-length", block); }
        else if (text.Lengths.Count != 0)
        {
            block = ExceedsMaximumStringLength(operation, text.Lengths.ToImmutable(), block, (int)text.Reserved,
                "interpolation:beyond-maximum-length");
        }
        var site = _context.Site(operation);
        if (text.Nonempty)
        { _builder!.Allocate(block, site, _factory.StringType); }
        var formatted = _context.Temporary(_factory.StringType);
        _builder!.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, formatted);
        var result = _factory.Variable(formatted);
        return Capture(operation, new(_factory.Conditional(
            _factory.Binary(IrBinaryOperator.Equal, result, _factory.Null(_factory.StringType)), _factory.String(""), result),
            block, FrontendSubsetClassification.Exact));
    }

    private void BoxCompositeArgument(IOperation expression, IrBlockId block)
    {
        if (expression.Type is not { IsReferenceType: false } type)
        { return; }
        if (type.IsValueType && CompilerIdentityBridge.GetNullableUnderlyingType(type) == null)
        { _builder!.Allocate(block, _context.Site(expression), _factory.ObjectType); }
        else
        { _ = MayAllocate(expression, type, block, "boxing"); }
    }

    private sealed class InterpolatedText
    {
        internal long Reserved;
        internal IrTerm? Remaining;
        internal bool Nonempty;
        internal bool Unbounded;
        internal ImmutableArray<IrTerm>.Builder Lengths { get; } = ImmutableArray.CreateBuilder<IrTerm>();
    }

    private static void AppendText(InterpolatedText text, IInterpolatedStringContentOperation part)
    {
        var literal = (string)((IInterpolatedStringTextOperation)part).Text.ConstantValue.Value!;
        text.Reserved += literal.Length;
        text.Nonempty |= literal.Length != 0;
    }

    private IrBlockId CheckPrefix(IOperation hole, InterpolatedText text, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (text.Unbounded || text.Reserved > MaximumStringLength)
        { return MayFault(hole, _factory.Boolean(true), "interpolation:prefix", block); }
        return text.Remaining == null ? block : MayFault(hole, _factory.Binary(IrBinaryOperator.GreaterThan,
            _factory.Integer((int)text.Reserved), text.Remaining), "interpolation:prefix", block);
    }

    private TotalBodyValue AppendHole(InterpolatedText text, IInterpolationOperation hole, InterpolationPart kind,
        IrBlockId block, int depth, bool format, IrTerm? argument = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var compilation = _context.Compilation ?? hole.SemanticModel?.Compilation;
        var shaped = CSharpOperationSemantics.IsShapedHole(hole);
        IMethodSymbol? method = null;
        if (kind is InterpolationPart.Integer or InterpolationPart.OptionalFormatted or InterpolationPart.CharSpan ||
            shaped && kind is InterpolationPart.Character or InterpolationPart.Boolean)
        { method = ParameterlessToString(hole.Expression.Type!); }
        else if (kind == InterpolationPart.Formatted)
        { method = FormattedToString(hole.Expression.Type!, compilation); }
        else if (kind is InterpolationPart.Reference or InterpolationPart.Value || shaped && kind == InterpolationPart.String)
        { method = compilation == null ? null : ParameterlessToString(compilation.GetSpecialType(SpecialType.System_Object)); }
        var value = argument == null ? LowerBodyValue(CSharpOperationSemantics.InterpolationValue(hole), block, depth + 1)
            : new TotalBodyValue(argument, block, FrontendSubsetClassification.Exact);
        var missing = method == null && (IsFormatting(kind) || shaped);
        if (missing || !value.Classification.IsExact)
        {
            return new(value.Value, value.Continuation, FrontendSubsetClassification.Abstain(
                missing ? FrontendAbstention.UnsupportedInvocationShape : value.Classification.Abstention));
        }
        block = value.Continuation;
        var effects = IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.ReadsAmbient | IrOpaqueCallEffects.Allocates;
        switch (kind)
        {
            case InterpolationPart.String:
                if (shaped)
                {
                    text.Unbounded = true;
                    effects = IrOpaqueCallEffects.Allocates;
                }
                else
                {
                    text.Lengths.Add(value.Value);
                    text.Remaining = _factory.Binary(IrBinaryOperator.Subtract,
                        text.Remaining ?? _factory.Integer(MaximumStringLength), _factory.Length(value.Value));
                }
                break;
            case InterpolationPart.Character:
                text.Nonempty = true;
                if (shaped)
                { text.Unbounded = true; }
                else
                { text.Reserved += 1; }
                break;
            case InterpolationPart.Boolean:
                if (shaped)
                { text.Unbounded = true; }
                else
                {
                    text.Reserved += 5;
                    text.Nonempty = true;
                }
                break;
            case InterpolationPart.CharSpan:
                text.Unbounded = true;
                effects = IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.Allocates;
                break;
            case InterpolationPart.Integer:
                text.Reserved += MaximumFormattedIntegerLength;
                text.Nonempty |= !shaped;
                text.Unbounded |= shaped;
                break;
            case InterpolationPart.Formatted:
                text.Unbounded = true;
                text.Nonempty |= !shaped;
                break;
            case InterpolationPart.OptionalFormatted:
                text.Unbounded = true;
                break;
            default:
                text.Unbounded = true;
                effects = IrOpaqueCallEffects.All;
                break;
        }
        if (format && method != null)
        { block = FormatHole(hole, method, value.Value, block, effects); }
        return new(value.Value, block, FrontendSubsetClassification.Exact);
    }

    private Dictionary<CaptureId, (IInterpolatedStringOperation Operation, ImmutableArray<InterpolationPart> Parts, int Index)>? _capturedHoles;
    private HashSet<CaptureId>? _appendedHoles;
    private Dictionary<CaptureId, IInterpolatedStringOperation>? _joinedHandlers;

    // Roslyn can emit one handler across two interpolations but leave a capture
    // between them in the CFG. Require a unique definition and consumer so we can
    // carry the first operand's frozen pieces across the second operand's branch.
    private void PlanJoinedHandlers(IOperation[] operations, Dictionary<CaptureId, int> reads)
    {
        _joinedHandlers = null;
        var definitions = operations.OfType<IFlowCaptureOperation>().ToLookup(static capture => capture.Id);
        foreach (var join in operations.OfType<IBinaryOperation>())
        {
            if (join is not { LeftOperand: IFlowCaptureReferenceOperation first, RightOperand: IInterpolatedStringOperation second } ||
                !CSharpOperationSemantics.IsEmittedConcatenation(join) || reads[first.Id] != 1 ||
                definitions[first.Id].Count() != 1 || definitions[first.Id].Single().Value is not { } prefix ||
                prefix.Syntax.Parent != join.Syntax || second.Syntax.Parent != join.Syntax ||
                !(CSharpOperationSemantics.IsLeftmostConcatenationOperand(join.Syntax) || IsGroupedHandler(join)) ||
                !IsHandler(second) || LastHoistedPart(second) < 0)
            { continue; }
            var prefixParts = JoinedInterpolationParts(prefix);
            if (prefixParts == 0 || prefixParts <= 4 && second.Parts.Length <= 4)
            { continue; }
            (_joinedHandlers ??= [])[first.Id] = second;
        }

        int JoinedInterpolationParts(IOperation value)
        {
            if (value is IInterpolatedStringOperation single)
            { return IsHandler(single) ? single.Parts.Length : 0; }
            if (value is IBinaryOperation binary && CSharpOperationSemantics.IsEmittedConcatenation(binary) &&
                binary.LeftOperand.Syntax.Parent == binary.Syntax && binary.RightOperand.Syntax.Parent == binary.Syntax)
            {
                var leftParts = JoinedInterpolationParts(binary.LeftOperand);
                var rightParts = JoinedInterpolationParts(binary.RightOperand);
                return leftParts > 0 && rightParts > 0 ? leftParts + rightParts : 0;
            }
            return 0;
        }

        bool IsHandler(IInterpolatedStringOperation value)
        {
            return !value.ConstantValue.HasValue &&
                CSharpOperationSemantics.StringOnlyInterpolationOperands(value) is { IsDefault: false } operands &&
                !operands.Any(static item => CSharpOperationSemantics.IsSplicedConcatenation(item) ||
                    CSharpOperationSemantics.IdentityCastConcatenation(item) != null) && !LacksInterpolationHandler(value) &&
                !value.Syntax.DescendantNodes().Any(static node => node is Microsoft.CodeAnalysis.CSharp.Syntax.AwaitExpressionSyntax);
        }
    }

    private IFlowCaptureReferenceOperation? JoinedPrefix(IInterpolatedStringOperation operation)
    {
        return operation.Parent is IBinaryOperation { LeftOperand: IFlowCaptureReferenceOperation first } &&
            _joinedHandlers?.TryGetValue(first.Id, out var joined) == true && joined == operation ? first : null;
    }

    // A non-interpolated left operand ends Roslyn's handler chain. The handler
    // on the right has its own length checks and finishes before the outer Concat.
    private bool IsIndependentHandler(IOperation operation)
    {
        if (operation is IBinaryOperation { RightOperand: IInterpolatedStringOperation joined } group)
        { return JoinedPrefix(joined) != null && IsGroupedHandler(group); }
        return operation is IInterpolatedStringOperation { Parts.Length: > 4 } interpolation &&
            operation.Parent is IBinaryOperation { LeftOperand: IFlowCaptureReferenceOperation first } binary &&
            binary.RightOperand == operation && CSharpOperationSemantics.IsStringConcatenation(binary) &&
            !IsInterpolationChain(first.Syntax) && !LacksInterpolationHandler(interpolation) &&
            CSharpOperationSemantics.StringOnlyInterpolationOperands(interpolation) is { IsDefault: false };
    }

    private static bool IsGroupedHandler(IBinaryOperation group)
    {
        return group.Syntax.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax &&
            group.Parent is IBinaryOperation outer && outer.RightOperand == group &&
            CSharpOperationSemantics.IsStringConcatenation(outer) && !IsInterpolationChain(outer.LeftOperand.Syntax);
    }

    private static bool IsInterpolationChain(SyntaxNode syntax, int depth = 0)
    {
        while (syntax is Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax parenthesized)
        { syntax = parenthesized.Expression; }
        return depth >= 256 || syntax is Microsoft.CodeAnalysis.CSharp.Syntax.InterpolatedStringExpressionSyntax ||
            syntax is Microsoft.CodeAnalysis.CSharp.Syntax.BinaryExpressionSyntax binary &&
            binary.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.AddExpression) &&
            IsInterpolationChain(binary.Left, depth + 1) && IsInterpolationChain(binary.Right, depth + 1);
    }

    private static int LastHoistedPart(IInterpolatedStringOperation operation)
    {
        var last = -1;
        for (var index = 0; index < operation.Parts.Length; index++)
        {
            if (operation.Parts[index] is IInterpolationOperation hole && HasHoistedValue(hole.Expression))
            { last = index; }
        }
        return last;
    }

    private static bool NeedsAppendAtCapture(IInterpolatedStringOperation operation, ImmutableArray<InterpolationPart> parts, int lastHoisted)
    {
        for (var index = 0; index < lastHoisted; index++)
        {
            if (IsFormattingPart(operation, parts, index) || parts[index] == InterpolationPart.String && lastHoisted > 1)
            { return true; }
        }
        return false;
    }

    private bool IsAppended(IInterpolationOperation hole)
    {
        return hole.Expression is IFlowCaptureReferenceOperation reference && _appendedHoles?.Contains(reference.Id) == true;
    }

    // Handler-backed string holes can cross a branch when the CFG captures the
    // preceding holes individually. A spliced operand may have different prefix
    // boundaries, so leave its checks with the enclosing concatenation.
    private bool CanPlanStringPrefix(IInterpolatedStringOperation operation, int lastHoisted)
    {
        // The first interpolation can contain its own branches. It has no
        // incoming prefix, while the right side inherits the handler even if
        // its part count alone would normally select a short concatenation.
        var first = operation.Parent is IFlowCaptureOperation capture && _joinedHandlers?.ContainsKey(capture.Id) == true;
        return (JoinedPrefix(operation) != null || operation.Parts.Length > 4 && lastHoisted >= 2 &&
                (first || IsIndependentHandler(operation) || CSharpOperationSemantics.IsLeftmostConcatenationOperand(operation.Syntax))) &&
            operation.Parts.Take(lastHoisted).OfType<IInterpolationOperation>()
                .All(static hole => hole.Expression is IFlowCaptureReferenceOperation);
    }

    internal void PlanCapturedHoles(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        _capturedHoles = null;
        _appendedHoles = null;
        if (_context.Compilation is not Microsoft.CodeAnalysis.CSharp.CSharpCompilation ||
            !graph.OriginalOperation.Syntax.DescendantNodesAndSelf().Any(static node =>
                node is Microsoft.CodeAnalysis.CSharp.Syntax.InterpolatedStringExpressionSyntax))
        { return; }
        var operations = graph.Blocks.SelectMany(static block => block.BranchValue == null
            ? block.Operations : block.Operations.Add(block.BranchValue)).SelectMany(static operation => operation.DescendantsAndSelf()).ToArray();
        var reads = operations.OfType<IFlowCaptureReferenceOperation>().GroupBy(static reference => reference.Id)
            .ToDictionary(static group => group.Key, static group => group.Count());
        PlanJoinedHandlers(operations, reads);
        foreach (var operation in operations.OfType<IInterpolatedStringOperation>())
        {
            var parts = CSharpOperationSemantics.InterpolationParts(operation);
            var lastHoisted = LastHoistedPart(operation);
            if (parts.IsDefault || lastHoisted < 1 ||
                operation.Syntax.DescendantNodes().Any(static node => node is Microsoft.CodeAnalysis.CSharp.Syntax.AwaitExpressionSyntax))
            { continue; }
            var strings = !CSharpOperationSemantics.StringOnlyInterpolationOperands(operation).IsDefault;
            // Even bool and char holes, which need no formatting call, are boxed
            // before the next operand on targets that use composite formatting.
            if (LacksInterpolationHandler(operation) ? strings :
                strings ? !CanPlanStringPrefix(operation, lastHoisted) : !NeedsAppendAtCapture(operation, parts, lastHoisted))
            { continue; }
            for (var index = 0; index < lastHoisted; index++)
            {
                if (operation.Parts[index] is IInterpolationOperation { Expression: IFlowCaptureReferenceOperation reference } &&
                    reads[reference.Id] == 1)
                { (_capturedHoles ??= [])[reference.Id] = (operation, parts, index); }
            }
        }
    }

    internal IrBlockId AppendCapturedHole(CaptureId capture,
        IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (_capturedHoles == null || !_capturedHoles.TryGetValue(capture, out var planned) ||
            HasSourceHandler(_context.Compilation))
        { return block; }
        var (operation, parts, last) = planned;
        if (LacksInterpolationHandler(operation))
        {
            // Roslyn has already evaluated this argument before the later branch.
            // Its boxing belongs at the capture, while formatting belongs at the join.
            BoxCompositeArgument(((IInterpolationOperation)operation.Parts[last]).Expression, block);
            (_appendedHoles ??= []).Add(capture);
            return block;
        }
        if (!AllowOpaqueCalls && !ShadowCallSkeleton && CSharpOperationSemantics.StringOnlyInterpolationOperands(operation).IsDefault)
        { return block; }
        var text = new InterpolatedText();
        if (JoinedPrefix(operation) is { } prefix)
        {
            var frozen = _context.ConcatenationOperands(prefix.Id);
            if (frozen.IsDefault)
            { return block; }
            foreach (var part in frozen)
            {
                text.Remaining = _factory.Binary(IrBinaryOperator.Subtract,
                    text.Remaining ?? _factory.Integer(MaximumStringLength), _factory.Length(part));
            }
        }
        for (var index = 0; index <= last; index++)
        {
            Spend?.Invoke();
            if (parts[index] == InterpolationPart.Text)
            {
                AppendText(text, operation.Parts[index]);
                continue;
            }
            block = AppendHole(text, (IInterpolationOperation)operation.Parts[index], parts[index], block, 0, index == last).Continuation;
        }
        var next = last + 1;
        for (; parts[next] == InterpolationPart.Text; next++)
        { AppendText(text, operation.Parts[next]); }
        (_appendedHoles ??= []).Add(capture);
        return CheckPrefix(operation.Parts[next], text, block);
    }

    private static bool IsFormatting(InterpolationPart part)
    {
        return part is InterpolationPart.Integer or InterpolationPart.Formatted or InterpolationPart.OptionalFormatted or
            InterpolationPart.CharSpan or InterpolationPart.Reference or InterpolationPart.Value;
    }

    private static bool IsFormattingPart(IInterpolatedStringOperation operation, ImmutableArray<InterpolationPart> parts, int index)
    {
        return IsFormatting(parts[index]) || CSharpOperationSemantics.IsShapedHole(operation.Parts[index]);
    }

    private IrBlockId FormatHole(IInterpolationOperation hole, IMethodSymbol format, IrTerm value, IrBlockId block,
        IrOpaqueCallEffects effects)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (ShadowCallSkeleton)
        { return block; }
        return EmitOpaqueCall(hole, format, [value], block, null, effects).Continuation;
    }

    private static IMethodSymbol? FormattedToString(ITypeSymbol type, Compilation? compilation)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        if (type.TypeKind != TypeKind.Enum)
        { return ParameterlessToString(type); }
        return compilation == null ? null : ParameterlessToString(compilation.GetSpecialType(SpecialType.System_Enum));
    }

    private static IMethodSymbol? ParameterlessToString(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return type.GetMembers().OfType<IMethodSymbol>()
            .FirstOrDefault(static method => method.Parameters.IsEmpty && !method.IsStatic && !method.IsGenericMethod &&
                method.ReturnType.SpecialType == SpecialType.System_String && OverridesObjectToString(method));

        // Structural identity of the parameterless formatting method: its
        // override chain must terminate at the parameterless string-returning
        // instance method declared on System.Object (ToString; the only such
        // method on Object, dotnet/runtime f9324eef: System/Object.cs:39). A
        // merely hiding member does not qualify: the interpolated-string
        // handler dispatches virtually through Object.ToString
        // (System/Runtime/CompilerServices/DefaultInterpolatedStringHandler.cs:295).
        static bool OverridesObjectToString(IMethodSymbol method)
        {
            var current = method;
            while (current.OverriddenMethod is { } overridden)
            { current = overridden; }
            return current.ContainingType?.SpecialType == SpecialType.System_Object;
        }
    }
}
