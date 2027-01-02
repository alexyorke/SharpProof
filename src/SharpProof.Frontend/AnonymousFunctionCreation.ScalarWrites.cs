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
        // Any non-static, non-ref-returning instance call or property getter on a
        // captured non-ref-like type parameter or forgettable struct can mutate
        // the cell in place; forgetting the cell at callback boundaries covers it.
        if ((type is ITypeParameterSymbol { AllowsRefLikeType: false } || structCell) &&
            (target.Parent switch
            {
                IInvocationOperation { TargetMethod: { IsStatic: false, RefKind: RefKind.None } method } call
                    when ReferenceEquals(call.Instance, target) => method,
                IPropertyReferenceOperation { Property.GetMethod: { RefKind: RefKind.None } getter, Instance: { } instance }
                    when ReferenceEquals(instance, target) => getter,
                _ => null
            }) is { } member && !TotalSourceCallSession.MayBeRefLike(member.ReturnType))
        { return LambdaCaptureWriteVerdict.Forgettable; }
        if (CSharpOperationSemantics.IsScalar(type) && IsDirectWrite(use))
        { return LambdaCaptureWriteVerdict.Scalar; }
        if (structCell)
        {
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
        // A modeled struct is forgettable when every field is copied by value
        // (unmanaged, scalar, string, or nested value-copy struct): writes
        // through the closure cell cannot reach pre-exposure copies.
        return CSharpOperationSemantics.IsModeledStruct(type) && IsValueCopyField(type, 0);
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
