namespace SharpProof.Analyzer;

// The rules a request type's FluentValidation validator declares, which a FastEndpoints endpoint
// enforces on the request it binds. Present means the request has a validator, which FastEndpoints
// runs in place of the request's DataAnnotations. Properties holds what each property's rules
// establish. Unknown means the validator is not read exactly, so no property's rules are used.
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
        if (Unknown)
        {
            return DeclaredValidation.Opaque;
        }

        return Properties.TryGetValue(name, out var rules) ? rules : DeclaredValidation.None;
    }
}

// Reads the FluentValidation rules of the validator a request type has. Only a validator whose
// constructor is a chain of RuleFor calls on the request's properties is read exactly. A rule
// this reader does not understand makes its property opaque, and anything it cannot attribute to a
// property, such as a call that is not RuleFor, a validator that inherits rules, or a second
// validator for the same request, makes every property unknown.
internal static class FluentValidationRules
{
    // The validator classes in a compilation, found once per compilation.
    private static readonly ConditionalWeakTable<Compilation, List<INamedTypeSymbol>> ValidatorClasses = new();

    // The rules the request type's validator declares. A request type with no validator has none.
    internal static FluentRules ForRequest(Compilation compilation, ITypeSymbol request)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        request = RepositoryParameterGuard.NotNull(request, nameof(request));
        var matches = ValidatorClasses.GetValue(compilation, ValidatorsIn)
            .Where(type => ValidatesRequest(type, request))
            .Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default)
            .ToImmutableArray();
        return matches.Length switch
        {
            0 => FluentRules.None,
            1 => ReadValidator(compilation, matches[0]),
            _ => new FluentRules(ImmutableDictionary<string, DeclaredValidation>.Empty, unknown: true, present: true),
        };
    }

    private static List<INamedTypeSymbol> ValidatorsIn(Compilation compilation)
    {
        var validators = new List<INamedTypeSymbol>();
        foreach (var tree in compilation.SyntaxTrees)
        {
            if (!AnalyzedTrees.TryGetSemanticModel(compilation, tree, out var model) || model is null)
            {
                continue;
            }

            foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                if (declaration.BaseList is not null &&
                    model.GetDeclaredSymbol(declaration) is INamedTypeSymbol type &&
                    HasValidatorBase(type))
                {
                    validators.Add(type);
                }
            }
        }

        return validators;
    }

    private static bool HasValidatorBase(INamedTypeSymbol type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (IsValidatorBase(current))
            {
                return true;
            }
        }

        return false;
    }

    // A validator for the request derives from AbstractValidator of the request type, directly or
    // through FastEndpoints' Validator of it.
    private static bool ValidatesRequest(INamedTypeSymbol validator, ITypeSymbol request)
    {
        for (var current = validator.BaseType; current is not null; current = current.BaseType)
        {
            if (IsValidatorBase(current) &&
                current.TypeArguments.Length == 1 &&
                SymbolEqualityComparer.Default.Equals(current.TypeArguments[0], request))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsValidatorBase(INamedTypeSymbol type)
    {
        return type.Name is "AbstractValidator" or "Validator" &&
            NamespaceNames.Of(type.ContainingNamespace) is "FluentValidation" or "FastEndpoints";
    }

    // A validator that derives from another validator inherits rules this reader does not read.
    private static bool HasUnknownBase(INamedTypeSymbol validator)
    {
        var current = validator.BaseType;
        while (current is not null && IsValidatorBase(current))
        {
            current = current.BaseType;
        }

        return current is not null && current.SpecialType != SpecialType.System_Object;
    }

    private static FluentRules ReadValidator(Compilation compilation, INamedTypeSymbol validator)
    {
        var rules = new Dictionary<string, DeclaredValidation>(StringComparer.Ordinal);
        var unknown = HasUnknownBase(validator);
        foreach (var reference in validator.DeclaringSyntaxReferences)
        {
            // A declaration this compilation cannot read leaves the validator unknown.
            var read = false;
            if (reference.GetSyntax() is ClassDeclarationSyntax declaration &&
                AnalyzedTrees.TryGetSemanticModel(compilation, reference.SyntaxTree, out var model) &&
                model is not null)
            {
                read = true;
                foreach (var constructor in declaration.Members.OfType<ConstructorDeclarationSyntax>())
                {
                    unknown |= !ReadConstructor(model, constructor, rules);
                }
            }

            unknown |= !read;
        }

        return new FluentRules(rules.ToImmutableDictionary(StringComparer.Ordinal), unknown, present: true);
    }

    // Reads each statement of a constructor. A statement that is neither a rule nor a cascade mode
    // setting makes the constructor unread, and the validator unknown.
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
                : IsCascadeModeAssignment(statement);
            if (!accepted)
            {
                return false;
            }
        }

        return true;
    }

    // A cascade mode decides whether later rules run after a failure, not which values pass them.
    private static bool IsCascadeModeAssignment(StatementSyntax statement)
    {
        return statement is ExpressionStatementSyntax
        {
            Expression: AssignmentExpressionSyntax { Left: IdentifierNameSyntax { Identifier.Text: "CascadeMode" } }
        };
    }

    // Reads one chain, RuleFor(x => x.Property) followed by its methods, into the property's rules.
    // A chain whose property cannot be read exactly returns false.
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
        if (CallName(root) is not "RuleFor" ||
            root.ArgumentList.Arguments.Count != 1 ||
            root.ArgumentList.Arguments[0].Expression is not SimpleLambdaExpressionSyntax lambda ||
            lambda.Body is not MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax receiver } member ||
            receiver.Identifier.Text != lambda.Parameter.Identifier.Text ||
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

    // What one method of a rule chain establishes. A method this reader does not know is opaque,
    // so the property is not compared.
    private static DeclaredValidation Method(SemanticModel model, InvocationExpressionSyntax call, bool integral)
    {
        var name = CallName(call);
        var arguments = call.ArgumentList.Arguments;

        // These change a rule's message, name, or error code, not the values it admits.
        if (name is "WithMessage" or "WithName" or "OverridePropertyName" or "WithErrorCode")
        {
            return DeclaredValidation.None;
        }

        if (name is "NotNull" or "NotEmpty")
        {
            return arguments.Count == 0 ? new DeclaredValidation(true, null, null, false) : DeclaredValidation.Opaque;
        }

        // A numeric rule states bounds only on an integral property; on any other it is not read.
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
            return Bounds(from, to);
        }

        if (arguments.Count == 1 && Constant(model, arguments[0], out var value))
        {
            switch (name)
            {
                case "Equal":
                    return Bounds(value, value);
                case "GreaterThan" when value < long.MaxValue:
                    return Bounds(value + 1, null);
                case "GreaterThanOrEqualTo":
                    return Bounds(value, null);
                case "LessThan" when value > long.MinValue:
                    return Bounds(null, value - 1);
                case "LessThanOrEqualTo":
                    return Bounds(null, value);
            }
        }

        return DeclaredValidation.Opaque;
    }

    private static DeclaredValidation Bounds(long? lower, long? upper)
    {
        return new DeclaredValidation(false, lower, upper, false);
    }

    private static bool Constant(SemanticModel model, ArgumentSyntax argument, out long value)
    {
        value = 0;
        var constant = model.GetConstantValue(argument.Expression);
        if (!constant.HasValue || constant.Value is not (sbyte or byte or short or ushort or int or uint or long))
        {
            return false;
        }

        value = Convert.ToInt64(constant.Value, CultureInfo.InvariantCulture);
        return true;
    }

    // The method a chain link calls, by its simple name, whether it is called on a receiver or alone.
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
