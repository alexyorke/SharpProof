namespace SharpProof.Specs;

internal static partial class ApiSpecTermValidator
{
    // Only the nested validation context can construct these nodes. A friend
    // assembly can neither derive a new kind nor wrap an unknown declaration.
    internal sealed partial class ValidatedSpecTerm
    {
        private ValidatedSpecTerm(
            SpecTermDeclaration declaration,
            object? payload,
            ImmutableArray<SpecTermDeclaration> children,
            long? arithmeticValue = null)
        {

            RepositoryParameterGuard.RequireInitialized(children.IsDefault, nameof(children), "Array must be initialized.");
            declaration = RepositoryParameterGuard.NotNull(declaration, nameof(declaration));
            Declaration = declaration;
            Payload = payload;
            Children = children;
            ArithmeticValue = arithmeticValue;
        }

        internal SpecTermDeclaration Declaration { get; }
        internal object? Payload { get; }
        internal ImmutableArray<SpecTermDeclaration> Children { get; }
        internal long? ArithmeticValue { get; }

        internal static TermFacts ValidateAndCompile(
            SpecTermDeclaration declaration,
            ImmutableDictionary<(SpecVariableRole Role, int Ordinal), SpecVariableInfo> variables,
            ApiSpecFacets facets,
            ImmutableDictionary<SpecTermDeclaration, ValidatedSpecTerm>.Builder validatedTerms,
            bool allowResult)
        {
            facets = RepositoryParameterGuard.NotNull(facets, nameof(facets));
            validatedTerms = RepositoryParameterGuard.NotNull(validatedTerms, nameof(validatedTerms));
            variables = RepositoryParameterGuard.NotNull(variables, nameof(variables));
            var facts = new ValidationContext(variables, facets, validatedTerms, allowResult)
                .Validate(declaration, depth: 1);
            ValidateExpansion(declaration);
            return facts;
        }
    }
}
