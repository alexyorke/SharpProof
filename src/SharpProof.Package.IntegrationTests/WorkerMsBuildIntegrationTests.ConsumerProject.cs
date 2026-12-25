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
        ImmutableArray<byte> Bytes, string ProjectDirectory, WorkerFeatureSet Features,
        string ManifestHash, ImmutableArray<string> ClaimPaths)
    {
        internal static async Task<CompilerManifestArtifact> ReadAsync(string path)
        {
            System.ArgumentNullException.ThrowIfNull(path);
            Assert.That(File.Exists(path), Is.True, path);
            var bytes = (await File.ReadAllBytesAsync(path)).ToImmutableArray();
            using var document = JsonDocument.Parse(bytes.AsMemory());
            var root = document.RootElement;
            var manifest = root.GetProperty("manifest");
            var artifact = new CompilerManifestArtifact(
                bytes,
                root.GetProperty("compilation").GetProperty("projectDirectory").GetString() ?? string.Empty,
                root.GetProperty("features").Deserialize<WorkerFeatureSet>(WorkerProtocolJson.Options),
                manifest.GetProperty("hash").GetString() ?? string.Empty,
                [.. manifest.GetProperty("claims").EnumerateArray()
                    .Select(static claim => ((claim.ValueKind == System.Text.Json.JsonValueKind.Undefined) ? throw new System.ArgumentException("Value must be initialized.", nameof(claim)) : (claim.GetProperty("location").GetProperty("path").GetString() ?? string.Empty)))]);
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
        public ImmutableArray<byte> Bytes { get; init; } = Bytes.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Bytes)) : Bytes;
        public string ProjectDirectory { get; init; } = ProjectDirectory ?? throw new System.ArgumentNullException(nameof(ProjectDirectory));
        public string ManifestHash { get; init; } = ManifestHash ?? throw new System.ArgumentNullException(nameof(ManifestHash));
        public ImmutableArray<string> ClaimPaths { get; init; } = ClaimPaths.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(ClaimPaths)) : ClaimPaths;
    }
    private sealed class ConsumerProject : IDisposable
    {
        private static readonly Lazy<ProjectTemplate> s_projectTemplate =
            new(CreateProjectTemplate);
        private static TempDirectory? s_sharedCompilerPayload;
        private readonly TempDirectory _temporary;
        private readonly string _root;
        private bool _defaultRestoreCompleted;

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
            string BuildTasksPath)
        {
            public string Repository { get; init; } = Repository ?? throw new System.ArgumentNullException(nameof(Repository));
            public string NativeZ3Path { get; init; } = NativeZ3Path ?? throw new System.ArgumentNullException(nameof(NativeZ3Path));
            public string AttributesAssemblyPath { get; init; } = AttributesAssemblyPath ?? throw new System.ArgumentNullException(nameof(AttributesAssemblyPath));
            public string PropsPath { get; init; } = PropsPath ?? throw new System.ArgumentNullException(nameof(PropsPath));
            public string VerifierPropsPath { get; init; } = VerifierPropsPath ?? throw new System.ArgumentNullException(nameof(VerifierPropsPath));
            public string AnalyzerDirectory { get; init; } = AnalyzerDirectory ?? throw new System.ArgumentNullException(nameof(AnalyzerDirectory));
            public string SharedDirectory { get; init; } = SharedDirectory ?? throw new System.ArgumentNullException(nameof(SharedDirectory));
            public string CollectorDirectory { get; init; } = CollectorDirectory ?? throw new System.ArgumentNullException(nameof(CollectorDirectory));
            public string TargetsPath { get; init; } = TargetsPath ?? throw new System.ArgumentNullException(nameof(TargetsPath));
            public string VerifierTargetsPath { get; init; } = VerifierTargetsPath ?? throw new System.ArgumentNullException(nameof(VerifierTargetsPath));
            public string WorkerPath { get; init; } = WorkerPath ?? throw new System.ArgumentNullException(nameof(WorkerPath));
            public string LauncherPath { get; init; } = LauncherPath ?? throw new System.ArgumentNullException(nameof(LauncherPath));
            public string ProtocolPath { get; init; } = ProtocolPath ?? throw new System.ArgumentNullException(nameof(ProtocolPath));
            public string BuildTasksPath { get; init; } = BuildTasksPath ?? throw new System.ArgumentNullException(nameof(BuildTasksPath));
        }

        private ConsumerProject(TempDirectory temporary)
        {
            System.ArgumentNullException.ThrowIfNull(temporary);
            _temporary = temporary;
            _root = temporary.FullName;
            var root = _root;
            ProjectPath = Path.Combine(root, "Consumer.csproj");
            RequestPath = Path.Combine(
                root,
                "obj",
                "Release",
                "net8.0",
                "SharpProof",
                "request.json");
            ResultPath = Path.Combine(
                root,
                "obj",
                "Release",
                "net8.0",
                "SharpProof",
                "result.json");
            CompilerManifestPath = Path.Combine(
                root,
                "obj",
                "Release",
                "net8.0",
                "SharpProof",
                "compiler-manifest.json");
            CollisionWorkerPath = Path.Combine(
                root,
                "obj",
                "collision-worker",
                "SharpProof.Worker.dll");
        }

        internal string ProjectPath
        {
            get;
        }
        internal string Root => _root;

        internal string RequestPath
        {
            get;
        }
        internal string ResultPath
        {
            get;
        }
        internal string CompilerManifestPath
        {
            get;
        }
        internal string InvocationRunsDirectory => Path.Combine(
            _root,
            "obj",
            "Release",
            "net8.0",
            "SharpProof",
            "runs");
        internal ImmutableArray<string> InvocationRunRoots =>
            Directory.Exists(InvocationRunsDirectory)
                ? Directory.GetDirectories(InvocationRunsDirectory).ToImmutableArray()
                : [];
        internal string CollisionWorkerPath
        {
            get;
        }
        internal string VerifyOutputPath(string framework, string fileName)
        {
            System.ArgumentNullException.ThrowIfNull(fileName);
            System.ArgumentNullException.ThrowIfNull(framework);
            return Path.Combine(_root, "obj", "Release", framework, "SharpProof",
                fileName);
        }

        internal string InvocationRunRoot(string invocationId)
        {
            System.ArgumentNullException.ThrowIfNull(invocationId);
            return Path.Combine(InvocationRunsDirectory, invocationId);
        }

        internal string CreateInvocationRunRoot(string invocationId)
        {
            System.ArgumentNullException.ThrowIfNull(invocationId);
            var path = InvocationRunRoot(invocationId);
            Directory.CreateDirectory(path);
            File.WriteAllText(
                Path.Combine(path, "owned-state.txt"),
                "owned",
                new System.Text.UTF8Encoding(false));
            return path;
        }

        internal string CompilerOutputPath(string kind)
        {
            var intermediate = Path.Combine(
                _root, "obj", "Release", "net8.0");
            return kind switch
            {
                "target" => Path.Combine(
                    _root, "bin", "Release", "net8.0", "Consumer.dll"),
                "intermediate" => Path.Combine(intermediate, "Consumer.dll"),
                "documentation" => Path.Combine(intermediate, "Consumer.xml"),
                "debug-symbols" => Path.Combine(intermediate, "Consumer.pdb"),
                "reference-assembly" => Path.Combine(
                    intermediate, "ref", "Consumer.dll"),
                "generated-editorconfig" => Path.Combine(
                    intermediate,
                    "Consumer.GeneratedMSBuildEditorConfig.editorconfig"),
                "intermediate-apphost" => Path.Combine(
                    intermediate, "apphost"),
                "final-apphost" => Path.Combine(
                    _root, "bin", "Release", "net8.0", "Consumer"),
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
        }

        internal static ConsumerProject Create(
            string source,
            bool useSpaces = false)
        {
            System.ArgumentNullException.ThrowIfNull(source);
            return CreateCore(source, useSpaces, []);
        }

        internal static ConsumerProject CreateConfigured(
            string source,
            ImmutableArray<(string Name, string Value)> properties)
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            System.ArgumentNullException.ThrowIfNull(source);
            return CreateCore(source, useSpaces: false, properties);
        }

        internal static ConsumerProject CreateWithPercentPath(
            string source,
            ImmutableArray<(string Name, string Value)> properties)
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            System.ArgumentNullException.ThrowIfNull(source);
            return CreateCore(
                source,
                useSpaces: false,
                properties,
                "consumer-%TEMP%-" + Guid.NewGuid().ToString("N"));
        }

        // The consumer references a plain SDK library project in Library/.
        internal static ConsumerProject CreateWithLibrary(string source, string librarySource)
        {
            System.ArgumentNullException.ThrowIfNull(source);
            System.ArgumentNullException.ThrowIfNull(librarySource);
            var project = CreateCore(source, useSpaces: false, [], items: """
                    <Compile Remove="Library/**" />
                    <ProjectReference Include="Library/Library.csproj" />
                """);
            try
            {
                var library = Directory.CreateDirectory(Path.Combine(project._root, "Library")).FullName;
                File.WriteAllText(Path.Combine(library, "Library.cs"), librarySource, new System.Text.UTF8Encoding(false));
                File.WriteAllText(Path.Combine(library, "Library.csproj"), $"""
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup>
                        <TargetFramework>net8.0</TargetFramework>
                        <LangVersion>12.0</LangVersion>
                        <RestoreIgnoreFailedSources>true</RestoreIgnoreFailedSources>
                      </PropertyGroup>
                      <ItemGroup>
                        <Reference Include="SharpProof.Attributes">
                          <HintPath>{s_projectTemplate.Value.AttributesAssemblyPath}</HintPath>
                        </Reference>
                      </ItemGroup>
                    </Project>
                    """, new System.Text.UTF8Encoding(false));
                return project;
            }
            catch
            {
                project.Dispose();
                throw;
            }
        }

        // The consumer references a verified library project in Library/,
        // which exports the Requires of its callables. The consumer verifies
        // with require-proven; the library only verifies, advisory.
        internal static ConsumerProject CreateWithVerifiedLibrary(string source, string librarySource,
            string libraryFrameworks = "net8.0")
        {
            System.ArgumentNullException.ThrowIfNull(source);
            System.ArgumentNullException.ThrowIfNull(librarySource);
            System.ArgumentNullException.ThrowIfNull(libraryFrameworks);
            var project = CreateCore(source, useSpaces: false,
                [("SharpProofVerify", "true"), ("SharpProofVerifyPolicy", "require-proven")], items: """
                    <Compile Remove="Library/**" />
                    <ProjectReference Include="Library/Library.csproj" />
                """);
            try
            {
                var library = Directory.CreateDirectory(Path.Combine(project._root, "Library")).FullName;
                project.WriteLibrarySource(librarySource);
                ImmutableArray<(string Name, string Value)> properties = libraryFrameworks.Contains(';', StringComparison.Ordinal)
                    ? [("SharpProofVerify", "true"), ("TargetFrameworks", libraryFrameworks)]
                    : [("SharpProofVerify", "true"), ("TargetFramework", libraryFrameworks)];
                File.WriteAllText(Path.Combine(library, "Library.csproj"), CreateProjectXml(properties),
                    new System.Text.UTF8Encoding(false));
                return project;
            }
            catch
            {
                project.Dispose();
                throw;
            }
        }

        internal void WriteLibrarySource(string source)
        {
            System.ArgumentNullException.ThrowIfNull(source);
            File.WriteAllText(Path.Combine(_root, "Library", "Library.cs"), source, new System.Text.UTF8Encoding(false));
        }

        // Builds every target framework of the library on its own.
        internal Task<BuildResult> BuildLibraryAsync()
        {
            return RunDotNetAsync(["build", Path.Combine(_root, "Library", "Library.csproj"), "-c", "Release", "--nologo",
                "/m:1", "/nodeReuse:false"]);
        }

        internal string LibraryContractsExportPath(string framework)
        {
            System.ArgumentNullException.ThrowIfNull(framework);
            return Path.Combine(_root, "Library", "obj", "Release", framework, "SharpProof", "contracts-export.json");
        }

        internal static ConsumerProject CreateWithLongPath(string source)
        {
            System.ArgumentNullException.ThrowIfNull(source);
            var segment = new string('l', 48);
            return CreateCore(
                source,
                useSpaces: false,
                [("TargetFrameworks", "netstandard2.0")],
                Path.Combine(
                    "consumer-long-" + Guid.NewGuid().ToString("N"),
                    segment + "1",
                    segment + "2",
                    segment + "3",
                    segment + "4",
                    segment + "5"));
        }

        private static ConsumerProject CreateCore(
            string source,
            bool useSpaces,
            ImmutableArray<(string Name, string Value)> properties,
            string? explicitName = null,
            string items = "")
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            System.ArgumentNullException.ThrowIfNull(source);
            var name = explicitName ?? (useSpaces
                ? "consumer project " + Guid.NewGuid().ToString("N")
                : Guid.NewGuid().ToString("N"));
            var temporary = TempDirectory.CreateOwned(
                "SharpProof.Package.Test",
                name,
                "Refusing to remove an unexpected package-test consumer directory.");
            try
            {
                var root = temporary.FullName;
                var template = s_projectTemplate.Value;
                File.Copy(
                    Path.Combine(template.Repository, "global.json"),
                    Path.Combine(root, "global.json"));
                File.WriteAllText(
                    Path.Combine(root, "Subject.cs"),
                    source,
                    new System.Text.UTF8Encoding(false));
                File.WriteAllText(
                    Path.Combine(root, "Consumer.csproj"),
                    CreateProjectXml(properties, items),
                    new System.Text.UTF8Encoding(false));
                return new ConsumerProject(temporary);
            }
            catch
            {
                temporary.Dispose();
                throw;
            }
        }

        internal Task<BuildResult> BuildAsync(
            bool? verify,
            ImmutableArray<(string Name, string Value)> properties)
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            return BuildCoreAsync(
                verify,
                buildInParallel: null,
                properties: properties);
        }

        internal Task<BuildResult> BuildNoRestoreAsync(
            bool? verify,
            ImmutableArray<(string Name, string Value)> properties)
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            return BuildCoreAsync(
                verify,
                buildInParallel: null,
                properties: properties,
                forceNoRestore: true);
        }

        internal Task<BuildResult> BuildSerialAsync(
            bool? verify,
            ImmutableArray<(string Name, string Value)> properties)
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            return BuildCoreAsync(
                verify,
                buildInParallel: false,
                properties: properties);
        }

        internal Task<BuildResult> BuildParallelAsync(
            bool? verify,
            ImmutableArray<(string Name, string Value)> properties)
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            return BuildCoreAsync(
                verify,
                buildInParallel: true,
                properties: properties);
        }

        private async Task<BuildResult> BuildCoreAsync(
            bool? verify,
            bool? buildInParallel,
            ImmutableArray<(string Name, string Value)> properties,
            bool forceNoRestore = false)
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            var restoreSensitive = properties.Any(
                static property => IsRestoreSensitiveProperty(property.Name));
            if (restoreSensitive)
            {
                _defaultRestoreCompleted = false;
            }
            var skipRestore = forceNoRestore ||
                _defaultRestoreCompleted &&
                !restoreSensitive &&
                File.Exists(Path.Combine(_root, "obj", "project.assets.json"));
            var arguments = ImmutableArray.CreateBuilder<string>();
            arguments.AddRange((ImmutableArray<string>)[
                "build",
                ProjectPath,
                "-c",
                "Release",
                "--nologo",
                buildInParallel == true ? "/m:3" : "/m:1",
                "/nodeReuse:false",
                "-p:GeneratePackageOnBuild=false"
            ]);
            if (buildInParallel.HasValue)
            {
                arguments.Add(
                    "-p:BuildInParallel=" +
                    (buildInParallel.Value ? "true" : "false"));
            }
            if (skipRestore)
            {
                arguments.Add("--no-restore");
            }
            if (verify.HasValue)
            {
                arguments.Add(
                    "-p:SharpProofVerify=" +
                        (verify.Value ? "true" : "false"));
                if (!verify.Value)
                {
                    // These setup builds deliberately keep verification off;
                    // no analyzer output is consumed before the follow-up
                    // target invocation. Avoid paying for analyzer execution
                    // while preserving the MSBuild/property checks under test.
                    arguments.Add("-p:RunAnalyzersDuringBuild=false");
                }
            }

            arguments.AddRange(properties.Select(static property =>
                "-p:" + property.Name + "=" + property.Value));
            var result = await RunDotNetAsync(arguments.ToImmutable());
            if (result.ExitCode == 0 && !restoreSensitive)
            {
                _defaultRestoreCompleted = true;
            }
            return result;
        }

        internal async Task<BuildResult> RestoreAsync(
            ImmutableArray<(string Name, string Value)> properties)
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            var restoreSensitive = properties.Any(
                static property => IsRestoreSensitiveProperty(property.Name));
            if (restoreSensitive)
            {
                _defaultRestoreCompleted = false;
            }
            var arguments = ImmutableArray.CreateBuilder<string>();
            arguments.AddRange((ImmutableArray<string>)[
                "restore",
                ProjectPath,
                "--nologo",
                "/nodeReuse:false",
                "-p:SharpProofVerify=false",
                "-p:NuGetAudit=false"
            ]);
            arguments.AddRange(properties.Select(static property =>
                "-p:" + property.Name + "=" + property.Value));
            var result = await RunDotNetAsync(arguments.ToImmutable());
            if (result.ExitCode == 0 && !restoreSensitive)
            {
                _defaultRestoreCompleted = true;
            }
            return result;
        }

        private static bool IsRestoreSensitiveProperty(string name)
        {
            System.ArgumentNullException.ThrowIfNull(name);
            return name.Equals(
                       "BaseIntermediateOutputPath",
                       StringComparison.OrdinalIgnoreCase) ||
                name.Equals(
                    "MSBuildProjectExtensionsPath",
                    StringComparison.OrdinalIgnoreCase) ||
                name.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("TargetFrameworks", StringComparison.OrdinalIgnoreCase) ||
                name.Equals(
                    "RuntimeIdentifier",
                    StringComparison.OrdinalIgnoreCase) ||
                name.Equals(
                    "RuntimeIdentifiers",
                    StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("Restore", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("Package", StringComparison.OrdinalIgnoreCase);
        }

        internal Task<BuildResult> RebuildParallelAsync(
            bool? verify,
            ImmutableArray<(string Name, string Value)> properties)
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            return RebuildCoreAsync(
                verify,
                buildInParallel: true,
                properties: properties);
        }

        private Task<BuildResult> RebuildCoreAsync(
            bool? verify,
            bool? buildInParallel,
            ImmutableArray<(string Name, string Value)> properties)
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            var arguments = ImmutableArray.CreateBuilder<string>();
            arguments.AddRange((ImmutableArray<string>)[
                "build",
                ProjectPath,
                "-t:Rebuild",
                "-c",
                "Release",
                "--no-restore",
                "--nologo",
                buildInParallel == true ? "/m:3" : "/m:1",
                "/nodeReuse:false",
                "-p:GeneratePackageOnBuild=false"
            ]);
            if (buildInParallel.HasValue)
            {
                arguments.Add(
                    "-p:BuildInParallel=" +
                    (buildInParallel.Value ? "true" : "false"));
            }
            if (verify.HasValue)
            {
                arguments.Add(
                    "-p:SharpProofVerify=" +
                    (verify.Value ? "true" : "false"));
            }
            arguments.AddRange(properties.Select(static property =>
                "-p:" + property.Name + "=" + property.Value));
            return RunDotNetAsync(arguments.ToImmutable());
        }

        internal async Task<ImmutableDictionary<string, string>>
            EvaluatePropertiesAsync(ImmutableArray<string> propertyNames)
        {
            if (propertyNames.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(propertyNames));
            }
            var result = await RunDotNetAsync([
                "msbuild",
                ProjectPath,
                "--nologo",
                "-getProperty:" + string.Join(';', propertyNames)
            ]);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException(result.Output);
            }
            using var document = JsonDocument.Parse(result.Output);
            var properties = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            foreach (var name in propertyNames)
            {
                System.ArgumentNullException.ThrowIfNull(name);
                var value = document.RootElement.GetProperty("Properties").GetProperty(name).GetString() ?? string.Empty;
                if (properties.ContainsKey(name))
                {
                    throw new ArgumentException("An item with the same key has already been added. Key: " + name);
                }
                properties.Add(name, value);
            }
            return properties.ToImmutable();
        }

        internal Task<BuildResult> RunVerificationTargetAsync(
            ImmutableArray<(string Name, string Value)> properties)
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            return RunVerificationTargetCoreAsync(
                Guid.NewGuid().ToString("N"),
                properties);
        }

        internal string CopyCompilerManifestForInvocation()
        {
            var invocationManifest =
                CompilerManifestPath + "." + Guid.NewGuid().ToString("N") +
                ".invocation";
            File.Copy(CompilerManifestPath, invocationManifest);
            return invocationManifest;
        }

        internal Task<BuildResult> RunVerificationTargetWithInvocationIdAsync(
            string invocationId,
            ImmutableArray<(string Name, string Value)> properties)
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            System.ArgumentNullException.ThrowIfNull(invocationId);
            return RunVerificationTargetCoreAsync(invocationId, properties);
        }

        private Task<BuildResult> RunVerificationTargetCoreAsync(
            string invocationId,
            ImmutableArray<(string Name, string Value)> properties)
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            System.ArgumentNullException.ThrowIfNull(invocationId);
            var arguments = ImmutableArray.CreateBuilder<string>();
            arguments.AddRange((ImmutableArray<string>)[
                "msbuild",
                ProjectPath,
                "/t:_SharpProofVerifyCore",
                "/nologo",
                "/nodeReuse:false",
                "-p:Configuration=Release",
                "-p:TargetFramework=net8.0",
                "-p:SharpProofVerify=true",
                "-p:SharpProofVerifyRequestFile=" + RequestPath,
                "-p:SharpProofVerifyResultFile=" + ResultPath,
                "-p:SharpProofVerifyCacheDirectory=" +
                    Path.Combine(
                        _root,
                        "obj",
                        "Release",
                        "net8.0",
                        "SharpProof",
                        "cache"),
                "-p:_SharpProofInvocationId=" + invocationId
            ]);
            arguments.AddRange(properties.Select(static property =>
                "-p:" + property.Name + "=" + property.Value));
            return RunDotNetAsync(arguments.ToImmutable());
        }

        internal Task<BuildResult> RunCleanupTargetAsync(
            string invocationId,
            string? invocationDirectory = null)
        {
            System.ArgumentNullException.ThrowIfNull(invocationId);
            var arguments = ImmutableArray.CreateBuilder<string>();
            arguments.AddRange((ImmutableArray<string>)[
                "msbuild",
                ProjectPath,
                "/t:_SharpProofCleanupInvocation",
                "/nologo",
                "/nodeReuse:false",
                "-p:Configuration=Release",
                "-p:TargetFramework=net8.0",
                "-p:_SharpProofInvocationId=" + invocationId
            ]);
            if (!string.IsNullOrEmpty(invocationDirectory))
            {
                arguments.Add(
                    "-p:_SharpProofInvocationDirectory=" + invocationDirectory);
            }
            return RunDotNetAsync(arguments.ToImmutable());
        }

        internal Task<BuildResult> RunNonBuildingInitializationAsync(
            string sarifPath)
        {
            System.ArgumentNullException.ThrowIfNull(sarifPath);
            return RunDotNetAsync([
                "msbuild",
                ProjectPath,
                "/t:GenerateMSBuildEditorConfigFile",
                "/nologo",
                "/nodeReuse:false",
                "-p:Configuration=Release",
                "-p:TargetFramework=net8.0",
                "-p:SharpProofVerify=true",
                "-p:BuildingProject=false",
                "-p:SharpProofVerifyRequestFile=" + RequestPath,
                "-p:SharpProofVerifyResultFile=" + ResultPath,
                "-p:SharpProofCompilerManifestFile=" + CompilerManifestPath,
                "-p:SharpProofVerifySarifFile=" + sarifPath
            ]);
        }

        private async Task<BuildResult> RunDotNetAsync(
            IEnumerable<string> arguments)
        {
            System.ArgumentNullException.ThrowIfNull(arguments);
            var startInfo = ProcessRunner.CreateStartInfo(
                _root,
                "dotnet",
                arguments);
            startInfo.Environment["SharedCompilationId"] =
                s_sharedCompilationServerId;
            var result = await ProcessRunner.RunCapturedAsync(
                startInfo,
                TestContext.CurrentContext.CancellationToken);
            return new BuildResult(
                result.ExitCode,
                result.CombinedOutput);
        }

        public void Dispose()
        {
            _temporary.Dispose();
        }

        private static string CreateProjectXml(
            ImmutableArray<(string Name, string Value)> properties, string items = "")
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            var template = s_projectTemplate.Value;
            var configuredProperties = string.Join(
                Environment.NewLine,
                properties.Select(static property =>
                    "    <" + property.Name + ">" +
                    SecurityElement.Escape(property.Value) +
                    "</" + property.Name + ">"));
            var nativeZ3Property = string.IsNullOrEmpty(template.NativeZ3Path)
                ? string.Empty
                : "    <_SharpProofPackageNativeZ3Path>" +
                    template.NativeZ3Path +
                    "</_SharpProofPackageNativeZ3Path>" +
                    Environment.NewLine;
            return
                $"""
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

        internal static void DisposeSharedCompilerPayload()
        {
            s_sharedCompilerPayload?.Dispose();
            s_sharedCompilerPayload = null;
        }

        private static string CreateSharedCompilerPayload(string repository, string configuration)
        {
            ArgumentException.ThrowIfNullOrEmpty(repository);
            ArgumentException.ThrowIfNullOrEmpty(configuration);
            var packageDirectory = Path.Combine(repository, "src", "SharpProof.Verifier");
            var manifest = XDocument.Load(Path.Combine(packageDirectory, "SharpProof.Verifier.nuspec"));
            var payload = TempDirectory.CreateOwned(
                "SharpProof.Compiler.Payload.Test", string.Empty,
                "Refusing to remove an unexpected compiler payload directory.");
            try
            {
                // Mirror the package's explicit shared payload, including its source
                // choices when product output folders contain different support DLLs.
                foreach (var entry in manifest.Descendants())
                {
                    var target = (string?)entry.Attribute("target");
                    var source = (string?)entry.Attribute("src");
                    if (entry.Name.LocalName != "file" || target != @"tools\shared\netstandard2.0" ||
                        source is null || !source.EndsWith(".dll", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    var sourcePath = Path.GetFullPath(Path.Combine(packageDirectory,
                        source.Replace("$configuration$", configuration, StringComparison.Ordinal)
                            .Replace('\\', Path.DirectorySeparatorChar)));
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

        private static ProjectTemplate CreateProjectTemplate()
        {
            static string EscapePath(ImmutableArray<string> parts)
            {
                if (parts.IsDefault)
                { throw new ArgumentNullException(nameof(parts)); }
                return SecurityElement.Escape(Path.Combine(parts.AsSpan()));
            }

            var repository = TestRepository.FindRoot();
            var nativeZ3Path = EscapePath([ContainerContract.ResolveZ3LibraryRequired()]);
            var attributes = EscapePath([ProductBuildOutputs.AttributesAssemblyPath()]);
            var props = EscapePath([repository, "src/SharpProof.Package", "build", "SharpProof.props"]);
            var verifierProps = EscapePath([repository, "src/SharpProof.Verifier", "build", "SharpProof.Verifier.props"]);
            var testConfiguration = new DirectoryInfo(
                Path.GetDirectoryName(
                    typeof(WorkerMsBuildIntegrationTests).Assembly.Location)!)
                .Parent?.Name ??
                throw new InvalidOperationException(
                    "The test build configuration was not found.");
            var analyzerDirectory = EscapePath([repository, "artifacts", "bin", "SharpProof.Analyzer", testConfiguration, "netstandard2.0"]);
            var collectorDirectory = EscapePath([repository, "artifacts", "bin", "SharpProof.CompilerCollector", testConfiguration, "netstandard2.0"]);
            var targets = EscapePath([repository, "src/SharpProof.Package", "build", "SharpProof.targets"]);
            var verifierTargets = EscapePath([repository, "src/SharpProof.Verifier", "build", "SharpProof.Verifier.targets"]);
            var worker = EscapePath([repository, "artifacts", "bin", "SharpProof.Worker", testConfiguration, "net10.0", "SharpProof.Worker.dll"]);
            var launcher = worker;
            var protocol = EscapePath([repository, "artifacts", "bin", "SharpProof.Worker.Protocol", testConfiguration, "netstandard2.0", "SharpProof.Worker.Protocol.dll"]);
            var buildTasks = EscapePath([repository, "artifacts", "bin", "SharpProof.BuildTasks", testConfiguration, "net10.0", "SharpProof.BuildTasks.dll"]);
            var sharedDirectory = CreateSharedCompilerPayload(repository, testConfiguration);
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
                buildTasks);
        }

    }

    private readonly record struct BuildResult(
        int ExitCode,
        string Output)
    {
        public string Output { get; init; } = Output ?? throw new System.ArgumentNullException(nameof(Output));
    }
}
