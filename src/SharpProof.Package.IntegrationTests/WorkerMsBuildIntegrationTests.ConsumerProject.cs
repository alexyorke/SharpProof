using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security;
using System.Text.Json;
using System.Xml.Linq;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Host;
using SharpProof.Worker;
using SharpProof.Worker.Launcher;
using SharpProof.Worker.Protocol;

namespace SharpProof.Package.Test;

public sealed partial class WorkerMsBuildIntegrationTests
{
    private sealed record CompilerManifestArtifact(
        ImmutableArray<byte> Bytes,
        string ProjectDirectory,
        WorkerFeatureSet Features,
        string ManifestHash,
        ImmutableArray<string> ClaimPaths
    )
    {
        internal static async Task<CompilerManifestArtifact> ReadAsync(string path)
        {
            ArgumentNullException.ThrowIfNull(path);
            Assert.That(File.Exists(path), Is.True, path);
            var bytes = (await File.ReadAllBytesAsync(path, TestContext.CurrentContext.CancellationToken)).ToImmutableArray();
            using var document = JsonDocument.Parse(bytes.AsMemory());
            var root = document.RootElement;
            var manifest = root.GetProperty("manifest");
            var artifact = new CompilerManifestArtifact(
                bytes,
                root.GetProperty("compilation").GetProperty("projectDirectory").GetString() ?? string.Empty,
                root.GetProperty("features").Deserialize<WorkerFeatureSet>(WorkerProtocolJson.Options),
                manifest.GetProperty("hash").GetString() ?? string.Empty,
                [
                    .. manifest
                        .GetProperty("claims")
                        .EnumerateArray()
                        .Select(static claim =>
                            (
                                (claim.ValueKind == System.Text.Json.JsonValueKind.Undefined)
                                    ? throw new System.ArgumentException("Value must be initialized.", nameof(claim))
                                    : (claim.GetProperty("location").GetProperty("path").GetString() ?? string.Empty)
                            )
                        ),
                ]
            );
            using (Assert.EnterMultipleScope())
            {
                JsonAssert.Equal(root, "schema", "SharpProof.CompilerManifest");
                JsonAssert.Equal(root, "schemaVersion", CompilerManifestArtifactVersions.Current);
                JsonAssert.Equal(root, "protocolVersion", WorkerProtocolVersions.Current);
                Assert.That(Path.IsPathFullyQualified(artifact.ProjectDirectory), Is.True);
                Assert.That(root.TryGetProperty("compilationSha256", out _), Is.False);
            }
            return artifact;
        }

        public ImmutableArray<byte> Bytes { get; init; } =
            Bytes.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Bytes)) : Bytes;
        public string ProjectDirectory { get; init; } =
            ProjectDirectory ?? throw new System.ArgumentNullException(nameof(ProjectDirectory));
        public string ManifestHash { get; init; } = ManifestHash ?? throw new System.ArgumentNullException(nameof(ManifestHash));
        public ImmutableArray<string> ClaimPaths { get; init; } =
            ClaimPaths.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(ClaimPaths)) : ClaimPaths;
    }

    internal sealed class ConsumerProject : IDisposable
    {
        private static readonly Lazy<Task<ProjectTemplate>> s_projectTemplate = new(CreateProjectTemplateAsync);
        private static readonly ConcurrentDictionary<RestoreTemplateKey, Lazy<Task<RestoreTemplate>>> s_restoreTemplates = new();
        private static TempDirectory? s_sharedCompilerPayload;
        private readonly TempDirectory _temporary;
        private readonly string _root;
        private bool _restored;

        private readonly record struct RestoreTemplateKey(
            string TargetFramework,
            string TargetFrameworks,
            string OutputType,
            string UseAppHost
        );

        private sealed record RestoreTemplate(
            TempDirectory Directory,
            string Root,
            ImmutableArray<(string RelativePath, string Content, bool IsText)> Files
        ) : IDisposable
        {
            public void Dispose() => Directory.Dispose();
        }

        private sealed record ProjectTemplate(
            string Repository,
            string NativeZ3Path,
            string AttributesAssemblyPath,
            string PropsPath,
            string VerifierPropsPath,
            string AnalyzerDirectory,
            string CollectorDirectory,
            string SharedDirectory,
            string TargetsPath,
            string VerifierTargetsPath,
            string WorkerPath,
            string LauncherPath,
            string ProtocolPath,
            string BuildTasksPath
        )
        {
            public string Repository { get; init; } = Repository ?? throw new System.ArgumentNullException(nameof(Repository));
            public string NativeZ3Path { get; init; } = NativeZ3Path ?? throw new System.ArgumentNullException(nameof(NativeZ3Path));
            public string AttributesAssemblyPath { get; init; } =
                AttributesAssemblyPath ?? throw new System.ArgumentNullException(nameof(AttributesAssemblyPath));
            public string PropsPath { get; init; } = PropsPath ?? throw new System.ArgumentNullException(nameof(PropsPath));
            public string VerifierPropsPath { get; init; } =
                VerifierPropsPath ?? throw new System.ArgumentNullException(nameof(VerifierPropsPath));
            public string AnalyzerDirectory { get; init; } =
                AnalyzerDirectory ?? throw new System.ArgumentNullException(nameof(AnalyzerDirectory));
            public string SharedDirectory { get; init; } =
                SharedDirectory ?? throw new System.ArgumentNullException(nameof(SharedDirectory));
            public string CollectorDirectory { get; init; } =
                CollectorDirectory ?? throw new System.ArgumentNullException(nameof(CollectorDirectory));
            public string TargetsPath { get; init; } = TargetsPath ?? throw new System.ArgumentNullException(nameof(TargetsPath));
            public string VerifierTargetsPath { get; init; } =
                VerifierTargetsPath ?? throw new System.ArgumentNullException(nameof(VerifierTargetsPath));
            public string WorkerPath { get; init; } = WorkerPath ?? throw new System.ArgumentNullException(nameof(WorkerPath));
            public string LauncherPath { get; init; } = LauncherPath ?? throw new System.ArgumentNullException(nameof(LauncherPath));
            public string ProtocolPath { get; init; } = ProtocolPath ?? throw new System.ArgumentNullException(nameof(ProtocolPath));
            public string BuildTasksPath { get; init; } = BuildTasksPath ?? throw new System.ArgumentNullException(nameof(BuildTasksPath));
        }

        private ConsumerProject(TempDirectory temporary)
        {
            ArgumentNullException.ThrowIfNull(temporary);
            _temporary = temporary;
            _root = temporary.FullName;
            var root = _root;
            ProjectPath = Path.Combine(root, "Consumer.csproj");
            RequestPath = Path.Combine(root, "obj", "Release", "net8.0", "SharpProof", "request.json");
            ResultPath = Path.Combine(root, "obj", "Release", "net8.0", "SharpProof", "result.json");
            CompilerManifestPath = Path.Combine(root, "obj", "Release", "net8.0", "SharpProof", "compiler-manifest.json");
            CollisionWorkerPath = Path.Combine(root, "obj", "collision-worker", "SharpProof.Worker.dll");
        }

        internal string ProjectPath { get; }
        internal string Root => _root;

        internal string SourcePath => Path.Combine(Root, "Subject.cs");
        internal string StagingPath => VerifyOutputPath("net8.0", "compiler-manifest.staging.json");
        internal string CompletionPath => VerifyOutputPath("net8.0", "compiler-capture.request.completed");
        internal string RequestPath { get; }
        internal string ResultPath { get; }
        internal string CompilerManifestPath { get; }
        internal string InvocationRunsDirectory => Path.Combine(_root, "obj", "Release", "net8.0", "SharpProof", "runs");
        internal ImmutableArray<string> InvocationRunRoots =>
            Directory.Exists(InvocationRunsDirectory) ? Directory.GetDirectories(InvocationRunsDirectory).ToImmutableArray() : [];
        internal string CollisionWorkerPath { get; }

        internal string VerifyOutputPath(string framework, string fileName)
        {
            ArgumentNullException.ThrowIfNull(fileName);
            ArgumentNullException.ThrowIfNull(framework);
            return Path.Combine(_root, "obj", "Release", framework, "SharpProof", fileName);
        }

        internal string InvocationRunRoot(string invocationId)
        {
            ArgumentNullException.ThrowIfNull(invocationId);
            return Path.Combine(InvocationRunsDirectory, invocationId);
        }

        internal async Task<string> CreateInvocationRunRootAsync(string invocationId)
        {
            ArgumentNullException.ThrowIfNull(invocationId);
            var path = InvocationRunRoot(invocationId);
            Directory.CreateDirectory(path);
            await File.WriteAllTextAsync(Path.Combine(path, "owned-state.txt"), "owned", TestContext.CurrentContext.CancellationToken);
            return path;
        }

        internal string CompilerOutputPath(string kind)
        {
            var intermediate = Path.Combine(_root, "obj", "Release", "net8.0");
            return kind switch
            {
                "target" => Path.Combine(_root, "bin", "Release", "net8.0", "Consumer.dll"),
                "intermediate" => Path.Combine(intermediate, "Consumer.dll"),
                "documentation" => Path.Combine(intermediate, "Consumer.xml"),
                "debug-symbols" => Path.Combine(intermediate, "Consumer.pdb"),
                "reference-assembly" => Path.Combine(intermediate, "ref", "Consumer.dll"),
                "generated-editorconfig" => Path.Combine(intermediate, "Consumer.GeneratedMSBuildEditorConfig.editorconfig"),
                "intermediate-apphost" => Path.Combine(intermediate, "apphost"),
                "final-apphost" => Path.Combine(_root, "bin", "Release", "net8.0", "Consumer"),
                _ => throw new ArgumentOutOfRangeException(nameof(kind)),
            };
        }

        internal static Task<ConsumerProject> CreateAsync(string source, bool useSpaces = false)
        {
            ArgumentNullException.ThrowIfNull(source);
            return CreateCoreAsync(source, useSpaces, []);
        }

        internal static Task<ConsumerProject> CreateConfiguredAsync(string source, ImmutableArray<(string Name, string Value)> properties)
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            ArgumentNullException.ThrowIfNull(source);
            return CreateCoreAsync(source, useSpaces: false, properties);
        }

        internal static Task<ConsumerProject> CreateWithPercentPathAsync(
            string source,
            ImmutableArray<(string Name, string Value)> properties
        )
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            ArgumentNullException.ThrowIfNull(source);
            return CreateCoreAsync(source, useSpaces: false, properties, "consumer-%TEMP%-" + Guid.NewGuid().ToString("N"));
        }

        internal static async Task<ConsumerProject> CreateWithLibraryAsync(string source, string librarySource)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(librarySource);
            var project = await CreateCoreAsync(
                source,
                useSpaces: false,
                [],
                items: """
                    <Compile Remove="Library/**" />
                    <ProjectReference Include="Library/Library.csproj" />
                """
            );
            try
            {
                var library = Directory.CreateDirectory(Path.Combine(project._root, "Library")).FullName;
                await File.WriteAllTextAsync(
                    Path.Combine(library, "Library.cs"),
                    librarySource,
                    TestContext.CurrentContext.CancellationToken
                );
                var template = await s_projectTemplate.Value;
                await File.WriteAllTextAsync(
                    Path.Combine(library, "Library.csproj"),
                    $"""
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup>
                        <TargetFramework>net8.0</TargetFramework>
                        <LangVersion>12.0</LangVersion>
                        <RestoreIgnoreFailedSources>true</RestoreIgnoreFailedSources>
                      </PropertyGroup>
                      <ItemGroup>
                        <Reference Include="SharpProof.Attributes">
                          <HintPath>{template.AttributesAssemblyPath}</HintPath>
                        </Reference>
                      </ItemGroup>
                    </Project>
                    """,
                    TestContext.CurrentContext.CancellationToken
                );
                return project;
            }
            catch
            {
                project.Dispose();
                throw;
            }
        }

        internal static async Task<ConsumerProject> CreateWithVerifiedLibraryAsync(
            string source,
            string librarySource,
            string libraryFrameworks = "net8.0"
        )
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(librarySource);
            ArgumentNullException.ThrowIfNull(libraryFrameworks);
            var project = await CreateCoreAsync(
                source,
                useSpaces: false,
                [("SharpProofVerify", "true"), ("SharpProofVerifyPolicy", "require-proven")],
                items: """
                    <Compile Remove="Library/**" />
                    <ProjectReference Include="Library/Library.csproj" />
                """
            );
            try
            {
                var library = Directory.CreateDirectory(Path.Combine(project._root, "Library")).FullName;
                await project.WriteLibrarySourceAsync(librarySource);
                ImmutableArray<(string Name, string Value)> properties = libraryFrameworks.Contains(';', StringComparison.Ordinal)
                    ? [("SharpProofVerify", "true"), ("TargetFrameworks", libraryFrameworks)]
                    : [("SharpProofVerify", "true"), ("TargetFramework", libraryFrameworks)];
                var template = await s_projectTemplate.Value;
                await File.WriteAllTextAsync(
                    Path.Combine(library, "Library.csproj"),
                    CreateProjectXml(template, properties),
                    TestContext.CurrentContext.CancellationToken
                );
                return project;
            }
            catch
            {
                project.Dispose();
                throw;
            }
        }

        internal Task WriteLibrarySourceAsync(string source)
        {
            ArgumentNullException.ThrowIfNull(source);
            return File.WriteAllTextAsync(
                Path.Combine(_root, "Library", "Library.cs"),
                source,
                TestContext.CurrentContext.CancellationToken
            );
        }

        internal Task<BuildResult> BuildLibraryAsync()
        {
            return RunDotNetAsync(["build", Path.Combine(_root, "Library", "Library.csproj"), "-c", "Release", "--nologo"]);
        }

        internal string LibraryContractsExportPath(string framework)
        {
            ArgumentNullException.ThrowIfNull(framework);
            return Path.Combine(_root, "Library", "obj", "Release", framework, "SharpProof", "contracts-export.json");
        }

        internal static Task<ConsumerProject> CreateWithLongPathAsync(string source)
        {
            ArgumentNullException.ThrowIfNull(source);
            var segment = new string('l', 48);
            return CreateCoreAsync(
                source,
                useSpaces: false,
                [("TargetFrameworks", "netstandard2.0")],
                Path.Combine(
                    "consumer-long-" + Guid.NewGuid().ToString("N"),
                    segment + "1",
                    segment + "2",
                    segment + "3",
                    segment + "4",
                    segment + "5"
                ),
                allowRestoreCache: false
            );
        }

        private static async Task<ConsumerProject> CreateCoreAsync(
            string source,
            bool useSpaces,
            ImmutableArray<(string Name, string Value)> properties,
            string? explicitName = null,
            string items = "",
            bool allowRestoreCache = true
        )
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            ArgumentNullException.ThrowIfNull(source);
            var name = explicitName ?? (useSpaces ? "consumer project " + Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N"));
            var temporary = TempDirectory.CreateOwned(
                "SharpProof.Package.Test",
                name,
                "Refusing to remove an unexpected package-test consumer directory."
            );
            try
            {
                var root = temporary.FullName;
                var template = await s_projectTemplate.Value;
                File.Copy(Path.Combine(template.Repository, "global.json"), Path.Combine(root, "global.json"));
                await File.WriteAllTextAsync(Path.Combine(root, "Subject.cs"), source, TestContext.CurrentContext.CancellationToken);
                await File.WriteAllTextAsync(
                    Path.Combine(root, "Consumer.csproj"),
                    CreateProjectXml(template, properties, items),
                    TestContext.CurrentContext.CancellationToken
                );
                var project = new ConsumerProject(temporary);
                if (allowRestoreCache && string.IsNullOrEmpty(items) && !HasRestoreAffectingProperty(properties))
                {
                    await project.SeedRestoreFromTemplateAsync(template, properties);
                }
                return project;
            }
            catch
            {
                temporary.Dispose();
                throw;
            }
        }

        private static bool HasRestoreAffectingProperty(ImmutableArray<(string Name, string Value)> properties)
        {
            foreach (var (name, _) in properties)
            {
                if (
                    string.Equals(name, "NETCoreSdkVersion", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "RuntimeIdentifier", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "RuntimeIdentifiers", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "DisableImplicitFrameworkReferences", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "NuGetAudit", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("Restore", StringComparison.OrdinalIgnoreCase)
                )
                {
                    return true;
                }
            }
            return false;
        }

        private static bool HasBuildRestoreOverride(ImmutableArray<(string Name, string Value)> properties)
        {
            foreach (var (name, _) in properties)
            {
                if (
                    string.Equals(name, "TargetFramework", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "TargetFrameworks", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "OutputType", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "UseAppHost", StringComparison.OrdinalIgnoreCase)
                    || HasRestoreAffectingProperty([(name, string.Empty)])
                )
                {
                    return true;
                }
            }
            return false;
        }

        private static RestoreTemplateKey BuildRestoreTemplateKey(ImmutableArray<(string Name, string Value)> properties)
        {
            var tfm = string.Empty;
            var tfms = string.Empty;
            var outputType = string.Empty;
            var useAppHost = string.Empty;
            foreach (var (name, value) in properties)
            {
                if (string.Equals(name, "TargetFramework", StringComparison.OrdinalIgnoreCase))
                {
                    tfm = value.Trim();
                }
                else if (string.Equals(name, "TargetFrameworks", StringComparison.OrdinalIgnoreCase))
                {
                    tfms = value.Trim();
                }
                else if (string.Equals(name, "OutputType", StringComparison.OrdinalIgnoreCase))
                {
                    outputType = value.Trim();
                }
                else if (string.Equals(name, "UseAppHost", StringComparison.OrdinalIgnoreCase))
                {
                    useAppHost = value.Trim();
                }
            }
            if (string.IsNullOrEmpty(tfm) && string.IsNullOrEmpty(tfms))
            {
                tfm = "net8.0";
            }
            return new RestoreTemplateKey(tfm, tfms, outputType, useAppHost);
        }

        private async Task SeedRestoreFromTemplateAsync(
            ProjectTemplate template,
            ImmutableArray<(string Name, string Value)> properties
        )
        {
            var key = BuildRestoreTemplateKey(properties);
            var restoreTemplate = await s_restoreTemplates
                .GetOrAdd(
                    key,
                    k => new Lazy<Task<RestoreTemplate>>(() => CreateRestoreTemplateAsync(template, k))
                )
                .Value;
            var targetRoot = _root;
            var templateRoot = restoreTemplate.Root;
            var jsonTemplateRoot = JsonEncodedText.Encode(templateRoot).Value;
            var jsonTargetRoot = JsonEncodedText.Encode(targetRoot).Value;
            var xmlTemplateRoot = SecurityElement.Escape(templateRoot);
            var xmlTargetRoot = SecurityElement.Escape(targetRoot);
            var targetObj = Path.Combine(targetRoot, "obj");
            Directory.CreateDirectory(targetObj);
            foreach (var (relativePath, content, isText) in restoreTemplate.Files)
            {
                var destination = Path.Combine(targetObj, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (!isText)
                {
                    File.Copy(Path.Combine(templateRoot, "obj", relativePath), destination, overwrite: true);
                    continue;
                }
                var rewritten = content
                    .Replace(jsonTemplateRoot, jsonTargetRoot, StringComparison.Ordinal)
                    .Replace(xmlTemplateRoot, xmlTargetRoot, StringComparison.Ordinal)
                    .Replace(templateRoot, targetRoot, StringComparison.Ordinal);
                if (
                    rewritten.Contains(templateRoot, StringComparison.Ordinal)
                    || rewritten.Contains(jsonTemplateRoot, StringComparison.Ordinal)
                    || rewritten.Contains(xmlTemplateRoot, StringComparison.Ordinal)
                )
                {
                    throw new InvalidOperationException(
                        $"Stale restore template path remained in '{relativePath}' after rewriting."
                    );
                }
                await File.WriteAllTextAsync(
                    destination,
                    rewritten,
                    new System.Text.UTF8Encoding(false),
                    TestContext.CurrentContext.CancellationToken
                );
            }
            _restored = true;
        }

        private static async Task<RestoreTemplate> CreateRestoreTemplateAsync(
            ProjectTemplate template,
            RestoreTemplateKey key
        )
        {
            var temporary = TempDirectory.CreateOwned(
                "SharpProof.RestoreTemplate.Test",
                Guid.NewGuid().ToString("N"),
                "Refusing to remove an unexpected restore-template directory."
            );
            try
            {
                var root = temporary.FullName;
                File.Copy(Path.Combine(template.Repository, "global.json"), Path.Combine(root, "global.json"));
                var props = ImmutableArray.CreateBuilder<(string Name, string Value)>();
                if (!string.IsNullOrEmpty(key.TargetFramework))
                {
                    props.Add(("TargetFramework", key.TargetFramework));
                }
                if (!string.IsNullOrEmpty(key.TargetFrameworks))
                {
                    props.Add(("TargetFrameworks", key.TargetFrameworks));
                }
                if (!string.IsNullOrEmpty(key.OutputType))
                {
                    props.Add(("OutputType", key.OutputType));
                }
                if (!string.IsNullOrEmpty(key.UseAppHost))
                {
                    props.Add(("UseAppHost", key.UseAppHost));
                }
                var projectPath = Path.Combine(root, "Consumer.csproj");
                await File.WriteAllTextAsync(
                    projectPath,
                    CreateProjectXml(template, props.ToImmutable()),
                    CancellationToken.None
                );
                var startInfo = ProcessRunner.CreateStartInfo(
                    root,
                    "dotnet",
                    ["restore", projectPath, "--nologo", "-p:SharpProofVerify=false", "-p:NuGetAudit=false"]
                );
                var result = await ProcessRunner.RunCapturedAsync(startInfo, CancellationToken.None);
                if (result.ExitCode != 0)
                {
                    throw new InvalidOperationException(
                        $"Failed to restore template project ({key}):{Environment.NewLine}{result.CombinedOutput}"
                    );
                }
                var objRoot = Path.Combine(root, "obj");
                if (!File.Exists(Path.Combine(objRoot, "project.assets.json")))
                {
                    throw new InvalidOperationException($"Template restore did not produce project.assets.json ({key}).");
                }
                var files = ImmutableArray.CreateBuilder<(string RelativePath, string Content, bool IsText)>();
                foreach (var file in Directory.EnumerateFiles(objRoot, "*", SearchOption.AllDirectories))
                {
                    var relativePath = Path.GetRelativePath(objRoot, file);
                    var extension = Path.GetExtension(file);
                    var isText =
                        extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
                        || extension.Equals(".props", StringComparison.OrdinalIgnoreCase)
                        || extension.Equals(".targets", StringComparison.OrdinalIgnoreCase)
                        || extension.Equals(".cache", StringComparison.OrdinalIgnoreCase);
                    var content = isText ? await File.ReadAllTextAsync(file, CancellationToken.None) : string.Empty;
                    files.Add((relativePath, content, isText));
                }
                return new RestoreTemplate(temporary, root, files.ToImmutable());
            }
            catch
            {
                temporary.Dispose();
                throw;
            }
        }

        internal Task<BuildResult> BuildWithAnalyzersAsync(ImmutableArray<(string Name, string Value)> properties)
        {
            return BuildAsync(true, [("SharpProofRunAnalyzersForPackageTests", "true"), .. properties]);
        }

        internal async Task<WorkerVerifyResponse> ReadResultAsync()
        {
            var json = await File.ReadAllTextAsync(ResultPath, TestContext.CurrentContext.CancellationToken);
            return WorkerProtocolJson.DeserializeResponse(json)!;
        }

        internal async Task<BuildResult> BuildAsync(bool? verify, ImmutableArray<(string Name, string Value)> properties)
        {
            var hasRestoreOverride = HasBuildRestoreOverride(properties);
            var arguments = ImmutableArray.CreateBuilder<string>();
            arguments.AddRange((ImmutableArray<string>)["build", ProjectPath, "-c", "Release", "--nologo"]);
            if (_restored && !hasRestoreOverride)
            {
                arguments.Add("--no-restore");
            }
            if (verify.HasValue)
            {
                arguments.Add("-p:SharpProofVerify=" + (verify.Value ? "true" : "false"));
            }

            arguments.AddRange(properties.Select(static property => "-p:" + property.Name + "=" + property.Value));
            var result = await RunDotNetAsync(arguments.ToImmutable());
            if (result.ExitCode == 0 && !hasRestoreOverride && File.Exists(Path.Combine(_root, "obj", "project.assets.json")))
            {
                _restored = true;
            }
            return result;
        }

        internal async Task<BuildResult> RestoreAsync(ImmutableArray<(string Name, string Value)> properties)
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            var arguments = ImmutableArray.CreateBuilder<string>();
            arguments.AddRange(
                (ImmutableArray<string>)["restore", ProjectPath, "--nologo", "-p:SharpProofVerify=false", "-p:NuGetAudit=false"]
            );
            arguments.AddRange(properties.Select(static property => "-p:" + property.Name + "=" + property.Value));
            var result = await RunDotNetAsync(arguments.ToImmutable());
            if (result.ExitCode == 0 && properties.IsEmpty && File.Exists(Path.Combine(_root, "obj", "project.assets.json")))
            {
                _restored = true;
            }
            return result;
        }

        internal Task<BuildResult> RebuildAsync(bool? verify, ImmutableArray<(string Name, string Value)> properties)
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            var arguments = ImmutableArray.CreateBuilder<string>();
            arguments.AddRange((ImmutableArray<string>)["build", ProjectPath, "-t:Rebuild", "-c", "Release", "--no-restore", "--nologo"]);
            if (verify.HasValue)
            {
                arguments.Add("-p:SharpProofVerify=" + (verify.Value ? "true" : "false"));
            }
            arguments.AddRange(properties.Select(static property => "-p:" + property.Name + "=" + property.Value));
            return RunDotNetAsync(arguments.ToImmutable());
        }

        internal async Task<ImmutableDictionary<string, string>> EvaluatePropertiesAsync(ImmutableArray<string> propertyNames)
        {
            if (propertyNames.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(propertyNames));
            }
            var result = await RunDotNetAsync(["msbuild", ProjectPath, "--nologo", "-getProperty:" + string.Join(';', propertyNames)]);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException(result.Output);
            }
            using var document = JsonDocument.Parse(result.Output);
            var properties = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            foreach (var name in propertyNames)
            {
                ArgumentNullException.ThrowIfNull(name);
                var value = document.RootElement.GetProperty("Properties").GetProperty(name).GetString() ?? string.Empty;
                if (properties.ContainsKey(name))
                {
                    throw new ArgumentException("An item with the same key has already been added. Key: " + name);
                }
                properties.Add(name, value);
            }
            return properties.ToImmutable();
        }

        internal Task<BuildResult> RunVerificationTargetAsync(ImmutableArray<(string Name, string Value)> properties)
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            return RunVerificationTargetCoreAsync(Guid.NewGuid().ToString("N"), properties);
        }

        internal async Task<string> CopyCompilerManifestForInvocationAsync()
        {
            var invocationManifest = CompilerManifestPath + "." + Guid.NewGuid().ToString("N") + ".invocation";
            await using var source = File.OpenRead(CompilerManifestPath);
            await using var destination = new FileStream(
                invocationManifest,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.Asynchronous
            );
            await source.CopyToAsync(destination, TestContext.CurrentContext.CancellationToken);
            return invocationManifest;
        }

        internal Task<BuildResult> RunVerificationTargetWithInvocationIdAsync(
            string invocationId,
            ImmutableArray<(string Name, string Value)> properties
        )
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            ArgumentNullException.ThrowIfNull(invocationId);
            return RunVerificationTargetCoreAsync(invocationId, properties);
        }

        private Task<BuildResult> RunVerificationTargetCoreAsync(
            string invocationId,
            ImmutableArray<(string Name, string Value)> properties
        )
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            ArgumentNullException.ThrowIfNull(invocationId);
            var arguments = ImmutableArray.CreateBuilder<string>();
            arguments.AddRange(
                (ImmutableArray<string>)
                    [
                        "msbuild",
                        ProjectPath,
                        "/t:_SharpProofVerifyCore",
                        "/nologo",
                        "-p:Configuration=Release",
                        "-p:TargetFramework=net8.0",
                        "-p:SharpProofVerify=true",
                        "-p:SharpProofVerifyRequestFile=" + RequestPath,
                        "-p:SharpProofVerifyResultFile=" + ResultPath,
                        "-p:SharpProofVerifyCacheDirectory=" + Path.Combine(_root, "obj", "Release", "net8.0", "SharpProof", "cache"),
                        "-p:_SharpProofInvocationId=" + invocationId,
                    ]
            );
            arguments.AddRange(properties.Select(static property => "-p:" + property.Name + "=" + property.Value));
            return RunDotNetAsync(arguments.ToImmutable());
        }

        internal Task<BuildResult> RunCleanupTargetAsync(string invocationId, string? invocationDirectory = null)
        {
            ArgumentNullException.ThrowIfNull(invocationId);
            var arguments = ImmutableArray.CreateBuilder<string>();
            arguments.AddRange(
                (ImmutableArray<string>)
                    [
                        "msbuild",
                        ProjectPath,
                        "/t:_SharpProofCleanupInvocation",
                        "/nologo",
                        "-p:Configuration=Release",
                        "-p:TargetFramework=net8.0",
                        "-p:_SharpProofInvocationId=" + invocationId,
                    ]
            );
            if (!string.IsNullOrEmpty(invocationDirectory))
            {
                arguments.Add("-p:_SharpProofInvocationDirectory=" + invocationDirectory);
            }
            return RunDotNetAsync(arguments.ToImmutable());
        }

        internal Task<BuildResult> RunNonBuildingInitializationAsync(string sarifPath)
        {
            ArgumentNullException.ThrowIfNull(sarifPath);
            return RunDotNetAsync([
                "msbuild",
                ProjectPath,
                "/t:GenerateMSBuildEditorConfigFile",
                "/nologo",
                "-p:Configuration=Release",
                "-p:TargetFramework=net8.0",
                "-p:SharpProofVerify=true",
                "-p:BuildingProject=false",
                "-p:SharpProofVerifyRequestFile=" + RequestPath,
                "-p:SharpProofVerifyResultFile=" + ResultPath,
                "-p:SharpProofCompilerManifestFile=" + CompilerManifestPath,
                "-p:SharpProofVerifySarifFile=" + sarifPath,
            ]);
        }

        private async Task<BuildResult> RunDotNetAsync(IEnumerable<string> arguments)
        {
            ArgumentNullException.ThrowIfNull(arguments);
            var startInfo = ProcessRunner.CreateStartInfo(_root, "dotnet", arguments);
            var result = await ProcessRunner.RunCapturedAsync(startInfo, TestContext.CurrentContext.CancellationToken);
            return new BuildResult(result.ExitCode, result.CombinedOutput);
        }

        public void Dispose()
        {
            _temporary.Dispose();
        }

        private static string CreateProjectXml(ProjectTemplate template, ImmutableArray<(string Name, string Value)> properties, string items = "")
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            var configuredProperties = string.Join(
                Environment.NewLine,
                properties.Select(static property =>
                    "    <" + property.Name + ">" + SecurityElement.Escape(property.Value) + "</" + property.Name + ">"
                )
            );
            var nativeZ3Property = string.IsNullOrEmpty(template.NativeZ3Path)
                ? string.Empty
                : "    <_SharpProofPackageNativeZ3Path>"
                    + template.NativeZ3Path
                    + "</_SharpProofPackageNativeZ3Path>"
                    + Environment.NewLine;
            return $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <Import Project="{template.PropsPath}" />
                  <Import Project="{template.VerifierPropsPath}" />
                  <PropertyGroup>
                    <_SharpProofTestAnalyzerDirectory>{template.AnalyzerDirectory}</_SharpProofTestAnalyzerDirectory>
                    <_SharpProofSharedDirectory>{template.SharedDirectory}</_SharpProofSharedDirectory>
                    <_SharpProofTestCollectorDirectory>{template.CollectorDirectory}</_SharpProofTestCollectorDirectory>
                    <_SharpProofTestCompilerCollectorPath>{template.CollectorDirectory}/SharpProof.CompilerCollector.dll</_SharpProofTestCompilerCollectorPath>
                    <!-- Worker-target fixtures opt into advisory; package-default tests cover zero-configuration installation. -->
                    <SharpProofProfile Condition="'$(SharpProofProfile)' == ''">advisory</SharpProofProfile>
                    <LangVersion>12.0</LangVersion>
                    <RestoreIgnoreFailedSources>true</RestoreIgnoreFailedSources>
                    <SharpProofWorkerPath>{template.WorkerPath}</SharpProofWorkerPath>
                    <SharpProofLauncherPath>{template.LauncherPath}</SharpProofLauncherPath>
                    <_SharpProofTestWorkerProtocolPath>{template.ProtocolPath}</_SharpProofTestWorkerProtocolPath>
                    <_SharpProofTestBuildTasksPath>{template.BuildTasksPath}</_SharpProofTestBuildTasksPath>
                    <_SharpProofPackageWorkerPath>{template.WorkerPath}</_SharpProofPackageWorkerPath>
                    <_SharpProofPackageWorkerPath Condition="'$(_SharpProofTestWorkerPath)' != ''">$([System.IO.Path]::GetFullPath('$(_SharpProofTestWorkerPath)'))</_SharpProofPackageWorkerPath>
                    <_SharpProofPackageLauncherPath>{template.LauncherPath}</_SharpProofPackageLauncherPath>
                    <_SharpProofPackageWorkerProtocolPath>{template.ProtocolPath}</_SharpProofPackageWorkerProtocolPath>
                    <_SharpProofPackageBuildTasksPath>{template.BuildTasksPath}</_SharpProofPackageBuildTasksPath>
                {nativeZ3Property}{configuredProperties}
                    <TargetFramework Condition="'$(TargetFrameworks)' == '' and '$(TargetFramework)' == ''">net8.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <Reference Include="SharpProof.Attributes">
                      <HintPath>{template.AttributesAssemblyPath}</HintPath>
                      <Private>true</Private>
                    </Reference>
                {items}
                  </ItemGroup>
                  <Import Project="{template.TargetsPath}" />
                  <Import Project="{template.VerifierTargetsPath}" />
                  <Target Name="_SharpProofTestInvalidatePublishedResult"
                          BeforeTargets="_SharpProofVerifyCore"
                          Condition="'$(BuildingProject)' == 'false' and
                                     '$(_SharpProofSkipTestInvalidation)' != 'true'">
                    <SharpProof.BuildTasks.InvalidatePublishedResult
                        ResultPath="$(SharpProofVerifyResultFile)"
                        ProjectDirectory="$(MSBuildProjectDirectory)"
                        RequestPath="$(SharpProofVerifyRequestFile)"
                        ManifestPath="$(SharpProofCompilerManifestFile)"
                        SarifPath="$(SharpProofVerifySarifFile)"
                        InvocationRequestPath="$(_SharpProofInvocationRequestFile)"
                        InvocationResultPath="$(_SharpProofInvocationResultFile)"
                        InvocationManifestPath="$(_SharpProofCompilerManifestPath)"
                        WorkerPath="$(_SharpProofWorkerPath)"
                        LauncherPath="$(_SharpProofLauncherPath)"
                        WorkerProtocolPath="$(_SharpProofWorkerProtocolPath)"
                        CachePath="$(_SharpProofActiveCacheDirectory)" />
                  </Target>
                  <Target Name="_RemoveSharpProofAnalyzersForWorkerTargetTest"
                          BeforeTargets="CoreCompile"
                          Condition="'$(SharpProofRunAnalyzersForPackageTests)' != 'true'">
                    <ItemGroup>
                      <!-- This fixture isolates worker targets; IDE enrollment is tested with the packed product. -->
                      <Analyzer Remove="$(_SharpProofAnalyzerPath);$(_SharpProofAnalyzerDirectory)/SharpProof.CodeFixes.dll" />
                    </ItemGroup>
                  </Target>
                </Project>
                """;
        }

        internal static Task WarmUpAsync()
        {
            return s_projectTemplate.Value;
        }

        internal static void DisposeSharedCompilerPayload()
        {
            s_sharedCompilerPayload?.Dispose();
            s_sharedCompilerPayload = null;
            foreach (var entry in s_restoreTemplates)
            {
                if (entry.Value.IsValueCreated && entry.Value.Value.IsCompletedSuccessfully)
                {
                    entry.Value.Value.Result.Dispose();
                }
            }
            s_restoreTemplates.Clear();
        }

        private static async Task<string> CreateSharedCompilerPayloadAsync(string repository, string configuration)
        {
            ArgumentException.ThrowIfNullOrEmpty(repository);
            ArgumentException.ThrowIfNullOrEmpty(configuration);
            var packageDirectory = Path.Combine(repository, "src", "SharpProof.Verifier");
            var manifest = XDocument.Parse(await File.ReadAllTextAsync(Path.Combine(packageDirectory, "SharpProof.Verifier.nuspec"), TestContext.CurrentContext.CancellationToken));
            var payload = TempDirectory.CreateOwned(
                "SharpProof.Compiler.Payload.Test",
                string.Empty,
                "Refusing to remove an unexpected compiler payload directory."
            );
            try
            {
                foreach (var entry in manifest.Descendants())
                {
                    var target = (string?)entry.Attribute("target");
                    var source = (string?)entry.Attribute("src");
                    if (
                        entry.Name.LocalName != "file"
                        || target != @"tools\shared\netstandard2.0"
                        || source is null
                        || !source.EndsWith(".dll", StringComparison.Ordinal)
                    )
                    {
                        continue;
                    }
                    var sourcePath = Path.GetFullPath(
                        Path.Combine(
                            packageDirectory,
                            source
                                .Replace("$configuration$", configuration, StringComparison.Ordinal)
                                .Replace('\\', Path.DirectorySeparatorChar)
                        )
                    );
                    File.Copy(sourcePath, Path.Combine(payload.FullName, Path.GetFileName(sourcePath)));
                }
                if (!File.Exists(Path.Combine(payload.FullName, "SharpProof.Compiler.Semantics.dll")))
                {
                    throw new InvalidDataException("The verifier manifest did not supply the shared compiler payload.");
                }
                s_sharedCompilerPayload = payload;
                return SecurityElement.Escape(payload.FullName);
            }
            catch
            {
                payload.Dispose();
                throw;
            }
        }

        private static async Task<ProjectTemplate> CreateProjectTemplateAsync()
        {
            static string EscapePath(ImmutableArray<string> parts)
            {
                if (parts.IsDefault)
                {
                    throw new ArgumentNullException(nameof(parts));
                }
                return SecurityElement.Escape(Path.Combine(parts.AsSpan()));
            }

            var repository = TestRepository.FindRoot();
            var nativeZ3Path = EscapePath([await ContainerContract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken)]);
            var attributes = EscapePath([ProductBuildOutputs.AttributesAssemblyPath()]);
            var props = EscapePath([repository, "src/SharpProof.Package", "build", "SharpProof.props"]);
            var verifierProps = EscapePath([repository, "src/SharpProof.Verifier", "build", "SharpProof.Verifier.props"]);
            var testConfiguration = new DirectoryInfo(Path.GetDirectoryName(typeof(WorkerMsBuildIntegrationTests).Assembly.Location)!)
                .Parent
                ?.Name
                ?? throw new InvalidOperationException("The test build configuration was not found.");
            var analyzerDirectory = EscapePath([repository, "src", "SharpProof.Analyzer", "bin", testConfiguration, "netstandard2.0"]);
            var collectorDirectory = EscapePath([
                repository,
                "src",
                "SharpProof.CompilerCollector",
                "bin",
                testConfiguration,
                "netstandard2.0",
            ]);
            var targets = EscapePath([repository, "src/SharpProof.Package", "build", "SharpProof.targets"]);
            var verifierTargets = EscapePath([repository, "src/SharpProof.Verifier", "build", "SharpProof.Verifier.targets"]);
            var worker = EscapePath([repository, "src", "SharpProof.Worker", "bin", testConfiguration, "net10.0", "SharpProof.Worker.dll"]);
            var launcher = worker;
            var protocol = EscapePath([
                repository,
                "src",
                "SharpProof.Worker.Protocol",
                "bin",
                testConfiguration,
                "netstandard2.0",
                "SharpProof.Worker.Protocol.dll",
            ]);
            var buildTasks = EscapePath([
                repository,
                "src",
                "SharpProof.BuildTasks",
                "bin",
                testConfiguration,
                "net10.0",
                "SharpProof.BuildTasks.dll",
            ]);
            var sharedDirectory = await CreateSharedCompilerPayloadAsync(repository, testConfiguration);
            return new ProjectTemplate(
                repository,
                nativeZ3Path,
                attributes,
                props,
                verifierProps,
                analyzerDirectory,
                collectorDirectory,
                sharedDirectory,
                targets,
                verifierTargets,
                worker,
                launcher,
                protocol,
                buildTasks
            );
        }
    }

    internal readonly record struct BuildResult(int ExitCode, string Output)
    {
        public string Output { get; init; } = Output ?? throw new System.ArgumentNullException(nameof(Output));
    }
}
