using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpProof.Frontend.Host;

namespace SharpProof.Frontend;

internal static partial class AnonymousFunctionCreation
{
    // A conversion of a non-static local function to a delegate runs none of
    // its body, like a lambda conversion. Admitted for a local function of
    // this owner that writes nothing outside itself and references no other
    // local function declared outside it, whose captures the compiler's data
    // flow would not show. Null when the conversion is not admitted; otherwise
    // whether it captures `this`, a local or a parameter.
    internal static bool? LocalFunctionGroupCaptures(IDelegateCreationOperation creation, IMethodSymbol owner,
        Compilation? compilation, Action spend, CancellationToken cancellationToken)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        spend = RepositoryParameterGuard.NotNull(spend, nameof(spend));
        if (compilation == null || creation.Type is not { TypeKind: TypeKind.Delegate } ||
            creation.Target is not IMethodReferenceOperation { Method: { MethodKind: MethodKind.LocalFunction, IsStatic: false } referenced })
        { return null; }
        var function = referenced.OriginalDefinition;
        if (function.ContainingSymbol is not IMethodSymbol declaring ||
            !SymbolEqualityComparer.Default.Equals(declaring.OriginalDefinition, owner.OriginalDefinition) ||
            !IsAdmittedOwner(declaring) || function.DeclaringSyntaxReferences.Length != 1 ||
            function.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not LocalFunctionStatementSyntax syntax ||
            !compilation.ContainsSyntaxTree(syntax.SyntaxTree))
        { return null; }
        var model = CompilationModelProvider.GetSemanticModel(compilation, syntax.SyntaxTree);
        if (model.GetOperation(syntax, cancellationToken) is not { } body)
        { return null; }
        var remaining = MaximumWork;
        var usesThis = false;
        foreach (var operation in body.Descendants())
        {
            cancellationToken.ThrowIfCancellationRequested();
            spend();
            var local = operation switch
            {
                IInvocationOperation invocation => invocation.TargetMethod,
                IMethodReferenceOperation reference => reference.Method,
                _ => null
            };
            if (--remaining < 0 ||
                local is { MethodKind: MethodKind.LocalFunction, IsStatic: false } &&
                    !SymbolEqualityComparer.Default.Equals(local.OriginalDefinition, function) &&
                    !DeclaredWithin(local.OriginalDefinition, function))
            { return null; }
            usesThis |= operation is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance };
        }
        if (RegionDataFlow.Analyze(model, syntax) is not { Succeeded: true } flow)
        { return null; }
        var captures = false;
        foreach (var capture in flow.CapturedInside)
        {
            cancellationToken.ThrowIfCancellationRequested();
            spend();
            if (DeclaredWithin(capture, function))
            { continue; }
            if (capture is IParameterSymbol { IsThis: true })
            { usesThis = true; continue; }
            // A primary constructor parameter lives on the receiver, not in
            // this owner's frame. Writes stay refused.
            if (capture is not (ILocalSymbol or IParameterSymbol) ||
                !SymbolEqualityComparer.Default.Equals(capture.ContainingSymbol, declaring) ||
                flow.WrittenInside.Contains(capture, SymbolEqualityComparer.Default))
            { return null; }
            captures = true;
        }
        // A constructor's receiver is its own fresh object; a delegate over
        // it would publish that object unseen.
        return usesThis && declaring.MethodKind == MethodKind.Constructor ? null : usesThis || captures;
    }
}
