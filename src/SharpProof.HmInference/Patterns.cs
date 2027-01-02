using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace SharpProof.HmInference;

public static partial class Inference
{
    private sealed partial class Session
    {
        private void Pattern(PatternSyntax syntax, HmType input)
        {
            if (syntax is null)
            { throw new ArgumentNullException(nameof(syntax)); }
            if (input is null)
            { throw new ArgumentNullException(nameof(input)); }
            if (syntax is ParenthesizedPatternSyntax parenthesized)
            { Pattern(parenthesized.Pattern, input); return; }
            if (model.GetOperation(syntax, cancellationToken) is not IPatternOperation operation)
            { throw new InferenceException("Unresolved pattern."); }
            BindPattern(operation, input);
        }

        private void BindPattern(IPatternOperation pattern, HmType input)
        {
            if (pattern is null)
            { throw new ArgumentNullException(nameof(pattern)); }
            if (input is null)
            { throw new ArgumentNullException(nameof(input)); }
            cancellationToken.ThrowIfCancellationRequested();
            var narrowed = pattern is IRecursivePatternOperation { Syntax: RecursivePatternSyntax { Type: not null } } typed
                ? CSharpTypes.Rigid(typed.MatchedType) : PatternNarrowing(pattern.InputType, pattern.NarrowedType, input);
            switch (pattern)
            {
                case IDeclarationPatternOperation declaration:
                    BindPatternSymbol(declaration.DeclaredSymbol, declaration.Syntax is VarPatternSyntax ? input : CSharpTypes.Rigid(declaration.MatchedType!));
                    break;
                case IDiscardPatternOperation or ITypePatternOperation:
                    break;
                case IConstantPatternOperation constant:
                    // Null and object-domain constant patterns are equality tests
                    // valid for any input domain; concrete value domains retain
                    // theirs (numeric promotions and enum constants).
                    if (constant.Value.ConstantValue is { HasValue: true, Value: not null }
                        && constant.InputType is not { SpecialType: SpecialType.System_Object }
                        && constant.InputType.TypeKind is not (TypeKind.Interface or TypeKind.TypeParameter or TypeKind.Dynamic))
                    { UnifyDeconstructionReceiver(CSharpTypes.Rigid(constant.InputType), input); }
                    break;
                case IRelationalPatternOperation:
                    UnifyDeconstructionReceiver(CSharpTypes.Rigid(pattern.InputType), input);
                    break;
                case INegatedPatternOperation negated:
                    BindPattern(negated.Pattern, input);
                    break;
                case IBinaryPatternOperation binary:
                    BindPattern(binary.LeftPattern, input);
                    BindPattern(binary.RightPattern, PatternNarrowing(pattern.InputType, binary.RightPattern.InputType, input));
                    break;
                case IRecursivePatternOperation recursive:
                    if (recursive.DeconstructSymbol is INamedTypeSymbol runtimeTuple && runtimeTuple.ToDisplayString() == "System.Runtime.CompilerServices.ITuple")
                    { UnifyDeconstructionReceiver(CSharpTypes.Rigid(pattern.InputType), input); }
                    BindPatternSymbol(recursive.DeclaredSymbol, narrowed);
                    var elements = PatternDeconstruction(recursive, narrowed);
                    for (var i = 0; i < recursive.DeconstructionSubpatterns.Length; i++)
                    { BindPattern(recursive.DeconstructionSubpatterns[i], elements[i]); }
                    foreach (var property in recursive.PropertySubpatterns)
                    { BindPattern(property.Pattern, PatternMemberValue(property.Member, narrowed, recursive.NarrowedType)); }
                    break;
                case IListPatternOperation list:
                    if (list.InputType.SpecialType == SpecialType.System_String)
                    { UnifyDeconstructionReceiver(new HmType("string"), input); }
                    BindPatternSymbol(list.DeclaredSymbol, narrowed);
                    HmType? element = null;
                    foreach (var child in list.Patterns)
                    {
                        if (child is ISlicePatternOperation)
                        { BindPattern(child, narrowed); continue; }
                        element ??= list.InputType is IArrayTypeSymbol && narrowed.Name.StartsWith("[", StringComparison.Ordinal)
                            ? narrowed.Arguments[0] : list.InputType.SpecialType == SpecialType.System_String ? new HmType("char")
                            : PatternSymbolType(list.IndexerSymbol, narrowed, list.NarrowedType);
                        BindPattern(child, element);
                    }
                    break;
                case ISlicePatternOperation slice:
                    if (slice.Pattern is not null)
                    {
                        var sliced = slice.SliceSymbol is null ? input : PatternSymbolType(slice.SliceSymbol, input, slice.InputType);
                        BindPattern(slice.Pattern, sliced);
                    }
                    break;
                default:
                    throw new InferenceException("Unsupported pattern operation: " + pattern.Kind);
            }
        }

