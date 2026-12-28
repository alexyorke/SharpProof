using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Attributes;

internal static class TestCompilation
{
    internal static CSharpCompilationOptions CreateOptions(
        OutputKind outputKind,
        NullableContextOptions nullableContextOptions =
            NullableContextOptions.Disable)
    {
        return new(
            outputKind,
            nullableContextOptions: nullableContextOptions);
    }

    internal static CSharpCompilation Create(
        string assemblyPrefix,
        string source,
        bool allowUnsafe = false,
        OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary,
        bool includeSharpProofReference = true)
    {
        System.ArgumentNullException.ThrowIfNull(assemblyPrefix);
        System.ArgumentNullException.ThrowIfNull(source);
        return CreateCore(
            assemblyPrefix,
            [(string.Empty, source)],
            allowUnsafe: allowUnsafe,
            outputKind: outputKind,
            includeSharpProofReference: includeSharpProofReference);
    }

    internal static CSharpCompilation Create(
        string assemblyPrefix,
        IEnumerable<(string FileName, string Source)> sources,
        LanguageVersion languageVersion = LanguageVersion.CSharp12,
        bool allowUnsafe = false,
        OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary,
        bool includeSharpProofReference = true)
    {
        System.ArgumentNullException.ThrowIfNull(assemblyPrefix);
        System.ArgumentNullException.ThrowIfNull(sources);
        return CreateCore(
            assemblyPrefix,
            sources,
            languageVersion,
            allowUnsafe: allowUnsafe,
            outputKind: outputKind,
            includeSharpProofReference: includeSharpProofReference);
    }

    internal static CSharpCompilation CreateExact(
        string assemblyName,
        ImmutableArray<(string FileName, string Source)> sources)
    {
        if (sources.IsDefault)
        { throw new ArgumentNullException(nameof(sources)); }
        System.ArgumentNullException.ThrowIfNull(assemblyName);
        return CreateCore(
            assemblyName,
            sources,
            appendUniqueAssemblySuffix: false);
    }

    internal static CSharpCompilation CreateExact(
        string assemblyName,
        OutputKind outputKind,
        ImmutableArray<(string FileName, string Source)> sources)
    {
        System.ArgumentNullException.ThrowIfNull(assemblyName);
        if (sources.IsDefault)
        { throw new ArgumentNullException(nameof(sources)); }
        return CreateCore(
            assemblyName,
            sources,
            outputKind: outputKind,
            appendUniqueAssemblySuffix: false);
    }

    // Compiles against the reference pack, as a real build does. Tests that need
    // framework method bodies use the other overloads, whose references are the
    // loaded implementation assemblies.
    internal static CSharpCompilation CreateAgainstReferencePack(
        string assemblyName,
        ImmutableArray<(string FileName, string Source)> sources)
    {
        System.ArgumentNullException.ThrowIfNull(assemblyName);
        if (sources.IsDefault)
        { throw new ArgumentNullException(nameof(sources)); }
        return CreateCore(
            assemblyName,
            sources,
            appendUniqueAssemblySuffix: false,
            referencePack: true);
    }

    internal static void AssertNoErrors(Compilation compilation)
    {
        System.ArgumentNullException.ThrowIfNull(compilation);
        var errors = compilation.GetDiagnostics()
            .Where(static diagnostic =>
                diagnostic.Severity == DiagnosticSeverity.Error)
            .ToImmutableArray();
        Assert.That(
            errors,
            Is.Empty,
            string.Join(
                Environment.NewLine,
                errors.Select(static diagnostic => diagnostic.ToString())));
    }

    private static CSharpCompilation CreateCore(
        string assemblyName,
        IEnumerable<(string FileName, string Source)> sources,
        LanguageVersion languageVersion = LanguageVersion.CSharp12,
        bool allowUnsafe = false,
        OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary,
        bool includeSharpProofReference = true,
        bool appendUniqueAssemblySuffix = true,
        bool referencePack = false)
    {
        System.ArgumentNullException.ThrowIfNull(assemblyName);
        System.ArgumentNullException.ThrowIfNull(sources);
        var parseOptions = new CSharpParseOptions(
            languageVersion,
            preprocessorSymbols: [Contract.ConditionalSymbol]);
        var compilation = CSharpCompilation.Create(
            appendUniqueAssemblySuffix
                ? assemblyName + "_" + Guid.NewGuid().ToString("N")
                : assemblyName,
            sources.Select(source => CSharpSyntaxTree.ParseText(
                source.Source,
                parseOptions,
                source.FileName)),
            referencePack
                ? TestMetadataReferences.ReferencePackWithSharpProof
                : includeSharpProofReference
                    ? TestMetadataReferences.WithSharpProof
                    : TestMetadataReferences.WithoutSharpProof,
            new CSharpCompilationOptions(
                outputKind,
                nullableContextOptions: NullableContextOptions.Enable,
                allowUnsafe: allowUnsafe,
                // The .NET SDK suppresses these by default: SharpProof.Attributes
                // targets an older runtime than the pack.
                specificDiagnosticOptions: referencePack
                    ?
                    [
                        new("CS1701", ReportDiagnostic.Suppress),
                        new("CS1702", ReportDiagnostic.Suppress)
                    ]
                    : null));
        AssertNoErrors(compilation);
        return compilation;
    }
}
