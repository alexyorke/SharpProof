using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace SharpProof.Tool;

// One disagreement between the document and the running service. Kind names the direction: the
// document admits a value the service rejects, or the document rejects a value the service accepts.
internal sealed class ConformanceFinding
{
    public ConformanceFinding(string operation, string parameter, string location, string kind, string value, int status, string message)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(message);
        Operation = operation;
        Parameter = parameter;
        Location = location;
        Kind = kind;
        Value = value;
        Status = status;
        Message = message;
    }

    public string Operation { get; }

    public string Parameter { get; }

    public string Location { get; }

    public string Kind { get; }

    public string Value { get; }

    public int Status { get; }

    public string Message { get; }
}

// What one run observed: the findings, the probes sent, how many agreed or were inconclusive, and the
// operations that were not probed, each with its reason.
internal sealed class ConformanceResult
{
    public ConformanceResult(ImmutableArray<ConformanceFinding> findings, int probes, int matched, int inconclusive, ImmutableArray<string> skipped)
    {
        RepositoryParameterGuard.ThrowIfMissing(findings.IsDefault, nameof(findings));
        RepositoryParameterGuard.ThrowIfMissing(skipped.IsDefault, nameof(skipped));
        Findings = findings;
        Probes = probes;
        Matched = matched;
        Inconclusive = inconclusive;
        Skipped = skipped;
    }

    public ImmutableArray<ConformanceFinding> Findings { get; }

    public int Probes { get; }

    public int Matched { get; }

    public int Inconclusive { get; }

    public ImmutableArray<string> Skipped { get; }
}

// Sends the requests and compares each service answer with the bound the document declares. A bound is
// tested at its own value, which the document admits, and one step beyond it, which the document rejects.
// An operation is probed only after a valid sample request succeeds, so a missing record does not pass as
// a verdict on validation.
internal static class ConformanceProbe
{
    internal const string ServerRejectsDocumentedValue = "server-rejects-documented-value";
    internal const string ServerAcceptsUndocumentedValue = "server-accepts-undocumented-value";

    // The most sample requests one operation may send while it searches for a valid baseline.
    private const int MaxSampleRequests = 32;

    private static readonly ImmutableArray<string> SafeMethods = ["GET", "HEAD", "OPTIONS"];

    private enum Verdict
    {
        Accepted,
        Rejected,
        Inconclusive
    }

    internal static async Task<ConformanceResult> RunAsync(
        ImmutableArray<ProbeOperation> operations,
        ConformanceOptions options,
        HttpMessageHandler handler,
        CancellationToken cancellationToken)
    {
        RepositoryParameterGuard.ThrowIfMissing(operations.IsDefault, nameof(operations));
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(handler);

        // Each request's own deadline, set from the options, is the only timeout, so the client does not impose
        // its default of 100 seconds on a service that answers within the configured limit.
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        var findings = ImmutableArray.CreateBuilder<ConformanceFinding>();
        var skipped = ImmutableArray.CreateBuilder<string>();
        var probes = 0;
        var matched = 0;
        var inconclusive = 0;
        foreach (var operation in operations)
        {
            var label = operation.Method.ToUpperInvariant() + " " + operation.Route;
            if (operation.SkipReason is { } reason)
            {
                skipped.Add(label + ": " + reason);
                continue;
            }

            if (!SafeMethods.Contains(operation.Method.ToUpperInvariant()) && !options.AllowWrites)
            {
                skipped.Add(label + ": a write needs --allow-writes");
                continue;
            }

            // A service stricter than its document can reject some samples while accepting others, and a bound on one
            // parameter may depend on another's value. The candidate combinations are tried in rank order, most typical
            // first, until one valid request is accepted.
            JsonNode[]? baseline = null;
            int? sampleStatus = null;
            foreach (var combination in SampleCombinations(operation.Parameters, MaxSampleRequests))
            {
                var candidate = new JsonNode[operation.Parameters.Length];
                for (var index = 0; index < candidate.Length; index++)
                {
                    candidate[index] = operation.Parameters[index].Candidates[combination[index]];
                }

                sampleStatus = await SendAsync(client, options, operation, candidate, cancellationToken).ConfigureAwait(false);
                if (sampleStatus is { } code && Classify(code) == Verdict.Accepted)
                {
                    baseline = candidate;
                    break;
                }
            }

            if (baseline is null)
            {
                skipped.Add(label + ": the sample request returned " + (sampleStatus?.ToString(CultureInfo.InvariantCulture) ?? "no response") +
                    ", so its values were not probed");
                continue;
            }

            for (var index = 0; index < operation.Parameters.Length; index++)
            {
                var parameter = operation.Parameters[index];
                foreach (var point in ProbePoints(parameter))
                {
                    var values = (JsonNode?[])baseline.Clone();
                    values[index] = JsonValue.Create(point.Value);
                    probes++;
                    var observed = await SendAsync(client, options, operation, values, cancellationToken).ConfigureAwait(false);
                    if (observed is not { } status || Classify(status) == Verdict.Inconclusive)
                    {
                        inconclusive++;
                        continue;
                    }

                    if ((Classify(status) == Verdict.Accepted) == point.Accepted)
                    {
                        matched++;
                        continue;
                    }

                    findings.Add(Finding(label, parameter, point.Value, point.Accepted, status));
                }
            }
        }

        return new ConformanceResult(findings.ToImmutable(), probes, matched, inconclusive, skipped.ToImmutable());
    }

