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
