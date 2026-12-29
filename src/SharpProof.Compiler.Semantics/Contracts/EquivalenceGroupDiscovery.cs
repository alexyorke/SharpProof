namespace SharpProof.Compiler.Semantics;

internal static class EquivalenceGroupDiscovery
{
    internal static bool TryExtractEquivalenceId(AttributeData attribute, out string id)
    {
        attribute = ArgumentNullGuard.NotNull(attribute, nameof(attribute));
        if (attribute.ConstructorArguments.Length == 1 &&
            attribute.ConstructorArguments[0] is { Kind: TypedConstantKind.Primitive, Value: string value } &&
            !string.IsNullOrWhiteSpace(value))
        {
            id = value;
            return true;
        }

        id = string.Empty;
        return false;
    }

    internal static bool ValidateSignatureCompatibility(
        IMethodSymbol anchor,
        IMethodSymbol candidate,
        out string reason)
    {
        anchor = ArgumentNullGuard.NotNull(anchor, nameof(anchor));
        candidate = ArgumentNullGuard.NotNull(candidate, nameof(candidate));

        if (anchor.IsStatic != candidate.IsStatic)
        {
            reason = "methods must both be static or both be instance methods";
            return false;
        }

        if (!anchor.IsStatic && !SymbolEqualityComparer.Default.Equals(anchor.ContainingType, candidate.ContainingType))
        {
            reason = "instance methods must belong to the same containing type";
            return false;
        }

        if (anchor.TypeParameters.Length != candidate.TypeParameters.Length)
        {
            reason = "generic type parameter counts do not match";
            return false;
        }

        if (anchor.ReturnsVoid != candidate.ReturnsVoid ||
            anchor.ReturnsByRef != candidate.ReturnsByRef ||
            anchor.ReturnsByRefReadonly != candidate.ReturnsByRefReadonly ||
            (!anchor.ReturnsVoid && !SymbolEqualityComparer.Default.Equals(anchor.ReturnType, candidate.ReturnType)))
        {
            var expectedReturn = anchor.ReturnsVoid ? "void" : anchor.ReturnType.Name;
            var actualReturn = candidate.ReturnsVoid ? "void" : candidate.ReturnType.Name;
            reason = "return type '" + actualReturn + "' does not match '" + expectedReturn + "'";
            return false;
        }

        if (anchor.Parameters.Length != candidate.Parameters.Length)
        {
            reason = "parameter count (" + candidate.Parameters.Length.ToString(CultureInfo.InvariantCulture) +
                ") does not match (" + anchor.Parameters.Length.ToString(CultureInfo.InvariantCulture) + ")";
            return false;
        }

        for (var index = 0; index < anchor.Parameters.Length; index++)
        {
            var expectedParameter = anchor.Parameters[index];
            var actualParameter = candidate.Parameters[index];
            if (expectedParameter.RefKind != actualParameter.RefKind)
            {
                reason = "parameter " + index.ToString(CultureInfo.InvariantCulture) + " ref kind does not match";
                return false;
            }

            if (!SymbolEqualityComparer.Default.Equals(expectedParameter.Type, actualParameter.Type))
            {
                reason = "parameter " + index.ToString(CultureInfo.InvariantCulture) +
                    " type '" + actualParameter.Type.Name +
                    "' does not match '" + expectedParameter.Type.Name + "'";
                return false;
            }
        }

        reason = string.Empty;
        return true;
    }
}