    // Candidate positions for the sample request, ordered by their total rank so the most typical combinations come
    // first. At most budget combinations are produced, which bounds the requests one operation can send.
    private static IEnumerable<int[]> SampleCombinations(ImmutableArray<ProbeParameter> parameters, int budget)
    {
        var lengths = parameters.Select(static parameter => parameter.Candidates.Length).ToArray();
        var maximumRank = lengths.Sum(static length => length - 1);
        var produced = 0;
        for (var rank = 0; rank <= maximumRank; rank++)
        {
            foreach (var combination in Combinations(lengths, 0, rank))
            {
                if (produced == budget)
                {
                    yield break;
                }

                produced++;
                yield return combination;
            }
        }
    }

    // Every choice of one candidate position per parameter, from index onward, whose positions sum to remaining.
    private static IEnumerable<int[]> Combinations(int[] lengths, int index, int remaining)
    {
        if (index == lengths.Length)
        {
            if (remaining == 0)
            {
                yield return [];
            }

            yield break;
        }

        for (var position = 0; position < lengths[index] && position <= remaining; position++)
        {
            foreach (var suffix in Combinations(lengths, index + 1, remaining - position))
            {
                var combination = new int[suffix.Length + 1];
                combination[0] = position;
                suffix.CopyTo(combination, 1);
                yield return combination;
            }
        }
    }

    // The values a bound is probed at: the bound itself, which the document admits, and the value one step
    // outside it, which the document rejects. A value that would overflow a long is not sent.
    private static ImmutableArray<(long Value, bool Accepted)> ProbePoints(ProbeParameter parameter)
    {
        var points = ImmutableArray.CreateBuilder<(long Value, bool Accepted)>();
        if (parameter.Minimum is { } minimum)
        {
            points.Add((minimum, true));
            if (minimum > long.MinValue)
            {
                points.Add((minimum - 1, false));
            }
        }

        if (parameter.Maximum is { } maximum)
        {
            points.Add((maximum, true));
            if (maximum < long.MaxValue)
            {
                points.Add((maximum + 1, false));
            }
        }

        return points.ToImmutable();
    }

    private static Verdict Classify(int status)
    {
        if (status is >= 200 and < 300)
        {
            return Verdict.Accepted;
        }

        return status is 400 or 422 ? Verdict.Rejected : Verdict.Inconclusive;
    }

    private static ConformanceFinding Finding(string label, ProbeParameter parameter, long value, bool accepted, int status)
    {
        var documented = RangePhrase(parameter.Minimum, parameter.Maximum);
        var where = parameter.Location == ProbeLocation.Body ? "in the request body of " + label : "of " + label;
        var location = LocationName(parameter.Location);
        var text = value.ToString(CultureInfo.InvariantCulture);
        if (accepted)
        {
            return new ConformanceFinding(label, parameter.Name, location, ServerRejectsDocumentedValue, text, status,
                $"OpenAPI declares {documented} for '{parameter.Name}' {where}, but the server rejects {text} (HTTP {status.ToString(CultureInfo.InvariantCulture)}), which the document admits.");
        }

        return new ConformanceFinding(label, parameter.Name, location, ServerAcceptsUndocumentedValue, text, status,
            $"OpenAPI declares {documented} for '{parameter.Name}' {where}, but the server accepts {text} (HTTP {status.ToString(CultureInfo.InvariantCulture)}), which the document rejects.");
    }

    private static string RangePhrase(long? minimum, long? maximum)
    {
        if (minimum is { } low && maximum is { } high)
        {
            return low.ToString(CultureInfo.InvariantCulture) + " through " + high.ToString(CultureInfo.InvariantCulture);
        }

        return minimum is { } only
            ? "at least " + only.ToString(CultureInfo.InvariantCulture)
            : "at most " + maximum!.Value.ToString(CultureInfo.InvariantCulture);
    }

    private static string LocationName(ProbeLocation location)
    {
        return location switch
        {
            ProbeLocation.Path => "path",
            ProbeLocation.Query => "query",
            _ => "body",
        };
    }

    // The status a request got, or null when it got no response: a transport failure or a timeout.
    private static async Task<int?> SendAsync(
        HttpClient client,
        ConformanceOptions options,
        ProbeOperation operation,
        JsonNode?[] values,
        CancellationToken cancellationToken)
    {
        using var request = Build(options, operation, values);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.Timeout);
        try
        {
            using var response = await client.SendAsync(request, deadline.Token).ConfigureAwait(false);
            return (int)response.StatusCode;
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static HttpRequestMessage Build(ConformanceOptions options, ProbeOperation operation, JsonNode?[] values)
    {
        var route = operation.Route;
        var query = new List<string>();
        var body = new JsonObject();
        for (var index = 0; index < operation.Parameters.Length; index++)
        {
            var parameter = operation.Parameters[index];
            var value = values[index] ?? parameter.Sample;
            switch (parameter.Location)
            {
                case ProbeLocation.Path:
                    route = route.Replace("{" + parameter.Name + "}", Uri.EscapeDataString(Text(value)), StringComparison.Ordinal);
                    break;
                case ProbeLocation.Query:
                    query.Add(Uri.EscapeDataString(parameter.Name) + "=" + Uri.EscapeDataString(Text(value)));
                    break;
                default:
                    body[parameter.Name] = value.DeepClone();
                    break;
            }
        }

        var url = options.BaseUrl.ToString().TrimEnd('/') + route + (query.Count == 0 ? string.Empty : "?" + string.Join("&", query));
        var request = new HttpRequestMessage(new HttpMethod(operation.Method.ToUpperInvariant()), url);
        if (operation.HasJsonBody)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        foreach (var header in options.Headers)
        {
            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return request;
    }

    private static string Text(JsonNode value)
    {
        return value is JsonValue json && json.TryGetValue(out string? text) ? text : value.ToJsonString();
    }
}
