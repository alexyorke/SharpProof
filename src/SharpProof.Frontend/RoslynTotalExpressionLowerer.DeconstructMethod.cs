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
            DeconstructMethod(operation) is not { } method || !CanInvokeDeconstruct(valueType, method, tuple.Elements.Length))
        { return null; }
        var first = method.IsExtensionMethod ? 1 : 0;
        var targets = ImmutableArray.CreateBuilder<TupleTarget>(tuple.Elements.Length);
        for (var index = 0; index < tuple.Elements.Length; index++)
        {
            if (method.Parameters[index + first] is not { RefKind: RefKind.Out, Type: var type } ||
                !TryCollectTupleTargets(tuple.Elements[index], type, targets, depth + 1))
            { return null; }
        }
        var collected = targets.ToImmutable();
        if (!AdmitTupleTargets(collected, operation, out _, out _))
        { return null; }
        if (PinTupleArrayTargets(collected, operation, ref block, depth, addressAll: true) is { } failed)
        { return failed; }
        var lowered = LowerBodyValue(operation.Value, block, depth + 1);
        if (!lowered.Classification.IsExact)
        { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
        block = lowered.Continuation;
        if (!method.IsExtensionMethod && (_context.SpecializeSourceType(valueType) ?? valueType).IsReferenceType)
        { block = CheckReceiver(operation, lowered.Value, block); }
        var continuation = EmitDeconstructCall(operation, method, lowered.Value, block);
        var stored = StoreTupleElements(collected, new(lowered.Value, continuation, FrontendSubsetClassification.Exact), depth, byCall: true);
        if (!stored.Classification.IsExact)
        { return Approximate(operation, stored.Continuation, stored.Classification.Abstention); }
        return new(Unknown(operation, stored.Continuation, _context.Type(operation.Type)), stored.Continuation, FrontendSubsetClassification.Exact);
    }

    private bool CanInvokeDeconstruct(ITypeSymbol valueType, IMethodSymbol method, int elementCount)
    {
        var receiverType = _context.SpecializeSourceType(valueType) ?? valueType;
        var extension = method.IsExtensionMethod;
        var first = extension ? 1 : 0;
        var declaredHere = !method.DeclaringSyntaxReferences.IsEmpty;
        return method is { Name: "Deconstruct", ReturnsVoid: true } &&
            !IsSharpProofApi(method.ContainingNamespace) && !method.ContainingType.IsExtension &&
            method.IsStatic == extension && method.Parameters.Length == elementCount + first &&
            CSharpOperationSemantics.IsValueDomain(valueType) &&
            (!extension || method.Parameters[0].RefKind == RefKind.None &&
                SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, valueType)) &&
            (extension || method.IsReadOnly || !CSharpOperationSemantics.IsMutableModeledStruct(receiverType)) &&
            (declaredHere
                ? (TypeInitializationFree?.Invoke(method.ContainingType) == true || Calls?.HasNoNestedFieldInitialization(method.ContainingType) == true) &&
                    (method.IsImplicitlyDeclared && method.ContainingType.IsRecord || HasNoPreconditions?.Invoke(method, _context) == true)
                : MetadataCallee?.Invoke(method) == null);
    }

    private IrBlockId EmitDeconstructCall(IOperation operation, IMethodSymbol method, IrTerm receiver, IrBlockId block)
    {
        var extension = method.IsExtensionMethod;
        var first = extension ? 1 : 0;
        var values = ImmutableArray.CreateBuilder<IrTerm>(method.Parameters.Length);
        if (extension)
        { values.Add(receiver); }
        foreach (var parameter in method.Parameters.Skip(first))
        { values.Add(CSharpOperationSemantics.DefaultValue(_factory, _context.Type(parameter.Type))); }
        var declaredHere = !method.DeclaringSyntaxReferences.IsEmpty;
        var dispatched = method.IsVirtual || method.IsAbstract || method.IsOverride || method.ContainingType.TypeKind == TypeKind.Interface;
        return EmitOpaqueCall(operation, method, values.MoveToImmutable(), block, null,
            (dispatched || declaredHere ? null : OpaqueEffects?.Invoke(method)) ?? IrOpaqueCallEffects.All).Continuation;
    }

    private bool AdmitTupleTargets(ImmutableArray<TupleTarget> targets, IOperation operation, out bool hasParameters, out bool hasLocations)
    {
        hasParameters = targets.Any(static leaf => leaf.Target is IParameterReferenceOperation);
        hasLocations = targets.Any(static leaf => leaf.Target is IMemberReferenceOperation or IArrayElementReferenceOperation);
        if (hasLocations && (RootBody?.Invoke() != true || operation.Parent is not IExpressionStatementOperation))
        { return false; }
        if (!hasParameters)
        { return true; }
        var captures = _context.OwnerCapturedStorage(Spend, Calls);
        return !captures.IsDefault && !targets.Any(leaf => leaf.Target is IParameterReferenceOperation parameter &&
            captures.Contains(parameter.Parameter, SymbolEqualityComparer.Default));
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
