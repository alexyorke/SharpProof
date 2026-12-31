using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpProof.Frontend.Host;

namespace SharpProof.Frontend;

internal static partial class AnonymousFunctionCreation
{
    // A continuation can invoke a synchronous local helper that shares the async frame's
    // counter. Include its indirect captures and allow only Interlocked updates to the cell.
    private static bool CaptureAtomicHelper(IMethodSymbol function, IMethodSymbol? owner, Compilation compilation,
        ref int remaining, CancellationToken cancellationToken, HashSet<ISymbol> captured, HashSet<ISymbol> counters)
    {
        if (owner is not { MethodKind: MethodKind.Ordinary, IsAsync: true } ||
            function is not { IsAsync: false, ReturnsVoid: true, Parameters.IsEmpty: true, DeclaringSyntaxReferences.Length: 1 } ||
            !SymbolEqualityComparer.Default.Equals(function.ContainingSymbol, owner) ||
            function.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not LocalFunctionStatementSyntax syntax ||
            !compilation.ContainsSyntaxTree(syntax.SyntaxTree))
        { return false; }
        var model = CompilationModelProvider.GetSemanticModel(compilation, syntax.SyntaxTree);
        if (model.GetOperation(syntax, cancellationToken) is not { } body)
        { return false; }
        var updatesCounter = false;
        foreach (var operation in body.Descendants())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (--remaining < 0 || operation is IAnonymousFunctionOperation or ILocalFunctionOperation or IInstanceReferenceOperation or
                IInvocationOperation { TargetMethod.MethodKind: MethodKind.LocalFunction } or
                IMethodReferenceOperation { Method.MethodKind: MethodKind.LocalFunction })
            { return false; }
            if (ReferencedStorage(operation) is not { } variable || DeclaredWithin(variable, function))
            { continue; }
            if (!SymbolEqualityComparer.Default.Equals(variable.ContainingSymbol, owner))
            { return false; }
            captured.Add(variable);
            if (!MayChange(operation, 0))
            { continue; }
            if (!IsAtomicCounterUpdate(operation, compilation))
            { return false; }
            counters.Add(variable);
            updatesCounter = true;
        }
        return updatesCounter;
    }

    private static bool IsAtomicCounterUpdate(IOperation operation, Compilation compilation)
    {
        return operation is ILocalReferenceOperation { Local.RefKind: RefKind.None, Type.SpecialType: SpecialType.System_Int32 or SpecialType.System_Int64,
            Parent: IArgumentOperation { Parameter.RefKind: RefKind.Ref, Parent: IInvocationOperation
                { TargetMethod: { IsStatic: true, Name: "Increment" or "Decrement" } method } } } &&
            CSharpOperationSemantics.IsFrameworkInterlocked(method.ContainingType, compilation);
    }

    internal static bool? LocalFunctionGroupCaptures(IDelegateCreationOperation creation, IMethodSymbol owner,
        Compilation? compilation, Action spend, CancellationToken cancellationToken)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        spend = RepositoryParameterGuard.NotNull(spend, nameof(spend));
        if (compilation == null || creation.Type is not { TypeKind: TypeKind.Delegate } ||
            creation.Target is not IMethodReferenceOperation { Method: { MethodKind: MethodKind.LocalFunction, IsStatic: false } referenced } ||
            referenced.OriginalDefinition is not { ContainingSymbol: IMethodSymbol declaring } function ||
            !SymbolEqualityComparer.Default.Equals(declaring.OriginalDefinition, owner.OriginalDefinition) ||
            !(IsAdmittedOwner(declaring) || declaring.MethodKind is MethodKind.AnonymousFunction or MethodKind.LocalFunction) ||
            function.DeclaringSyntaxReferences.Length != 1 ||
            function.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not LocalFunctionStatementSyntax syntax ||
            !compilation.ContainsSyntaxTree(syntax.SyntaxTree) ||
            CompilationModelProvider.GetSemanticModel(compilation, syntax.SyntaxTree) is not { } model ||
            model.GetOperation(syntax, cancellationToken) is not { } body)
        { return null; }
        var requireNoClosure = !IsAdmittedOwner(declaring);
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
                    !DeclaredWithin(local.OriginalDefinition, function) &&
                    !LocalFunctionHasNoCaptures(local.OriginalDefinition, compilation, ref remaining, cancellationToken))
            { return null; }
            usesThis |= operation is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance };
        }
        var flow = RegionDataFlow.Analyze(model, syntax)!;
        var outer = flow.CapturedInside.Where(capture => !DeclaredWithin(capture, function) &&
            capture is not IParameterSymbol { IsThis: true }).ToImmutableArray();
        var captured = new HashSet<ISymbol>(outer, SymbolEqualityComparer.Default);
        var refused = !flow.Succeeded || requireNoClosure && (usesThis || !outer.IsEmpty) ||
            outer.Any(capture => capture is not (ILocalSymbol or IParameterSymbol) ||
                !SymbolEqualityComparer.Default.Equals(capture.ContainingSymbol, declaring) ||
                flow.WrittenInside.Contains(capture, SymbolEqualityComparer.Default) &&
                    !IsAdmissibleCapturedLocalFunctionWrite(capture, body, compilation, captured));
        return refused || usesThis && declaring.MethodKind == MethodKind.Constructor ? null : usesThis || !outer.IsEmpty;
    }

    // A local function (sync, async, or iterator) converted to a delegate can
    // change a captured scalar or forgettable-struct cell on either side of
    // an await/yield. Every changing use must classify Scalar (tracked in
    // place) or Forgettable (forgotten at callback boundaries) under the
    // lambda classifier, exactly as for a lambda body write; an Unread
    // verdict keeps the group refused. The scalar/forgettable type gate
    // stays: the method-group path has no unread-reference channel for
    // other cell kinds.
    private static bool IsAdmissibleCapturedLocalFunctionWrite(ISymbol capture, IOperation body,
        Compilation compilation, HashSet<ISymbol> captured)
    {
        var type = StorageType(capture);
        if (!CSharpOperationSemantics.IsScalar(type) && !IsForgettableCellStruct(type))
        { return false; }
        var writes = false;
        foreach (var operation in body.Descendants())
        {
            if (ReferencedStorage(operation) is not { } variable ||
                !SymbolEqualityComparer.Default.Equals(variable, capture) || !MayChange(operation, 0))
            { continue; }
            if (ClassifyLambdaCaptureWrite(operation, capture, body, compilation, captured) ==
                LambdaCaptureWriteVerdict.Unread)
            { return false; }
            writes = true;
        }
        return writes;
    }
}
