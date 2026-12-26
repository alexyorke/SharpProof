using System.Resources;
using Microsoft.CodeAnalysis;

namespace SharpProof.CompilerCollector;

internal static class CompilerCollectorResources
{
    internal const string SP0049_Title = nameof(SP0049_Title);
    internal const string SP0049_MessageFormat = nameof(SP0049_MessageFormat);
    internal const string SP0049_Description = nameof(SP0049_Description);

    internal static ResourceManager ResourceManager { get; } =
        new("SharpProof.CompilerCollector.Resources.CompilerCollectorResources", typeof(CompilerCollectorResources).Assembly);

    internal static LocalizableResourceString Localizable(string key)
    {
        key = RepositoryParameterGuard.NotNull(key, nameof(key));
        return new LocalizableResourceString(key, ResourceManager, typeof(CompilerCollectorResources));
    }
}
