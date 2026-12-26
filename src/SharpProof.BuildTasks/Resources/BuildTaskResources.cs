using System.Globalization;
using System.Resources;

namespace SharpProof.BuildTasks;

internal static class BuildTaskResources
{
    internal const string RunVerifier_InvalidInput = nameof(RunVerifier_InvalidInput);
    internal const string RunVerifier_ProcessAbandoned = nameof(RunVerifier_ProcessAbandoned);
    internal const string RunVerifier_OutputDiscarded = nameof(RunVerifier_OutputDiscarded);
    internal const string RunVerifier_PublicationFailed = nameof(RunVerifier_PublicationFailed);
    internal const string RunVerifier_LaunchFailed = nameof(RunVerifier_LaunchFailed);
    internal const string Invalidate_DistinctOutputs = nameof(Invalidate_DistinctOutputs);
    internal const string Invalidate_OutputAliasesInput = nameof(Invalidate_OutputAliasesInput);
    internal const string Invalidate_DistinctCacheAndWorker = nameof(Invalidate_DistinctCacheAndWorker);
    internal const string Invalidate_AliasesCompilerOutputs = nameof(Invalidate_AliasesCompilerOutputs);
    internal const string Invalidate_CaptureAliasesPublication = nameof(Invalidate_CaptureAliasesPublication);
    internal const string Invalidate_AliasesCompilerInputs = nameof(Invalidate_AliasesCompilerInputs);
    internal const string Invalidate_InvalidNonce = nameof(Invalidate_InvalidNonce);
    internal const string Validate_InvalidResult = nameof(Validate_InvalidResult);
    internal const string Stamp_SizeLimitExceeded = nameof(Stamp_SizeLimitExceeded);
    internal const string Stamp_UnknownSchema = nameof(Stamp_UnknownSchema);
    internal const string NetFramework_MissingPackageDir = nameof(NetFramework_MissingPackageDir);
    internal const string NetFramework_MissingWorker = nameof(NetFramework_MissingWorker);
    internal const string NetFramework_StartFailed = nameof(NetFramework_StartFailed);
    internal const string NetFramework_TaskFailed = nameof(NetFramework_TaskFailed);

    internal static ResourceManager ResourceManager { get; } =
        new("SharpProof.BuildTasks.Resources.BuildTaskResources", typeof(BuildTaskResources).Assembly);

    internal static string GetString(string key)
    {
        key = key ?? throw new ArgumentNullException(nameof(key));
        return ResourceManager.GetString(key, CultureInfo.CurrentUICulture) ?? key;
    }
}
