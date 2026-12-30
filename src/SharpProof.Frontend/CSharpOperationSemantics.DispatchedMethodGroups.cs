using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    // Receiver kinds that carry an instance method group. A type parameter
    // constrained only by interfaces is neither a Roslyn reference nor value
    // type, but dispatching a constrained method group through it is the
    // same as through the interface.
    internal static bool IsMethodGroupReceiverKind(ITypeSymbol? type)
    {
        return type?.TypeKind is TypeKind.Class or TypeKind.Interface or TypeKind.Array or
            TypeKind.TypeParameter or TypeKind.Delegate;
    }

    internal static bool IsDispatchedMethodGroupConversion(IDelegateCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation.Type is INamedTypeSymbol { TypeKind: TypeKind.Delegate } &&
            creation.Target is IMethodReferenceOperation
            {
                Instance: { Type: { } receiverType },
                Method: { MethodKind: MethodKind.Ordinary, IsStatic: false } method
            } &&
            IsMethodGroupReceiverKind(receiverType) &&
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
