using System.Collections.Immutable;

namespace SharpProof.Tool;

internal static class ToolApplication
{
    internal const string Help = """
        SharpProof optional diagnostics tool
        Usage:
          dotnet sharpproof init --project <csproj> [--verification portable|native|container] [--apply] [--consumer-image <digest-pinned-image>] [--local-feed <dir>]
          dotnet sharpproof doctor [--project <csproj> [--verification portable|container]]
          dotnet sharpproof explain [--result <result.json>] [--claim <id>] [--only-failures] [--outcome <proven|refuted|unknown>] [--method <name>] [--request <json>] [--compiler-manifest <json>]
          dotnet sharpproof compare --baseline <result.json> --current <result.json> [--fail-on-regression]
                [--request <json>] [--compiler-manifest <json>] [--baseline-request <json>] [--baseline-compiler-manifest <json>]
          dotnet sharpproof export-test --project <csproj> --result <result.json> (--claim <id> | --method <name>) --output <new-directory> [--workspace <root>]
                [--test-framework nunit|xunit|mstest] [--request <json>] [--compiler-manifest <json>]
          dotnet sharpproof conformance --document <openapi.json> --base-url <local-url> [--header "Name: value"]... [--timeout <seconds>] [--allow-writes] [--allow-remote] [--output <report.json>]
          dotnet sharpproof --help | <command> --help | --version
        Commands accept --format text|json|markdown (default text). Short aliases: -p (--project), -r (--result), -f (--format), -o (--output), -c (--claim), -m (--method).
        Init previews changes unless --apply is specified.
        doctor without --project discovers SDK/runtime information without evaluating projects. With --project it checks evaluated configuration and existing restore evidence. Neither mode restores, builds, or loads the solver.
        explain validates the stored worker protocol and explains recorded outcomes. It does not verify current source. When --result is omitted, a unique result.json under artifacts/sharpproof or obj is selected automatically.
        Install this tool optionally. A normal SharpProof PackageReference already enables build verification.
        """;

    internal static string GetCommandHelp(string command)
    {
        ArgumentException.ThrowIfNullOrEmpty(command);
        return command switch
        {
            "init" => """
                Usage:
                  dotnet sharpproof init --project <csproj> [--verification portable|native|container] [--apply] [--consumer-image <digest-pinned-image>] [--local-feed <dir>] [--format text|json|markdown]
                Options:
                  -p, --project <csproj>           Target SDK-style C# project (required).
                  --verification <mode>            portable (default), native, or container.
                  --apply                          Write planned files (preview-only without --apply).
                  --consumer-image <image>         Pinned SHA-256 image for container verification.
                  --local-feed <dir>               Add a local directory NuGet source for preview packages.
                  -f, --format <fmt>               text (default), json, or markdown.
                Example:
                  dotnet sharpproof init -p MyLibrary.csproj --verification native --apply
                """,
            "doctor" => """
                Usage:
                  dotnet sharpproof doctor [--project <csproj> [--verification portable|container]] [--format text|json|markdown]
                Options:
                  -p, --project <csproj>           Evaluate project configuration and restore evidence.
                  --verification <mode>            portable or container.
                  -f, --format <fmt>               text (default), json, or markdown.
                Note: Without --project, reports SDK/runtime discovery only. Exit 1 on setup findings.
                Example:
                  dotnet sharpproof doctor -p MyLibrary.csproj
                """,
            "explain" => """
                Usage:
                  dotnet sharpproof explain [--result <result.json>] [--claim <id>] [--only-failures] [--outcome <list>] [--method <name>] [--request <json>] [--compiler-manifest <json>] [--format text|json|markdown]
                Options:
                  -r, --result <json>              Path to result.json (auto-discovered if unique in current directory).
                  -c, --claim <id>                 Focus on a single claim ID.
                  --only-failures                  Show only Refuted and Unknown claims.
                  --outcome <list>                 Comma-separated outcomes: proven, refuted, unknown.
                  -m, --method <name>              Filter claims whose method name contains <name>.
                  -f, --format <fmt>               text (default), json, or markdown.
                Note: Reads stored evidence only; does not verify current source.
                Example:
                  dotnet sharpproof explain --only-failures
                """,
            "compare" => """
                Usage:
                  dotnet sharpproof compare --baseline <result.json> --current <result.json> [--fail-on-regression] [--request <json>] [--compiler-manifest <json>] [--baseline-request <json>] [--baseline-compiler-manifest <json>] [--format text|json|markdown]
                Options:
                  --baseline <json>                Baseline result.json (required).
                  --current <json>                 Current result.json (required).
                  --fail-on-regression             Exit 1 if any regression is detected.
                  -f, --format <fmt>               text (default), json, or markdown.
                Example:
                  dotnet sharpproof compare --baseline base/result.json --current artifacts/sharpproof/result.json --fail-on-regression
                """,
            "export-test" => """
                Usage:
                  dotnet sharpproof export-test --project <csproj> --result <result.json> (--claim <id> | --method <name>) --output <new-directory> [--workspace <root>] [--test-framework nunit|xunit|mstest] [--request <json>] [--compiler-manifest <json>] [--format text|json|markdown]
                Options:
                  -p, --project <csproj>           Consumer C# project (required).
                  -r, --result <json>              Path to result.json (required).
                  -c, --claim <id>                 Exact refuted claim ID to export.
                  -m, --method <name>              Select a unique refuted claim by method name.
                  -o, --output <dir>               New output directory for the regression project (required).
                  --workspace <root>               Canonical container workspace root.
                  --test-framework <fw>            nunit (default), xunit, or mstest.
                  -f, --format <fmt>               text (default), json, or markdown.
                Example:
                  dotnet sharpproof export-test -p MyLibrary.csproj -r artifacts/sharpproof/result.json -m Midpoint -o ../MyLibrary.Regression --test-framework xunit
                """,
            "conformance" => """
                Usage:
                  dotnet sharpproof conformance --document <openapi.json> --base-url <local-url> [--header "Name: value"]... [--timeout <seconds>] [--allow-writes] [--allow-remote] [--output <report.json>]
                Note: Probes a running service against an OpenAPI document. Repeatable --header is supported.
                """,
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
