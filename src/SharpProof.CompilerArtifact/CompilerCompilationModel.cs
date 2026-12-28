using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace SharpProof.CompilerArtifact;

internal static class CompilerReferenceLimits
{
    internal const int MaximumModuleBytes = 268435456;
    internal const int MaximumClosureBytes = 1073741824;
    internal const int MaximumModuleCount = 4096;
}

internal sealed record CompilerCompilationSnapshot
{
    public string ProjectDirectory { get; init; } = string.Empty;
    public string AssemblyName { get; init; } = string.Empty;
    public string AssemblyIdentity { get; init; } = string.Empty;
    public string TargetFramework { get; init; } = string.Empty;
    public string ResourceTargetPlatform { get; init; } = string.Empty;
    [JsonIgnore]
    public string CompilerVersion { get; init; } = string.Empty;
    [JsonIgnore]
    public string CompilerMvid { get; init; } = string.Empty;
    [JsonIgnore]
    public string CSharpCompilerVersion { get; init; } = string.Empty;
    [JsonIgnore]
    public string CSharpCompilerMvid { get; init; } = string.Empty;
    [JsonIgnore]
    public ImmutableArray<string> SpecificationPackIds { get; init; } = [];
    [JsonIgnore]
    public int SpecificationPackCatalogVersion { get; init; } = CompilerSpecificationPackCatalogVersions.Current;
    [JsonIgnore]
    public string SpecificationPackCatalogSha256 { get; init; } = CompilerSpecificationPackCatalogVersions.Sha256;
    public CompilerCompilationOptionsSnapshot Options { get; init; } = new();
    public ImmutableArray<CompilerSyntaxTreeSnapshot> SyntaxTrees { get; init; } = [];
    public ImmutableArray<CompilerReferenceSnapshot> References { get; init; } = [];
    public ImmutableArray<CompilerReferenceSnapshot> ResourceMetadataReferences { get; init; } = [];
    [JsonIgnore]
    public ImmutableArray<CompilerAdditionalFileSnapshot> AdditionalFiles { get; init; } = [];
    // The contract exports of referenced projects this compilation accepted.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<CompilerContractExportSnapshot> ContractExports { get; init; }
}

internal enum CompilerReportDiagnostic
{
    Default = 0,
    Error = 1,
    Warn = 2,
    Info = 3,
    Hidden = 4,
    Suppress = 5
}

internal sealed record CompilerVisualBasicOptionsSnapshot
{
    public string RootNamespace { get; init; } = string.Empty;
    public string OptionStrict { get; init; } = string.Empty;
    public bool OptionExplicit { get; init; }
    public bool OptionInfer { get; init; }
    public bool OptionCompareText { get; init; }
}

internal sealed record CompilerCompilationOptionsSnapshot
{
    public CompilerOutputKind OutputKind { get; init; }
    public string MainTypeName { get; init; } = string.Empty;
    public CompilerOptimizationLevel OptimizationLevel { get; init; }
    public CompilerPlatform Platform { get; init; }
    public CompilerNullableContext NullableContext { get; init; }
    public CompilerMetadataImportOptions MetadataImportOptions { get; init; }
    public int WarningLevel { get; init; }
    public CompilerReportDiagnostic GeneralDiagnosticOption { get; init; }
    public ImmutableArray<CompilerDiagnosticOptionSnapshot> SpecificDiagnosticOptions { get; init; } = [];
    public bool ReportSuppressedDiagnostics { get; init; }
    public bool CheckOverflow { get; init; }
    public bool AllowUnsafe { get; init; }
    public bool Deterministic { get; init; }
    public bool ReferencesSupersedeLowerVersions { get; init; }
    public CompilerAssemblyIdentityComparer AssemblyIdentityComparer { get; init; }
    public ImmutableArray<string> Usings { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompilerVisualBasicOptionsSnapshot? VisualBasic { get; init; }
    public CompilerResolverPolicy ResolverPolicy { get; init; }
}

internal sealed record CompilerDiagnosticOptionSnapshot
{
    public string Id { get; init; } = string.Empty;
    public CompilerReportDiagnostic ReportDiagnostic { get; init; }
}

internal sealed record CompilerSourceLineMapEntry
{
    public int SourceStart { get; init; }
    public int SourceLength { get; init; }
    public string MappedPath { get; init; } = string.Empty;
    public int MappedLine { get; init; }
    public int MappedColumn { get; init; }
    public int CharacterOffset { get; init; }
}

internal sealed record CompilerSyntaxTreeSnapshot
{
    public string Path { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;
    public string Encoding { get; init; } = string.Empty;
    public string ChecksumAlgorithm { get; init; } = string.Empty;
    public string RoslynChecksum { get; init; } = string.Empty;
    public string LineMapSha256 { get; init; } = string.Empty;
    public int TextLength { get; init; }
    public ImmutableArray<CompilerSourceLineMapEntry> LineMap { get; init; } = [];
    public string LanguageVersion { get; init; } = string.Empty;
    public string DocumentationMode { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public ImmutableArray<string> PreprocessorSymbols { get; init; } = [];
    public ImmutableArray<string> EffectivePreprocessorSymbols { get; init; } = [];
    public ImmutableArray<CompilerFeatureSnapshot> Features { get; init; } = [];
}

internal sealed record CompilerReferenceSnapshot
{
    public string Kind { get; init; } = string.Empty;
    public bool EmbedInteropTypes { get; init; }
    public bool HasRecursiveAliases { get; init; }
    public ImmutableArray<string> Aliases { get; init; } = [];
    public string Identity { get; init; } = string.Empty;
    public ImmutableArray<CompilerReferenceModuleSnapshot> Modules { get; init; } = [];
}

internal sealed record CompilerReferenceModuleSnapshot
{
    public string Name { get; init; } = string.Empty;
    public string Mvid { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
}

internal sealed record CompilerAdditionalFileSnapshot
{
    public string Path { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;
}

internal sealed record CompilerFeatureSnapshot
{
    public string Key { get; init; } = string.Empty;
    public string Value { get; init; } = string.Empty;
}
