using System.Security;
using System.Text;
using NUnit.Framework;

namespace SharpProof.Package.Test;

internal static class IsolatedPackageFeedConfiguration
{
    private const string ApprovedPackageSource = "https://api.nuget.org/v3/index.json";

    internal static async Task<string> WriteAsync(string directory, string productSource, string? offlineFrameworkSource = null)
    {
        System.ArgumentNullException.ThrowIfNull(directory);
        System.ArgumentNullException.ThrowIfNull(productSource);
        var path = Path.Combine(directory, "NuGet.config");
        var escapedProductSource = Escape(Path.GetFullPath(productSource));
        var frameworkSource =
            offlineFrameworkSource == null
                ? $"""
                        <add key="nuget.org"
                             value="{ApprovedPackageSource}"
                             protocolVersion="3" />
                    """
                : $"""
                        <add key="FrameworkOffline"
                             value="{Escape(Path.GetFullPath(offlineFrameworkSource))}" />
                    """;
        var frameworkMapping =
            offlineFrameworkSource == null
                ? """
                        <packageSource key="nuget.org">
                          <package pattern="Microsoft.*" />
                          <package pattern="NETStandard.*" />
                          <package pattern="runtime.*" />
                          <package pattern="System.*" />
                        </packageSource>
                    """
                : """
                        <packageSource key="FrameworkOffline">
                          <package pattern="Microsoft.NETCore.Platforms" />
                          <package pattern="Microsoft.NETFramework.ReferenceAssemblies*" />
                          <package pattern="NETStandard.*" />
                        </packageSource>
                    """;
        await File.WriteAllTextAsync(
            path,
            $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="SharpProofLocal"
                     value="{escapedProductSource}" />
            {frameworkSource}
              </packageSources>
              <packageSourceMapping>
                <packageSource key="SharpProofLocal">
                  <package pattern="SharpProof*" />
                </packageSource>
            {frameworkMapping}
              </packageSourceMapping>
            </configuration>
            """,
            new UTF8Encoding(false),
            TestContext.CurrentContext.CancellationToken
        );
        return path;
    }

    private static string Escape(string value)
    {
        System.ArgumentNullException.ThrowIfNull(value);
        return PackageTestXml.EscapeOrThrow(value, "Failed to escape an isolated package source.");
    }
}

internal static class PackageTestXml
{
    internal static string EscapeOrThrow(string value, string failureMessage)
    {
        System.ArgumentNullException.ThrowIfNull(failureMessage);
        return SecurityElement.Escape(value) ?? throw new InvalidOperationException(failureMessage);
    }
}
