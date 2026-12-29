using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

internal static partial class AnonymousFunctionCreation
{
    private static bool IsScalarLambdaWrite(IOperation use, ISymbol variable, IOperation body)
    {
        return CSharpOperationSemantics.IsScalar(variable is ILocalSymbol local ? local.Type : ((IParameterSymbol)variable).Type) &&
            IsDirectLambdaWrite(use, body);
    }

    private static bool IsForgettableReferenceLambdaWrite(IOperation use, ISymbol variable, IOperation body)
    {
        var type = variable is ILocalSymbol local ? local.Type : ((IParameterSymbol)variable).Type;
        return !CSharpOperationSemantics.IsScalar(type) && type.SpecialType != SpecialType.System_String &&
            IsDirectLambdaWrite(use, body);
    }

    private static bool IsDirectLambdaWrite(IOperation use, IOperation body)
    {
        if (use.Syntax.Parent is RefExpressionSyntax || !IsDirectWrite(use))
        { return false; }
        for (var parent = use.Parent; parent != null && !ReferenceEquals(parent, body); parent = parent.Parent)
        {
            if (parent is ILocalFunctionOperation ||
                parent is IAnonymousFunctionOperation { Symbol: var function } && (function.IsAsync || function.RefKind != RefKind.None))
            { return false; }
        }
        return true;
    }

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
