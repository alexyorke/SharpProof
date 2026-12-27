namespace SharpProof.Frontend;

// An interpolated string converted to string. When every hole is a string
// with no alignment or format, the compiler emits String.Concat over the
// parts, exactly as for a `+` chain, so the value is the concatenation. Other
// admitted holes (char, bool, built-in integers, references) are formatted by
// DefaultInterpolatedStringHandler, or String.Format on older frameworks, and
// the result is a fresh string whose content is not modeled:
//   - char and bool format without culture or user code ("True"/"False");
//   - an integer formats through the ambient culture: a call that reads
//     ambient state and, by the culture assumption, runs no user code, cannot
//     throw and yields at most MaximumFormattedIntegerLength characters;
//   - an enum, a floating-point or decimal value, or a Guid, DateTime,
//     DateTimeOffset or TimeSpan formats through its parameterless ToString:
//     framework code, with the ambient culture read for the numeric and date
//     types. The text's length is not bounded, so a longer result faults;
//   - a nullable of one of those formats as its value does, or as an empty
//     text when it has none;
//   - a reference calls the value's ToString (or IFormattable.ToString), which
//     is user code: an unknown call;
//   - a struct or a type-parameter value is boxed, so the same unknown call runs
//     on a copy: it can run any code, and changes nothing the caller holds;
//   - an alignment pads the text and a format clause may be rejected with a
//     FormatException, and a custom format may give an empty text, so a hole
//     with either has no known length or content, and a fault is possible.
// The handler's ArrayPool<char>.Shared buffer is not modeled state: every
// renter must already treat a rented array's contents and identity as
// unspecified.
// A string-only interpolation is also spliced by the compiler into an enclosing
// `+` chain, so its operands join that chain's concatenation (see
// CollectSplicedOperands). A formatted interpolation is not spliced, so it
// lowers as a standalone operand wherever it appears.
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
        // A string-only interpolation is String.Concat over its operands, and the
        // compiler splices it, with its holes, into an enclosing `+` chain. The
        // chain lowers such an operand through CollectSplicedOperands, so reaching
        // it here as a `+` operand means the splice did not happen: refuse.
        if (CSharpOperationSemantics.StringOnlyInterpolationOperands(operation) is { IsDefault: false })
        {
            var spliced = CSharpOperationSemantics.IsConcatenationOperand(operation.Syntax) || IsSplicedHole(operation);
            var leaves = ImmutableArray.CreateBuilder<IOperation>();
            var handled = CollectSplicedOperands(operation, depth, leaves);
            var deferred = operation.Parent is IFlowCaptureOperation && spliced;
            return ConcatenateLeaves(operation, leaves.ToImmutable(), block, depth, deferred, handled);
        }
        // A formatted interpolation is a standalone string even as a `+` operand:
        // the compiler does not splice it, so it lowers as any other operand.
        return LowerFormattedInterpolation(operation, parts, block, depth);
    }

    private static bool HasSourceHandler(Compilation? compilation)
    {
        return compilation?.GetTypeByMetadataName("System.Runtime.CompilerServices.DefaultInterpolatedStringHandler")
            is { DeclaringSyntaxReferences.IsEmpty: false };
    }

    // An index or argument inside an otherwise ordinary hole can have its
    // own control flow. The CFG can hoist just that subexpression.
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
        // A hole with control flow makes the control-flow graph evaluate the
        // holes into captures before this operation, while the handler formats
        // each hole before it evaluates the next. An earlier hole that formats
        // was therefore appended where its capture was assigned (see
        // AppendCapturedHole); otherwise its effect would be placed after a
        // later hole that may already have thrown.
        var lastHoisted = LastHoistedPart(operation);
        var appended = NeedsAppendAtCapture(operation, parts, lastHoisted);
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
            // A hole up to the last hoisted one had its prefix checked when
            // the hole before it was appended.
            if (!appended || index > lastHoisted)
            { block = CheckPrefix(hole, text, block); }
            var value = AppendHole(text, hole, parts[index], block, depth, !appended || index >= lastHoisted);
            if (!value.Classification.IsExact)
            { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
            block = value.Continuation;
        }
        // A result longer than the runtime's maximum string length throws
        // OutOfMemoryException, as String.Concat does. A format clause the
        // hole's type rejects throws FormatException, which is not told apart
        // here from that fault.
        if (text.Unbounded || text.Reserved > MaximumStringLength)
        { block = MayFault(operation, _factory.Boolean(true), "interpolation:beyond-maximum-length", block); }
        else if (text.Lengths.Count != 0)
        {
            block = ExceedsMaximumStringLength(operation, text.Lengths.ToImmutable(), block, (int)text.Reserved,
                "interpolation:beyond-maximum-length");
        }
        var site = _context.Site(operation);
        // A result that always has a character is a new string. Otherwise a
        // reference hole's unknown call already may allocate.
        if (text.Nonempty)
        { _builder!.Allocate(block, site, _factory.StringType); }
        var formatted = _context.Temporary(_factory.StringType);
        _builder!.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, formatted);
        var result = _factory.Variable(formatted);
        return Capture(operation, new(_factory.Conditional(
            _factory.Binary(IrBinaryOperator.Equal, result, _factory.Null(_factory.StringType)), _factory.String(""), result),
            block, FrontendSubsetClassification.Exact));
    }

    // The running text of one interpolation as its parts are appended.
    private sealed class InterpolatedText
    {
        // Characters the text and the bounded holes contribute at most.
        internal long Reserved;
        // The maximum length less the unshaped string holes.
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

    // The handler appends each prefix before evaluating the next hole. A later
    // expression that always throws cannot hide a formatting fault or an
    // oversized prefix. Keep the running length in the IR.
    private IrBlockId CheckPrefix(IOperation hole, InterpolatedText text, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (text.Unbounded || text.Reserved > MaximumStringLength)
        { return MayFault(hole, _factory.Boolean(true), "interpolation:prefix", block); }
        return text.Remaining == null ? block : MayFault(hole, _factory.Binary(IrBinaryOperator.GreaterThan,
            _factory.Integer((int)text.Reserved), text.Remaining), "interpolation:prefix", block);
    }

    // Evaluates one hole and appends it. Without `format`, the hole was already
    // formatted where its capture was assigned, so only the text is tracked.
    private TotalBodyValue AppendHole(InterpolatedText text, IInterpolationOperation hole, InterpolationPart kind,
        IrBlockId block, int depth, bool format)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var compilation = _context.Compilation ?? hole.SemanticModel?.Compilation;
        var shaped = hole.Alignment != null || hole.FormatString != null;
        IMethodSymbol? method = null;
        if (kind is InterpolationPart.Integer or InterpolationPart.OptionalFormatted or InterpolationPart.CharSpan ||
            shaped && kind is InterpolationPart.Character or InterpolationPart.Boolean)
        { method = ParameterlessToString(hole.Expression.Type!); }
        else if (kind == InterpolationPart.Formatted)
        { method = FormattedToString(hole.Expression.Type!, compilation); }
        else if (kind is InterpolationPart.Reference or InterpolationPart.Value || shaped && kind == InterpolationPart.String)
        { method = compilation == null ? null : ParameterlessToString(compilation.GetSpecialType(SpecialType.System_Object)); }
        var value = LowerBodyValue(CSharpOperationSemantics.InterpolationValue(hole), block, depth + 1);
        // A formatting hole with no method to call is refused like its value.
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
                // A custom format can give no text, and may pad or lengthen it.
                text.Nonempty |= !shaped;
                text.Unbounded |= shaped;
                break;
            case InterpolationPart.Formatted:
                // The formatted text is never empty without a format clause, and its
                // length is not bounded here: a longer result faults as a
                // maximum-length approximation.
                text.Unbounded = true;
                text.Nonempty |= !shaped;
                break;
            case InterpolationPart.OptionalFormatted:
                // A nullable without a value formats as no text.
                text.Unbounded = true;
                break;
            default:
                text.Unbounded = true;
                effects = IrOpaqueCallEffects.All;
                break;
        }
        // An unshaped string, char or bool hole calls nothing.
        if (format && method != null)
        { block = FormatHole(hole, method, value.Value, block, effects); }
        return new(value.Value, block, FrontendSubsetClassification.Exact);
    }

    // The holes to append where their captures are assigned, by capture.
    private Dictionary<CaptureId, (IInterpolatedStringOperation Operation, ImmutableArray<InterpolationPart> Parts, int Index)>? _capturedHoles;
    private HashSet<CaptureId>? _appendedHoles;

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

    // Whether a part before the last hoisted one has an effect that the order
    // of the holes matters for.
    private static bool NeedsAppendAtCapture(IInterpolatedStringOperation operation, ImmutableArray<InterpolationPart> parts, int lastHoisted)
    {
        for (var index = 0; index < lastHoisted; index++)
        {
            // Appending a string after any prefix can exceed the runtime
            // length limit, before a later hoisted expression runs.
            if (IsFormattingPart(operation, parts, index) || parts[index] == InterpolationPart.String && lastHoisted > 1)
            { return true; }
        }
        return false;
    }

    private bool IsAppended(IInterpolationOperation hole)
    {
        return hole.Expression is IFlowCaptureReferenceOperation reference && _appendedHoles?.Contains(reference.Id) == true;
    }

    // Finds the holes that the handler formats before a later hoisted hole
    // runs. Without the handler (an older framework or language version, or an
    // await in a hole) the compiler evaluates every hole first, and this order
    // does not apply: those keep their refusal.
    internal void PlanCapturedHoles(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        _capturedHoles = null;
        _appendedHoles = null;
        if (_context.Compilation is not Microsoft.CodeAnalysis.CSharp.CSharpCompilation
            { LanguageVersion: >= Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp10 } compilation ||
            compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.DefaultInterpolatedStringHandler") == null ||
            !graph.OriginalOperation.Syntax.DescendantNodesAndSelf().Any(static node =>
                node is Microsoft.CodeAnalysis.CSharp.Syntax.InterpolatedStringExpressionSyntax))
        { return; }
        var operations = graph.Blocks.SelectMany(static block => block.BranchValue == null
            ? block.Operations : block.Operations.Add(block.BranchValue)).SelectMany(static operation => operation.DescendantsAndSelf()).ToArray();
        // A hole capture that anything else reads is not only that hole's text.
        var reads = operations.OfType<IFlowCaptureReferenceOperation>().GroupBy(static reference => reference.Id)
            .ToDictionary(static group => group.Key, static group => group.Count());
        foreach (var operation in operations.OfType<IInterpolatedStringOperation>())
        {
            var parts = CSharpOperationSemantics.InterpolationParts(operation);
            var lastHoisted = LastHoistedPart(operation);
            if (parts.IsDefault || CSharpOperationSemantics.StringOnlyInterpolationOperands(operation) is { IsDefault: false } ||
                !NeedsAppendAtCapture(operation, parts, lastHoisted) ||
                operation.Syntax.DescendantNodes().Any(static node => node is Microsoft.CodeAnalysis.CSharp.Syntax.AwaitExpressionSyntax))
            { continue; }
            for (var index = 0; index < lastHoisted; index++)
            {
                if (operation.Parts[index] is IInterpolationOperation { Expression: IFlowCaptureReferenceOperation reference } &&
                    reads[reference.Id] == 1)
                { (_capturedHoles ??= [])[reference.Id] = (operation, parts, index); }
            }
        }
    }

    // Appends a planned hole right after the capture that holds its value, so
    // its formatting precedes the later holes. Then checks the prefix, as
    // before the next hole. A hole that cannot be appended is left out, and the
    // interpolation is refused.
    internal IrBlockId AppendCapturedHole(CaptureId capture /* SPINT001: all values valid - every capture token, including zero, is a valid lookup key */,
        IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (_capturedHoles == null || !_capturedHoles.TryGetValue(capture, out var planned) ||
            !AllowOpaqueCalls && !ShadowCallSkeleton || HasSourceHandler(_context.Compilation))
        { return block; }
        var (operation, parts, last) = planned;
        var text = new InterpolatedText();
        for (var index = 0; index <= last; index++)
        {
            Spend?.Invoke();
            if (parts[index] == InterpolationPart.Text)
            {
                AppendText(text, operation.Parts[index]);
                continue;
            }
            var value = AppendHole(text, (IInterpolationOperation)operation.Parts[index], parts[index], block, 0, index == last);
            block = value.Continuation;
            if (!value.Classification.IsExact)
            { return block; }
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
        return IsFormatting(parts[index]) ||
            operation.Parts[index] is IInterpolationOperation { Alignment: not null } or IInterpolationOperation { FormatString: not null };
    }

    // The formatting call for one hole: an effect site only, since the
    // formatted text is not modeled.
    private IrBlockId FormatHole(IInterpolationOperation hole, IMethodSymbol format, IrTerm value, IrBlockId block,
        IrOpaqueCallEffects effects)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (ShadowCallSkeleton)
        { return block; }
        return EmitOpaqueCall(hole, format, [value], block, null, effects).Continuation;
    }

    // An enum declares no ToString of its own: it formats through System.Enum's.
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
        return type.GetMembers("ToString").OfType<IMethodSymbol>()
            .FirstOrDefault(static method => method.Parameters.IsEmpty && !method.IsStatic && !method.IsGenericMethod);
    }
}
