using System.Text;

namespace SharpProof.Compiler.Semantics;

// A canonical structural rendering of a contract condition. Parameters are
// identified by ordinal, so companion and override conditions written over
// differently named parameters compare equal when their operations match.
internal static class ContractStructuralKey
{
    // Tuple element labels are not part of a constructed member's type.
    private static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.ExpandValueTuple);

    internal static string Create(IOperation operation, IMethodSymbol? instanceCompanion, INamedTypeSymbol? containingType)
    {
        operation = ArgumentNullGuard.NotNull(operation, nameof(operation));
        var builder = new StringBuilder();
        Dictionary<ISymbol, int>? patternLocals = null;
        Append(builder, operation, instanceCompanion, containingType, ref patternLocals);
        return builder.ToString();
    }

    // Documentation IDs qualify open type parameters by their declaring
    // method. Use their positions so overrides may rename those parameters.
    private static void AppendType(StringBuilder builder, ITypeSymbol type, INamedTypeSymbol? containingType)
    {
        foreach (var part in type.ToDisplayParts(TypeFormat))
        {
            if (part.Symbol is ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Type } formal &&
                TypeArgument(containingType, formal) is { } argument)
            {
                // The operation comes from the original declaration. The
                // dispatch slot may instead be inherited from e.g. Base<string>.
                AppendType(builder, argument, null);
            }
            // Dynamic and object close a generic parameter with the same CLR
            // type. Dynamic invocations have a separate operation kind.
            else if (part.Symbol is IDynamicTypeSymbol or INamedTypeSymbol { SpecialType: SpecialType.System_Object })
            { builder.Append("object"); }
            else if (part.Symbol is ITypeParameterSymbol parameter)
            {
                if (parameter.TypeParameterKind == TypeParameterKind.Type)
                { builder.Append(CompilerIdentityBridge.CreateTypeDisplay(parameter.ContainingType)); }
                builder.Append(parameter.TypeParameterKind).Append('#').Append(parameter.Ordinal);
            }
            else
            {
                if (part.Symbol is INamedTypeSymbol named)
                { builder.Append('[').Append(named.ContainingAssembly?.Identity).Append(']'); }
                builder.Append(part.ToString());
            }
        }
    }

    private static ITypeSymbol? TypeArgument(INamedTypeSymbol? containingType, ITypeParameterSymbol formal)
    {
        for (var current = containingType; current != null; current = current.ContainingType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, formal.ContainingType))
            { return current.TypeArguments[formal.Ordinal]; }
        }
        return null;
    }

    private static void AppendMember(StringBuilder builder, ISymbol member, INamedTypeSymbol? containingType, bool dispatch = false)
    {
        var bound = member;
        if (dispatch || member is IMethodSymbol or IPropertySymbol && member.IsOverride && member.IsSealed)
        {
            // An override and its base declaration use the same dispatch slot.
            // Keep the type arguments of the call, including constructed methods.
            while (member is IMethodSymbol { OverriddenMethod: { } methodSlot })
            { member = methodSlot; }
            while (member is IPropertySymbol { OverriddenProperty: { } propertySlot })
            { member = propertySlot; }
            builder.Append(" virtual");
            // A covariant return can change which operator binds at the call
            // site even though the runtime implementation is the same.
            AppendType(builder, bound is IMethodSymbol call ? call.ReturnType : ((IPropertySymbol)bound).Type, containingType);
        }
        builder.Append(' ').Append(member.OriginalDefinition.GetDocumentationCommentId());
        if (member.ContainingType is { IsGenericType: true } owner)
        {
            builder.Append(" on ");
            AppendType(builder, owner, containingType);
        }
        if (bound is IMethodSymbol { IsGenericMethod: true } method)
        {
            foreach (var argument in method.TypeArguments)
            {
                builder.Append(" of ");
                AppendType(builder, argument, containingType);
            }
        }
    }

    private static ITypeSymbol NumericType(ITypeSymbol type, CSharpCompilation compilation)
    {
        type = ArgumentNullGuard.NotNull(type, nameof(type));
        compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        { type = nullable.TypeArguments[0]; }
        type = (type as INamedTypeSymbol)?.EnumUnderlyingType ?? type;
        // char and ushort have the same range despite requiring an explicit cast.
        return type.SpecialType == SpecialType.System_Char ? compilation.GetSpecialType(SpecialType.System_UInt16) : type;
    }

    private static void Append(StringBuilder builder, IOperation operation, IMethodSymbol? instanceCompanion, INamedTypeSymbol? containingType,
        ref Dictionary<ISymbol, int>? patternLocals)
    {
        builder = ArgumentNullGuard.NotNull(builder, nameof(builder));
        operation = ArgumentNullGuard.NotNull(operation, nameof(operation));
        // Only the companion's own parameters have an explicit receiver
        // before the target parameters. A nested lambda has its own ordinals.
        var offset = 0;
        if (instanceCompanion != null && operation is IParameterReferenceOperation reference &&
            reference.Parameter.ContainingSymbol is IMethodSymbol owner &&
            ContractClauseInventoryBuilder.HaveSameDefinition(owner, instanceCompanion))
        {
            if (reference.Parameter.Ordinal == 0)
            {
                builder.Append('(').Append(OperationKind.InstanceReference).Append(')');
                return;
            }
            offset = 1;
        }
        // A pattern can rename its bindings, or swap their names without
        // changing the later expression's spelling. Identify each binding by
        // its position in the normalized tree, including unbound siblings.
        var declaredLocal = operation switch
        {
            IDeclarationPatternOperation declaration => declaration.DeclaredSymbol,
            IRecursivePatternOperation recursivePattern => recursivePattern.DeclaredSymbol,
            IListPatternOperation listPattern => listPattern.DeclaredSymbol,
            _ => null
        };
        if (declaredLocal != null)
        {
            patternLocals ??= new(SymbolEqualityComparer.Default);
            patternLocals[declaredLocal] = builder.Length;
        }
        builder.Append('(').Append(operation.Kind);
        switch (operation)
        {
            case IParameterReferenceOperation parameter:
                builder.Append(" p").Append(parameter.Parameter.Ordinal - offset);
                // Ordinals restart in each lambda. Count the declarations
                // between this reference and the parameter's own scope.
                for (var parent = parameter.Parent; parent != null; parent = parent.Parent)
                {
                    if (parent is IAnonymousFunctionOperation lambda)
                    {
                        if (SymbolEqualityComparer.Default.Equals(lambda.Symbol, parameter.Parameter.ContainingSymbol))
                        { break; }
                        builder.Append(" outer");
                    }
                }
                break;
            case ILocalReferenceOperation local:
                if (patternLocals != null && patternLocals.TryGetValue(local.Local, out var position))
                { builder.Append(" pattern#").Append(position); }
                else
                { builder.Append(" l:").Append(local.Local.Name); }
                break;
            case IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } }:
                // Roslyn converts the null to the input type, which differs
                // between a companion receiver and an override's `this`.
                builder.Append(" null)");
                return;
            case IDefaultValueOperation { Type: { } defaultType }:
                AppendType(builder, defaultType, containingType);
                break;
            case ITypeOfOperation typeOf:
                AppendType(builder, typeOf.TypeOperand, containingType);
                break;
            case IIsTypeOperation test:
                AppendType(builder, test.TypeOperand, containingType);
                break;
            case ITypePatternOperation typePattern:
                AppendType(builder, typePattern.MatchedType, containingType);
                break;
            case IDeclarationPatternOperation { MatchedType: { } declared }:
                AppendType(builder, declared, containingType);
                break;
            case IRecursivePatternOperation { Syntax: RecursivePatternSyntax { Type: not null } } recursive:
                AppendType(builder, recursive.MatchedType, containingType);
                break;
            case IRelationalPatternOperation relational:
                builder.Append(' ').Append(relational.OperatorKind);
                break;
            case IBinaryPatternOperation pattern:
                builder.Append(' ').Append(pattern.OperatorKind);
                break;
            case IIncrementOrDecrementOperation increment:
                builder.Append(increment.IsPostfix ? " postfix" : " prefix").Append(increment.IsChecked ? " checked" : string.Empty);
                break;
            case IEventAssignmentOperation subscription:
                builder.Append(subscription.Adds ? " add" : " remove");
                break;
            case ICompoundAssignmentOperation assignment:
                var checkedStore = assignment.IsChecked ||
                    (assignment.OperatorKind is BinaryOperatorKind.LeftShift or BinaryOperatorKind.UnsignedRightShift &&
                    assignment.Target.Type is { } storage &&
                    assignment.SemanticModel?.Compilation is CSharpCompilation context &&
                    (NumericType(storage, context).SpecialType is SpecialType.System_SByte or SpecialType.System_Int16 ||
                     (assignment.OperatorKind == BinaryOperatorKind.LeftShift &&
                      NumericType(storage, context).SpecialType is SpecialType.System_Byte or SpecialType.System_UInt16)) &&
                    CSharpOperationSemantics.CheckedContext(assignment, context.Options.CheckOverflow) == true);
                builder.Append(' ').Append(assignment.OperatorKind).Append(checkedStore ? " checked" : string.Empty);
                break;
            case IBinaryOperation binary:
                builder.Append(' ').Append(binary.OperatorKind).Append(binary.IsChecked ? " checked" : string.Empty);
                break;
            case IUnaryOperation unary:
                builder.Append(' ').Append(unary.OperatorKind).Append(unary.IsChecked ? " checked" : string.Empty);
                break;
            case IMemberReferenceOperation member:
                // The same symbol can be invoked virtually or directly via base.
                var dispatch = member is IMethodReferenceOperation { IsVirtual: true } ||
                    member is IPropertyReferenceOperation { Property: { IsVirtual: true } or { IsOverride: true } or { IsAbstract: true } } &&
                    member.Instance?.Syntax is not BaseExpressionSyntax;
                AppendMember(builder, member.Member, containingType, dispatch);
                break;
            case IInvocationOperation invocation:
                AppendMember(builder, invocation.TargetMethod, containingType, invocation.IsVirtual);
                break;
            case IObjectCreationOperation { Constructor: { } constructor }:
                AppendMember(builder, constructor, containingType);
                break;
            case IArgumentOperation argument:
                // Children are in evaluation order even for reordered named arguments.
                builder.Append(" to ").Append(argument.Parameter?.Ordinal);
                break;
            case IConversionOperation conversion:
                builder.Append(conversion.IsTryCast ? " as " : " ");
                if (conversion.Type != null)
                { AppendType(builder, conversion.Type, containingType); }
                // Roslyn omits IsChecked on enum and lifted numeric casts.
                var overflowChecked = conversion.IsChecked || (!conversion.IsImplicit &&
                    conversion.Operand.Type is { } source && conversion.Type is { } target &&
                    conversion.SemanticModel?.Compilation is CSharpCompilation compilation &&
                    NumericType(target, compilation) is { SpecialType: not (SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal) } destination &&
                    NumericType(source, compilation) is { SpecialType: not SpecialType.System_Decimal } operand &&
                    compilation.ClassifyConversion(operand, destination) is { IsNumeric: true, IsExplicit: true } &&
                    CSharpOperationSemantics.CheckedContext(conversion, compilation.Options.CheckOverflow) == true);
                builder.Append(overflowChecked ? " checked" : string.Empty);
                break;
        }
        // A concrete default may be constant even when the corresponding
        // generic default was not. Its substituted type already fixes the value.
        if (operation is not IDefaultValueOperation && operation.ConstantValue is { HasValue: true } constant)
        {
            builder.Append(" =").Append(operation.Type?.SpecialType).Append(':')
                .Append(Convert.ToString(constant.Value, System.Globalization.CultureInfo.InvariantCulture));
        }
        foreach (var child in operation.ChildOperations)
        {
            Append(builder, child, instanceCompanion, containingType, ref patternLocals);
        }
        builder.Append(')');
    }
}
