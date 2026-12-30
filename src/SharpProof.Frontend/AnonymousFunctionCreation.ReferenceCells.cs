using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpProof.Frontend.Host;

namespace SharpProof.Frontend;

internal static partial class AnonymousFunctionCreation
{
    internal static HashSet<ISymbol>? ForgettableCapturedReferences(IMethodSymbol owner, ImmutableArray<ISymbol> storage, Compilation compilation,
        Func<ITypeSymbol, ITypeSymbol?> specialize, ImmutableArray<IOperation> original, CancellationToken cancellationToken)
    {
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        specialize = RepositoryParameterGuard.NotNull(specialize, nameof(specialize));
        if (owner.DeclaringSyntaxReferences.Length != 1 || !compilation.ContainsSyntaxTree(owner.DeclaringSyntaxReferences[0].SyntaxTree))
        { return null; }
        var declaration = owner.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
        var model = CompilationModelProvider.GetSemanticModel(compilation, declaration.SyntaxTree);
        var references = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var unforgettables = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var symbol in storage.IsDefault ? [] : storage)
        {
            var type = symbol is ILocalSymbol local ? local.Type : ((IParameterSymbol)symbol).Type;
            if (CSharpOperationSemantics.IsScalar(type))
            { continue; }
            if (specialize(type) is { } actual && IsForgettableCell(actual, symbol, owner, model, original, cancellationToken))
            { references.Add(symbol); }
            else
            { unforgettables.Add(symbol); }
        }
        if (unforgettables.Count != 0 &&
            !StorageUnreadAfterExposure(owner, unforgettables, storage, compilation, null, cancellationToken, allowDelegateLocal: true))
        { return null; }
        var body = declaration switch
        {
            BaseMethodDeclarationSyntax method => (SyntaxNode?)method.Body ?? method.ExpressionBody?.Expression,
            AccessorDeclarationSyntax accessor => (SyntaxNode?)accessor.Body ?? accessor.ExpressionBody?.Expression,
            _ => (declaration as ArrowExpressionClauseSyntax)?.Expression
        };
        var remaining = MaximumWork;
        // Local method groups have the same callback exposure as lambdas.
        // Only their own declarations can share the tracked closure cells.
        HashSet<int>? groups = null;
        foreach (var operation in original)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (operation is IMethodReferenceOperation { Parent: IDelegateCreationOperation,
                    Method: { MethodKind: MethodKind.LocalFunction, IsStatic: false } method } &&
                SymbolEqualityComparer.Default.Equals(method.ContainingSymbol, owner) &&
                method.DeclaringSyntaxReferences.Length == 1)
            { (groups ??= []).Add(method.DeclaringSyntaxReferences[0].Span.Start); }
        }
        if (!IsAdmittedOwner(owner) || body == null ||
            declaration is ConstructorDeclarationSyntax { Initializer: not null } ||
            declaration is BaseMethodDeclarationSyntax { Modifiers: var modifiers } && modifiers.Any(SyntaxKind.UnsafeKeyword) ||
            body.DescendantNodesAndSelf(node => node == body || node is not AnonymousFunctionExpressionSyntax).Any(node => --remaining < 0 ||
                node is LocalFunctionStatementSyntax function && !function.Modifiers.Any(SyntaxKind.StaticKeyword) &&
                    groups?.Contains(function.SpanStart) != true &&
                    (RegionDataFlow.Analyze(model, function) is not { Succeeded: true } localFlow ||
                        localFlow.WrittenInside.Any(symbol => references.Contains(symbol) || unforgettables.Contains(symbol))) ||
                node is FixedStatementSyntax or UnsafeStatementSyntax or RefExpressionSyntax or RefTypeSyntax or MakeRefExpressionSyntax or
                    RefValueExpressionSyntax or PointerTypeSyntax or FunctionPointerTypeSyntax ||
                node.IsKind(SyntaxKind.AddressOfExpression)) ||
            model.GetOperation(body, cancellationToken) is not { } root)
        { return null; }
        foreach (var operation in root.DescendantsAndSelf())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var variable = operation switch
            {
                ILocalReferenceOperation local => (ISymbol)local.Local,
                IParameterReferenceOperation parameter => parameter.Parameter,
                _ => null
            };
            if (--remaining < 0)
            { return null; }
            if (variable == null || !references.Contains(variable))
            { continue; }
            var use = operation.Type is { } type && IsForgettableStruct(type) ? StructStorageUse(operation) : operation;
            if ((use.Parent is IArgumentOperation { Parameter.RefKind: not RefKind.None } ||
                use.Syntax.Parent is ArgumentSyntax { RefKindKeyword.RawKind: not 0 }) &&
                (use != operation || !IsDirectCallbackRefCall(use, root, references, compilation, ref remaining)))
            { return null; }
        }
        return references;
    }

    // Shared shape of a synchronous source-helper call taking a closure cell
    // by ref/out: an ordinary static method declared in this compilation with
    // no ref-like return, invoked on the use itself from a synchronous lambda.
    private static bool IsDirectRefHelperInvocation(IOperation use, IOperation body, Compilation compilation,
        out IInvocationOperation call)
    {
        if (use.Parent is IArgumentOperation
            {
                Parameter.RefKind: RefKind.Ref or RefKind.Out,
                Parent: IInvocationOperation
                {
                    TargetMethod: { MethodKind: MethodKind.Ordinary, IsStatic: true, IsExtern: false, IsAsync: false,
                        RefKind: RefKind.None, IsVararg: false, DeclaringSyntaxReferences.Length: 1 } method
                } invocation
            } argument && ReferenceEquals(argument.Value, use) &&
            compilation.ContainsSyntaxTree(method.DeclaringSyntaxReferences[0].SyntaxTree) &&
            !method.ReturnType.IsRefLikeType && method.ReturnType is not ITypeParameterSymbol { AllowsRefLikeType: true } &&
            !CSharpOperationSemantics.IsPointerType(method.ReturnType) &&
            WithinAnonymousFunction(use, body) && IsSynchronousLambdaUse(use, body))
        {
            call = invocation;
            return true;
        }
        call = null!;
        return false;
    }

    // A synchronous source helper can update the closure cells by ref/out. The
    // callback boundary invalidates each cell on both normal and fault paths.
    // Only admit distinct, directly named cells with no escaping references.
    private static bool IsDirectCallbackRefCall(IOperation use, IOperation body, HashSet<ISymbol> references,
        Compilation compilation, ref int remaining)
    {
        if (!IsDirectRefHelperInvocation(use, body, compilation, out var call))
        { return false; }

        var cells = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var input in call.Arguments)
        {
            if (--remaining < 0)
            { return false; }
            if (input.Parameter?.RefKind == RefKind.None)
            { continue; }
            if (input.Parameter?.RefKind is not (RefKind.Ref or RefKind.Out) ||
                input.Value is not (ILocalReferenceOperation { Local.RefKind: RefKind.None } or
                    IParameterReferenceOperation { Parameter.RefKind: RefKind.None }) ||
                ReferencedStorage(input.Value) is not { } cell || !cells.Add(cell) ||
                !references.Contains(cell) && !CSharpOperationSemantics.IsScalar(input.Value.Type))
            { return false; }
        }
        return true;
    }

    private static bool IsForgettableCell(ITypeSymbol type, ISymbol symbol, IMethodSymbol owner, SemanticModel model,
        ImmutableArray<IOperation> original, CancellationToken cancellationToken)
    {
        if (type.SpecialType == SpecialType.System_String)
        {
            // Restoring a string cell after a callback need not restore its contents.
            return owner.MethodKind == MethodKind.Ordinary &&
                owner.Parameters.All(static parameter => parameter.RefKind == RefKind.None) &&
                (SourceBodyGraphs.StableCapture(symbol, owner, model, cancellationToken) ||
                    !owner.IsAsync && symbol is IParameterSymbol { Type.SpecialType: SpecialType.System_String } parameter &&
                    HasSeparateCaptureAndAssignmentBranches(parameter, original, cancellationToken));
        }
        return type.IsReferenceType || type.TypeKind == TypeKind.TypeParameter || IsForgettableCellStruct(type) ||
            type is INamedTypeSymbol { IsValueType: true, IsRefLikeType: false, DeclaringSyntaxReferences.IsEmpty: true } named &&
                (named.IsReadOnly || named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T);
    }

    // A top-level if/else can expose the cell on only one path. Keep every
    // assignment in the other arm and reject jumps that could reach both.
    private static bool HasSeparateCaptureAndAssignmentBranches(IParameterSymbol parameter, ImmutableArray<IOperation> original,
        CancellationToken cancellationToken)
    {
        if (original.IsDefaultOrEmpty || original.Length > MaximumWork ||
            original[0] is not IMethodBodyOperation { BlockBody: { } body })
        { return false; }
        var capture = original.OfType<IParameterReferenceOperation>().FirstOrDefault(use =>
            SymbolEqualityComparer.Default.Equals(use.Parameter, parameter) && WithinFunction(use, body));
        if (capture?.Syntax.Ancestors().OfType<IfStatementSyntax>().FirstOrDefault(statement => statement.Parent == body.Syntax)
            is not { Else: { } other } branch)
        { return false; }

        var inThen = branch.Statement.Span.Contains(capture.Syntax.Span);
        var captureBranch = inThen ? branch.Statement : other.Statement;
        var assignmentBranch = inThen ? other.Statement : branch.Statement;
        foreach (var operation in original)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (operation is IBranchOperation { BranchKind: BranchKind.GoTo })
            { return false; }
            if (operation is not IParameterReferenceOperation use || !SymbolEqualityComparer.Default.Equals(use.Parameter, parameter))
            { continue; }
            if (WithinFunction(use, body) && !captureBranch.Span.Contains(use.Syntax.Span) ||
                MayChange(use, 0) && !assignmentBranch.Span.Contains(use.Syntax.Span))
            { return false; }
        }
        return true;
    }
}
