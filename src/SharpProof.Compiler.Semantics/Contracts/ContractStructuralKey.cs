using System.Text;

namespace SharpProof.Compiler.Semantics;

// A canonical structural rendering of a contract condition. Parameters are
// identified by ordinal, so companion and override conditions written over
// differently named parameters compare equal when their operations match.
internal static class ContractStructuralKey
{
    internal static string Create(IOperation operation, IMethodSymbol? instanceCompanion)
    {
        operation = ArgumentNullGuard.NotNull(operation, nameof(operation));
        var builder = new StringBuilder();
        Append(builder, operation, instanceCompanion);
        return builder.ToString();
    }

    // Documentation IDs qualify open type parameters by their declaring
    // method. Use their positions so overrides may rename those parameters.
    private static void AppendType(StringBuilder builder, ITypeSymbol type)
    {
        builder.Append(' ');
        foreach (var part in type.ToDisplayParts(SymbolDisplayFormat.FullyQualifiedFormat))
        {
            if (part.Symbol is ITypeParameterSymbol parameter)
            {
                builder.Append(parameter.TypeParameterKind).Append('#').Append(parameter.Ordinal);
            }
            else
            {
                if (part.Symbol is INamedTypeSymbol named)
                { builder.Append('[').Append(named.ContainingAssembly.Identity).Append(']'); }
                builder.Append(part.ToString());
            }
        }
    }

    private static void Append(StringBuilder builder, IOperation operation, IMethodSymbol? instanceCompanion)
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
        builder.Append('(').Append(operation.Kind);
        switch (operation)
        {
            case IParameterReferenceOperation parameter:
                builder.Append(" p").Append(parameter.Parameter.Ordinal - offset);
                break;
            case ILocalReferenceOperation local:
                builder.Append(" l:").Append(local.Local.Name);
                break;
            case IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } }:
                // Roslyn converts the null to the input type, which differs
                // between a companion receiver and an override's `this`.
                builder.Append(" null)");
                return;
            case ITypeOfOperation typeOf:
                AppendType(builder, typeOf.TypeOperand);
                break;
            case IIsTypeOperation test:
                AppendType(builder, test.TypeOperand);
                break;
            case ITypePatternOperation typePattern:
                AppendType(builder, typePattern.MatchedType);
                break;
            case IDeclarationPatternOperation { MatchedType: { } declared }:
                AppendType(builder, declared);
                break;
            case IRecursivePatternOperation { Syntax: RecursivePatternSyntax { Type: not null } } recursive:
                AppendType(builder, recursive.MatchedType);
                break;
            case IRelationalPatternOperation relational:
                builder.Append(' ').Append(relational.OperatorKind);
                break;
            case IBinaryPatternOperation pattern:
                builder.Append(' ').Append(pattern.OperatorKind);
                break;
            case IBinaryOperation binary:
                builder.Append(' ').Append(binary.OperatorKind).Append(binary.IsChecked ? " checked" : string.Empty);
                break;
            case IUnaryOperation unary:
                builder.Append(' ').Append(unary.OperatorKind).Append(unary.IsChecked ? " checked" : string.Empty);
                break;
            case IMemberReferenceOperation member:
                builder.Append(' ').Append(member.Member.OriginalDefinition.GetDocumentationCommentId());
                break;
            case IInvocationOperation invocation:
                builder.Append(' ').Append(invocation.TargetMethod.OriginalDefinition.GetDocumentationCommentId());
                break;
            case IConversionOperation conversion:
                builder.Append(' ').Append(conversion.Type?.GetDocumentationCommentId())
                    .Append(conversion.IsChecked ? " checked" : string.Empty);
                break;
        }
        if (operation.ConstantValue is { HasValue: true } constant)
        {
            builder.Append(" =").Append(operation.Type?.SpecialType).Append(':')
                .Append(Convert.ToString(constant.Value, System.Globalization.CultureInfo.InvariantCulture));
        }
        foreach (var child in operation.ChildOperations)
        {
            Append(builder, child, instanceCompanion);
        }
        builder.Append(')');
    }
}
