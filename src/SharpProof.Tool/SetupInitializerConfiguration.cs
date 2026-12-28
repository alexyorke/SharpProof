using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace SharpProof.Tool;

internal static class SetupInitializerConfiguration
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new() { WriteIndented = true };
    private static readonly string[] NuGetNames = ["NuGet.Config", "nuget.config", "NuGet.config"];
    private const string FeedName = "nuget.org";
    private const string FeedUrl = "https://api.nuget.org/v3/index.json";
    private const string LocalFeedName = "SharpProofLocal";

    internal static async Task PlanAsync(SetupInitializerFiles files, string directory, string version, string? localFeedPath = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentException.ThrowIfNullOrEmpty(version);
        await PlanFeedAsync(files, directory, localFeedPath).ConfigureAwait(false);
        await PlanManifestAsync(files, directory, version).ConfigureAwait(false);
    }

    private static async Task PlanFeedAsync(SetupInitializerFiles files, string directory, string? localFeedPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        string? path = null;
        for (var current = new DirectoryInfo(directory); current != null; current = current.Parent)
        {
            var candidates = NuGetNames.Select(name =>
            {
                ArgumentNullException.ThrowIfNull(name);
                return Path.Combine(current.FullName, name);
            }).Where(static candidate =>
            {
                ArgumentNullException.ThrowIfNull(candidate);
                return File.Exists(candidate) || Directory.Exists(candidate);
            }).Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
            if (candidates.Length > 1)
            { throw new InvalidOperationException("Multiple NuGet configuration files make initialization ambiguous."); }
            if (candidates.Length == 1)
            { path = candidates[0]; break; }
        }
        path ??= Path.Combine(directory, "NuGet.Config");
        var document = SetupInitializerFiles.Xml(await files.ReadAsync(path).ConfigureAwait(false), "configuration");
        var root = document.Root!;
        var plannedSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [FeedName] = FeedUrl };
        if (localFeedPath != null)
        { plannedSources.Add(LocalFeedName, localFeedPath); }
        var sources = Section(root, "packageSources");
        var disabled = root.Element("disabledPackageSources");
        foreach (var (name, location) in plannedSources)
        {
            if (root.Element("packageSourceCredentials")?.Elements().Any(element =>
            {
                ArgumentNullException.ThrowIfNull(element);
                return element.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase);
            }) == true)
            { throw new InvalidOperationException($"Keep {name} credentials in a credential provider or environment, outside the generated configuration."); }
            var source = Entries(sources, "add", "key", name).SingleOrDefault();
            if (source != null && !string.Equals((string?)source.Attribute("value"), location, StringComparison.Ordinal))
            { throw new InvalidOperationException($"The existing {name} source points to a different location."); }
            if (disabled != null && Entries(disabled, "add", "key", name).Any(static element =>
            {
                ArgumentNullException.ThrowIfNull(element);
                return ((string?)element.Attribute("value"))?.Equals("true", StringComparison.OrdinalIgnoreCase) == true;
            }))
            { throw new InvalidOperationException($"The {name} source is explicitly disabled."); }
            // Name each source locally even when user settings provide it, so a
            // project with <clear /> above it still restores SharpProof.
            if (source == null)
            { SetupInitializerFiles.Append(sources, new XElement("add", new XAttribute("key", name), new XAttribute("value", location))); }
        }
        // Read an existing mapping without creating one: a section added and
        // then removed would leave whitespace behind and break repeat runs.
        var mappingSections = root.Elements("packageSourceMapping").ToArray();
        if (mappingSections.Length > 1)
        { throw new InvalidOperationException("Repeated NuGet configuration sections require manual initialization."); }
        var existingMapping = mappingSections.SingleOrDefault();
        foreach (var mapped in existingMapping?.Elements("packageSource") ?? [])
        {
            if (mapped.Attribute("key") is { } key && plannedSources.ContainsKey(key.Value))
            { continue; }
            if (mapped.Elements("package").Any(static package =>
            {
                ArgumentNullException.ThrowIfNull(package);
                return ((string?)package.Attribute("pattern"))?.StartsWith("SharpProof", StringComparison.OrdinalIgnoreCase) == true;
            }))
            { throw new InvalidOperationException("SharpProof packages are already mapped to another package source."); }
        }
        // Resolve inheritance with NuGet's reader, including user/machine settings,
        // clear/remove entries and disabled sources. Never write those settings.
        using var settingsContext = new NuGet.Configuration.SettingsLoadingContext();
        var settings = await LoadFeedSettingsAsync(files, directory,
            NuGet.Common.NuGetEnvironment.GetFolderPath(NuGet.Common.NuGetFolderPath.UserSettingsDirectory), settingsContext).ConfigureAwait(false);
        var effectiveSources = new NuGet.Configuration.PackageSourceProvider(settings).LoadPackageSources().ToArray();
        var effectiveMapping = NuGet.Configuration.PackageSourceMapping.GetPackageSourceMapping(settings);
        foreach (var inheritedSource in effectiveSources)
        {
            if (!plannedSources.TryGetValue(inheritedSource.Name, out var location))
            { continue; }
            if (inheritedSource.Source != location)
            { throw new InvalidOperationException($"The existing {inheritedSource.Name} source points to a different location."); }
            if (!inheritedSource.IsEnabled)
            { throw new InvalidOperationException($"The {inheritedSource.Name} source is explicitly disabled."); }
        }
        foreach (var inheritedMapping in new NuGet.Configuration.PackageSourceMappingProvider(settings).GetPackageSourceMappingItems())
        {
            if (!plannedSources.ContainsKey(inheritedMapping.Key) &&
                effectiveSources.Any(packageSource =>
                {
                    ArgumentNullException.ThrowIfNull(packageSource);
                    return packageSource.IsEnabled && packageSource.Name.Equals(inheritedMapping.Key, StringComparison.OrdinalIgnoreCase);
                }) &&
                inheritedMapping.Patterns.Any(static pattern =>
                {
                    ArgumentNullException.ThrowIfNull(pattern);
                    return pattern.Pattern.StartsWith("SharpProof", StringComparison.OrdinalIgnoreCase);
                }))
            { throw new InvalidOperationException("SharpProof packages are already mapped to another package source."); }
        }
        // Without source mapping, NuGet already searches all enabled sources.
        if (effectiveMapping.IsEnabled)
        {
            var mapping = existingMapping ?? Section(root, "packageSourceMapping");
            var mappedSourceName = localFeedPath != null ? LocalFeedName : FeedName;
            var targetMapping = Entries(mapping, "packageSource", "key", mappedSourceName).SingleOrDefault();
            if (targetMapping == null)
            {
                targetMapping = new XElement("packageSource", new XAttribute("key", mappedSourceName));
                SetupInitializerFiles.Append(mapping, targetMapping);
            }
            if (!targetMapping.Elements("package").Any(static package =>
            {
                ArgumentNullException.ThrowIfNull(package);
                // Not "*": NuGet prefers a longer prefix such as Sharp* mapped
                // elsewhere, and only an explicit SharpProof* outranks it.
                return (string?)package.Attribute("pattern") == "SharpProof*";
            }))
            { SetupInitializerFiles.Append(targetMapping, new XElement("package", new XAttribute("pattern", "SharpProof*"))); }
        }
        await files.AddAsync(path, SetupInitializerFiles.Serialize(document)).ConfigureAwait(false);
    }

    internal static async Task<NuGet.Configuration.ISettings> LoadFeedSettingsAsync(SetupInitializerFiles files, string directory, string userDirectory,
        NuGet.Configuration.SettingsLoadingContext settingsContext)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentException.ThrowIfNullOrEmpty(userDirectory);
        ArgumentNullException.ThrowIfNull(settingsContext);
        // LoadDefaultSettings can create the user config. Discover existing files
        // explicitly and use the immutable reader so preview never writes it.
        var paths = new List<string>();
        for (var current = new DirectoryInfo(directory); current != null; current = current.Parent)
        {
            var candidates = NuGetNames.Select(name =>
            {
                ArgumentNullException.ThrowIfNull(name);
                return Path.Combine(current.FullName, name);
            })
                .Where(File.Exists).Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
            if (candidates.Length > 1)
            { throw new InvalidOperationException("Multiple NuGet configuration files make initialization ambiguous."); }
            paths.AddRange(candidates);
        }
        var userFile = Path.Combine(userDirectory, NuGet.Configuration.Settings.DefaultSettingsFileName);
        if (File.Exists(userFile))
        { paths.Add(userFile); }
        var additionalDirectory = Path.Combine(userDirectory, "config");
        if (Directory.Exists(additionalDirectory))
        {
            paths.AddRange(Directory.EnumerateFiles(additionalDirectory)
                .Where(static path =>
                {
                    ArgumentNullException.ThrowIfNull(path);
                    var extension = Path.GetExtension(path);
                    return (OperatingSystem.IsWindows() ? extension.Equals(".config", StringComparison.OrdinalIgnoreCase) : extension is ".config" or ".Config") &&
                        !Path.GetFileName(path).Equals(NuGet.Configuration.Settings.DefaultSettingsFileName,
                            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                })
                .Order(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal));
        }
        paths.AddRange(new NuGet.Configuration.XPlatMachineWideSetting().Settings.GetConfigFilePaths());
        paths = paths.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToList();
        foreach (var configPath in paths)
        {
            var config = SetupInitializerFiles.Xml(await files.ReadAsync(configPath).ConfigureAwait(false), "configuration");
            foreach (var name in new[] { "packageSources", "packageSourceMapping" })
            {
                var section = Section(config.Root!, name);
                var entryName = name == "packageSources" ? "add" : "packageSource";
                _ = Entries(section, entryName, "key", FeedName);
            }
        }
        try
        { return NuGet.Configuration.Settings.LoadImmutableSettingsGivenConfigPaths(paths, settingsContext); }
        catch (NuGet.Configuration.NuGetConfigurationException)
        { throw new InvalidDataException("Inherited NuGet configuration is invalid; initialize it manually."); }
    }

    private static async Task PlanManifestAsync(SetupInitializerFiles files, string directory, string version)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentException.ThrowIfNullOrEmpty(version);
        string? path = null;
        for (var current = new DirectoryInfo(directory); current != null; current = current.Parent)
        {
            var local = Path.Combine(current.FullName, ".config", "dotnet-tools.json");
            var root = Path.Combine(current.FullName, "dotnet-tools.json");
            if ((File.Exists(local) || Directory.Exists(local)) && (File.Exists(root) || Directory.Exists(root)))
            { throw new InvalidOperationException("Multiple tool manifests make initialization ambiguous."); }
            if (File.Exists(local) || Directory.Exists(local))
            { path = local; break; }
            if (File.Exists(root) || Directory.Exists(root))
            { path = root; break; }
        }
        path ??= Path.Combine(directory, ".config", "dotnet-tools.json");
        var original = await files.ReadAsync(path).ConfigureAwait(false);
        JsonObject manifest;
        try
        { manifest = original == null ? new JsonObject { ["version"] = 1, ["isRoot"] = true, ["tools"] = new JsonObject() } : JsonNode.Parse(original.TrimStart('\uFEFF'))?.AsObject() ?? throw new InvalidDataException("The tool manifest must be a JSON object."); }
        catch (JsonException)
        { throw new InvalidDataException("The tool manifest must be well-formed JSON."); }
        if (manifest["version"]?.GetValue<int>() != 1 || manifest["isRoot"] is not JsonValue || manifest["tools"] is not JsonObject tools)
        { throw new InvalidOperationException("Only a simple version-1 .NET tool manifest is supported."); }
        _ = manifest["isRoot"]!.GetValue<bool>();
        var keys = tools.Select(static entry =>
        {
            global::SharpProof.Internal.InputValidation.Require(entry, nameof(entry));
            return entry.Key;
        }).Where(static key =>
        {
            ArgumentNullException.ThrowIfNull(key);
            return key.Equals("sharpproof.tool", StringComparison.OrdinalIgnoreCase);
        }).ToArray();
        if (keys.Length > 1)
        { throw new InvalidOperationException("The tool manifest contains duplicate SharpProof tool entries."); }
        if (keys.Length == 1)
        {
            var existing = tools[keys[0]]?.AsObject();
            if (existing == null || existing["version"]?.GetValue<string>() != version || existing["commands"] is not JsonArray commands ||
                commands.Count != 1 || commands[0]?.GetValue<string>() != "dotnet-sharpproof")
            { throw new InvalidOperationException("The existing SharpProof.Tool manifest entry conflicts with this tool version or command."); }
        }
        else
        {
            tools.Add("sharpproof.tool", new JsonObject
            {
                ["version"] = version,
                ["commands"] = new JsonArray("dotnet-sharpproof")
            });
        }
        await files.AddAsync(path, manifest.ToJsonString(ManifestJsonOptions) + "\n").ConfigureAwait(false);
    }

    private static XElement Section(XElement root, string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var sections = root.Elements(name).ToArray();
        if (sections.Length > 1)
        { throw new InvalidOperationException("Repeated NuGet configuration sections require manual initialization."); }
        if (sections.Length == 1)
        { return sections[0]; }
        var section = new XElement(name);
        SetupInitializerFiles.Append(root, section);
        return section;
    }

    private static XElement[] Entries(XElement section, string elementName, string attributeName, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(elementName);
        ArgumentException.ThrowIfNullOrEmpty(attributeName);
        var entries = section.Elements(elementName).Where(element =>
        {
            ArgumentNullException.ThrowIfNull(element);
            return string.Equals((string?)element.Attribute(attributeName), value, StringComparison.OrdinalIgnoreCase);
        }).ToArray();
        if (entries.Length > 1)
        { throw new InvalidOperationException("Repeated setup entries require manual initialization."); }
        return entries;
    }
}
