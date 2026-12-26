using System.Collections.Immutable;
using System.Diagnostics;

namespace SharpProof.Package.Test;

// Tracks the bounded per-fixture VBCSCompiler server IDs used by package
// integration tests so they can be shut down deterministically at fixture
// teardown before shared package caches are removed and before coverage exits.
internal static class SharedCompilerServer
{
    private static ImmutableHashSet<string> s_serverIds =
        ImmutableHashSet.Create<string>(StringComparer.Ordinal);

    internal static string Register(string serverId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        ImmutableInterlocked.Update(
            ref s_serverIds,
            static (set, id) => set.Add(id),
            serverId);
        return serverId;
    }

    internal static void ShutdownAll()
    {
        var serverIds = Interlocked.Exchange(
            ref s_serverIds,
            ImmutableHashSet.Create<string>(StringComparer.Ordinal));
        foreach (var serverId in serverIds)
        {
            Shutdown(serverId);
        }
    }

    private static void Shutdown(string serverId)
    {
        try
        {
            var startInfo = ProcessRunner.CreateStartInfo(
                Path.GetTempPath(),
                "dotnet",
                ["build-server", "shutdown", "--vbcscompiler"]);
            startInfo.Environment["SharedCompilationId"] = serverId;
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return;
            }

            if (!process.WaitForExit(15_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
        }
    }
}