        private static HmType PatternNarrowing(ITypeSymbol original, ITypeSymbol narrowed, HmType input)
        {
            if (original is null)
            { throw new ArgumentNullException(nameof(original)); }
            if (narrowed is null)
            { throw new ArgumentNullException(nameof(narrowed)); }
            if (input is null)
            { throw new ArgumentNullException(nameof(input)); }
            return SymbolEqualityComparer.Default.Equals(original, narrowed) ? ConversionCore(input)
                : original is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } optional
                    && SymbolEqualityComparer.Default.Equals(optional.TypeArguments[0], narrowed) && input.Root.Name == CSharpTypes.NullableValue
                    ? input.Root.Arguments[0] : CSharpTypes.Rigid(narrowed);
        }

        private void BindPatternSymbol(ISymbol? symbol, HmType type)
        {
            if (type is null)
            { throw new ArgumentNullException(nameof(type)); }
            if (symbol is null)
            { return; }
            if (environment.TryGetValue(symbol, out var previous))
            { HmType.Unify(previous, type); }
            else
            { environment.Add(symbol, type); }
        }

        private static Dictionary<ITypeParameterSymbol, HmType> PatternOwnerMapping(INamedTypeSymbol owner, HmType input, ITypeSymbol original)
        {
            if (owner is null)
            { throw new ArgumentNullException(nameof(owner)); }
            if (input is null)
            { throw new ArgumentNullException(nameof(input)); }
            if (original is null)
            { throw new ArgumentNullException(nameof(original)); }
            var mapping = new Dictionary<ITypeParameterSymbol, HmType>(SymbolEqualityComparer.Default);
            var projected = ProjectDeconstructionReceiver(original, input, owner);
            if (projected is null)
            { UnifyDeconstructionReceiver(CSharpTypes.Rigid(original), input); AddNamedArguments(owner, mapping); return mapping; }
            projected = ConversionCore(projected);
            if (!CSharpTypes.MapNamedArguments(owner, projected, mapping))
            { throw new InferenceException("Invalid pattern owner shape."); }
            return mapping;
        }

        private static HmType PatternSymbolType(ISymbol? symbol, HmType input, ITypeSymbol original)
        {
            if (input is null)
            { throw new ArgumentNullException(nameof(input)); }
            if (original is null)
            { throw new ArgumentNullException(nameof(original)); }
            if (symbol is null)
            { throw new InferenceException("Unresolved pattern member."); }
            if (original is INamedTypeSymbol { IsTupleType: true } tuple && symbol is IFieldSymbol tupleField)
            {
                var index = TuplePatternFieldIndex(tuple, tupleField);
                if (index < 0)
                { throw new InferenceException("Unresolved tuple pattern field."); }
                var elements = tuple.TupleElements.Select(_ => HmType.Variable()).ToArray();
                UnifyDeconstructionReceiver(new("Tuple", elements), input);
                return elements[index];
            }
            if (symbol is IPropertySymbol { ContainingType.IsAnonymousType: true } anonymousProperty)
            {
                var shape = ConversionCore(input);
                var properties = anonymousProperty.ContainingType.GetMembers().OfType<IPropertySymbol>().ToArray();
                if (shape.Name != CSharpTypes.AnonymousName(anonymousProperty.ContainingType) || shape.Arguments.Length != properties.Length)
                { throw new InferenceException("Anonymous property shape mismatch."); }
                for (var i = 0; i < properties.Length; i++)
                { if (properties[i].Name == anonymousProperty.Name) { return shape.Arguments[i]; } }
                throw new InferenceException("Unresolved anonymous property.");
            }
            var mapping = PatternOwnerMapping(symbol.ContainingType, input, original);
            return symbol.OriginalDefinition switch
            {
                IPropertySymbol property => CSharpTypes.Rigid(property.Type, mapping),
                IFieldSymbol field => CSharpTypes.Rigid(field.Type, mapping),
                IMethodSymbol method => CSharpTypes.Rigid(method.ReturnType, mapping),
                _ => throw new InferenceException("Unsupported pattern member.")
            };
        }

