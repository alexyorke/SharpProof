using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Frontend.Host;
using SharpProof.Ir;

namespace SharpProof.Frontend;

// `x is { P: 1 }`, `x is T { P: > 0, Q: null } t` and `x is not { P: "a" }` over a
// reference. The value is tested for its type and for null, then each property is
// read in the order written, on the value the type test passed, and its subpattern
// applied; the first subpattern that fails ends the pattern without reading the
// rest. The reads are ordinary member reads, so a getter that is not modeled runs
// as the unknown call it is.
internal sealed partial class RoslynTotalExpressionLowerer
{
    // The value a property subpattern's member is read from: Roslyn's implicit
    // `PatternInput` instance of the member reference.
    private IrTerm? _patternInput;

    // A property pattern, possibly under one `not`: a recursive pattern with
    // property subpatterns and no deconstruction.
    private static IRecursivePatternOperation? PropertyPatternCore(IPatternOperation pattern)
    {
        var core = pattern is INegatedPatternOperation negated ? negated.Pattern : pattern;
        return core is IRecursivePatternOperation { DeconstructSymbol: null, DeconstructionSubpatterns.IsEmpty: true, PropertySubpatterns.IsEmpty: false } recursive &&
            recursive.PropertySubpatterns.All(static subpattern => IsPatternInputMember(subpattern.Member))
            ? recursive : null;
    }

    private static bool IsPatternInputMember(IOperation member)
    {
        return member is IPropertyReferenceOperation { Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.PatternInput } } property &&
                property.Arguments.IsEmpty ||
            member is IFieldReferenceOperation { Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.PatternInput } };
    }

    // A switch decision DAG may reuse a getter result or a field read made
    // before a guard changed the field. Independently lowering those tests
    // is safe for one property pattern and for immutable Length reads.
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
        var canMutate = recursive.PropertySubpatterns.Any(static part =>
            part.Member is IPropertyReferenceOperation property && !CSharpOperationSemantics.IsLength(property));
        var model = _context.Compilation is { } compilation
            ? CompilationModelProvider.GetSemanticModel(compilation, pattern.Syntax.SyntaxTree) : pattern.SemanticModel;
        var reads = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (arm, guard) in arms)
        {
            Spend?.Invoke();
            canMutate |= guard != null;
            if (arm.Span.Contains(pattern.Syntax.Span))
            { continue; }
            foreach (var subpattern in arm.DescendantNodes().OfType<SubpatternSyntax>())
            {
                Spend?.Invoke();
                if (subpattern.ExpressionColon is { } colon)
                {
                    reads.Add(colon.Expression.GetFirstToken().ValueText);
                    // A getter in an intervening arm can change a field
                    // whose earlier value is still in the decision DAG.
                    canMutate = canMutate || model?.GetSymbolInfo(colon.Expression).Symbol is not IFieldSymbol;
                }
            }
        }
        return recursive.PropertySubpatterns.Any(part => part.Member is IMemberReferenceOperation member &&
            reads.Contains(member.Member.Name) &&
            (member is IPropertyReferenceOperation property ? !CSharpOperationSemantics.IsLength(property) : canMutate));
    }

    private TotalBodyValue? PropertyPattern(IOperation operation, IIsPatternOperation pattern, IOperation input, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var recursive = PropertyPatternCore(pattern.Pattern)!;
        if (MayReuseMemberRead(pattern.Pattern, recursive))
        { return Approximate(operation, block, FrontendAbstention.UnsupportedControlFlow); }
        var negated = pattern.Pattern is INegatedPatternOperation;
        var matched = recursive.MatchedType;
        var declared = recursive.DeclaredSymbol as ILocalSymbol;
        if (matched is not { IsReferenceType: true } || matched is ITypeParameterSymbol || matched.TypeKind == TypeKind.Dynamic ||
            // As for a type pattern with a variable, an object is not bridged to a
            // string or an array.
            (matched is IArrayTypeSymbol || matched.SpecialType == SpecialType.System_String) &&
            !SymbolEqualityComparer.Default.Equals(input.Type, matched) ||
            declared != null && (declared.RefKind != RefKind.None || RootClosure?.Captures.Contains(declared, SymbolEqualityComparer.Default) == true))
        { return null; }
        var value = LowerBodyValue(input, block, depth + 1);
        if (!value.Classification.IsExact)
        { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
        var site = _context.Site(operation);
        var current = value.Continuation;
        var asks = AsksObject(input, input.Type, matched);
        if (asks && !AllowOpaqueCalls)
        { return Approximate(operation, current, FrontendAbstention.UnsupportedOperationKind); }
        var test = asks ? AskedTest(operation, value.Value, ref current) : TypeTest(value.Value, input.Type, matched);
        var type = _context.Type(matched);
        var narrowed = SymbolEqualityComparer.Default.Equals(input.Type, matched) ? value.Value : _context.BridgeValue(value.Value, type);
        // The compiler saves the tested value once. A getter that runs for an earlier
        // subpattern, or a variable it reads, cannot change what a later one reads.
        var held = _context.Temporary(type);
        var heldValue = _factory.Variable(held);
        _builder!.Assign(current, site, held, _factory.Conditional(test, narrowed, _factory.Null(type)));
        if (declared != null)
        {
            // C# lets the variable be read only where the whole pattern matched, so
            // giving it the value early is unobservable.
            var mutation = _builder.Assign(current, site, _context.Variable(declared), heldValue);
            _builder.Write(current, mutation.Operation, IrWriteRegion.Local);
        }
        var result = _context.Temporary(_factory.BooleanType);
        var skipped = _builder!.CreateBlock("pattern:skip");
        var join = _builder.CreateBlock("pattern:join");
        _builder.Assign(skipped, site, result, _factory.Boolean(false));
        _builder.Goto(skipped, site, join);
        var read = _builder.CreateBlock("pattern:read");
        _builder.Branch(current, site, test, read, skipped);
        current = read;
        TotalBodyValue Abstain(IrBlockId open, FrontendAbstention reason)
        {
            _builder.Goto(open, site, join);
            return Approximate(operation, join, reason);
        }
        var saved = _patternInput;
        _patternInput = heldValue;
        try
        {
            for (var index = 0; index < recursive.PropertySubpatterns.Length; index++)
            {
                Spend?.Invoke();
                var subpattern = recursive.PropertySubpatterns[index];
                var member = LowerBodyValue(subpattern.Member, current, depth + 1);
                // Where the pattern abstains, the open block still leads to the join.
                if (!member.Classification.IsExact)
                { return Abstain(member.Continuation, member.Classification.Abstention); }
                if (subpattern.Member.Type is not { } memberType || BuiltInPattern(subpattern.Pattern, memberType, member.Value, depth + 1) is not { } passed)
                { return Abstain(member.Continuation, FrontendAbstention.UnsupportedOperationKind); }
                if (index == recursive.PropertySubpatterns.Length - 1)
                {
                    _builder.Assign(member.Continuation, site, result, passed);
                    _builder.Goto(member.Continuation, site, join);
                }
                else
                {
                    var next = _builder.CreateBlock("pattern:next");
                    _builder.Branch(member.Continuation, site, passed, next, skipped);
                    current = next;
                }
            }
        }
        finally
        { _patternInput = saved; }
        var matchedValue = _factory.Variable(result);
        return Capture(operation, new(negated ? Not(matchedValue) : matchedValue, join, FrontendSubsetClassification.Exact));
    }
}
