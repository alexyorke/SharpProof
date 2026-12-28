namespace SharpProof.Analyzer;

internal static class InvalidContractArgumentDiagnostics
{
    internal static Diagnostic Create(ContractIntrinsicViolation violation)
    {
        violation = RepositoryParameterGuard.ValidateInitialized(violation, violation.Operation is null, nameof(violation), "Value must be initialized.");

        var (argument, reason) =
            AnalyzerDiagnosticCatalog.DescribeIntrinsicViolation(
                violation.Failure,
                violation.Intrinsic);
        if (violation.Intrinsic == ContractIntrinsic.Result && violation.Failure == ContractBindingFailure.InvalidIntrinsicSignature)
        {
            return Diagnostic.Create(
                GeneratedDiagnosticDescriptors.InvalidContractArgumentRule,
                violation.Operation.Syntax.GetLocation(),
                properties: ImmutableDictionary<string, string?>.Empty.Add("SharpProof.FixKind", "ResultReturnType"),
                messageArgs: ["Contract.Result", argument, reason]);
        }
        return Create(
            "Contract." + violation.Intrinsic,
            argument,
            reason,
            violation.Operation.Syntax.GetLocation());
    }

    internal static Diagnostic Create(string attributeName, string argument, string reason, Location location)
    {
        argument = RepositoryParameterGuard.NotNull(argument, nameof(argument));
        attributeName = RepositoryParameterGuard.NotNull(attributeName, nameof(attributeName));
        location = RepositoryParameterGuard.NotNull(location, nameof(location));
        reason = RepositoryParameterGuard.NotNull(reason, nameof(reason));
        return Create(attributeName, argument, reason, location, ImmutableDictionary<string, string?>.Empty);
    }

    internal static Diagnostic Create(
        string attributeName,
        string argument,
        string reason,
        Location location,
        ImmutableDictionary<string, string?> properties)
    {
        argument = RepositoryParameterGuard.NotNull(argument, nameof(argument));
        attributeName = RepositoryParameterGuard.NotNull(attributeName, nameof(attributeName));
        location = RepositoryParameterGuard.NotNull(location, nameof(location));
        reason = RepositoryParameterGuard.NotNull(reason, nameof(reason));
        properties = RepositoryParameterGuard.NotNull(properties, nameof(properties));
        return Diagnostic.Create(
                GeneratedDiagnosticDescriptors.InvalidContractArgumentRule,
                location,
                properties: properties,
                messageArgs: [attributeName, argument, reason]);
    }
}