        private static HmType PatternMemberValue(IOperation operation, HmType input, ITypeSymbol original)
        {
            if (operation is null)
            { throw new ArgumentNullException(nameof(operation)); }
            if (input is null)
            { throw new ArgumentNullException(nameof(input)); }
            if (original is null)
            { throw new ArgumentNullException(nameof(original)); }
            if (operation is IInstanceReferenceOperation)
            { return input; }
            if (operation is not IMemberReferenceOperation member || member.Instance is null)
            { throw new InferenceException("Unsupported property subpattern."); }
            var receiver = PatternMemberValue(member.Instance, input, original);
            return PatternSymbolType(member.Member, receiver, member.Instance.Type ?? original);
        }

        private HmType[] PatternDeconstruction(IRecursivePatternOperation pattern, HmType input)
        {
            if (pattern is null)
            { throw new ArgumentNullException(nameof(pattern)); }
            if (input is null)
            { throw new ArgumentNullException(nameof(input)); }
            if (pattern.DeconstructionSubpatterns.Length == 0)
            { return []; }
            if (pattern.MatchedType is INamedTypeSymbol { IsTupleType: true } && input.Root.Name == "Tuple")
            { return input.Root.Arguments.ToArray(); }
            if (pattern.DeconstructSymbol is INamedTypeSymbol runtimeTuple && runtimeTuple.ToDisplayString() == "System.Runtime.CompilerServices.ITuple")
            {
                return pattern.DeconstructionSubpatterns.Select(child =>
                { if (child is null) { throw new ArgumentNullException(nameof(child)); } return CSharpTypes.Rigid(child.InputType); }).ToArray();
            }
            if (pattern.DeconstructSymbol is not IMethodSymbol method)
            { throw new InferenceException("Unresolved positional pattern deconstructor."); }
            return DeconstructMethodOutputs(method, pattern.MatchedType, input, pattern.DeconstructionSubpatterns.Length);
        }

        private bool PreservesPatternBindings(SyntaxNode before, SyntaxNode after, SemanticModel beforeModel, SemanticModel afterModel, MethodDeclarationSyntax changedMethod, SyntaxTree changedTree)
        {
            if (before is null)
            { throw new ArgumentNullException(nameof(before)); }
            if (after is null)
            { throw new ArgumentNullException(nameof(after)); }
            if (beforeModel is null)
            { throw new ArgumentNullException(nameof(beforeModel)); }
            if (afterModel is null)
            { throw new ArgumentNullException(nameof(afterModel)); }
            if (changedMethod is null)
            { throw new ArgumentNullException(nameof(changedMethod)); }
            if (changedTree is null)
            { throw new ArgumentNullException(nameof(changedTree)); }
            var originals = before.DescendantNodes().OfType<PatternSyntax>().ToArray();
            var candidates = after.DescendantNodes().OfType<PatternSyntax>().ToArray();
            return originals.Length == candidates.Length && originals.Select((_, i /* SPINT001: all values valid - Index addresses the equally sized candidate array. */) =>
                SamePatternProtocol(
                    beforeModel.GetOperation(originals[i], cancellationToken),
                    afterModel.GetOperation(candidates[i], cancellationToken),
                    changedMethod, changedTree)).All(static matched /* SPINT001: all values valid - Every matched flag is a valid comparison outcome. */ => matched);
        }

