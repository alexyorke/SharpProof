using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static IMethodReferenceOperation? DelegateMethodGroup(IDelegateCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        if (!IsNamedDelegateType(creation.Type) || creation.Target is not IMethodReferenceOperation target)
        { return null; }

        var method = target.Method;
        if (target.Instance == null)
        {
            // A closed extension group binds one parameter as its receiver.
            return method is { IsStatic: true, ReducedFrom: null, MethodKind: MethodKind.Ordinary or MethodKind.LocalFunction } &&
                (!method.IsExtensionMethod || creation.Type is INamedTypeSymbol { DelegateInvokeMethod: { } invoke } &&
                    invoke.Parameters.Length == method.Parameters.Length) ? target : null;
        }
        if (method.IsStatic || target.Instance.Type is not { } receiver)
        { return null; }
        if (method.MethodKind == MethodKind.DelegateInvoke)
        { return IsNamedDelegateType(receiver) ? target : null; }

        // An interface-constrained type parameter can have neither Roslyn type flag set.
        var supported = receiver.IsValueType
            ? !receiver.IsRefLikeType && receiver.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T
            : receiver.TypeKind is TypeKind.Class or TypeKind.Interface or TypeKind.Array or TypeKind.TypeParameter or TypeKind.Delegate;
        return method.MethodKind == MethodKind.Ordinary && supported ? target : null;
    }

    internal static IrExceptionKind NullDelegateReceiverException(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return IsDispatched(method) ? IrExceptionKind.NullReference : IrExceptionKind.Argument;
    }

    internal static bool DelegateTargetMayAskReceiver(IMethodReferenceOperation target, ITypeSymbol receiverType)
    {
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
        receiverType = RepositoryParameterGuard.NotNull(receiverType, nameof(receiverType));
        return IsDispatched(target.Method) && target.Method.ContainingType.TypeKind == TypeKind.Interface &&
            MayCastDynamically(target.Instance!, receiverType);
    }

    private static bool IsDispatched(IMethodSymbol method)
    {
        return method.MethodKind != MethodKind.DelegateInvoke && (method.IsVirtual || method.IsAbstract || method.IsOverride);
    }
}
