using System.Resources;
using Microsoft.CodeAnalysis;

namespace SharpProof.EditorSuggestions;

internal static class EditorSuggestionResources
{
    internal const string SPED0001_Title = nameof(SPED0001_Title);
    internal const string SPED0001_MessageFormat = nameof(SPED0001_MessageFormat);
    internal const string SPED0001_Description = nameof(SPED0001_Description);

    internal static ResourceManager ResourceManager { get; } =
        new("SharpProof.EditorSuggestions.Resources.EditorSuggestionResources", typeof(EditorSuggestionResources).Assembly);

    internal static LocalizableResourceString Localizable(string key)
    {
        global::SharpProof.Internal.CodeFixInputValidation.Require(key, nameof(key));
        return new LocalizableResourceString(key, ResourceManager, typeof(EditorSuggestionResources));
    }
}
