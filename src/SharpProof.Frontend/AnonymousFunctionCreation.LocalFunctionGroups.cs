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

    // An atomic update of a captured counter cell: a by-ref Int32/UInt32/
    // Int64/UInt64 local passed to a pinned framework Interlocked method
    // (bound through IsFrameworkInterlocked to the compilation's framework
    // reference assembly) whose first parameter is ref of the cell type,
    // whose remaining parameters are by-value of that type, and which
    // returns that type. On the pinned runtime reference surface those
    // shapes are exactly the mutating Interlocked updates - Increment and
    // Decrement, Add, And, Or, Exchange, and CompareExchange, including
    // generic instantiations at these types - while Read(ref readonly
    // Int64) is excluded by the RefKind.Ref requirement. No method name
    // is consulted, so a source-defined lookalike cannot qualify: the
    // containing type must be the bound framework type.
    private static bool IsAtomicCounterUpdate(IOperation operation, Compilation compilation)
    {
        if (operation is not ILocalReferenceOperation
            {
                Local.RefKind: RefKind.None,
                Type.SpecialType: SpecialType.System_Int32 or SpecialType.System_UInt32 or
                    SpecialType.System_Int64 or SpecialType.System_UInt64
            } local ||
            operation.Parent is not IArgumentOperation { Parameter.RefKind: RefKind.Ref } argument ||
            argument.Parent is not IInvocationOperation { TargetMethod: { } method } ||
            method is not { IsStatic: true, MethodKind: MethodKind.Ordinary, DeclaringSyntaxReferences.IsEmpty: true } ||
            method.Parameters.Length == 0 ||
            method.Parameters[0].RefKind != RefKind.Ref ||
            method.Parameters[0].Type?.SpecialType != local.Type?.SpecialType ||
            method.ReturnType?.SpecialType != local.Type?.SpecialType ||
            method.Parameters.Skip(1).Any(parameter => parameter.RefKind != RefKind.None ||
                parameter.Type?.SpecialType != local.Type?.SpecialType))
        { return false; }
        return CSharpOperationSemantics.IsFrameworkInterlocked(method.ContainingType, compilation);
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
        var capturesFrame = usesThis || !outer.IsEmpty;
        var refused = !flow.Succeeded || requireNoClosure && capturesFrame ||
            outer.Any(capture => capture is not (ILocalSymbol or IParameterSymbol) ||
                !SymbolEqualityComparer.Default.Equals(capture.ContainingSymbol, declaring)) ||
            !IsAdmissibleCapturedLocalFunctionWrites(
                outer.Where(capture => flow.WrittenInside.Contains(capture, SymbolEqualityComparer.Default))
                    .ToImmutableArray(), body, compilation, captured);
        return refused || usesThis && declaring.MethodKind == MethodKind.Constructor ? null : capturesFrame;
    }

    // A local function (sync, async, or iterator) converted to a delegate can
    // change a captured cell on either side of an await/yield. Every changing
    // use must classify Scalar (tracked in place) or Forgettable (forgotten
    // at callback boundaries) under the lambda classifier, exactly as for a
    // lambda body write; an Unread verdict keeps the group refused. No
    // storage-kind pre-gate: the classifier's fallback Forgettable branch
    // (direct writes to non-scalar, non-string cells, type parameters
    // included) is forgotten by the owner scan, which treats local method
    // groups like lambdas (ForgettableCapturedReferences), and strings stay
    // Unread in the classifier itself.
    // Aggregated over every written capture in one body pass (previously one
    // rescan per capture): each written capture must see at least one
    // changing use, and no changing use may classify Unread.
    private static bool IsAdmissibleCapturedLocalFunctionWrites(ImmutableArray<ISymbol> writtenCaptures,
        IOperation body, Compilation compilation, HashSet<ISymbol> captured)
    {
        if (writtenCaptures.IsEmpty)
        { return true; }
        var written = new HashSet<ISymbol>(writtenCaptures, SymbolEqualityComparer.Default);
        var writes = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var operation in body.Descendants())
        {
            if (ReferencedStorage(operation) is not { } variable ||
                !written.Contains(variable) || !MayChange(operation, 0))
            { continue; }
            if (ClassifyLambdaCaptureWrite(operation, variable, body, compilation, captured) ==
                LambdaCaptureWriteVerdict.Unread)
            { return false; }
            writes.Add(variable);
        }
        return writes.SetEquals(written);
    }
}
