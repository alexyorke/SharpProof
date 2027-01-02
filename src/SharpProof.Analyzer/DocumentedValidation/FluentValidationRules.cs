namespace SharpProof.Analyzer;

internal sealed class FluentRules
{
    public FluentRules(ImmutableDictionary<string, DeclaredValidation> properties, bool unknown, bool present)
    {
        Properties = RepositoryParameterGuard.NotNull(properties, nameof(properties));
        Unknown = unknown;
        Present = present;
    }

    public static FluentRules None { get; } = new(ImmutableDictionary<string, DeclaredValidation>.Empty, unknown: false, present: false);

    public ImmutableDictionary<string, DeclaredValidation> Properties { get; }

    public bool Unknown { get; }

    public bool Present { get; }

    public DeclaredValidation ForProperty(string name)
    {
        name = RepositoryParameterGuard.NotNull(name, nameof(name));
        return Unknown ? DeclaredValidation.Opaque :
            Properties.TryGetValue(name, out var rules) ? rules : DeclaredValidation.None;
    }
}

internal static class FluentValidationRules
{
    private static readonly ConditionalWeakTable<Compilation, Dictionary<ITypeSymbol, INamedTypeSymbol?>> Validators = new();

    internal static FluentRules ForRequest(Compilation compilation, ITypeSymbol request)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        request = RepositoryParameterGuard.NotNull(request, nameof(request));
        if (!Validators.GetValue(compilation, ValidatorsIn).TryGetValue(request, out var validator))
        {
            return FluentRules.None;
        }

