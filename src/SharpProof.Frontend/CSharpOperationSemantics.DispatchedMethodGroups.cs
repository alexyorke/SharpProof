using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static bool IsDispatchedMethodGroupConversion(IDelegateCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation.Type is INamedTypeSymbol { TypeKind: TypeKind.Delegate } &&
            creation.Target is IMethodReferenceOperation
            {
                Instance.Type: { IsReferenceType: true, TypeKind: TypeKind.Class or TypeKind.Interface or TypeKind.Array or TypeKind.TypeParameter or TypeKind.Delegate },
                Method: { MethodKind: MethodKind.Ordinary, IsStatic: false } method
            } &&
            IsDispatched(method);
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
