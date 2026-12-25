using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

// A method group over a method that dispatch chooses at run time: the compiler
// reads the method from the receiver (`ldvirtftn`), then builds the delegate.
internal static partial class CSharpOperationSemantics
{
    // A conversion of `M`, `this.M` or `value.M` to a delegate, explicit or not,
    // for a virtual, abstract, override or interface method, of the compilation
    // or not, on a receiver of a reference type. Running the delegate may run
    // any override.
    internal static bool IsDispatchedMethodGroupConversion(IDelegateCreationOperation creation)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        return creation.Type is INamedTypeSymbol { TypeKind: TypeKind.Delegate } delegateType &&
            !MentionsTypeParameter(delegateType) &&
            creation.Target is IMethodReferenceOperation
            {
                Instance.Type: INamedTypeSymbol { IsReferenceType: true, TypeKind: TypeKind.Class or TypeKind.Interface } receiverType,
                Method: { MethodKind: MethodKind.Ordinary, IsStatic: false, IsExtern: false, Arity: 0 } method
            } reference &&
            IsDispatched(method) && IsInUngenericType(method.ContainingType) &&
            (reference.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } ||
                IsInUngenericType(receiverType));
    }

    // What the delegate over a null receiver throws. `ldvirtftn` throws
    // NullReferenceException. After `ldftn` the delegate constructor throws
    // ArgumentException, which is what a method that C# does not dispatch gets,
    // even one that its metadata marks virtual to implement an interface.
    internal static IrExceptionKind NullDelegateReceiverException(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return IsDispatched(method) ? IrExceptionKind.NullReference : IrExceptionKind.Argument;
    }

    // Reading an interface method from an object that answers for interfaces at
    // run time asks the object which method that is, which runs its code.
    internal static bool DelegateTargetMayAskReceiver(IMethodReferenceOperation target, ITypeSymbol receiverType)
    {
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
        receiverType = RepositoryParameterGuard.NotNull(receiverType, nameof(receiverType));
        return IsDispatched(target.Method) && target.Method.ContainingType.TypeKind == TypeKind.Interface &&
            MayCastDynamically(target.Instance!, receiverType);
    }

    private static bool IsDispatched(IMethodSymbol method)
    {
        return method.IsVirtual || method.IsAbstract || method.IsOverride;
    }
}
