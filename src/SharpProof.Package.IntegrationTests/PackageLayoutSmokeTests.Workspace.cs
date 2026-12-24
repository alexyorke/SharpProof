using System.Collections.Immutable;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.Loader;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerProbe.TestAsset;
using SharpProof.Worker;

namespace SharpProof.Package.Test;

public sealed partial class PackageLayoutSmokeTests
{
    private sealed class PackageWorkspace : IDisposable
    {
        private static readonly TempDirectory s_sharedPackageCache =
            TempDirectory.CreateOwned(
                "SharpProof.Package.Layout.Test",
                "package-cache-",
                "Refusing to remove an unexpected shared package cache.");
        private readonly TempDirectory _temporary;
        private readonly string _root;

        private PackageWorkspace(TempDirectory temporary)
        {
            System.ArgumentNullException.ThrowIfNull(temporary);
            _temporary = temporary;
            _root = temporary.FullName;
            PackageCache = s_sharedPackageCache.FullName;
            ConsumerDirectory = Path.Combine(_root, "consumer project");
            ConsumerProject = Path.Combine(
                ConsumerDirectory,
                "Consumer.csproj");
            ResultPath = Path.Combine(
                ConsumerDirectory,
                "obj",
                "Release",
                "net8.0",
                "SharpProof",
                "result.json");
            CompilerManifestPath = Path.Combine(
                ConsumerDirectory,
                "obj",
                "Release",
                "net8.0",
                "SharpProof",
                "compiler-manifest.json");
            SarifPath = Path.Combine(
                ConsumerDirectory,
                "obj",
                "Release",
                "net8.0",
                "SharpProof",
                "mapped-result.sarif");
            LinkedSourcePath = Path.Combine(
                _root,
                "shared source",
                "LinkedSubject.cs");
            ProbeOutputPath = Path.Combine(
                ConsumerDirectory,
                "obj",
                "Release",
                "net8.0",
                "SharpProof",
                "compiler-probe.json");
            ProbeInputPath = Path.Combine(
                ConsumerDirectory,
                CompilerProbeContract.AdditionalFileName);
            Directory.CreateDirectory(ConsumerDirectory);
        }

        internal string PackageCache
        {
            get;
        }
        internal string ConsumerDirectory
        {
            get;
        }
        internal string ConsumerProject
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
        internal string SarifPath
        {
            get;
        }
        internal string LinkedSourcePath
        {
            get;
        }
        internal string ProbeOutputPath
        {
            get;
        }
        internal string ProbeInputPath
        {
            get;
        }
        internal string MappedAnalyzerItemsPath => Path.Combine(
            ConsumerDirectory,
            "mapped-analyzers.txt");
        internal string MappedProjectConfigurationsPath => Path.Combine(
            ConsumerDirectory,
            "mapped-project-configurations.txt");

        internal static PackageWorkspace Create()
        {
            var temporary = TempDirectory.CreateOwned(
                "SharpProof.Package.Layout.Test",
                string.Empty,
                "Refusing to remove an unexpected package-layout workspace.");
            try
            {
                File.Copy(
                    Path.Combine(TestRepository.FindRoot(), "global.json"),
                    Path.Combine(temporary.FullName, "global.json"));
                return new PackageWorkspace(temporary);
            }
            catch
            {
                temporary.Dispose();
                throw;
            }
        }

        internal static void DisposeSharedPackageCache()
        {
            s_sharedPackageCache.Dispose();
        }

        internal void WriteConsumer(string version, string packageId)
        {
            System.ArgumentNullException.ThrowIfNull(packageId);
            System.ArgumentNullException.ThrowIfNull(version);
            WriteAnalyzerConsumer(
                version,
                packageId,
                """
                using SharpProof.Attributes;
                public static class Subject {
                    [ZeroAllocations]
                    public static object Allocate() => new object();

                    public static long Identity(long value) {
                        Contract.Ensures(Contract.Result<long>() == value);
                        return value;
                    }
                }
                """,
                "all",
[
                "SP0045"
]);
        }

