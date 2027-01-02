using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

internal static partial class AnonymousFunctionCreation
{
    // Storage cells in these formulations are locals or parameters only;
    // the cast preserves the historical formulations exactly.
    private static ITypeSymbol StorageType(ISymbol symbol)
    {
        return symbol is ILocalSymbol local ? local.Type : ((IParameterSymbol)symbol).Type;
    }

    // By-value parameters only, under the caller's ref-like predicate: the
    // constrained-call site admits type parameters that may be ref-like,
    // while the synchronous-getter site admits only non-ref-like types, so
    // the two predicates are deliberately not identified.
    private static bool HasOnlyByValueParameters(IMethodSymbol method, Func<ITypeSymbol, bool> mayBeRefLike)
    {
        return method.Parameters.All(parameter => parameter.RefKind == RefKind.None && !mayBeRefLike(parameter.Type));
    }

    private enum LambdaCaptureWriteVerdict { Scalar, Forgettable, Unread }

    // Scalar cells are tracked in place. Forgettable cells must be forgotten
    // at callback boundaries, and Unread cells must stay unread after exposure.
    private static LambdaCaptureWriteVerdict ClassifyLambdaCaptureWrite(IOperation use, ISymbol variable,
        IOperation body, Compilation compilation, HashSet<ISymbol> captured, HashSet<int>? groups = null)
    {
        var type = StorageType(variable);
        var structCell = IsForgettableCellStruct(type);
        var target = structCell ? StructStorageUse(use) : use;
        if (!IsCallbackUse(target, body, groups))
        { return LambdaCaptureWriteVerdict.Unread; }
        // A constrained interface call can mutate a value-type instantiation
        // in place. Track the actual closure cell across callback boundaries.
        if (type is ITypeParameterSymbol { AllowsRefLikeType: false } &&
            use.Parent is IInvocationOperation
            {
                TargetMethod: { MethodKind: MethodKind.Ordinary, IsStatic: false, RefKind: RefKind.None,
                    ContainingType.TypeKind: TypeKind.Interface } constrainedMethod
            } invocation && ReferenceEquals(invocation.Instance, use) &&
            !TotalSourceCallSession.MayBeRefLike(constrainedMethod.ReturnType) &&
            HasOnlyByValueParameters(constrainedMethod, TotalSourceCallSession.MayBeRefLike))
        { return LambdaCaptureWriteVerdict.Forgettable; }
        // A synchronous property read on a captured value-type receiver can
        // mutate the cell through a non-readonly getter. Forgetting the cell
        // at the callback boundary covers it, as for a constrained call.
        if (use.Parent is IPropertyReferenceOperation
            {
                Property.GetMethod: { RefKind: RefKind.None } getter, Instance: { } propertyInstance
            } property && ReferenceEquals(propertyInstance, use) &&
            !getter.ReturnType.IsRefLikeType &&
            HasOnlyByValueParameters(getter, static parameterType => parameterType.IsRefLikeType) &&
            (type is ITypeParameterSymbol { AllowsRefLikeType: false } || structCell))
        { return LambdaCaptureWriteVerdict.Forgettable; }
        if (CSharpOperationSemantics.IsScalar(type) && IsDirectWrite(use))
        { return LambdaCaptureWriteVerdict.Scalar; }
        if (structCell)
        {
            if (target.Parent is IInvocationOperation { TargetMethod: { IsStatic: false, IsReadOnly: false, RefKind: RefKind.None } method } call &&
                ReferenceEquals(call.Instance, target) && !method.ReturnType.IsRefLikeType &&
                (SymbolEqualityComparer.Default.Equals(method.ContainingType, target.Type) ||
                    method.ContainingType.TypeKind == TypeKind.Interface))
            { return LambdaCaptureWriteVerdict.Forgettable; }
            // A synchronous source helper taking the cell by ref/out updates
            // the same tracked cell; invalidation at callback boundaries
            // covers it, unlike an opaque framework ref/out target.
            if (target.Parent is IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out })
            { return IsDirectRefHelperCall(target, compilation, (cell, type) => IsTrackedRefCell(cell, type, captured))
                ? LambdaCaptureWriteVerdict.Forgettable : LambdaCaptureWriteVerdict.Unread; }
            return target.Parent is not IArgumentOperation && IsDirectWrite(target)
                ? LambdaCaptureWriteVerdict.Forgettable : LambdaCaptureWriteVerdict.Unread;
        }
        return !CSharpOperationSemantics.IsScalar(type) && type.SpecialType != SpecialType.System_String &&
            IsDirectWrite(use)
            ? LambdaCaptureWriteVerdict.Forgettable : LambdaCaptureWriteVerdict.Unread;
    }

    // Shared admission for a synchronous source helper taking closure cells
    // by ref/out: distinct, directly named cells only; each caller supplies
    // its cell-admission rule (tracked lambda captures, or the forgettable
    // references of the owner scan) and, where it spends a shared budget,
    // a per-argument spend check.
    private static bool IsDirectRefHelperCall(IOperation target, Compilation compilation,
        Func<ISymbol, ITypeSymbol?, bool> admitsCell, Func<bool>? spend = null)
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
            TotalSourceCallSession.MayBeRefLike(method.ReturnType) || CSharpOperationSemantics.IsPointerType(method.ReturnType))
        { return false; }

        var cells = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var input in call.Arguments)
        {
            if (spend != null && !spend())
            { return false; }
            if (input.Parameter?.RefKind == RefKind.None)
            { continue; }
            if (input.Parameter?.RefKind is not (RefKind.Ref or RefKind.Out) ||
                input.Value is not (ILocalReferenceOperation { Local.RefKind: RefKind.None } or
                    IParameterReferenceOperation { Parameter.RefKind: RefKind.None }) ||
                ReferencedStorage(input.Value) is not { } cell || !cells.Add(cell) ||
                !admitsCell(cell, input.Value.Type))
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
        return AllFieldsValueCopy(named, depth);
    }

    // Both value-copy walks refuse on the first field that is not itself
    // copied by value; only their entry guards differ.
    private static bool AllFieldsValueCopy(INamedTypeSymbol named, int depth)
    {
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
        return AllFieldsValueCopy(named, depth);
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

    // The group classifier starts inside the converted function. The owner
    // scan must instead find its declaration in the delegate inventory.
    private static bool IsCallbackUse(IOperation use, IOperation body, HashSet<int>? groups = null)
    {
        if (use.Syntax.Parent is RefExpressionSyntax)
        { return false; }
        var inCallback = body is ILocalFunctionOperation;
        for (var parent = use.Parent; parent != null && !ReferenceEquals(parent, body); parent = parent.Parent)
        {
            if (parent is ILocalFunctionOperation local && groups?.Contains(local.Syntax.SpanStart) != true ||
                parent is IAnonymousFunctionOperation { Symbol.RefKind: not RefKind.None })
            { return false; }
            inCallback |= parent is IAnonymousFunctionOperation or ILocalFunctionOperation;
        }
        return inCallback;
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
