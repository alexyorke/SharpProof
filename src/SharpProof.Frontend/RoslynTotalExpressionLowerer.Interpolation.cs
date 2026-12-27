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
        var objectFormat = compilation == null ? null : ParameterlessToString(compilation.GetSpecialType(SpecialType.System_Object));
        var lengths = ImmutableArray.CreateBuilder<IrTerm>();
        // Characters the text and the bounded holes contribute at most.
        // A hole with control flow makes the control-flow graph evaluate the
        // holes into captures before this operation, while the handler formats
        // each hole before it evaluates the next. A formatting effect would
        // then be placed after a later hole that may already have thrown.
        var lastHoisted = -1;
        for (var index = 0; index < parts.Length; index++)
        {
            if (operation.Parts[index] is IInterpolationOperation hole && HasHoistedValue(hole.Expression))
            { lastHoisted = index; }
        }
        for (var index = 0; index < lastHoisted; index++)
        {
            // Appending a string after any prefix can exceed the runtime
            // length limit, before a later hoisted expression runs.
            if (IsFormattingPart(operation, parts, index) || parts[index] == InterpolationPart.String && lastHoisted > 1)
            { return Approximate(operation, block, FrontendAbstention.UnsupportedControlFlow); }
        }
        long reserved = 0;
        IrTerm? remaining = null;
        var nonempty = false;
        var unbounded = false;
        for (var index = 0; index < parts.Length; index++)
        {
            Spend?.Invoke();
            var kind = parts[index];
            if (kind == InterpolationPart.Text)
            {
                var text = (string)((IInterpolatedStringTextOperation)operation.Parts[index]).Text.ConstantValue.Value!;
                reserved += text.Length;
                nonempty |= text.Length != 0;
                continue;
            }
            var hole = (IInterpolationOperation)operation.Parts[index];
            // The handler appends each prefix before evaluating the next hole.
            // A later expression that always throws cannot hide a formatting
            // fault or an oversized prefix. Keep the running length in the IR.
            if (unbounded || reserved > MaximumStringLength)
            { block = MayFault(hole, _factory.Boolean(true), "interpolation:prefix", block); }
            else if (remaining != null)
            {
                block = MayFault(hole, _factory.Binary(IrBinaryOperator.GreaterThan,
                    _factory.Integer((int)reserved), remaining), "interpolation:prefix", block);
            }
            var shaped = hole.Alignment != null || hole.FormatString != null;
            IMethodSymbol? format = null;
            if (kind is InterpolationPart.Integer or InterpolationPart.OptionalFormatted or InterpolationPart.CharSpan ||
                shaped && kind is InterpolationPart.Character or InterpolationPart.Boolean)
            { format = ParameterlessToString(hole.Expression.Type!); }
            else if (kind == InterpolationPart.Formatted)
            { format = FormattedToString(hole.Expression.Type!, compilation); }
            else if (kind is InterpolationPart.Reference or InterpolationPart.Value || shaped && kind == InterpolationPart.String)
            { format = objectFormat; }
            var value = LowerBodyValue(CSharpOperationSemantics.InterpolationValue(hole), block, depth + 1);
            // A formatting hole with no method to call is refused like its value.
            var missing = format == null && (IsFormatting(kind) || shaped);
            if (missing || !value.Classification.IsExact)
            { return Approximate(operation, value.Continuation, missing ? FrontendAbstention.UnsupportedInvocationShape : value.Classification.Abstention); }
            block = value.Continuation;
            switch (kind)
            {
                case InterpolationPart.String:
                    if (shaped)
                    {
                        unbounded = true;
                        block = FormatHole(hole, format!, value.Value, block, IrOpaqueCallEffects.Allocates);
                    }
                    else
                    {
                        lengths.Add(value.Value);
                        remaining = _factory.Binary(IrBinaryOperator.Subtract,
                            remaining ?? _factory.Integer(MaximumStringLength), _factory.Length(value.Value));
                    }
                    break;
                case InterpolationPart.Character:
                    nonempty = true;
                    if (shaped)
                    {
                        unbounded = true;
                        block = FormatHole(hole, format!, value.Value, block,
                            IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.ReadsAmbient | IrOpaqueCallEffects.Allocates);
                    }
                    else
                    { reserved += 1; }
                    break;
                case InterpolationPart.Boolean:
                    if (shaped)
                    {
                        unbounded = true;
                        block = FormatHole(hole, format!, value.Value, block,
                            IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.ReadsAmbient | IrOpaqueCallEffects.Allocates);
                    }
                    else
                    {
                        reserved += 5;
                        nonempty = true;
                    }
                    break;
                case InterpolationPart.CharSpan:
                    unbounded = true;
                    block = FormatHole(hole, format!, value.Value, block,
                        IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.Allocates);
                    break;
                case InterpolationPart.Integer:
                    reserved += MaximumFormattedIntegerLength;
                    // A custom format can give no text, and may pad or lengthen it.
                    nonempty |= !shaped;
                    unbounded |= shaped;
                    block = FormatHole(hole, format!, value.Value, block,
                        IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.ReadsAmbient | IrOpaqueCallEffects.Allocates);
                    break;
                case InterpolationPart.Formatted:
                    // The formatted text is never empty without a format clause, and its
                    // length is not bounded here: a longer result faults as a
                    // maximum-length approximation.
                    unbounded = true;
                    nonempty |= !shaped;
                    block = FormatHole(hole, format!, value.Value, block,
                        IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.ReadsAmbient | IrOpaqueCallEffects.Allocates);
                    break;
                case InterpolationPart.OptionalFormatted:
                    // A nullable without a value formats as no text.
                    unbounded = true;
                    block = FormatHole(hole, format!, value.Value, block,
                        IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.ReadsAmbient | IrOpaqueCallEffects.Allocates);
                    break;
                default:
                    unbounded = true;
                    block = FormatHole(hole, format!, value.Value, block, IrOpaqueCallEffects.All);
                    break;
            }
        }
        // A result longer than the runtime's maximum string length throws
        // OutOfMemoryException, as String.Concat does. A format clause the
        // hole's type rejects throws FormatException, which is not told apart
        // here from that fault.
        if (unbounded || reserved > MaximumStringLength)
        { block = MayFault(operation, _factory.Boolean(true), "interpolation:beyond-maximum-length", block); }
        else if (lengths.Count != 0)
        {
            block = ExceedsMaximumStringLength(operation, lengths.ToImmutable(), block, (int)reserved,
                "interpolation:beyond-maximum-length");
        }
        var site = _context.Site(operation);
        // A result that always has a character is a new string. Otherwise a
        // reference hole's unknown call already may allocate.
        if (nonempty)
        { _builder!.Allocate(block, site, _factory.StringType); }
        var formatted = _context.Temporary(_factory.StringType);
        _builder!.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, formatted);
        var result = _factory.Variable(formatted);
        return Capture(operation, new(_factory.Conditional(
            _factory.Binary(IrBinaryOperator.Equal, result, _factory.Null(_factory.StringType)), _factory.String(""), result),
            block, FrontendSubsetClassification.Exact));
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