        internal void WritePassingVerifierConsumer(
            string version,
            string packageId)
        {
            System.ArgumentNullException.ThrowIfNull(packageId);
            System.ArgumentNullException.ThrowIfNull(version);
            WriteAnalyzerConsumer(
                version,
                packageId,
                """
                using SharpProof.Attributes;
                public static class Subject {
                    [ZeroAllocations]
                    public static long Identity(long value) {
                        Contract.Ensures(
                            Contract.Result<long>() == value);
                        return value;
                    }
                }
                """,
                "all",
[
                "SP0045"
]);
        }

        internal void WriteRuntimeAssetIsolationConsumer(string version)
        {
            System.ArgumentNullException.ThrowIfNull(version);
            WriteSource("public static class Subject { public static int Value => 1; }");
            var escapedVersion = SecurityElement.Escape(version);
            WriteUtf8(
                ConsumerProject,
                $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net8.0</TargetFramework>
                    <RuntimeIdentifier>linux-x64</RuntimeIdentifier>
                    <SelfContained>false</SelfContained>
                    <SharpProofProfile>off</SharpProofProfile>
                    <SharpProofVerify>false</SharpProofVerify>
                    <RunAnalyzersDuringBuild>false</RunAnalyzersDuringBuild>
                    <NuGetAudit>false</NuGetAudit>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="SharpProof.Verifier"
                                      Version="{escapedVersion}"
                                      PrivateAssets="all" />
                  </ItemGroup>
                  <Target Name="CaptureRuntimeAssets"
                          DependsOnTargets="ResolvePackageAssets">
                    <WriteLinesToFile
                        File="$(MSBuildProjectDirectory)/obj/runtime-assets.txt"
                        Lines="@(RuntimeCopyLocalItems);@(NativeCopyLocalItems)"
                        Overwrite="true" />
                  </Target>
                </Project>
                """);
        }

        internal void WriteEffectReplayVerifierConsumer(string version)
        {
            System.ArgumentNullException.ThrowIfNull(version);
            WriteAnalyzerConsumer(
                version,
                PackagedProductFeed.VerifierPackageId,
                """
                using SharpProof.Attributes;
                public static class Subject {
                    [ZeroAllocations]
                    public static object AllocateObject() => new object();

                    [ZeroAllocations]
                    public static object[] AllocateArray() => new object[1];
                }
                """,
                "effects",
[
                "SP0016"
]);
        }

        internal string PrepareFrameworkSource(
            bool includeNetStandard,
            bool includeNet472)
        {
            var frameworkSource = Path.Combine(
                _root,
                "framework package source");
            Directory.CreateDirectory(frameworkSource);
            if (includeNetStandard)
            {
                CopyGlobalPackageToSource(
                    frameworkSource,
                    "netstandard.library",
                    "2.0.3");
                CopyGlobalPackageToSource(
                    frameworkSource,
                    "microsoft.netcore.platforms",
                    "1.1.0");
            }
            if (includeNet472)
            {
                CopyGlobalPackageToSource(
                    frameworkSource,
                    "microsoft.netframework.referenceassemblies",
                    "1.0.3");
                CopyGlobalPackageToSource(
                    frameworkSource,
                    "microsoft.netframework.referenceassemblies.net472",
                    "1.0.3");
            }
            if (Directory.EnumerateFiles(
                    frameworkSource,
                    "SharpProof*.nupkg").Any())
            {
                throw new InvalidOperationException(
                    "The framework-only package source unexpectedly " +
                    "contains a SharpProof package.");
            }

            return frameworkSource;
        }

        private static void CopyGlobalPackageToSource(
            string destination,
            string packageId,
            string version)
        {
            System.ArgumentNullException.ThrowIfNull(destination);
            System.ArgumentNullException.ThrowIfNull(packageId);
            System.ArgumentNullException.ThrowIfNull(version);
            var configuredPackages = Environment.GetEnvironmentVariable(
                "NUGET_PACKAGES");
            var globalPackages = string.IsNullOrWhiteSpace(configuredPackages)
                ? Path.Combine(
                    Environment.GetFolderPath(
                        Environment.SpecialFolder.UserProfile),
                    ".nuget",
                    "packages")
                : Path.GetFullPath(configuredPackages);
            var fileName = packageId + "." + version + ".nupkg";
            var source = Path.Combine(
                globalPackages,
                packageId,
                version,
                fileName);
            if (!File.Exists(source))
            {
                throw new InvalidOperationException(
                    "The offline framework package is missing from the " +
                    "restored global package cache: " + source);
            }

            File.Copy(
                source,
                Path.Combine(destination, fileName),
                overwrite: true);
        }

        internal void WriteFrameworkConsumer(
            string version,
            string targetFramework)
        {
            System.ArgumentNullException.ThrowIfNull(targetFramework);
            System.ArgumentNullException.ThrowIfNull(version);
            WriteSource(
                """
                using SharpProof.Attributes;

                public static class Subject {
                    [ZeroAllocations]
                    public static int Identity(int value) => value;
                }
                """);
            var escapedVersion = SecurityElement.Escape(version);
            var escapedFramework =
                SecurityElement.Escape(targetFramework);
            var referenceAssemblies = targetFramework == "net472"
                ? """
                    <PackageReference Include="Microsoft.NETFramework.ReferenceAssemblies.net472"
                                      Version="1.0.3"
                                      PrivateAssets="all" />
                  """
                : string.Empty;
            WriteUtf8(
                ConsumerProject,
                $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>{escapedFramework}</TargetFramework>
                    <LangVersion>12.0</LangVersion>
                    <SharpProofProfile>advisory</SharpProofProfile>
                    <SharpProofFeatures>all</SharpProofFeatures>
                    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                    <WarningsAsErrors>AD0001;CS8032;CS8034;CS8785</WarningsAsErrors>
                    <NuGetAudit>false</NuGetAudit>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="SharpProof"
                                      Version="{escapedVersion}" />
                    {referenceAssemblies}
                  </ItemGroup>
                </Project>
                """);
        }

