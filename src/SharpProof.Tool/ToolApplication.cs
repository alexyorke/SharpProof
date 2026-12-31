using System.Collections.Immutable;

namespace SharpProof.Tool;

internal static class ToolApplication
{
    internal static string Help => ToolResources.GetString(nameof(ToolResources.Help_Overview));

    internal static string GetCommandHelp(string command)
    {
        ArgumentException.ThrowIfNullOrEmpty(command);
        return command switch
        {
            "init" => ToolResources.GetString(nameof(ToolResources.Help_Init)),
            "doctor" => ToolResources.GetString(nameof(ToolResources.Help_Doctor)),
            "explain" => ToolResources.GetString(nameof(ToolResources.Help_Explain)),
            "verify" => """
                Usage:
                  dotnet sharpproof verify --project <csproj> [--configuration Debug|Release] [--framework <tfm>] [--verify-policy <policy>] [--assumption-policy <policy>] [--no-restore] [--version <version>] [--sarif <path>] [--baseline <path> | --write-baseline <path>] [--format text|json|markdown]
                Options:
                  -p, --project <csproj>           Target C# project to verify (required).
                  --sarif <path>                   Publish verification results as SARIF 2.1.0 JSON.
                  --write-baseline <path>          Snapshot current Unknown and Proven claims to a baseline JSON file.
                  --baseline <path>                Enforce a baseline ratchet (fails on Refuted, new Unknown, or Proven->Unknown regressions).
                Example:
                  dotnet sharpproof verify -p MyLibrary.csproj --sarif sharpproof.sarif --baseline sharpproof-baseline.json
                """,
            "report" => """
                Usage:
                  dotnet sharpproof report --project <csproj> --complexity-out <report.html> [--configuration Debug|Release] [--framework <tfm>] [--no-restore]
                Options:
                  -p, --project <csproj>           Target C# project to analyze (required; must reference the SharpProof analyzer).
                  --complexity-out <path>          Write a self-contained HTML per-line lowering-work report (required).
                Example:
                  dotnet sharpproof report -p MyLibrary.csproj --complexity-out complexity.html
                """,
            "baseline" => """
                Usage:
                  dotnet sharpproof baseline [--result <result.json>] (--write <baseline.json> | --check <baseline.json>) [--sarif <path>] [--format text|json|markdown]
                Options:
                  -r, --result <json>              Path to result.json (auto-discovered if unique in current directory).
                  --write <path>                   Write a new baseline JSON from stored verification evidence.
                  --check <path>                   Evaluate stored evidence against an existing baseline (exit 1 on regressions).
                  --sarif <path>                   Also export stored evidence as SARIF 2.1.0 JSON.
                Example:
                  dotnet sharpproof baseline -r obj/Release/net8.0/SharpProof/result.json --check sharpproof-baseline.json
                """,
            "compare" => ToolResources.GetString(nameof(ToolResources.Help_Compare)),
            "export-test" => ToolResources.GetString(nameof(ToolResources.Help_ExportTest)),
            "conformance" => ToolResources.GetString(nameof(ToolResources.Help_Conformance)),
            _ => Help
        };
    }

    internal static async Task<int> RunAsync(
        ImmutableArray<string> args, TextWriter output, TextWriter error, Func<CancellationToken, Task<string>> discoverSdk,
        CancellationToken cancellationToken)
    {
        RepositoryParameterGuard.ThrowIfMissing(args.IsDefault, nameof(args));
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(discoverSdk);
        cancellationToken.ThrowIfCancellationRequested();
        if (args.Length == 0 || args is ["--help" or "-h"])
        {
            await output.WriteLineAsync(Help.AsMemory(), cancellationToken).ConfigureAwait(false);
            return 0;
        }
        if (args is [var command, "--help" or "-h"])
        {
            await output.WriteLineAsync(GetCommandHelp(command).AsMemory(), cancellationToken).ConfigureAwait(false);
            return 0;
        }
        if (args is ["--version"])
        {
            var version = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(
                typeof(ToolApplication).Assembly)?.InformationalVersion;
            await output.WriteLineAsync((version ?? "unknown").AsMemory(), cancellationToken).ConfigureAwait(false);
            return 0;
        }
        return await DeveloperCommands.RunAsync([.. args], output, error, discoverSdk, cancellationToken).ConfigureAwait(false);
    }
}
