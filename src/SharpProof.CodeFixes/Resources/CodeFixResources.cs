using System.Globalization;
using System.Resources;

namespace SharpProof.CodeFixes;

internal static class CodeFixResources
{
    internal const string GenerateCompanion_Title = nameof(GenerateCompanion_Title);
    internal const string AddContractPrologue_Title = nameof(AddContractPrologue_Title);
    internal const string MirrorGuardAsRequires_Title = nameof(MirrorGuardAsRequires_Title);
    internal const string AddMissingCompanionMembers_Title = nameof(AddMissingCompanionMembers_Title);
    internal const string MoveClauseToPrologue_Title = nameof(MoveClauseToPrologue_Title);
    internal const string MatchContractResultType_Title = nameof(MatchContractResultType_Title);

    internal static ResourceManager ResourceManager { get; } =
        new("SharpProof.CodeFixes.Resources.CodeFixResources", typeof(CodeFixResources).Assembly);

    internal static string GetString(string key)
    {
        global::SharpProof.Internal.CodeFixInputValidation.Require(key, nameof(key));
        return ResourceManager.GetString(key, CultureInfo.CurrentUICulture) ?? key;
    }
}