        internal void WriteSourceConsumerEvaluationProject(
            ImmutableArray<(string Name, string Value)> properties)
        {
            if (properties.IsDefault)
            { throw new ArgumentNullException(nameof(properties)); }
            var configuredProperties = string.Join(
                Environment.NewLine,
                properties.Select(static property =>
                    "    <" + property.Name + ">" +
                    SecurityElement.Escape(property.Value) +
                    "</" + property.Name + ">"));
            var consumerProps = SecurityElement.Escape(Path.Combine(
                TestRepository.FindRoot(),
                "eng/AnalyzerConsumer.props"));
            WriteUtf8(
                ConsumerProject,
                $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net8.0</TargetFramework>
                {configuredProperties}
                  </PropertyGroup>
                  <Import Project="{consumerProps}" />
                </Project>
                """);
        }

        internal string WriteMappedSourceConsumerSolution()
        {
            var repository = TestRepository.FindRoot();
            var consumerProps = SecurityElement.Escape(Path.Combine(
                repository,
                "eng/AnalyzerConsumer.props"));
            var analyzerItemsPath = SecurityElement.Escape(
                MappedAnalyzerItemsPath);
            var configurationsPath = SecurityElement.Escape(
                MappedProjectConfigurationsPath);
            WriteUtf8(
                ConsumerProject,
                $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net8.0</TargetFramework>
                  </PropertyGroup>
                  <Import Project="{consumerProps}" />
                  <Target Name="CaptureMappedAnalyzerItems"
                          DependsOnTargets="AssignProjectConfiguration">
                    <WriteLinesToFile File="{analyzerItemsPath}"
                                      Lines="@(Analyzer)"
                                      Overwrite="true" />
                    <WriteLinesToFile File="{configurationsPath}"
                                      Lines="@(ProjectReferenceWithConfiguration->'%(Filename)|%(Configuration)')"
                                      Overwrite="true" />
                  </Target>
                </Project>
                """);

            const string consumerGuid =
                "{2D442BC0-F301-4913-B82B-178DB3AE1012}";
            const string attributesGuid =
                "{7B5B2351-815A-4416-A221-7D14948A120B}";
            const string analyzerGuid =
                "{07A87750-C6BB-401D-B53D-1D9890F6FF3C}";
            const string projectTypeGuid =
                "{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}";
            var attributesProject = GetSolutionPath(
                repository,
                "src/SharpProof.Attributes",
                "SharpProof.Attributes.csproj");
            var analyzerProject = GetSolutionPath(
                repository,
                "src/SharpProof.Analyzer",
                "SharpProof.Analyzer.csproj");
            var solution = Path.Combine(
                ConsumerDirectory,
                "MappedConsumer.sln");
            WriteUtf8(
                solution,
                $"""
                Microsoft Visual Studio Solution File, Format Version 12.00
                # Visual Studio Version 17
                VisualStudioVersion = 17.0.31903.59
                MinimumVisualStudioVersion = 10.0.40219.1
                Project("{projectTypeGuid}") = "Consumer", "Consumer.csproj", "{consumerGuid}"
                EndProject
                Project("{projectTypeGuid}") = "SharpProof.Attributes", "{attributesProject}", "{attributesGuid}"
                EndProject
                Project("{projectTypeGuid}") = "SharpProof.Analyzer", "{analyzerProject}", "{analyzerGuid}"
                EndProject
                Global
                    GlobalSection(SolutionConfigurationPlatforms) = preSolution
                        Debug|Any CPU = Debug|Any CPU
                    EndGlobalSection
                    GlobalSection(ProjectConfigurationPlatforms) = postSolution
                        {consumerGuid}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
                        {consumerGuid}.Debug|Any CPU.Build.0 = Debug|Any CPU
                        {attributesGuid}.Debug|Any CPU.ActiveCfg = Release|Any CPU
                        {attributesGuid}.Debug|Any CPU.Build.0 = Release|Any CPU
                        {analyzerGuid}.Debug|Any CPU.ActiveCfg = Release|Any CPU
                        {analyzerGuid}.Debug|Any CPU.Build.0 = Release|Any CPU
                    EndGlobalSection
                EndGlobal
                """);
            return solution;

            string GetSolutionPath(
                string root,
                string projectDirectory,
                string projectFile)
            {
                System.ArgumentNullException.ThrowIfNull(projectDirectory);
                System.ArgumentNullException.ThrowIfNull(projectFile);
                System.ArgumentNullException.ThrowIfNull(root);
                return Path.GetRelativePath(
                        ConsumerDirectory,
                        Path.Combine(root, projectDirectory, projectFile))
                    .Replace('/', '\\');
            }
        }

