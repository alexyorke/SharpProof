using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text.Json;

namespace SharpProof.Tool;

internal static class ConformanceCommand
{
    internal const string SchemaName = "SharpProof.Conformance";
    internal const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions ReportOptions = new() { WriteIndented = true };

    internal static async Task<int> RunAsync(string[] args, TextWriter output, CancellationToken cancellationToken, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        var options = ConformanceOptions.Parse(args);
        var document = await File.ReadAllTextAsync(options.Document, cancellationToken).ConfigureAwait(false);
        using var network = handler is null ? new SocketsHttpHandler { AllowAutoRedirect = false } : null;
        var result = await ConformanceProbe.RunAsync(OpenApiProbeModel.Read(document), options, handler ?? network!, cancellationToken)
            .ConfigureAwait(false);
        await output.WriteAsync(Render(options, result).AsMemory(), cancellationToken).ConfigureAwait(false);
        if (options.OutputPath is { } path)
        {
            var report = new ConformanceReport(
                SchemaName,
                CurrentSchemaVersion,
                options.Document,
                options.BaseUrl.ToString(),
                result.Probes,
                result.Matched,
                result.Inconclusive,
                result.Findings.ToArray(),
                result.Skipped.ToArray());
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(report, ReportOptions), cancellationToken).ConfigureAwait(false);
        }

        return result.Findings.IsEmpty ? 0 : 1;
    }

    private static string Render(ConformanceOptions options, ConformanceResult result)
    {
        var text = new System.Text.StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"Black-box conformance of {options.BaseUrl} against {options.Document}.{Environment.NewLine}");
        text.Append("Observed behaviour of the running service: 2xx counts as accepted, 400 and 422 as rejected, and any other status is inconclusive.").Append(Environment.NewLine);
        text.Append(CultureInfo.InvariantCulture, $"Probes sent: {result.Probes}; matched: {result.Matched}; inconclusive: {result.Inconclusive}; findings: {result.Findings.Length}.{Environment.NewLine}");
        foreach (var finding in result.Findings)
        {
            text.Append("FINDING ").Append(finding.Message).Append(Environment.NewLine);
        }

        foreach (var skipped in result.Skipped)
        {
            text.Append("skipped ").Append(skipped).Append(Environment.NewLine);
        }

        return text.ToString();
    }
}

internal sealed class ConformanceOptions
{
    public ConformanceOptions(
        string document,
        Uri baseUrl,
        ImmutableArray<KeyValuePair<string, string>> headers,
        TimeSpan timeout,
        bool allowWrites,
        string? outputPath)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(baseUrl);
        RepositoryParameterGuard.ThrowIfMissing(headers.IsDefault, nameof(headers));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero, nameof(timeout));
        Document = document;
        BaseUrl = baseUrl;
        Headers = headers;
        Timeout = timeout;
        AllowWrites = allowWrites;
        OutputPath = outputPath;
    }

    public string Document { get; }

    public Uri BaseUrl { get; }

    public ImmutableArray<KeyValuePair<string, string>> Headers { get; }

    public TimeSpan Timeout { get; }

    public bool AllowWrites { get; }

    public string? OutputPath { get; }

    internal static ConformanceOptions Parse(string[] args)
    {
        var options = CommandOptions.Parse(args, "header");
        options.Allow("document", "base-url", "header", "timeout", "output", "allow-remote", "allow-writes");
        var document = options.Required("document");
        var baseUrl = options.Required("base-url");
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("--base-url must be an absolute http or https URL.");
        }

        if (!options.Has("allow-remote") && !IsLocal(uri.Host))
        {
            throw new ArgumentException("--base-url must name a local host (localhost, 127.0.0.1, ::1, *.localhost, or *.test). Pass --allow-remote to probe another host.");
        }

        var headers = options.GetAll("header").Select(ParseHeader).ToImmutableArray();
        return new ConformanceOptions(
            document,
            uri,
            headers,
            ParseTimeout(options.Get("timeout") ?? "10"),
            options.Has("allow-writes"),
            options.Get("output"));
    }

    private static TimeSpan ParseTimeout(string text)
    {
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds is >= 1 and <= 300
            ? TimeSpan.FromSeconds(seconds)
            : throw new ArgumentException("--timeout must be a whole number of seconds from 1 to 300.");
    }

    private static KeyValuePair<string, string> ParseHeader(string text)
    {
        var separator = text.IndexOf(':', StringComparison.Ordinal);
        if (separator <= 0)
        {
            throw new ArgumentException("--header must be written as Name: value.");
        }

        var name = text[..separator].Trim();
        if (name.Length == 0 || name.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException("--header must be written as Name: value.");
        }

        return new KeyValuePair<string, string>(name, text[(separator + 1)..].Trim());
    }

    private static bool IsLocal(string host)
    {
        return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".test", StringComparison.OrdinalIgnoreCase) ||
            (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address));
    }
}

internal sealed class ConformanceReport
{
    public ConformanceReport(
        string schema,
        int schemaVersion,
        string document,
        string baseUrl,
        int probes,
        int matched,
        int inconclusive,
        ConformanceFinding[] findings,
        string[] skipped)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(baseUrl);
        ArgumentNullException.ThrowIfNull(findings);
        ArgumentNullException.ThrowIfNull(skipped);
        Schema = schema;
        SchemaVersion = schemaVersion;
        Document = document;
        BaseUrl = baseUrl;
        Probes = probes;
        Matched = matched;
        Inconclusive = inconclusive;
        Findings = findings;
        Skipped = skipped;
    }

    public string Schema { get; }

    public int SchemaVersion { get; }

    public string Document { get; }

    public string BaseUrl { get; }

    public int Probes { get; }

    public int Matched { get; }

    public int Inconclusive { get; }

    public ConformanceFinding[] Findings { get; }

    public string[] Skipped { get; }
}
