namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static InitializationEffect? EncodingOrLockValue(IOperation value)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        var compilation = value.SemanticModel?.Compilation;
        switch (value)
        {
            case IPropertyReferenceOperation
            {
                Instance: null, Arguments.IsEmpty: true,
                Property: { IsStatic: true, Name: "UTF8" or "ASCII" or "Unicode" or "BigEndianUnicode" or "UTF32" or "Latin1" } property
            } when IsBoundFrameworkType(property.ContainingType, "System.Text.Encoding", compilation):
                return InitializationEffect.FreshValues;
            case IObjectCreationOperation { Initializer: null, Arguments.IsEmpty: true, Constructor: { Parameters.IsEmpty: true } constructor }
                when IsBoundFrameworkType(constructor.ContainingType, "System.Text.UTF8Encoding", compilation) ||
                    IsBoundFrameworkType(constructor.ContainingType, "System.Threading.Lock", compilation):
                return InitializationEffect.FreshValues;
            default:
                return null;
        }
    }
}