        internal void WriteLinkedMappedVerifierConsumer(string version)
        {
            System.ArgumentNullException.ThrowIfNull(version);
            Directory.CreateDirectory(
                Path.GetDirectoryName(LinkedSourcePath)!);
            WriteUtf8(
                LinkedSourcePath,
                """
                using SharpProof.Attributes;

                public static class Subject {
                    public static long Identity(long value) {
                #line 73 "mapped/contracts/Identity.cs"
                        Contract.Ensures(
                            Contract.Result<long>() > value);
                #line default
                        return value;
                    }
                }
                """);
            var escapedVersion = SecurityElement.Escape(version);
            var escapedSource =
                SecurityElement.Escape(LinkedSourcePath);
            WriteUtf8(
                ConsumerProject,
                $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net8.0</TargetFramework>
                    <LangVersion>12.0</LangVersion>
                    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
                    <SharpProofProfile>advisory</SharpProofProfile>
                    <SharpProofFeatures>contracts</SharpProofFeatures>
                    <WarningsAsErrors>AD0001;CS8032;CS8034;CS8785</WarningsAsErrors>
                    <NuGetAudit>false</NuGetAudit>
                  </PropertyGroup>
                  <ItemGroup>
                    <Compile Include="{escapedSource}"
                             Link="Linked/Subject.cs" />
                    <PackageReference Include="SharpProof.Verifier"
                                      Version="{escapedVersion}" />
                  </ItemGroup>
                </Project>
                """);
        }

        internal void WriteAnalyzerConsumer(
            string version,
            string packageId,
            string source,
            string features,
            ImmutableArray<string> enabledDiagnosticIds)
        {
            if (enabledDiagnosticIds.IsDefault)
            { throw new ArgumentNullException(nameof(enabledDiagnosticIds)); }
            System.ArgumentNullException.ThrowIfNull(features);
            System.ArgumentNullException.ThrowIfNull(packageId);
            System.ArgumentNullException.ThrowIfNull(source);
            System.ArgumentNullException.ThrowIfNull(version);
            WriteSource(source);
            WriteUtf8(
                Path.Combine(ConsumerDirectory, ".globalconfig"),
                string.Join(
                    "\n",
                    enabledDiagnosticIds
                        .Select(static id =>
                            "dotnet_diagnostic." + id + ".severity = warning")
                        .Prepend("is_global = true")) + "\n");
            var escapedVersion = SecurityElement.Escape(version);
            var escapedPackageId = SecurityElement.Escape(packageId);
            var escapedFeatures = SecurityElement.Escape(features);
            WriteUtf8(
                ConsumerProject,
                $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net8.0</TargetFramework>
                    <LangVersion>12.0</LangVersion>
                    <SharpProofProfile>advisory</SharpProofProfile>
                    <SharpProofFeatures>{escapedFeatures}</SharpProofFeatures>
                    <WarningsAsErrors>AD0001;CS8032;CS8034;CS8785</WarningsAsErrors>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="{escapedPackageId}"
                                      Version="{escapedVersion}" />
                  </ItemGroup>
                </Project>
                """);
        }

