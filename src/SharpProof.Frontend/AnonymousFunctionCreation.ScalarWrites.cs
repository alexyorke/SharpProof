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
        // A constrained interface call can mutate a value-type instantiation
        // in place. Track the actual closure cell across callback boundaries.
        if (type is ITypeParameterSymbol { AllowsRefLikeType: false } &&
            use.Parent is IInvocationOperation
            {
                TargetMethod: { MethodKind: MethodKind.Ordinary, IsStatic: false, RefKind: RefKind.None,
                    ContainingType.TypeKind: TypeKind.Interface } constrainedMethod
            } invocation && ReferenceEquals(invocation.Instance, use) &&
            !constrainedMethod.ReturnType.IsRefLikeType && constrainedMethod.ReturnType is not ITypeParameterSymbol { AllowsRefLikeType: true } &&
            constrainedMethod.Parameters.All(static parameter => parameter.RefKind == RefKind.None && !parameter.Type.IsRefLikeType &&
                parameter.Type is not ITypeParameterSymbol { AllowsRefLikeType: true }))
        { return IsSynchronousLambdaUse(use, body); }
        if (IsForgettableStruct(type))
        {
            var target = StructStorageUse(use);
            if (target.Parent is IInvocationOperation { TargetMethod: { IsStatic: false, IsReadOnly: false, RefKind: RefKind.None } method } call &&
                ReferenceEquals(call.Instance, target) && !method.ReturnType.IsRefLikeType &&
                SymbolEqualityComparer.Default.Equals(method.ContainingType, target.Type))
            { return IsSynchronousLambdaUse(target, body); }
            return target.Parent is not IArgumentOperation && IsDirectLambdaWrite(target, body);
        }
        return !CSharpOperationSemantics.IsScalar(type) && type.SpecialType != SpecialType.System_String &&
            IsDirectLambdaWrite(use, body);
    }

    internal static bool IsForgettableStruct(ITypeSymbol type)
    {
        // An unmanaged modeled struct is copied by value. Forgetting its cell
        // at a callback covers changes to its fields without invalidating copies.
        return type.IsUnmanagedType && CSharpOperationSemantics.IsModeledStruct(type);
    }

    private static IOperation StructStorageUse(IOperation use)
    {
        // Follow storage paths, never a property or method returning a ref.
        while (use.Parent is IFieldReferenceOperation { Field.IsStatic: false } field && ReferenceEquals(field.Instance, use) ||
            use.Parent is IPropertyReferenceOperation property && ReferenceEquals(property.Instance, use) &&
            CSharpOperationSemantics.StructAutoPropertyField(property.Property) != null)
        { use = use.Parent; }
        return use;
    }

    private static bool IsDirectLambdaWrite(IOperation use, IOperation body)
    {
        return IsDirectWrite(use) && IsSynchronousLambdaUse(use, body);
    }

    // A direct write anywhere in a lambda body (async continuations included)
    // changes the captured cell when the delegate runs; the owner forgets the
    // cell at the same escape/call boundaries as for a synchronous lambda.
    private static bool IsSynchronousLambdaUse(IOperation use, IOperation body)
    {
        if (use.Syntax.Parent is RefExpressionSyntax)
        { return false; }
        for (var parent = use.Parent; parent != null && !ReferenceEquals(parent, body); parent = parent.Parent)
        {
            if (parent is ILocalFunctionOperation ||
                parent is IAnonymousFunctionOperation { Symbol: var function } && function.RefKind != RefKind.None)
            { return false; }
        }
        return true;
    }

    private static bool IsDirectWrite(IOperation use)
    {
        if (use.Parent is IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } or IIncrementOrDecrementOperation ||
            use.Parent is ISimpleAssignmentOperation { IsRef: false } simple && ReferenceEquals(simple.Target, use) ||
            use.Parent is ICompoundAssignmentOperation compound && ReferenceEquals(compound.Target, use) ||
            use.Parent is ICoalesceAssignmentOperation coalesce && ReferenceEquals(coalesce.Target, use))
        { return true; }
        var target = use;
        while (target.Parent is ITupleOperation tuple)
        { target = tuple; }
        return target != use && target.Parent is IDeconstructionAssignmentOperation deconstruction &&
            ReferenceEquals(deconstruction.Target, target);
    }
}
