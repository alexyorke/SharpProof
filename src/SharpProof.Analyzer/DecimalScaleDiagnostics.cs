using System.Numerics;

namespace SharpProof.Analyzer;

internal static class DecimalScaleDiagnostics
{
    internal static readonly DiagnosticDescriptor Rule = new(
        "SP0079", AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0079_Title)),
        "{0}", "Safety", DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0079_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0079");

    private static readonly BigInteger MaximumCoefficient = (BigInteger.One << 96) - 1;

    // A value is an integer multiple of 10^-Scale. The coefficient bound
    // includes both signs. All arithmetic on the bound is mathematical.
    private readonly record struct Units(int Scale, BigInteger Maximum)
    {
        internal bool Fits(Units required)
        {
            return Scale <= required.Scale && Maximum * BigInteger.Pow(10, required.Scale - Scale) <= required.Maximum;
        }
    }

    internal static void Register(CompilationStartAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Compilation is null, nameof(context), "Value must be initialized.");
        var attribute = ContractApiIdentityResolver.ForCompilation(context.Compilation).ResolveAttribute(ContractApiCatalog.DecimalScale);
        if (attribute != null)
        { context.RegisterOperationBlockAction(block => Analyze(block, attribute)); }
    }

    private static void Analyze(OperationBlockAnalysisContext context, INamedTypeSymbol attribute)
    {
        RepositoryParameterGuard.RequireInitialized(context.Equals(default(OperationBlockAnalysisContext)), nameof(context), "Value must be initialized.");
        attribute = ArgumentNullGuard.NotNull(attribute, nameof(attribute));
        if (context.OwningSymbol is not IMethodSymbol method)
        { return; }
        var result = Read(method.GetReturnTypeAttributes(), attribute);
        foreach (var root in context.OperationBlocks)
        {
            if (root is IAttributeOperation ||
                AnalyzerGeneratedCodePolicy.IsGenerated(method, root.Syntax.SyntaxTree, context.Compilation, context.CancellationToken))
            { continue; }
            var inputs = new Dictionary<IParameterSymbol, Units>(SymbolEqualityComparer.Default);
            foreach (var parameter in method.Parameters)
            {
                if (Read(parameter.GetAttributes(), attribute) is { } units && parameter.RefKind == RefKind.None &&
                    parameter.Type.SpecialType == SpecialType.System_Decimal)
                { inputs.Add(parameter, units); }
            }
            foreach (var operation in root.DescendantsAndSelf())
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var changed = operation switch
                {
                    IAssignmentOperation assignment => assignment.Target,
                    IIncrementOrDecrementOperation increment => increment.Target,
                    IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } argument => argument.Value,
                    _ => null
                };
                if (changed is IParameterReferenceOperation parameter)
                { inputs.Remove(parameter.Parameter); }
            }
            foreach (var operation in root.DescendantsAndSelf())
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (operation is IReturnOperation { ReturnedValue: { } value } && result is { } required &&
                    !OperationAncestors.Of(operation).Any(static ancestor => ancestor is IAnonymousFunctionOperation or ILocalFunctionOperation))
                { Check(value, required); }
                if (operation is IArgumentOperation { Parameter: { } parameter } argument &&
                    Read(parameter.GetAttributes(), attribute) is { } expected)
                { Check(argument.Value, expected); }
            }

            void Check(IOperation value, Units required)
            {
                value = ArgumentNullGuard.NotNull(value, nameof(value));
                var actual = Evaluate(value, inputs, 0, context.CancellationToken);
                if (actual is { } proven && proven.Fits(required))
                { return; }
                var refuted = actual != null && value.ConstantValue.HasValue;
                var reason = refuted ? "DecimalScaleViolation" : "DecimalScaleUnproved";
                var properties = ImmutableDictionary<string, string?>.Empty.Add("Reason", reason)
                    .Add("Status", refuted ? "Refuted" : "Unknown")
                    .Add("Scale", required.Scale.ToString(CultureInfo.InvariantCulture))
                    .Add("MaximumUnits", required.Maximum.ToString(CultureInfo.InvariantCulture));
                context.ReportDiagnostic(Diagnostic.Create(Rule, value.Syntax.GetLocation(), properties, reason));
            }
        }
    }

    private static Units? Read(ImmutableArray<AttributeData> attributes, INamedTypeSymbol marker)
    {
        RepositoryParameterGuard.RequireInitialized(attributes.IsDefault, nameof(attributes), "Attributes must be initialized.");
        marker = ArgumentNullGuard.NotNull(marker, nameof(marker));
        foreach (var attribute in attributes)
        {
            if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, marker) &&
                attribute.ConstructorArguments.Length == 2 &&
                attribute.ConstructorArguments[0].Value is int scale && scale is >= 0 and <= 28 &&
                attribute.ConstructorArguments[1].Value is long maximum && maximum >= 0)
            { return new Units(scale, maximum); }
        }
        return null;
    }

    private static Units? Evaluate(IOperation value, Dictionary<IParameterSymbol, Units> inputs,
        int depth, CancellationToken cancellation)
    {
        value = ArgumentNullGuard.NotNull(value, nameof(value));
        inputs = ArgumentNullGuard.NotNull(inputs, nameof(inputs));
        cancellation.ThrowIfCancellationRequested();
        if (depth > 64 || value.Type?.SpecialType != SpecialType.System_Decimal)
        { return null; }
        if (value.ConstantValue is { HasValue: true, Value: decimal literal })
        {
            var bits = decimal.GetBits(literal);
            var scale = (bits[3] >> 16) & 255;
            var coefficient = (BigInteger)(uint)bits[0] + ((BigInteger)(uint)bits[1] << 32) + ((BigInteger)(uint)bits[2] << 64);
            while (scale > 0 && coefficient % 10 == 0)
            { coefficient /= 10; scale--; }
            return new Units(scale, coefficient);
        }
        if (value is IParameterReferenceOperation parameter && inputs.TryGetValue(parameter.Parameter, out var input))
        { return input; }
        if (value is IUnaryOperation { OperatorMethod: null, OperatorKind: UnaryOperatorKind.Plus or UnaryOperatorKind.Minus } unary)
        { return Evaluate(unary.Operand, inputs, depth + 1, cancellation); }
        if (value is not IBinaryOperation { OperatorMethod: null, IsLifted: false } binary ||
            Evaluate(binary.LeftOperand, inputs, depth + 1, cancellation) is not { } left ||
            Evaluate(binary.RightOperand, inputs, depth + 1, cancellation) is not { } right)
        { return null; }
        var scaleResult = Math.Max(left.Scale, right.Scale);
        BigInteger maximum;
        if (binary.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract)
        {
            maximum = left.Maximum * BigInteger.Pow(10, scaleResult - left.Scale) +
                right.Maximum * BigInteger.Pow(10, scaleResult - right.Scale);
        }
        else if (binary.OperatorKind == BinaryOperatorKind.Multiply)
        {
            scaleResult = left.Scale + right.Scale;
            maximum = left.Maximum * right.Maximum;
        }
        else if (binary.OperatorKind == BinaryOperatorKind.Divide && binary.RightOperand.ConstantValue.HasValue && right.Maximum > 0)
        {
            // A terminating decimal has a reduced denominator with no
            // prime factors other than two and five.
            var divisor = right.Maximum;
            var numerator = BigInteger.Pow(10, right.Scale);
            var common = BigInteger.GreatestCommonDivisor(numerator, divisor);
            divisor /= common;
            numerator /= common;
            var digits = 0;
            while (divisor != 1 && digits <= 28)
            {
                var factor = BigInteger.GreatestCommonDivisor(10, divisor);
                if (factor == 1)
                { return null; }
                numerator *= 10 / factor;
                divisor /= factor;
                digits++;
            }
            scaleResult = left.Scale + digits;
            maximum = left.Maximum * numerator;
        }
        else
        { return null; }
        return scaleResult <= 28 && maximum <= MaximumCoefficient ? new Units(scaleResult, maximum) : null;
    }
}
