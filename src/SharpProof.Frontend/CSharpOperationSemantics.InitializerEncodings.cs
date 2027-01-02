namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static InitializationEffect? EncodingOrLockValue(IOperation value)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        var compilation = value.SemanticModel?.Compilation;
        switch (value)
        {
            case IObjectCreationOperation { Initializer: null, Arguments.IsEmpty: true, Constructor: { Parameters.IsEmpty: true } constructor }
                when IsBoundFrameworkType(constructor.ContainingType, "System.Threading.Lock", compilation) ||
                    IsEncodingSubclass(constructor.ContainingType, compilation):
                return InitializationEffect.FreshValues;
            default:
                return null;
        }
    }

    // Parameterless creations of bound System.Text.Encoding subclasses are fresh closed values.
    private static bool IsEncodingSubclass(ITypeSymbol? type, Compilation? compilation)
    {
        return IsBoundFrameworkType(type, "System.Text.Encoding", compilation) ||
            type is INamedTypeSymbol { BaseType: { } baseType } && IsEncodingSubclass(baseType, compilation);
    }
}
