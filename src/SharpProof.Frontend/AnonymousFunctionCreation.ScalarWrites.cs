using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

internal static partial class AnonymousFunctionCreation
{
    // A write to a captured scalar that only happens when a delegate is
    // invoked, so forgetting the cell after unknown calls covers it. The write
    // must be in lambdas alone: a local function runs by direct call. An async
    // lambda keeps running after its invocation returns, and a ref-returning
    // one hands the cell's address to its caller.
    private static bool IsScalarLambdaWrite(IOperation use, ISymbol variable, IOperation body)
    {
        if (!CSharpOperationSemantics.IsScalar(variable is ILocalSymbol local ? local.Type : ((IParameterSymbol)variable).Type) ||
            use.Syntax.Parent is RefExpressionSyntax || !IsDirectWrite(use))
        { return false; }
        for (var parent = use.Parent; parent != null && !ReferenceEquals(parent, body); parent = parent.Parent)
        {
            if (parent is ILocalFunctionOperation ||
                parent is IAnonymousFunctionOperation { Symbol: var function } && (function.IsAsync || function.RefKind != RefKind.None))
            { return false; }
        }
        return true;
    }

    // An assignment, increment, deconstruction or ref or out argument.
    private static bool IsDirectWrite(IOperation use)
    {
        if (use.Parent is IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } or IIncrementOrDecrementOperation ||
            use.Parent is ISimpleAssignmentOperation { IsRef: false } simple && ReferenceEquals(simple.Target, use) ||
            use.Parent is ICompoundAssignmentOperation compound && ReferenceEquals(compound.Target, use))
        { return true; }
        var target = use;
        while (target.Parent is ITupleOperation tuple)
        { target = tuple; }
        return target != use && target.Parent is IDeconstructionAssignmentOperation deconstruction &&
            ReferenceEquals(deconstruction.Target, target);
    }
}
