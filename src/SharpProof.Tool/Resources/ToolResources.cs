using System.Globalization;
using System.Resources;

namespace SharpProof.Tool;

internal static class ToolResources
{
    internal const string Help_Overview = nameof(Help_Overview);
    internal const string Help_Init = nameof(Help_Init);
    internal const string Help_Doctor = nameof(Help_Doctor);
    internal const string Help_Explain = nameof(Help_Explain);
    internal const string Help_Compare = nameof(Help_Compare);
    internal const string Help_ExportTest = nameof(Help_ExportTest);
    internal const string Help_Conformance = nameof(Help_Conformance);
    internal const string Help_DeveloperCommands = nameof(Help_DeveloperCommands);
    internal const string Error_InvalidFormat = nameof(Error_InvalidFormat);
    internal const string Error_UnknownCommand = nameof(Error_UnknownCommand);
    internal const string Error_ExpectedNamedOption = nameof(Error_ExpectedNamedOption);
    internal const string Error_SwitchOptionTakesNoValue = nameof(Error_SwitchOptionTakesNoValue);
    internal const string Error_MissingOptionValue = nameof(Error_MissingOptionValue);
    internal const string Error_DuplicateOption = nameof(Error_DuplicateOption);
    internal const string Error_UnknownOption = nameof(Error_UnknownOption);
    internal const string Error_DidYouMeanOption = nameof(Error_DidYouMeanOption);
    internal const string Error_RequiredOption = nameof(Error_RequiredOption);
    internal const string Error_ClaimOrMethodExclusive = nameof(Error_ClaimOrMethodExclusive);
    internal const string Error_ClaimOrMethodRequired = nameof(Error_ClaimOrMethodRequired);
    internal const string Error_NoRefutedClaimMatchedMethod = nameof(Error_NoRefutedClaimMatchedMethod);
    internal const string Error_MultipleRefutedClaimsMatchedMethod = nameof(Error_MultipleRefutedClaimsMatchedMethod);
    internal const string Error_RequiredResultNotFound = nameof(Error_RequiredResultNotFound);
    internal const string Error_MultipleResultsFound = nameof(Error_MultipleResultsFound);
    internal const string Error_CompareIdentityMismatch = nameof(Error_CompareIdentityMismatch);
    internal const string Error_CompareSpecPackMismatch = nameof(Error_CompareSpecPackMismatch);
    internal const string Error_ComparePolicyMismatch = nameof(Error_ComparePolicyMismatch);
    internal const string Note_CompareBudgetsDiffer = nameof(Note_CompareBudgetsDiffer);
    internal const string Note_CompareVersionsDiffer = nameof(Note_CompareVersionsDiffer);
    internal const string Summary_CompareResult = nameof(Summary_CompareResult);
    internal const string Summary_ExportProject = nameof(Summary_ExportProject);
    internal const string Scope_Init = nameof(Scope_Init);
    internal const string Scope_DoctorDiscovery = nameof(Scope_DoctorDiscovery);
    internal const string Message_DoctorNextSteps = nameof(Message_DoctorNextSteps);
    internal const string Scope_ExportTest = nameof(Scope_ExportTest);

    internal static ResourceManager ResourceManager { get; } =
        new("SharpProof.Tool.Resources.ToolResources", typeof(ToolResources).Assembly);

    internal static string GetString(string key)
    {
        key = RepositoryParameterGuard.NotNull(key, nameof(key));
        return ResourceManager.GetString(key, CultureInfo.CurrentUICulture) ?? key;
    }

    internal static string Format(string key, params object?[] args)
    {
        key = RepositoryParameterGuard.NotNull(key, nameof(key));
        args = RepositoryParameterGuard.NotNull(args, nameof(args));
        return string.Format(CultureInfo.CurrentCulture, GetString(key), args);
    }
}
