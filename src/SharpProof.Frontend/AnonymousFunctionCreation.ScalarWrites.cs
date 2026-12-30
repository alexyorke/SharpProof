using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

internal static partial class AnonymousFunctionCreation
{
    private static bool IsScalarLambdaWrite(IOperation use, ISymbol variable, IOperation body)
    {
        return CSharpOperationSemantics.IsScalar(variable is ILocalSymbol local ? local.Type : ((IParameterSymbol)variable).Type) &&
            IsDirectLambdaWrite(use, body);
    }

    private static bool IsForgettableReferenceLambdaWrite(IOperation use, ISymbol variable, IOperation body,
        Compilation compilation, HashSet<ISymbol> captured)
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
        // A synchronous property read on a captured value-type receiver can
        // mutate the cell through a non-readonly getter. Forgetting the cell
        // at the callback boundary covers it, as for a constrained call.
        if (use.Parent is IPropertyReferenceOperation
            {
                Property.GetMethod: { RefKind: RefKind.None } getter, Instance: { } propertyInstance
            } property && ReferenceEquals(propertyInstance, use) &&
            !getter.ReturnType.IsRefLikeType &&
            getter.Parameters.All(static parameter => parameter.RefKind == RefKind.None && !parameter.Type.IsRefLikeType) &&
            (type is ITypeParameterSymbol { AllowsRefLikeType: false } || IsForgettableCellStruct(type)))
        { return IsSynchronousLambdaUse(use, body); }
        if (IsForgettableCellStruct(type))
        {
            var target = StructStorageUse(use);
            if (target.Parent is IInvocationOperation { TargetMethod: { IsStatic: false, IsReadOnly: false, RefKind: RefKind.None } method } call &&
                ReferenceEquals(call.Instance, target) && !method.ReturnType.IsRefLikeType &&
                (SymbolEqualityComparer.Default.Equals(method.ContainingType, target.Type) ||
                    method.ContainingType.TypeKind == TypeKind.Interface))
            { return IsSynchronousLambdaUse(target, body); }
            // A synchronous source helper taking the cell by ref/out updates
            // the same tracked cell; invalidation at callback boundaries
            // covers it, unlike an opaque framework ref/out target.
            if (target.Parent is IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out })
            { return IsDirectRefHelperCall(target, body, compilation, captured); }
            return target.Parent is not IArgumentOperation && IsDirectLambdaWrite(target, body);
        }
        return !CSharpOperationSemantics.IsScalar(type) && type.SpecialType != SpecialType.System_String &&
            IsDirectLambdaWrite(use, body);
    }

    private static bool IsDirectRefHelperCall(IOperation target, IOperation body, Compilation compilation,
        HashSet<ISymbol> captured)
    {
        if (target.Parent is not IArgumentOperation
            {
                Parameter.RefKind: RefKind.Ref or RefKind.Out,
                Parent: IInvocationOperation
                {
                    TargetMethod: { MethodKind: MethodKind.Ordinary, IsStatic: true, IsExtern: false, IsAsync: false,
                        RefKind: RefKind.None, IsVararg: false, DeclaringSyntaxReferences.Length: 1 } method
                } call
            } argument || !ReferenceEquals(argument.Value, target) ||
            !compilation.ContainsSyntaxTree(method.DeclaringSyntaxReferences[0].SyntaxTree) ||
            method.ReturnType.IsRefLikeType || method.ReturnType is ITypeParameterSymbol { AllowsRefLikeType: true } ||
            CSharpOperationSemantics.IsPointerType(method.ReturnType) ||
            !WithinAnonymousFunction(target, body) || !IsSynchronousLambdaUse(target, body))
        { return false; }

        var cells = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var input in call.Arguments)
        {
            if (input.Parameter?.RefKind == RefKind.None)
            { continue; }
            if (input.Parameter?.RefKind is not (RefKind.Ref or RefKind.Out) ||
                input.Value is not (ILocalReferenceOperation { Local.RefKind: RefKind.None } or
                    IParameterReferenceOperation { Parameter.RefKind: RefKind.None }) ||
                ReferencedStorage(input.Value) is not { } cell || !cells.Add(cell) ||
                !IsTrackedRefCell(cell, input.Value.Type, captured))
            { return false; }
        }
        return true;
    }

    private static bool IsTrackedRefCell(ISymbol cell, ITypeSymbol? type, HashSet<ISymbol> captured)
    {
        return type != null && (CSharpOperationSemantics.IsScalar(type) ||
            captured.Contains(cell) && type.SpecialType != SpecialType.System_String &&
            (IsForgettableStruct(type) || type.IsReferenceType));
    }

    internal static bool IsForgettableStruct(ITypeSymbol type)
    {
        // An unmanaged modeled struct is copied by value. Forgetting its cell
        // at a callback covers changes to its fields without invalidating copies.
        // The same holds for a managed modeled struct whose fields are all
        // copied by value (scalars, strings, and nested value-copy structs):
        // writes through the closure cell cannot reach pre-exposure copies,
        // because no field shares mutable storage with a copy.
        return type.IsUnmanagedType && CSharpOperationSemantics.IsModeledStruct(type) ||
            IsValueCopyStruct(type, 0);
    }

    private static bool IsValueCopyStruct(ITypeSymbol type, int depth)
    {
        if (depth > 8 || type.IsUnmanagedType || type is not INamedTypeSymbol named ||
            !CSharpOperationSemantics.IsModeledStruct(named))
        { return false; }
        foreach (var member in named.GetMembers())
        {
            if (member is IFieldSymbol { IsStatic: false, IsConst: false, IsVolatile: false, IsFixedSizeBuffer: false } field &&
                !IsValueCopyField(field.Type, depth + 1))
            { return false; }
        }
        return true;
    }

    private static bool IsValueCopyField(ITypeSymbol type, int depth)
    {
        if (type.SpecialType == SpecialType.System_String || CSharpOperationSemantics.IsScalar(type))
        { return true; }
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } nullable)
        { return IsValueCopyField(nullable.TypeArguments[0], depth); }
        if (depth > 8 || type is not INamedTypeSymbol { IsValueType: true, IsRefLikeType: false } named)
        { return false; }
        if (named.IsUnmanagedType)
        { return true; }
        foreach (var member in named.GetMembers())
        {
            if (member is IFieldSymbol { IsStatic: false, IsConst: false, IsVolatile: false, IsFixedSizeBuffer: false } field &&
                !IsValueCopyField(field.Type, depth + 1))
            { return false; }
        }
        return true;
    }

    internal static bool IsForgettableCellStruct(ITypeSymbol type)
    {
        // An unmodeled struct (including a generic instantiation) is stored as
        // one opaque variable. Forgetting that variable at a callback boundary
        // covers in-place writes without modeling its fields.
        return IsForgettableStruct(type) ||
            type is INamedTypeSymbol { TypeKind: TypeKind.Struct, IsRefLikeType: false } &&
                !CSharpOperationSemantics.IsModeledStruct(type);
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
