using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SharpProof.Worker.Protocol;

namespace SharpProof.Tool;

// Exports a validated WorkerVerifyResponse as SARIF 2.1.0 JSON for GitHub Code
// Scanning, Azure DevOps, and IDE SARIF viewers.
internal static class SarifExporter
{
    internal const string SchemaUri = "https://json.schemastore.org/sarif-2.1.0.json";
    internal const string SarifVersion = "2.1.0";
    internal const string RefutedRuleId = "SP0051";
    internal const string UnknownRuleId = "SP0047";
    internal const string ProvenRuleId = "SP0053";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static string Serialize(WorkerVerifyResponse response, string? baseDirectory = null, ExplainFilter? filter = null)
    {
        ArgumentNullException.ThrowIfNull(response);
        var claims = response.Manifest.Claims.ToDictionary(static claim =>
        {
            global::SharpProof.Internal.InputValidation.Require(claim, nameof(claim));
            return claim.ClaimId;
        }, StringComparer.Ordinal);

        var results = ImmutableArray.CreateBuilder<object>(response.ClaimResults.Length);
        foreach (var result in response.ClaimResults.OrderBy(static item =>
        {
            global::SharpProof.Internal.InputValidation.Require(item, nameof(item));
            return item.ClaimId;
        }, StringComparer.Ordinal))
        {
            var claim = claims[result.ClaimId];
            if (filter != null && !filter.Matches(claim, result))
            { continue; }
            results.Add(BuildResult(claim, result, baseDirectory));
        }

        var driver = new
        {
            name = "SharpProof",
            informationUri = "https://github.com/alexyorke/SharpProof",
            version = string.IsNullOrWhiteSpace(response.Summary.Versions.WorkerVersion)
                ? "1.0.0"
                : response.Summary.Versions.WorkerVersion,
            rules = ImmutableArray.Create<object>(
                new
                {
                    id = RefutedRuleId,
                    name = "RefutedContract",
                    shortDescription = new { text = "Contract claim refuted with a concrete counterexample." },
                    helpUri = "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#worker-reporting"
                },
                new
                {
                    id = UnknownRuleId,
                    name = "UnknownClaim",
                    shortDescription = new { text = "Verification claim could not be proven within modeled semantics or budgets." },
                    helpUri = "https://github.com/alexyorke/SharpProof/blob/master/docs/unknown-reasons.md"
                },
                new
                {
                    id = ProvenRuleId,
                    name = "ProvenClaim",
                    shortDescription = new { text = "Contract claim proven by the SMT solver." },
                    helpUri = "https://github.com/alexyorke/SharpProof/blob/master/docs/verification-results.md"
                })
        };

        var document = new SarifLogDocument(
            SchemaUri,
            SarifVersion,
            ImmutableArray.Create<object>(new
            {
                tool = new { driver },
                results = results.ToImmutable()
            }));

        return JsonSerializer.Serialize(document, SerializerOptions);
    }

    internal static async Task WriteAsync(
        WorkerVerifyResponse response,
        string outputPath,
        string? baseDirectory,
        CancellationToken cancellationToken,
        ExplainFilter? filter = null)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        cancellationToken.ThrowIfCancellationRequested();

        var fullPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = Serialize(response, baseDirectory, filter);
        await File.WriteAllTextAsync(fullPath, json + Environment.NewLine, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
    }

