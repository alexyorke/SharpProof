using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static IMethodReferenceOperation? DelegateMethodGroup(IDelegateCreationOperation creation, Compilation? compilation = null)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        if (creation.Type is not INamedTypeSymbol { DelegateInvokeMethod: { } invoke } ||
            creation.Target is not IMethodReferenceOperation target)
        { return null; }

        var method = target.Method;
        if (target.Instance == null)
        {
            if (method is not { IsStatic: true, ReducedFrom: null, MethodKind: MethodKind.Ordinary or MethodKind.LocalFunction })
            { return null; }
            if (!method.IsExtensionMethod || invoke.Parameters.Length == method.Parameters.Length)
            { return target; }

            // The CFG drops the receiver of a closed extension method group.
            if (compilation == null || method.Parameters.Length != invoke.Parameters.Length + 1 ||
                method.Parameters[0] is not { RefKind: RefKind.None, Type.IsReferenceType: true } ||
                !compilation.ContainsSyntaxTree(target.Syntax.SyntaxTree))
            { return null; }
            var model = Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, target.Syntax.SyntaxTree);
            return model.GetOperation(target.Syntax) is IMethodReferenceOperation { Instance.Type.IsReferenceType: true } original &&
                SymbolEqualityComparer.Default.Equals(method, original.Method) ? original : null;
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
