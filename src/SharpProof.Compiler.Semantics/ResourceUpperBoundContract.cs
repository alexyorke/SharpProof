namespace SharpProof.Compiler.Semantics;

internal static class ResourceUpperBoundContract
{
    internal static ResourceBoundConstraint? Decode(IMethodSymbol method, AttributeData attribute, CancellationToken cancellationToken)
    {
        method = ArgumentNullGuard.NotNull(method, nameof(method));
        attribute = ArgumentNullGuard.NotNull(attribute, nameof(attribute));
        cancellationToken.ThrowIfCancellationRequested();
        var arguments = attribute.ConstructorArguments;
        if (method.MethodKind != MethodKind.Ordinary || arguments.Length != 4 ||
            arguments.Any(static argument => argument.Kind == TypedConstantKind.Error) ||
            arguments[0].Value is not int metricValue || !Enum.IsDefined(typeof(ResourceCostMetric), metricValue) ||
            arguments[1].Value is not long constant || constant < 0 ||
            arguments[3].Value is not long coefficient || coefficient < 0)
        { return null; }
        var metric = (ResourceCostMetric)metricValue;
        string? growth = null;
        if (!attribute.NamedArguments.IsEmpty)
        {
            if (attribute.NamedArguments.Length != 1 || attribute.NamedArguments[0].Key != "Growth" ||
                attribute.NamedArguments[0].Value.Value is not string order || constant != 0 ||
                metric is not (ResourceCostMetric.LoopBodyEntries or ResourceCostMetric.ArrayAllocations or ResourceCostMetric.AllocatedElements))
            { return null; }
            growth = order;
        }
        ResourceExpression upper = ResourceExpression.Literal(constant);
        if (arguments[2].Value is null)
        {
            if (coefficient != 0 || growth is not (null or "O(1)"))
            { return null; }
            return growth is null ? new(metric, upper) : new(metric, ResourceExpression.Literal(1)) { IsAsymptotic = true };
        }
        if (arguments[2].Value is not string size || string.IsNullOrWhiteSpace(size) || coefficient == 0)
        { return null; }
        var sequenceLength = size.EndsWith(".Length", StringComparison.Ordinal);
        var name = sequenceLength ? size.Substring(0, size.Length - ".Length".Length) : size;
        var parameter = method.Parameters.FirstOrDefault(parameter => parameter.Name == name);
        if (parameter is null || parameter.RefKind != RefKind.None || parameter.Name.Length == 0 ||
            parameter.Name.Length > ResourceExpression.MaximumTextLength || parameter.Name.Any(static value => char.IsControl(value)))
        { return null; }
        ResourceInputKind inputKind;
        long maximum;
        if (sequenceLength && parameter.Type is IArrayTypeSymbol { IsSZArray: true, Rank: 1 })
        {
            inputKind = ResourceInputKind.ArrayLength;
            maximum = int.MaxValue;
        }
        else if (sequenceLength && parameter.Type.SpecialType == SpecialType.System_String)
        {
            inputKind = ResourceInputKind.StringLength;
            maximum = int.MaxValue;
        }
        else if (!sequenceLength && parameter.Type.SpecialType is SpecialType.System_Int32 or SpecialType.System_Int64)
        {
            inputKind = ResourceInputKind.NonNegativeScalar;
            maximum = parameter.Type.SpecialType == SpecialType.System_Int32 ? int.MaxValue : long.MaxValue;
        }
        else
        { return null; }
        var input = ResourceExpression.InputSize(new ResourceInput(parameter.Ordinal, inputKind, parameter.Name, maximum));
        if (growth is not null)
        {
            if (coefficient != 1)
            { return null; }
            var representative = growth switch
            {
                "O(log(n))" => ResourceExpression.Geometric(input, 2, false, cancellationToken),
                "O(n)" => input,
                "O(n * log(n))" => ResourceExpression.Multiply(input, ResourceExpression.Geometric(input, 2, false, cancellationToken)),
                "O(n^2)" => ResourceExpression.Multiply(input, input),
                _ => null
            };
            return representative is null ? null : new(metric, representative) { IsAsymptotic = true };
        }
        upper = ResourceExpression.Add(ResourceExpression.Multiply(input, ResourceExpression.Literal(coefficient)), upper);
        return new(metric, upper);
    }
}