    private static object BuildResult(
        WorkerClaimManifestEntry claim,
        WorkerClaimResult result,
        string? baseDirectory)
    {
        var (ruleId, level) = result.Outcome switch
        {
            WorkerClaimOutcome.Refuted => (RefutedRuleId, "error"),
            WorkerClaimOutcome.Unknown => (UnknownRuleId, "warning"),
            _ => (ProvenRuleId, "note")
        };

        var callableName = result.Presentation is { Name.Length: > 0 } presentation
            ? presentation.Name
            : claim.CallableId;
        var message = BuildMessage(claim, result, callableName);

        var counterexample = result.Model.Select(value =>
        {
            global::SharpProof.Internal.InputValidation.Require(value, nameof(value));
            return new
            {
                variable = VerificationReport.VariableName(result, value.Variable),
                kind = value.Kind,
                value = VerificationReport.FormatModelValue(value)
            };
        }).ToImmutableArray();

        return new
        {
            ruleId,
            level,
            message = new { text = message },
            locations = BuildLocations(claim.Location, baseDirectory),
            partialFingerprints = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["sharpProofClaimId/v1"] = claim.ClaimId
            },
            properties = new
            {
                outcome = result.Outcome.ToString(),
                claimId = claim.ClaimId,
                callableId = claim.CallableId,
                claimKind = claim.Kind.ToString(),
                reason = result.Reason.ToString(),
                resource = result.ResourceBound is { } bound ? new
                {
                    metric = bound.Metric.ToString(),
                    reason = bound.UnknownReason,
                    upper = bound.Asymptotic?.UpperBound,
                    lower = bound.Asymptotic?.Lower?.LowerBound,
                    tight = bound.Asymptotic?.Lower?.TightBound,
                    input = bound.Asymptotic?.InputName,
                    inputOrdinal = bound.Asymptotic?.InputOrdinal
                } : null,
                counterexample
            }
        };
    }

    private static string BuildMessage(
        WorkerClaimManifestEntry claim,
        WorkerClaimResult result,
        string callableName)
    {
        var builder = new StringBuilder();
        builder.Append(result.Outcome.ToString())
            .Append(' ')
            .Append(claim.Kind.ToString())
            .Append(" claim for ")
            .Append(callableName)
            .Append('.');

        if (result.Outcome == WorkerClaimOutcome.Refuted && result.Model.Length > 0)
        {
            builder.Append(" Counterexample: ")
                .Append(string.Join(", ", result.Model.Select(value =>
                {
                    global::SharpProof.Internal.InputValidation.Require(value, nameof(value));
                    return VerificationReport.VariableName(result, value.Variable) + " = " + VerificationReport.FormatModelValue(value);
                })))
                .Append('.');
        }
        else if (result.Outcome == WorkerClaimOutcome.Unknown)
        {
            var explanation = ReasonCatalog.Explain(result.Reason);
            builder.Append(" Reason: ")
                .Append(result.Reason.ToString())
                .Append(" - ")
                .Append(explanation.Description);
        }

        builder.Append(" Claim ").Append(claim.ClaimId).Append('.');
        return builder.ToString();
    }

    private static ImmutableArray<object> BuildLocations(WorkerSourceLocation location, string? baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(location.Path))
        {
            return [];
        }

        var uri = NormalizeArtifactUri(location.Path, baseDirectory);
        var line = Math.Max(1, location.Line);
        var column = Math.Max(1, location.Column);
        return
        [
            new
            {
                physicalLocation = new
                {
                    artifactLocation = new { uri },
                    region = new
                    {
                        startLine = line,
                        startColumn = column
                    }
                }
            }
        ];
    }

    internal static string NormalizeArtifactUri(string path, string? baseDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var normalized = path;
        if (!string.IsNullOrWhiteSpace(baseDirectory) && Path.IsPathFullyQualified(path))
        {
            var fullBase = Path.GetFullPath(baseDirectory);
            var relative = Path.GetRelativePath(fullBase, Path.GetFullPath(path));
            if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathFullyQualified(relative))
            {
                normalized = relative;
            }
        }

        normalized = normalized.Replace('\\', '/');
        // Escape the individual path segments. A literal # or ? in a file
        // name must not turn the rest of the path into a fragment or query.
        var drive = normalized.Length >= 3 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':' && normalized[2] == '/';
        var prefix = drive ? "file:///" + normalized[..2] : string.Empty;
        var pathPart = drive ? normalized[2..] : normalized;
        return prefix + string.Join("/", pathPart.Split('/').Select(static segment => Uri.EscapeDataString(segment)));
    }

    private sealed record SarifLogDocument
    {
        [JsonPropertyName("$schema"), JsonPropertyOrder(0)]
        public string Schema { get; }

        [JsonPropertyName("version"), JsonPropertyOrder(1)]
        public string Version { get; }

        [JsonPropertyName("runs"), JsonPropertyOrder(2)]
        public ImmutableArray<object> Runs { get; }

        internal SarifLogDocument(string schema, string version, ImmutableArray<object> runs)
        {
            ArgumentNullException.ThrowIfNull(schema);
            ArgumentNullException.ThrowIfNull(version);
            RepositoryParameterGuard.ThrowIfMissing(runs.IsDefault, nameof(runs));
            Schema = schema;
            Version = version;
            Runs = runs;
        }
    }
}