        private static int TuplePatternFieldIndex(INamedTypeSymbol tuple, IFieldSymbol field)
        {
            if (tuple is null)
            { throw new ArgumentNullException(nameof(tuple)); }
            if (field is null)
            { throw new ArgumentNullException(nameof(field)); }
            for (var i = 0; i < tuple.TupleElements.Length; i++)
            {
                var element = tuple.TupleElements[i];
                if (SymbolEqualityComparer.Default.Equals(element, field)
                    || (element.CorrespondingTupleField?.Name ?? element.Name) == (field.CorrespondingTupleField?.Name ?? field.Name))
                { return i; }
            }
            return -1;
        }

        private bool SamePatternMember(ISymbol? before, ISymbol? after, MethodDeclarationSyntax changedMethod, SyntaxTree changedTree)
        {
            if (changedMethod is null)
            { throw new ArgumentNullException(nameof(changedMethod)); }
            if (changedTree is null)
            { throw new ArgumentNullException(nameof(changedTree)); }
            if (before is IMethodSymbol original && after is IMethodSymbol candidate
                && SameMethodDefinition(original, currentMethod)
                && ImplementationMethod(candidate).DeclaringSyntaxReferences.Any(reference =>
                {
                    if (reference is null)
                    { throw new ArgumentNullException(nameof(reference)); }
                    return reference.SyntaxTree == changedTree && reference.Span.Start == changedMethod.SpanStart;
                }))
            { return SameCallSignature(original, candidate); }
            if (before is IPropertySymbol { ContainingType.IsAnonymousType: true } left && after is IPropertySymbol { ContainingType.IsAnonymousType: true } right)
            { return MemberSymbol(left) == MemberSymbol(right); }
            if (before is IFieldSymbol { ContainingType.IsTupleType: true } leftField && after is IFieldSymbol { ContainingType.IsTupleType: true } rightField)
            {
                var index = TuplePatternFieldIndex(leftField.ContainingType, leftField);
                return index >= 0 && index == TuplePatternFieldIndex(rightField.ContainingType, rightField)
                    && leftField.ContainingType.TupleElements.Length == rightField.ContainingType.TupleElements.Length;
            }
            return ProtocolMember(before) == ProtocolMember(after);
        }

        private bool SamePatternProtocol(IOperation? before, IOperation? after, MethodDeclarationSyntax changedMethod, SyntaxTree changedTree)
        {
            if (changedMethod is null)
            { throw new ArgumentNullException(nameof(changedMethod)); }
            if (changedTree is null)
            { throw new ArgumentNullException(nameof(changedTree)); }
            if (before?.Kind != after?.Kind)
            { return false; }
            switch (before)
            {
                case IRecursivePatternOperation original when after is IRecursivePatternOperation candidate:
                    if (!SamePatternMember(original.DeconstructSymbol, candidate.DeconstructSymbol, changedMethod, changedTree)
                        || original.PropertySubpatterns.Length != candidate.PropertySubpatterns.Length)
                    { return false; }
                    for (var i = 0; i < original.PropertySubpatterns.Length; i++)
                    { if (!SamePatternProtocol(original.PropertySubpatterns[i].Member, candidate.PropertySubpatterns[i].Member, changedMethod, changedTree)) { return false; } }
                    return true;
                case IListPatternOperation original when after is IListPatternOperation candidate:
                    return SamePatternMember(original.LengthSymbol, candidate.LengthSymbol, changedMethod, changedTree)
                        && SamePatternMember(original.IndexerSymbol, candidate.IndexerSymbol, changedMethod, changedTree);
                case ISlicePatternOperation original when after is ISlicePatternOperation candidate:
                    return SamePatternMember(original.SliceSymbol, candidate.SliceSymbol, changedMethod, changedTree);
                case IMemberReferenceOperation original when after is IMemberReferenceOperation candidate:
                    return SamePatternMember(original.Member, candidate.Member, changedMethod, changedTree)
                        && SamePatternProtocol(original.Instance, candidate.Instance, changedMethod, changedTree);
                default:
                    return true;
            }
        }
    }
}
