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

    private static bool IsScalarLambdaWrite(IOperation use, ISymbol variable, IOperation body)
    {
        return CSharpOperationSemantics.IsScalar(StorageType(variable)) && IsDirectLambdaWrite(use, body);
    }

    // Synchronous receiver uses are forgotten at callback boundaries; uses
    // reachable only from asynchronous continuations stay unread.
    private static LambdaCaptureWriteVerdict SynchronousOrUnread(IOperation use, IOperation body)
    {
        return IsSynchronousLambdaUse(use, body) ? LambdaCaptureWriteVerdict.Forgettable : LambdaCaptureWriteVerdict.Unread;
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

    // One classifier for a changing use of a captured cell inside an
    // anonymous function, by storage kind (scalar / type parameter /
    // forgettable-cell struct / other reference) and write kind (receiver
    // call or getter, direct write, ref/out source helper). The receiver
    // branches cannot hold for a direct write (their use is an invocation
    // instance or property instance, never an assignment target), so
    // evaluating them before the scalar-direct branch preserves the
    // historical caller order's verdicts exactly: Scalar cells are tracked
    // in place, Forgettable cells must be forgotten at callback boundaries,
    // and Unread cells must stay unread after exposure or be refused.
    private static LambdaCaptureWriteVerdict ClassifyLambdaCaptureWrite(IOperation use, ISymbol variable,
        IOperation body, Compilation compilation, HashSet<ISymbol> captured)
    {
        var type = StorageType(variable);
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
        { return SynchronousOrUnread(use, body); }
        // A synchronous property read on a captured value-type receiver can
        // mutate the cell through a non-readonly getter. Forgetting the cell
        // at the callback boundary covers it, as for a constrained call.
        if (use.Parent is IPropertyReferenceOperation
            {
                Property.GetMethod: { RefKind: RefKind.None } getter, Instance: { } propertyInstance
            } property && ReferenceEquals(propertyInstance, use) &&
            !getter.ReturnType.IsRefLikeType &&
            HasOnlyByValueParameters(getter, static parameterType => parameterType.IsRefLikeType) &&
            (type is ITypeParameterSymbol { AllowsRefLikeType: false } || IsForgettableCellStruct(type)))
        { return SynchronousOrUnread(use, body); }
        if (IsScalarLambdaWrite(use, variable, body))
        { return LambdaCaptureWriteVerdict.Scalar; }
        if (IsForgettableCellStruct(type))
        {
            var target = StructStorageUse(use);
            if (target.Parent is IInvocationOperation { TargetMethod: { IsStatic: false, IsReadOnly: false, RefKind: RefKind.None } method } call &&
                ReferenceEquals(call.Instance, target) && !method.ReturnType.IsRefLikeType &&
                (SymbolEqualityComparer.Default.Equals(method.ContainingType, target.Type) ||
                    method.ContainingType.TypeKind == TypeKind.Interface))
            { return SynchronousOrUnread(target, body); }
            // A synchronous source helper taking the cell by ref/out updates
            // the same tracked cell; invalidation at callback boundaries
            // covers it, unlike an opaque framework ref/out target.
            if (target.Parent is IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out })
            { return IsDirectRefHelperCall(target, body, compilation, (cell, type) => IsTrackedRefCell(cell, type, captured))
                ? LambdaCaptureWriteVerdict.Forgettable : LambdaCaptureWriteVerdict.Unread; }
            return IsDirectForgettableCellWrite(target, body)
                ? LambdaCaptureWriteVerdict.Forgettable : LambdaCaptureWriteVerdict.Unread;
        }
        return !CSharpOperationSemantics.IsScalar(type) && type.SpecialType != SpecialType.System_String &&
            IsDirectLambdaWrite(use, body)
            ? LambdaCaptureWriteVerdict.Forgettable : LambdaCaptureWriteVerdict.Unread;
    }

    // Shared admission for a synchronous source helper taking closure cells
    // by ref/out: distinct, directly named cells only; each caller supplies
    // its cell-admission rule (tracked lambda captures, or the forgettable
    // references of the owner scan) and, where it spends a shared budget,
    // a per-argument spend check.
    private static bool IsDirectRefHelperCall(IOperation target, IOperation body, Compilation compilation,
        Func<ISymbol, ITypeSymbol?, bool> admitsCell, Func<bool>? spend = null)
    {
        if (!IsDirectRefHelperInvocation(target, body, compilation, out var call))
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

    private static bool IsDirectLambdaWrite(IOperation use, IOperation body)
    {
        return IsDirectWrite(use) && IsSynchronousLambdaUse(use, body);
    }

    // Direct write to a forgettable struct cell through its storage path,
    // not as an argument: the ref/out helper shape is admitted separately.
    private static bool IsDirectForgettableCellWrite(IOperation target, IOperation body)
    {
        return target.Parent is not IArgumentOperation && IsDirectLambdaWrite(target, body);
    }

    // A direct write anywhere in a lambda body (async continuations included)
    // changes the captured cell when the delegate runs; the owner forgets the
    // cell at the same escape/call boundaries as for a synchronous lambda.
    // requireAnonymousFunction folds the containment walk into this pass for
    // the shared ref-helper shape, whose callers have no containment
    // guarantee; other callers pre-check containment or must not require it.
    private static bool IsSynchronousLambdaUse(IOperation use, IOperation body, bool requireAnonymousFunction = false)
    {
        if (use.Syntax.Parent is RefExpressionSyntax)
        { return false; }
        var withinAnonymousFunction = false;
        for (var parent = use.Parent; parent != null && !ReferenceEquals(parent, body); parent = parent.Parent)
        {
            if (parent is ILocalFunctionOperation ||
                parent is IAnonymousFunctionOperation { Symbol: var function } && function.RefKind != RefKind.None)
            { return false; }
            withinAnonymousFunction |= parent is IAnonymousFunctionOperation;
        }
        return !requireAnonymousFunction || withinAnonymousFunction;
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
