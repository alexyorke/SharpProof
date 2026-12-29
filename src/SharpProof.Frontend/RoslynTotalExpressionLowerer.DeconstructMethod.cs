using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Frontend.Host;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? DeconstructCall(IDeconstructionAssignmentOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var target = operation.Target is IDeclarationExpressionOperation declaration ? declaration.Expression : operation.Target;
        if (operation.Value.Type is not { IsTupleType: false } valueType || target is not ITupleOperation tuple ||
            DeconstructMethod(operation) is not { Name: "Deconstruct", ReturnsVoid: true } method ||
            IsSharpProofApi(method.ContainingNamespace) || method.ContainingType.IsExtension)
        { return null; }
        var receiverType = _context.SpecializeSourceType(valueType) ?? valueType;
        var extension = method.IsExtensionMethod;
        var first = extension ? 1 : 0;
        if (method.IsStatic != extension || method.Parameters.Length != tuple.Elements.Length + first ||
            !CSharpOperationSemantics.IsValueDomain(valueType) ||
            extension && (method.Parameters[0].RefKind != RefKind.None ||
                !SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, valueType)) ||
            !extension && !method.IsReadOnly && CSharpOperationSemantics.IsMutableModeledStruct(receiverType))
        { return null; }
        var targets = ImmutableArray.CreateBuilder<IOperation>(tuple.Elements.Length);
        for (var index = 0; index < tuple.Elements.Length; index++)
        {
            var element = tuple.Elements[index] is IDeclarationExpressionOperation declared ? declared.Expression : tuple.Elements[index];
            if (method.Parameters[index + first] is not { RefKind: RefKind.Out, Type: var type } ||
                !CSharpOperationSemantics.IsValueDomain(type) ||
                element is not IDiscardOperation &&
                    !(element is ILocalReferenceOperation { Local: { RefKind: RefKind.None, IsFixed: false, HasConstantValue: false } } local &&
                        SymbolEqualityComparer.Default.Equals(local.Type, type) && TryStorage(local, out _)))
            { return null; }
            targets.Add(element);
        }
        var declaredHere = !method.DeclaringSyntaxReferences.IsEmpty;
        if (declaredHere
                ? TypeInitializationFree?.Invoke(method.ContainingType) != true || HasNoPreconditions?.Invoke(method, _context) != true
                : MetadataCallee?.Invoke(method) != null)
        { return null; }
        var lowered = LowerBodyValue(operation.Value, block, depth + 1);
        if (!lowered.Classification.IsExact)
        { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
        block = lowered.Continuation;
        if (!extension && receiverType.IsReferenceType)
        { block = CheckReceiver(operation, lowered.Value, block); }
        var values = ImmutableArray.CreateBuilder<IrTerm>(method.Parameters.Length);
        if (extension)
        { values.Add(lowered.Value); }
        foreach (var parameter in method.Parameters.Skip(first))
        { values.Add(CSharpOperationSemantics.DefaultValue(_factory, _context.Type(parameter.Type))); }
        var dispatched = method.IsVirtual || method.IsAbstract || method.IsOverride || method.ContainingType.TypeKind == TypeKind.Interface;
        var call = EmitOpaqueCall(operation, method, values.MoveToImmutable(), block, null,
            (dispatched || declaredHere ? null : OpaqueEffects?.Invoke(method)) ?? IrOpaqueCallEffects.All);
        StoreUnknownElements(targets.MoveToImmutable(), call.Continuation, byCall: true);
        var result = _context.Temporary(_context.Type(operation.Type));
        _builder!.Havoc(call.Continuation, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, result);
        return new(_factory.Variable(result), call.Continuation, FrontendSubsetClassification.Exact);
    }

    private IMethodSymbol? DeconstructMethod(IDeconstructionAssignmentOperation operation)
    {
        var syntax = operation.Syntax;
        var model = _context.Compilation is { } compilation ? CompilationModelProvider.GetSemanticModel(compilation, syntax.SyntaxTree) : null;
        return (syntax is AssignmentExpressionSyntax assignment
            ? model?.GetDeconstructionInfo(assignment)
            : model?.GetDeconstructionInfo((ForEachVariableStatementSyntax)syntax.Parent!))?.Method;
    }
}
