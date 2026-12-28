using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Frontend.Host;
using SharpProof.Ir;

namespace SharpProof.Frontend;

// Recursive patterns over a reference, opaque struct or framework tuple:
//   - `x is { P: 1 }`, `x is T { P: > 0, Q: null } t`, `x is not { P: "a" }`
//   - nested property, type, declaration and positional subpatterns
//   - positional `Deconstruct` patterns (`Either<L, R>.Right(var v)`)
//   - framework tuple patterns (`(a, b) switch { (true, _) => ... }`).
// The outer value is tested for its type and null first (when applicable), then
// deconstructed (if positional) and each subpattern tested in left-to-right
// order; the first subpattern that fails ends the pattern without reading or
// deconstructing the rest.
internal sealed partial class RoslynTotalExpressionLowerer
{
    // The value a property subpattern's member is read from: Roslyn's implicit
    // `PatternInput` instance of the member reference.
    private IrTerm? _patternInput;

    private static bool IsRecursivePatternCandidate(ITypeSymbol? inputType, IPatternOperation pattern)
    {
        var core = pattern is INegatedPatternOperation negated ? negated.Pattern : pattern;
        if (core is not IRecursivePatternOperation recursive ||
            recursive.DeconstructionSubpatterns.IsEmpty && recursive.PropertySubpatterns.IsEmpty ||
            !recursive.PropertySubpatterns.All(static subpattern => IsPatternInputMember(subpattern.Member)))
        { return false; }
        if (IsReferenceInput(inputType))
        { return true; }
        // A framework tuple or struct value matched by a recursive pattern.
        return inputType != null && IsFrameworkTuplePattern(inputType, recursive) ||
            IsRecursiveStructTarget(inputType, recursive);
    }

    private static bool IsRecursiveStructTarget(ITypeSymbol? inputType, IRecursivePatternOperation recursive)
    {
        return IsOpaqueStructPatternTarget(inputType) ||
            recursive.DeconstructionSubpatterns.IsEmpty &&
            SymbolEqualityComparer.Default.Equals(CompilerIdentityBridge.GetNullableUnderlyingType(recursive.InputType), inputType) &&
            CSharpOperationSemantics.IsModeledStruct(inputType);
    }

