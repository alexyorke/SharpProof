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
        var targets = ImmutableArray.CreateBuilder<(IOperation Target, bool AddressFirst)>(tuple.Elements.Length);
        for (var index = 0; index < tuple.Elements.Length; index++)
        {
            if (method.Parameters[index + first] is not { RefKind: RefKind.Out, Type: var type } ||
                !TryCollectTupleTargets(tuple.Elements[index], type, targets, depth + 1))
            { return null; }
        }
        if (targets.Any(static leaf => leaf.Target is not (ILocalReferenceOperation or IDiscardOperation)))
        { return null; }
        var declaredHere = !method.DeclaringSyntaxReferences.IsEmpty;
        if (declaredHere
                ? (TypeInitializationFree?.Invoke(method.ContainingType) != true && Calls?.HasNoNestedFieldInitialization(method.ContainingType) != true) || HasNoPreconditions?.Invoke(method, _context) != true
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
        StoreTupleElements(targets.ToImmutable(), call, depth, byCall: true);
        return new(Unknown(operation, call.Continuation, _context.Type(operation.Type)), call.Continuation, FrontendSubsetClassification.Exact);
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
