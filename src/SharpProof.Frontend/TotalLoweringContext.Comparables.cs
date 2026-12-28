namespace SharpProof.Frontend;

internal sealed partial class TotalLoweringContext
{
    private HashSet<CaptureId>? _managedValueReceiverCaptures;
    private Dictionary<CaptureId, IrTerm>? _managedValueCaptureLocations;
    private Dictionary<IOperation, IrTerm>? _managedValueLocations;

    internal void TrackManagedValueReceivers(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        if (!TrackingBases(graph).CapturedReceiver)
        { return; }
        foreach (var operation in FactsOf(graph).Flow)
        {
            if (operation is IInvocationOperation { Instance: IFlowCaptureReferenceOperation capture } invocation &&
                (IsConstrainedIntegerComparable(invocation) || CSharpOperationSemantics.IsIntegerCompareTo(invocation.TargetMethod)) &&
                IsVariableComparableReceiver(invocation))
            { (_managedValueReceiverCaptures ??= []).Add(capture.Id); }
        }
    }

    internal bool IsManagedValueReceiverCapture(CaptureId capture /* SPINT001: all values valid - every Roslyn capture token is valid */)
    { return _managedValueReceiverCaptures != null && _managedValueReceiverCaptures.Contains(capture); }

    internal bool NeedsManagedValueLocation(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation.Parent is IFlowCaptureOperation capture && IsManagedValueReceiverCapture(capture.Id) ||
            operation.Parent is IInvocationOperation invocation && invocation.Instance == operation &&
            (IsConstrainedIntegerComparable(invocation) || CSharpOperationSemantics.IsIntegerCompareTo(invocation.TargetMethod)) && IsVariableComparableReceiver(invocation);
    }

    internal void RecordManagedValueLocation(IOperation operation, IrTerm location)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        location = RepositoryParameterGuard.NotNull(location, nameof(location));
        if (operation.Parent is IFlowCaptureOperation capture)
        { (_managedValueCaptureLocations ??= [])[capture.Id] = location; }
        else
        { (_managedValueLocations ??= [])[operation] = location; }
    }

    internal IrTerm? ManagedValueReceiverLocation(IInvocationOperation invocation)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        if (!IsVariableComparableReceiver(invocation) || invocation.Instance is not { } receiver)
        { return null; }
        if (CapturedStorage(receiver) is { } storage)
        { return Factory.Variable(storage); }
        if (receiver is IParameterReferenceOperation parameter)
        { return Factory.Variable(Variable(parameter.Parameter)); }
        if (receiver is ILocalReferenceOperation { Local.RefKind: RefKind.None } local)
        { return Factory.Variable(Variable(local.Local)); }
        if (receiver is IFlowCaptureReferenceOperation capture && _managedValueCaptureLocations != null && _managedValueCaptureLocations.TryGetValue(capture.Id, out var captured))
        { return captured; }
        return _managedValueLocations != null && _managedValueLocations.TryGetValue(receiver, out var location) ? location : null;
    }

    internal bool IsVariableComparableReceiver(IInvocationOperation invocation)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        if (invocation.Syntax is not Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax
            { Expression: Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax member })
        { return false; }
        Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax expression = member.Expression;
        while (true)
        {
            if (expression is Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax parenthesized)
            { expression = parenthesized.Expression; }
            else if (expression is Microsoft.CodeAnalysis.CSharp.Syntax.PostfixUnaryExpressionSyntax suppression &&
                suppression.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.SuppressNullableWarningExpression))
            { expression = suppression.Operand; }
            else
            { break; }
        }
        var model = invocation.SemanticModel ?? (Compilation is { } compilation
            ? Host.CompilationModelProvider.GetSemanticModel(compilation, expression.SyntaxTree) : null);
        var symbol = model?.GetSymbolInfo(expression).Symbol;
        if (symbol is IParameterSymbol parameter)
        {
            // A direct CompareTo on a readonly integer does not require a
            // defensive copy. An aliased argument can change the location.
            return parameter.RefKind is RefKind.None or RefKind.Ref or RefKind.Out ||
                CSharpOperationSemantics.IsIntegerCompareTo(invocation.TargetMethod);
        }
        if (symbol is ILocalSymbol local)
        { return local.RefKind == RefKind.None && !local.IsConst; }
        if (symbol is IFieldSymbol field)
        {
            if (field.IsConst)
            { return false; }
            return !field.IsReadOnly || (Target.MethodKind == MethodKind.Constructor || Target.IsInitOnly) &&
                SymbolEqualityComparer.Default.Equals(Target.ContainingType, field.ContainingType) &&
                (expression is Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax or
                    Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax { Expression: Microsoft.CodeAnalysis.CSharp.Syntax.ThisExpressionSyntax });
        }
        return expression is Microsoft.CodeAnalysis.CSharp.Syntax.ElementAccessExpressionSyntax element &&
            model?.GetTypeInfo(element.Expression).Type is IArrayTypeSymbol;
    }
}