    private static bool IsPatternInputMember(IOperation member)
    {
        return member is IPropertyReferenceOperation { Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.PatternInput } } property &&
                property.Arguments.IsEmpty ||
            member is IFieldReferenceOperation { Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.PatternInput } };
    }

    // An extended path can start and end with a field while invoking a
    // getter in between. Inspect the entire pattern, including implicit nodes.
    private static bool MayMutatePatternInput(IPatternOperation pattern)
    {
        pattern = RepositoryParameterGuard.NotNull(pattern, nameof(pattern));
        return pattern.DescendantsAndSelf().Any(static part => part is IPropertyReferenceOperation property &&
            !CSharpOperationSemantics.IsLength(property) || part is IRecursivePatternOperation { DeconstructSymbol: not null });
    }

    // A switch decision DAG may reuse a getter result or a field read made
    // before a guard changed the field.
    private bool MayReuseMemberRead(IPatternOperation pattern, IRecursivePatternOperation recursive)
    {
        var parent = pattern.Syntax.Parent;
        while (parent is ParenthesizedPatternSyntax)
        { parent = parent.Parent; }
        var arms = parent switch
        {
            SwitchExpressionArmSyntax { Parent: SwitchExpressionSyntax expression } =>
                expression.Arms.Select(static arm => (arm.Pattern, arm.WhenClause)),
            CasePatternSwitchLabelSyntax { Parent.Parent: SwitchStatementSyntax statement } =>
                statement.Sections.SelectMany(static section => section.Labels).OfType<CasePatternSwitchLabelSyntax>()
                    .Select(static label => (label.Pattern, label.WhenClause)),
            _ => null
        };
        if (arms == null)
        { return false; }
        var canMutate = MayMutatePatternInput(recursive);
        var model = _context.Compilation is { } compilation
            ? CompilationModelProvider.GetSemanticModel(compilation, pattern.Syntax.SyntaxTree) : pattern.SemanticModel;
        var reads = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (arm, guard) in arms)
        {
            Spend?.Invoke();
            canMutate |= guard != null;
            if (arm.Span.Contains(pattern.Syntax.Span))
            { continue; }
            // An intervening getter can also change the cached value.
            canMutate = canMutate || model?.GetOperation(arm) is not IPatternOperation other || MayMutatePatternInput(other);
            foreach (var subpattern in arm.DescendantNodes().OfType<SubpatternSyntax>())
            {
                Spend?.Invoke();
                if (subpattern.ExpressionColon is { } colon)
                {
                    reads.Add(colon.Expression.GetFirstToken().ValueText);
                }
            }
        }
        return recursive.PropertySubpatterns.Any(part => part.Member is IMemberReferenceOperation member &&
            reads.Contains(member.Member.Name) &&
            (member is IPropertyReferenceOperation property ? !CSharpOperationSemantics.IsLength(property) : canMutate));
    }

    private TotalBodyValue? RecursivePattern(IOperation operation, IIsPatternOperation pattern, IOperation input, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var recursive = (IRecursivePatternOperation)(pattern.Pattern is INegatedPatternOperation negated ? negated.Pattern : pattern.Pattern);
        if (MayReuseMemberRead(pattern.Pattern, recursive))
        { return Approximate(operation, block, FrontendAbstention.UnsupportedControlFlow); }
        if (!CanLowerRecursivePattern(input.Type!, recursive))
        { return null; }
        var value = LowerBodyValue(input, block, depth + 1);
        if (!value.Classification.IsExact)
        { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
        return CompleteRecursivePattern(operation, pattern, recursive, input, input.Type!, value.Value, value.Continuation, depth);
    }

    private TotalBodyValue CompleteRecursivePattern(IOperation operation, IIsPatternOperation pattern, IRecursivePatternOperation recursive,
        IOperation? input, ITypeSymbol inputType, IrTerm value, IrBlockId current, int depth, IrTerm? hasValue = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(current.IsDefault, nameof(current));
        var site = _context.Site(operation);
        var result = _context.Temporary(_factory.BooleanType);
        var skipped = _builder!.CreateBlock("pattern:skip");
        var join = _builder.CreateBlock("pattern:join");
        _builder.Assign(skipped, site, result, _factory.Boolean(false));
        _builder.Goto(skipped, site, join);
        // An empty nullable skips the entire pattern, including any getter or deconstruction.
        if (hasValue != null)
        {
            if (recursive.DeclaredSymbol is ILocalSymbol declared)
            { BindPatternLocal(operation, declared, CSharpOperationSemantics.DefaultValue(_factory, _context.Type(inputType)), current); }
            current = BranchOnSubpattern(hasValue, current, skipped, site);
        }
        var outcome = MatchRecursivePattern(operation, recursive, input, inputType, value, current, skipped, depth);
        if (!outcome.Classification.IsExact)
        {
            _builder.Goto(outcome.Continuation, site, join);
            return Approximate(operation, join, outcome.Classification.Abstention);
        }
        _builder.Assign(outcome.Continuation, site, result, outcome.Value);
        _builder.Goto(outcome.Continuation, site, join);
        var matchedValue = _factory.Variable(result);
        return Capture(operation, new(pattern.Pattern is INegatedPatternOperation ? Not(matchedValue) : matchedValue, join, FrontendSubsetClassification.Exact));
    }

    private bool CanLowerRecursivePattern(ITypeSymbol inputType, IRecursivePatternOperation recursive)
    {
        var matched = recursive.MatchedType;
        var declared = recursive.DeclaredSymbol as ILocalSymbol;
        if (IsFrameworkTuplePattern(inputType, recursive))
        { return AllowOpaqueCalls; }
        if (IsReferenceInput(inputType))
        {
            if (matched is not { IsReferenceType: true } && !IsOpaqueStructPatternTarget(matched) ||
                matched is IArrayTypeSymbol && !SymbolEqualityComparer.Default.Equals(inputType, matched) ||
                !CanMatchPatternType(inputType, matched, declared))
            { return false; }
        }
        else if (!IsRecursiveStructTarget(inputType, recursive) || !SymbolEqualityComparer.Default.Equals(inputType, matched))
        { return false; }
        if (!recursive.DeconstructionSubpatterns.IsEmpty)
        {
            if (!AllowOpaqueCalls || recursive.DeconstructSymbol is not IMethodSymbol deconstruct ||
                !CanCallDeconstructPattern(matched, deconstruct, recursive.DeconstructionSubpatterns.Length))
            { return false; }
        }
        return true;
    }

    private static bool IsFrameworkTuplePattern(ITypeSymbol inputType, IRecursivePatternOperation recursive)
    {
        return CSharpOperationSemantics.IsFrameworkTupleType(inputType) &&
            recursive.DeconstructSymbol == null &&
            recursive.DeconstructionSubpatterns.Length == ((INamedTypeSymbol)inputType).TupleElements.Length;
    }

    private bool CanCallDeconstructPattern(ITypeSymbol matched, IMethodSymbol method, int elementCount)
    {
        var receiverType = _context.SpecializeSourceType(matched) ?? matched;
        var extension = method.IsExtensionMethod;
        var first = extension ? 1 : 0;
        var declaredHere = !method.DeclaringSyntaxReferences.IsEmpty;
        return method is { Name: "Deconstruct", ReturnsVoid: true } &&
            !IsSharpProofApi(method.ContainingNamespace) && !RoslynVersionCompatibility.IsExtension(method.ContainingType) &&
            method.IsStatic == extension && method.Parameters.Length == elementCount + first &&
            CSharpOperationSemantics.IsValueDomain(matched) &&
            (!extension || method.Parameters[0].RefKind == RefKind.None &&
                SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, matched)) &&
            (extension || method.IsReadOnly || !CSharpOperationSemantics.IsMutableModeledStruct(receiverType)) &&
            method.Parameters.Skip(first).All(static parameter =>
                parameter.RefKind == RefKind.Out && CSharpOperationSemantics.IsValueDomain(parameter.Type)) &&
            (declaredHere
                ? method.IsImplicitlyDeclared && method.ContainingType.IsRecord || HasNoPreconditions?.Invoke(method, _context) == true
                : MetadataCallee?.Invoke(method) == null);
    }

    private TotalBodyValue MatchRecursivePattern(IOperation operation, IRecursivePatternOperation recursive, IOperation? inputOperation,
        ITypeSymbol inputType, IrTerm inputValue, IrBlockId current, IrBlockId skipped, int depth)
    {
        Spend?.Invoke();
        if (depth >= 256 || !CanLowerRecursivePattern(inputType, recursive))
        { return Approximate(operation, current, FrontendAbstention.UnsupportedOperationKind); }
        var site = _context.Site(operation);
        var matched = recursive.MatchedType;
        var declared = recursive.DeclaredSymbol as ILocalSymbol;
        IrTerm heldValue;
        if (IsFrameworkTuplePattern(inputType, recursive))
        {
            heldValue = inputValue;
            if (declared != null)
            { BindPatternLocal(operation, declared, heldValue, current); }
            var tuple = (INamedTypeSymbol)inputType;
            for (var index = 0; index < recursive.DeconstructionSubpatterns.Length; index++)
            {
                var subpattern = recursive.DeconstructionSubpatterns[index];
                if (subpattern is IDiscardPatternOperation)
                { continue; }
                var elementType = tuple.TupleElements[index].Type;
                var element = _context.Temporary(_context.Type(elementType));
                _builder!.Havoc(current, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, element);
                var sub = MatchSubpattern(operation, subpattern, elementType, _factory.Variable(element), current, skipped, depth + 1);
                if (!sub.Classification.IsExact)
                { return sub; }
                current = BranchOnSubpattern(sub.Value, sub.Continuation, skipped, site);
            }
        }
        else
        {
            if (IsReferenceInput(inputType))
            {
                var test = EvaluatePatternTypeTest(operation, inputOperation, inputType, matched, inputValue, ref current);
                if (test == null)
                { return Approximate(operation, current, FrontendAbstention.UnsupportedOperationKind); }
                if (declared != null)
                { BindPatternLocal(operation, declared, CSharpOperationSemantics.DefaultValue(_factory, _context.Type(matched)), current); }
                current = BranchOnSubpattern(test, current, skipped, site);
                var narrowed = NarrowPatternValue(operation, inputType, matched, inputValue, _factory.Boolean(true), current);
                var held = _context.Temporary(_context.Type(matched));
                heldValue = _factory.Variable(held);
                _builder!.Assign(current, site, held, narrowed);
                if (declared != null)
                { BindPatternLocal(operation, declared, heldValue, current); }
            }
            else
            {
                heldValue = inputValue;
                if (declared != null)
                { BindPatternLocal(operation, declared, heldValue, current); }
            }
            if (!recursive.DeconstructionSubpatterns.IsEmpty)
            {
                var deconstruct = (IMethodSymbol)recursive.DeconstructSymbol!;
                var extension = deconstruct.IsExtensionMethod;
                var first = extension ? 1 : 0;
                var values = ImmutableArray.CreateBuilder<IrTerm>(deconstruct.Parameters.Length);
                if (extension)
                { values.Add(heldValue); }
                foreach (var parameter in deconstruct.Parameters.Skip(first))
                { values.Add(CSharpOperationSemantics.DefaultValue(_factory, _context.Type(parameter.Type))); }
                var declaredHere = !deconstruct.DeclaringSyntaxReferences.IsEmpty;
                var dispatched = deconstruct.IsVirtual || deconstruct.IsAbstract || deconstruct.IsOverride ||
                    deconstruct.ContainingType.TypeKind == TypeKind.Interface;
                current = EmitOpaqueCall(operation, deconstruct, values.MoveToImmutable(), current, null,
                    (dispatched || declaredHere ? null : OpaqueEffects?.Invoke(deconstruct)) ?? IrOpaqueCallEffects.All).Continuation;
                for (var index = 0; index < recursive.DeconstructionSubpatterns.Length; index++)
                {
                    var subpattern = recursive.DeconstructionSubpatterns[index];
                    if (subpattern is IDiscardPatternOperation)
                    { continue; }
                    var paramType = deconstruct.Parameters[index + first].Type;
                    var output = _context.Temporary(_context.Type(paramType));
                    _builder!.Havoc(current, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, output);
                    var sub = MatchSubpattern(operation, subpattern, paramType, _factory.Variable(output), current, skipped, depth + 1);
                    if (!sub.Classification.IsExact)
                    { return sub; }
                    current = BranchOnSubpattern(sub.Value, sub.Continuation, skipped, site);
                }
            }
        }
        if (!recursive.PropertySubpatterns.IsEmpty)
        {
            // Extended patterns such as Child.X and Child.Y can share a
            // single read of Child. Re-evaluating that prefix can repeat a
            // getter or observe a field that another getter has changed.
            var reads = recursive.PropertySubpatterns.Length > 1 && MayMutatePatternInput(recursive)
                ? new HashSet<ISymbol>(SymbolEqualityComparer.Default) : null;
            var saved = _patternInput;
            _patternInput = heldValue;
            try
            {
                for (var index = 0; index < recursive.PropertySubpatterns.Length; index++)
                {
                    Spend?.Invoke();
                    var subpattern = recursive.PropertySubpatterns[index];
                    if (reads != null && subpattern.Member is IMemberReferenceOperation reference && !reads.Add(reference.Member))
                    { return Approximate(operation, current, FrontendAbstention.UnsupportedControlFlow); }
                    var member = LowerBodyValue(subpattern.Member, current, depth + 1);
                    if (!member.Classification.IsExact)
                    { return member; }
                    var sub = MatchSubpattern(operation, subpattern.Pattern, subpattern.Member.Type!, member.Value, member.Continuation, skipped, depth + 1);
                    if (!sub.Classification.IsExact)
                    { return sub; }
                    current = BranchOnSubpattern(sub.Value, sub.Continuation, skipped, site);
                }
            }
            finally
            { _patternInput = saved; }
        }
        return new(_factory.Boolean(true), current, FrontendSubsetClassification.Exact);
    }

    private IrBlockId BranchOnSubpattern(IrTerm passed, IrBlockId current, IrBlockId skipped, OperationId site)
    {
        var next = _builder!.CreateBlock("pattern:next");
        _builder.Branch(current, site, passed, next, skipped);
        return next;
    }

    private TotalBodyValue MatchSubpattern(IOperation operation, IPatternOperation subpattern, ITypeSymbol valueType, IrTerm value,
        IrBlockId current, IrBlockId skipped, int depth)
    {
        if (subpattern is IDeclarationPatternOperation { MatchesNull: true } varDeclaration)
        {
            if (varDeclaration.DeclaredSymbol is ILocalSymbol declared)
            { BindPatternLocal(operation, declared, value, current); }
            return new(_factory.Boolean(true), current, FrontendSubsetClassification.Exact);
        }
        if (BuiltInPattern(subpattern, valueType, value, depth + 1) is { } builtIn)
        { return new(builtIn, current, FrontendSubsetClassification.Exact); }
        if (IsReferenceInput(valueType) && TryExtractTypePattern(subpattern, out var matched, out var declaredLocal, out var negated) &&
            CanMatchPatternType(valueType, matched, declaredLocal) &&
            EvaluatePatternTypeTest(operation, null, valueType, matched, value, ref current) is { } test)
        {
            if (declaredLocal != null)
            { BindNarrowedPatternLocal(operation, valueType, matched, declaredLocal, value, test, ref current); }
            return new(negated ? Not(test) : test, current, FrontendSubsetClassification.Exact);
        }
        if (subpattern is IRecursivePatternOperation nested && IsRecursivePatternCandidate(valueType, nested))
        { return MatchRecursivePattern(operation, nested, null, valueType, value, current, skipped, depth + 1); }
        return Approximate(operation, current, FrontendAbstention.UnsupportedOperationKind);
    }
}
