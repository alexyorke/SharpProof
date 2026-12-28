using System.Globalization;
using System.Text.Json;

namespace SharpProof.Tool;

// The operator selects the evidence and optional build target when starting
// the server. Tool arguments only filter diagnostics from that evidence.
internal static class DiagnosticMcpServer
{
    internal static async Task<int> RunAsync(string[] args, TextReader input, TextWriter output, TextWriter error, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        try
        {
            var options = CommandOptions.Parse(args);
            options.Allow("result", "project");
            var resultPath = Path.GetFullPath(options.Required("result"));
            var project = options.Get("project") is { } path ? Path.GetFullPath(path) : null;
            while (await input.ReadLineAsync(cancellation).ConfigureAwait(false) is { } line)
            {
                var response = await DispatchAsync(line, resultPath, project, cancellation).ConfigureAwait(false);
                if (response is null)
                { continue; }
                await output.WriteLineAsync(JsonSerializer.Serialize(response).AsMemory(), cancellation).ConfigureAwait(false);
                await output.FlushAsync(cancellation).ConfigureAwait(false);
            }
            return 0;
        }
        catch (ArgumentException exception)
        {
            await error.WriteLineAsync(exception.Message.AsMemory(), cancellation).ConfigureAwait(false);
            return 2;
        }
    }

    private static async Task<object?> DispatchAsync(string line, string resultPath, string? project, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentException.ThrowIfNullOrEmpty(resultPath);
        JsonElement? id = null;
        try
        {
            using var document = JsonDocument.Parse(line);
            var request = document.RootElement;
            if (request.ValueKind != JsonValueKind.Object || !request.TryGetProperty("jsonrpc", out var version) ||
                version.ValueKind != JsonValueKind.String || version.GetString() != "2.0" ||
                !request.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String)
            { return Error(null, -32600, "Invalid request"); }
            if (!request.TryGetProperty("id", out var requestId))
            { return null; }
            if (requestId.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
            { return Error(null, -32600, "Invalid request ID"); }
            id = requestId.Clone();
            object result;
            switch (method.GetString())
            {
                case "initialize":
                    result = new
                    {
                        protocolVersion = "2025-06-18",
                        capabilities = new { tools = new { listChanged = false } },
                        serverInfo = new { name = "SharpProof", version = typeof(DiagnosticMcpServer).Assembly.GetName().Version?.ToString() }
                    };
                    break;
                case "ping":
                    result = new { };
                    break;
                case "tools/list":
                    result = new { tools = Tools(project != null) };
                    break;
                case "tools/call":
                    result = await CallAsync(request.GetProperty("params"), resultPath, project, cancellation).ConfigureAwait(false);
                    break;
                default:
                    return Error(id, -32601, "Method not found");
            }
            return new { jsonrpc = "2.0", id, result };
        }
        catch (JsonException)
        { return Error(id, -32700, "Invalid JSON"); }
        catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException or ArgumentException)
        { return Error(id, -32602, "Invalid parameters"); }
    }

    private static object Error(JsonElement? id, int code, string message)
    {
        ArgumentException.ThrowIfNullOrEmpty(message);
        return new { jsonrpc = "2.0", id, error = new { code, message } };
    }

    private static List<object> Tools(bool canVerify)
    {
        var tools = new List<object>
        {
            new
            {
                name = "explain",
                description = "Read stored SharpProof outcomes, source locations, counterexamples, vacuity and Unknown reasons.",
                inputSchema = new
                {
                    type = "object",
                    properties = new { claim = new { type = "string" }, method = new { type = "string" }, outcome = new { type = "string" } },
                    additionalProperties = false
                }
            }
        };
        if (canVerify)
        {
            tools.Add(new
            {
                name = "verify",
                description = "Build and verify the configured project. Use explain to inspect its stored results.",
                inputSchema = new { type = "object", properties = new { }, additionalProperties = false }
            });
        }
        return tools;
    }

    private static async Task<object> CallAsync(JsonElement parameters, string resultPath, string? project, CancellationToken cancellation)
    {
        ArgumentException.ThrowIfNullOrEmpty(resultPath);
        var name = parameters.GetProperty("name").GetString();
        var command = name switch
        {
            "explain" => new List<string> { "explain", "--result", resultPath, "--format=json" },
            "verify" when project != null => new List<string> { "verify", "--project", project, "--format=json" },
            _ => throw new ArgumentException("Unsupported tool.")
        };
        if (parameters.TryGetProperty("arguments", out var arguments))
        {
            foreach (var argument in arguments.EnumerateObject())
            {
                if (name != "explain" || argument.Name is not ("claim" or "method" or "outcome") ||
                    argument.Value.GetString() is not { Length: > 0 } value)
                { throw new ArgumentException("Unsupported argument."); }
                command.Add("--" + argument.Name + "=" + value);
            }
        }
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        var exit = await DeveloperCommands.RunAsync([.. command], output, error, cancellation).ConfigureAwait(false);
        var text = output.ToString();
        if (text.Length == 0)
        { return new { isError = true, content = new[] { new { type = "text", text = error.ToString() } } }; }
        using var result = JsonDocument.Parse(text);
        return new { isError = exit != 0, content = new[] { new { type = "text", text } }, structuredContent = result.RootElement.Clone() };
    }
}