        internal void WriteSource(string source)
        {
            System.ArgumentNullException.ThrowIfNull(source);
            WriteUtf8(
                Path.Combine(ConsumerDirectory, "Subject.cs"),
                source);
        }

        internal void WriteCompilerProbeConsumer(string version)
        {
            System.ArgumentNullException.ThrowIfNull(version);
            WriteSource(
                """
                extern alias probealias;
                public static class HandwrittenProbe {
                    public static string AliasAssemblyName() =>
                        typeof(probealias::NUnit.Framework.Assert)
                            .Assembly.GetName().Name!;

                #if SHARPPROOF_PROBE_GENERATED
                    public static int GeneratedIdentity(int value) =>
                        ProbeGenerated.Verify(value);
                #endif
                }
                """);
            WriteProbeInput("first-input");
            var escapedVersion = SecurityElement.Escape(version);
            var escapedProbe = SecurityElement.Escape(
                ProductBuildOutputs.CompilerProbeAssemblyPath());
            var escapedAlias = SecurityElement.Escape(
                typeof(Assert).Assembly.Location);
            WriteUtf8(
                ConsumerProject,
                $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net8.0</TargetFramework>
                    <LangVersion>13.0</LangVersion>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>annotations</Nullable>
                    <CheckForOverflowUnderflow>true</CheckForOverflowUnderflow>
                    <Optimize>false</Optimize>
                    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
                    <Deterministic>true</Deterministic>
                    <PlatformTarget>x64</PlatformTarget>
                    <DefineConstants>PROBE_SYMBOL</DefineConstants>
                    <DefineConstants Condition="'$({CompilerProbeContract.OutputPathPropertyName})' != '' AND '$(SharpProofProfile)' != 'off'">$(DefineConstants);SHARPPROOF_PROBE_GENERATED</DefineConstants>
                    <SharpProofProbeAdditionalMetadata>first-metadata</SharpProofProbeAdditionalMetadata>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="SharpProof"
                                      Version="{escapedVersion}" />
                    <Analyzer Include="{escapedProbe}"
                              Condition="'$({CompilerProbeContract.OutputPathPropertyName})' != '' AND '$(SharpProofProfile)' != 'off'" />
                    <AdditionalFiles Include="{CompilerProbeContract.AdditionalFileName}">
                      <{CompilerProbeContract.AdditionalFileMetadataName}>$(SharpProofProbeAdditionalMetadata)</{CompilerProbeContract.AdditionalFileMetadataName}>
                    </AdditionalFiles>
                    <CompilerVisibleProperty Include="{CompilerProbeContract.OutputPathPropertyName}" />
                    <CompilerVisibleProperty Include="{CompilerProbeContract.GlobalValuePropertyName}" />
                    <CompilerVisibleItemMetadata Include="AdditionalFiles"
                                                 MetadataName="{CompilerProbeContract.AdditionalFileMetadataName}" />
                    <Reference Include="NUnit.Framework">
                      <HintPath>{escapedAlias}</HintPath>
                      <Aliases>probealias</Aliases>
                      <Private>false</Private>
                    </Reference>
                  </ItemGroup>
                </Project>
                """);
        }

        internal void WriteProbeInput(string value)
        {
            System.ArgumentNullException.ThrowIfNull(value);
            WriteUtf8(
                ProbeInputPath,
                value + "\n");
        }

        public void Dispose()
        {
            _temporary.Dispose();
        }

        private static void WriteUtf8(string path, string contents)
        {
            System.ArgumentNullException.ThrowIfNull(contents);
            System.ArgumentNullException.ThrowIfNull(path);
            File.WriteAllText(path, contents, new UTF8Encoding(false));
        }
    }

    private readonly record struct PackagedAnalyzerItem(
        string FileName,
        string Role)
    {
        public string FileName { get; init; } = FileName ?? throw new System.ArgumentNullException(nameof(FileName));
        public string Role { get; init; } = Role ?? throw new System.ArgumentNullException(nameof(Role));
    }

    private readonly record struct SourceConsumerAnalyzerItems(
        ImmutableArray<string> EntryFileNames,
        ImmutableArray<string> DependencyFileNames)
    {
        public ImmutableArray<string> EntryFileNames { get; init; } = EntryFileNames.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(EntryFileNames)) : EntryFileNames;
        public ImmutableArray<string> DependencyFileNames { get; init; } = DependencyFileNames.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(DependencyFileNames)) : DependencyFileNames;
    }

    private sealed class PackageAnalyzerAssemblyLoader :
        IAnalyzerAssemblyLoader,
        IDisposable
    {
        private ImmutableDictionary<string, string> _dependencies =
            ImmutableDictionary.Create<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly PackageAnalyzerLoadContext _context;

        internal PackageAnalyzerAssemblyLoader()
        {
            _context = new PackageAnalyzerLoadContext(name => System.Threading.Volatile.Read(ref _dependencies).TryGetValue(name, out var path) ? path : null);
        }

        public void AddDependencyLocation(string fullPath)
        {
            System.ArgumentNullException.ThrowIfNull(fullPath);
            var name = AssemblyName.GetAssemblyName(fullPath).Name;
            if (!string.IsNullOrWhiteSpace(name))
            {
                ImmutableInterlocked.Update(ref _dependencies,
                    static (map, entry) =>
                    {
                        System.ArgumentNullException.ThrowIfNull(map);
                        return map.SetItem(entry.Name, entry.Path);
                    },
                    (Name: name, Path: Path.GetFullPath(fullPath)));
            }
        }

        public Assembly LoadFromPath(string fullPath)
        {
            System.ArgumentNullException.ThrowIfNull(fullPath);
            return _context.LoadPackageAssembly(Path.GetFullPath(fullPath));
        }

        public void Dispose()
        {
            _context.Unload();
        }

        private sealed class PackageAnalyzerLoadContext(
            Func<string, string?> dependencies) :
            AssemblyLoadContext(isCollectible: true)
        {
            private readonly Func<string, string?> _guarded_dependencies = dependencies ?? throw new System.ArgumentNullException(nameof(dependencies));
            internal Assembly LoadPackageAssembly(string path)
            {
                System.ArgumentNullException.ThrowIfNull(path);
                var identity = AssemblyName.GetAssemblyName(path);
                var loaded = Assemblies.FirstOrDefault(assembly =>
                    AssemblyName.ReferenceMatchesDefinition(
                        assembly.GetName(),
                        identity));
                return loaded ?? LoadWithoutLock(path);
            }

            protected override Assembly? Load(AssemblyName identity)
            {
                System.ArgumentNullException.ThrowIfNull(identity);
                var compilerAssembly = Default.Assemblies.FirstOrDefault(
                    assembly => AssemblyName.ReferenceMatchesDefinition(
                        assembly.GetName(),
                        identity));
                if (compilerAssembly != null)
                {
                    return compilerAssembly;
                }
                var path = identity.Name != null ? _guarded_dependencies(identity.Name) : null;
                return path != null ? LoadWithoutLock(path) : null;
            }

            private Assembly LoadWithoutLock(string path)
            {
                System.ArgumentNullException.ThrowIfNull(path);
                using var assembly = File.OpenRead(path);
                var symbolsPath = Path.ChangeExtension(path, ".pdb");
                if (!File.Exists(symbolsPath))
                {
                    return LoadFromStream(assembly);
                }
                using var symbols = File.OpenRead(symbolsPath);
                return LoadFromStream(assembly, symbols);
            }
        }
    }
}