        return validator is null
            ? new FluentRules(ImmutableDictionary<string, DeclaredValidation>.Empty, unknown: true, present: true)
            : ReadValidator(compilation, validator);
    }

    private static Dictionary<ITypeSymbol, INamedTypeSymbol?> ValidatorsIn(Compilation compilation)
    {
        var validators = new Dictionary<ITypeSymbol, INamedTypeSymbol?>(SymbolEqualityComparer.Default);
        foreach (var tree in compilation.SyntaxTrees)
        {
            if (!AnalyzedTrees.TryGetSemanticModel(compilation, tree, out var model) || model is null)
            {
                continue;
            }

            foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                if (declaration.BaseList is null || model.GetDeclaredSymbol(declaration) is not INamedTypeSymbol type)
                {
                    continue;
                }

                var current = type.BaseType;
                while (current is not null && !IsValidatorBase(current))
                {
                    current = current.BaseType;
                }

                if (current is { TypeArguments.Length: 1 })
                {
                    var request = current.TypeArguments[0];
                    if (!validators.TryGetValue(request, out var existing))
                    {
                        validators.Add(request, type);
                    }
                    else if (!SymbolEqualityComparer.Default.Equals(existing, type))
                    {
                        validators[request] = null;
                    }
                }
            }
        }

        return validators;
    }

    private static bool IsValidatorBase(INamedTypeSymbol? type)
    {
        return type is not null && type.Name is "AbstractValidator" or "Validator" &&
            NamespaceNames.Of(type.ContainingNamespace) is "FluentValidation" or "FastEndpoints";
    }

    private static bool HasUnknownBase(INamedTypeSymbol validator)
    {
        var current = validator.BaseType;
        while (IsValidatorBase(current))
        {
            current = current!.BaseType;
        }
        return current is not null && current.SpecialType != SpecialType.System_Object;
    }

    private static FluentRules ReadValidator(Compilation compilation, INamedTypeSymbol validator)
    {
        var rules = new Dictionary<string, DeclaredValidation>(StringComparer.Ordinal);
        var unknown = HasUnknownBase(validator) || validator.InstanceConstructors.Length > 1;
        foreach (var reference in validator.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax() is ClassDeclarationSyntax declaration &&
                AnalyzedTrees.TryGetSemanticModel(compilation, reference.SyntaxTree, out var model) && model is not null)
            {
                foreach (var constructor in declaration.Members.OfType<ConstructorDeclarationSyntax>())
                {
                    unknown |= !ReadConstructor(model, constructor, rules);
                }
            }
            else
            {
                unknown = true;
            }
        }

        return new FluentRules(rules.ToImmutableDictionary(StringComparer.Ordinal), unknown, present: true);
    }

    private static bool ReadConstructor(
        SemanticModel model,
        ConstructorDeclarationSyntax constructor,
        Dictionary<string, DeclaredValidation> rules)
    {
        if (constructor.Body is null)
        {
            return constructor.ExpressionBody is null;
        }

        foreach (var statement in constructor.Body.Statements)
        {
            var accepted = statement is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax call }
                ? ReadRule(model, call, rules)
                : statement is ExpressionStatementSyntax
                {
                    Expression: AssignmentExpressionSyntax
                    {
                        Left: IdentifierNameSyntax { Identifier.Text: "CascadeMode" }
                    }
                } || statement is ExpressionStatementSyntax
                {
                    Expression: AssignmentExpressionSyntax
                    {
                        Left: MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name.Identifier.Text: "CascadeMode" }
                    }
                };
            if (!accepted)
            {
                return false;
            }
        }

        return true;
    }

    private static bool ReadRule(
        SemanticModel model,
        InvocationExpressionSyntax call,
        Dictionary<string, DeclaredValidation> rules)
    {
        var chain = new List<InvocationExpressionSyntax>();
        InvocationExpressionSyntax? current = call;
        while (current is not null)
        {
            chain.Add(current);
            current = (current.Expression as MemberAccessExpressionSyntax)?.Expression as InvocationExpressionSyntax;
        }

        chain.Reverse();
        var root = chain[0];
        if (CallName(root) is not "RuleFor" || root.ArgumentList.Arguments.Count != 1 ||
            root.ArgumentList.Arguments[0].Expression is not LambdaExpressionSyntax lambda ||
            (lambda switch
            {
                SimpleLambdaExpressionSyntax simple => simple.Parameter.Identifier.Text,
                ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters: { Count: 1 } parameters } => parameters[0].Identifier.Text,
                _ => null
            }) is not { } parameterName ||
            lambda.Body is not MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax receiver } member ||
            receiver.Identifier.Text != parameterName ||
            model.GetSymbolInfo(member).Symbol is not IPropertySymbol property)
        {
            return false;
        }

        var integral = IntegralDomain.TryGet(property.Type, out _, out _);
        var rule = DeclaredValidation.None;
        foreach (var method in chain.Skip(1))
        {
            rule = rule.And(Method(model, method, integral));
        }

        rules[property.Name] = rules.TryGetValue(property.Name, out var existing) ? existing.And(rule) : rule;
        return true;
    }

    private static DeclaredValidation Method(SemanticModel model, InvocationExpressionSyntax call, bool integral)
    {
        var name = CallName(call);
        var arguments = call.ArgumentList.Arguments;

        if (name is "WithMessage" or "WithName" or "OverridePropertyName" or "WithErrorCode")
        {
            return DeclaredValidation.None;
        }

        if (name is "NotNull" or "NotEmpty")
        {
            return arguments.Count == 0 ? new DeclaredValidation(true, null, null, false) : DeclaredValidation.Opaque;
        }

        if (!integral)
        {
            return DeclaredValidation.Opaque;
        }

        if (name == "InclusiveBetween" && arguments.Count == 2 &&
            model.GetOperation(call) is IInvocationOperation invocation &&
            AnalyzerSyntaxHelpers.FirstTwoArguments(invocation) is ({ Syntax: ArgumentSyntax lower }, { Syntax: ArgumentSyntax upper }) &&
            Constant(model, lower, out var from) &&
            Constant(model, upper, out var to))
        {
            return DeclaredValidation.Between(from, to);
        }

        if (arguments.Count == 1 && Constant(model, arguments[0], out var value))
        {
            switch (name)
            {
                case "Equal":
                    return DeclaredValidation.Between(value, value);
                case "GreaterThan" when value < long.MaxValue:
                    return DeclaredValidation.Between(value + 1, null);
                case "GreaterThanOrEqualTo":
                    return DeclaredValidation.Between(value, null);
                case "LessThan" when value > long.MinValue:
                    return DeclaredValidation.Between(null, value - 1);
                case "LessThanOrEqualTo":
                    return DeclaredValidation.Between(null, value);
            }
        }

        return DeclaredValidation.Opaque;
    }

    private static bool Constant(SemanticModel model, ArgumentSyntax argument, out long value)
    {
        value = 0;
        if (model.GetConstantValue(argument.Expression) is not { HasValue: true, Value: sbyte or byte or short or ushort or int or uint or long } constant)
        {
            return false;
        }
        value = Convert.ToInt64(constant.Value, CultureInfo.InvariantCulture);
        return true;
    }

    private static string? CallName(InvocationExpressionSyntax call)
    {
        return call.Expression switch
        {
            IdentifierNameSyntax identifier => identifier.Identifier.Text,
            MemberAccessExpressionSyntax member => member.Name.Identifier.Text,
            _ => null,
        };
    }
}
