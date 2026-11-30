using System.Collections.Immutable;
using System.Text.Json;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace SharpProof.Analyzer.Test;

// Review sidecars for the documentation tests. The analyzer reads a claim only from an
// accepted entry, so a test states the claim a reviewer accepted from the documentation
// text. Each entry's key comes from the analyzer's own rule, so it applies to that text.
internal static class DocumentedValidationSidecar
{
    private const string FileName = "fixture.sharpproof-claims.json";

    // The Microsoft extension a minimal API program calls to register validation. Once it is called,
    // the framework validates the DataAnnotations of the handler's parameters.
    internal const string ValidationStubs = """
        namespace Microsoft.Extensions.DependencyInjection
        {
            public static class ValidationServiceExtensions
            {
                public static object AddValidation(this object services) => services;
            }
        }
        """;

    // A reviewer accepted a non-null claim from the text.
    internal static string NonNull(string subject, string text, string sourceText)
    {
        return Entry(subject, text, "accepted", "nonNull", lower: null, upper: null, sourceText);
    }

    // A reviewer accepted an interval claim from the text. A null bound is open on that side.
    internal static string Interval(string subject, string text, long? lower, long? upper, string sourceText)
    {
        return Entry(subject, text, "accepted", "interval", lower, upper, sourceText);
    }

    // The sidecar file holding the given entries.
    internal static AdditionalText File(params string[] entries)
    {
        return Named(FileName, "[" + string.Join(",", entries) + "]");
    }

    internal static AdditionalText Named(string path, string text)
    {
        return new MemoryAdditionalText(path, text);
    }

    // Analyzes the source with the given additional files under the contracts feature
    // of the named profile.
    internal static Task<ImmutableArray<Diagnostic>> AnalyzeAsync(
        string source,
        string[] enabledIds,
        string profile,
        params AdditionalText[] files)
    {
        var compilation = AnalyzerTestHost.CreateCompilation(source, enabledIds);
        var values = ImmutableDictionary.CreateRange(
            StringComparer.OrdinalIgnoreCase,
            [
                KeyValuePair.Create("build_property.SharpProofProfile", profile),
                KeyValuePair.Create("build_property.SharpProofFeatures", "contracts")
            ]);
        return AnalyzerTestHost.AnalyzeAsync(compilation, values, ImmutableArray.Create(files));
    }

    private static string Entry(
        string subject,
        string text,
        string status,
        string kind,
        long? lower,
        long? upper,
        string sourceText)
    {
        var fields = new Dictionary<string, object?>
        {
            ["key"] = ClaimReviewSidecar.KeyFor(subject, text),
            ["param"] = subject,
            ["text"] = text,
            ["status"] = status,
            ["kind"] = kind,
            ["lower"] = lower,
            ["upper"] = upper,
            ["source_text"] = sourceText,
            ["reason"] = string.Empty,
            ["model"] = "reviewer",
        };
        return JsonSerializer.Serialize(fields);
    }

    private sealed class MemoryAdditionalText(string path, string text) : AdditionalText
    {
        public override string Path => path;

        public override SourceText GetText(CancellationToken cancellationToken)
        {
            return SourceText.From(text);
        }
    }
}
