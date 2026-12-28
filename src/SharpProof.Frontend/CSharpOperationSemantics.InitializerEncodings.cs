namespace SharpProof.Frontend;

// The framework encodings and the framework lock a type initializer may make.
// Like the values in CSharpOperationSemantics.InitializerValues.cs, each calls
// no user code, reads no culture or other ambient state, and cannot throw
// except by running out of memory.
//
// - `Encoding.UTF8`, `ASCII`, `Unicode`, `BigEndianUnicode`, `UTF32` and
//   `Latin1` return a read-only encoding the framework makes once and caches.
//   Encoding.Default is excluded: on .NET Framework it follows the machine's
//   code page. So is GetEncoding, which consults registered providers.
// - `new UTF8Encoding()` and `new System.Threading.Lock()` only set the fields
//   of the new object.
internal static partial class CSharpOperationSemantics
{
    // The class of a value named above, or null for any other operation.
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
