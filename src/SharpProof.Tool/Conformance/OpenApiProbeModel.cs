using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SharpProof.Tool;

internal enum ProbeLocation
{
    Path,
    Query,
    Body
}

internal sealed class ProbeParameter
{
    public ProbeParameter(
        string name,
        ProbeLocation location,
        bool required,
        ImmutableArray<JsonNode> candidates,
        long? minimum,
        long? maximum,
        string? unsupportedReason)
    {
        ArgumentNullException.ThrowIfNull(name);
        RepositoryParameterGuard.ThrowIfMissing(candidates.IsDefault, nameof(candidates));
        if (candidates.IsEmpty)
        {
            throw new ArgumentException("A parameter needs at least one candidate value.", nameof(candidates));
        }

        Name = name;
        Location = location;
        Required = required;
        Candidates = candidates;
        Minimum = minimum;
        Maximum = maximum;
        UnsupportedReason = unsupportedReason;
    }

    public string Name { get; }

    public ProbeLocation Location { get; }

    public bool Required { get; }

    public ImmutableArray<JsonNode> Candidates { get; }

    public JsonNode Sample => Candidates[0];

    public long? Minimum { get; }

    public long? Maximum { get; }

    public string? UnsupportedReason { get; }
}

internal sealed class ProbeOperation
{
    public ProbeOperation(string method, string route, ImmutableArray<ProbeParameter> parameters, bool hasJsonBody, string? skipReason)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(route);
        RepositoryParameterGuard.ThrowIfMissing(parameters.IsDefault, nameof(parameters));
        Method = method;
        Route = route;
        Parameters = parameters;
        HasJsonBody = hasJsonBody;
        SkipReason = skipReason;
    }

    public string Method { get; }

    public string Route { get; }

    public ImmutableArray<ProbeParameter> Parameters { get; }

    public bool HasJsonBody { get; }

    public string? SkipReason { get; }
}

internal static class OpenApiProbeModel
{
    private static readonly ImmutableArray<string> Methods = ["get", "put", "post", "delete", "patch", "head", "options"];

    internal static ImmutableArray<ProbeOperation> Read(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var document = ParseDocument(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !TryString(root, "openapi", out var version) ||
            !version.StartsWith("3.", StringComparison.Ordinal))
        {
            throw new InvalidDataException("The document is not an OpenAPI 3 document.");
        }

        var operations = ImmutableArray.CreateBuilder<ProbeOperation>();
        if (!root.TryGetProperty("paths", out var paths) || paths.ValueKind != JsonValueKind.Object)
        {
            return ImmutableArray<ProbeOperation>.Empty;
        }

        foreach (var path in paths.EnumerateObject())
        {
            if (path.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            foreach (var method in Methods)
            {
                if (path.Value.TryGetProperty(method, out var operation) && operation.ValueKind == JsonValueKind.Object)
                {
                    operations.Add(ReadOperation(method, path.Name, path.Value, operation, root));
                }
            }
        }

        return operations.ToImmutable();
    }

    private static JsonDocument ParseDocument(string json)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The document is not valid JSON.", exception);
        }
    }

    private static ProbeOperation ReadOperation(string method, string route, JsonElement pathItem, JsonElement operation, JsonElement root)
    {
        var parameters = new List<ProbeParameter>();
        string? skipReason = null;
        foreach (var source in new[] { pathItem, operation })
        {
            if (!source.TryGetProperty("parameters", out var declared) || declared.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var element in declared.EnumerateArray())
            {
                var resolved = ResolveParameter(element, root);
                if (resolved.ValueKind != JsonValueKind.Object)
                {
                    skipReason ??= "a parameter reference cannot be read";
                    continue;
                }

                if (ReadParameter(resolved, root) is not { } parameter)
                {
                    continue;
                }

                if (parameter.UnsupportedReason is { } unsupported)
                {
                    skipReason ??= unsupported;
                }

                parameters.RemoveAll(existing => existing.Name == parameter.Name && existing.Location == parameter.Location);
                parameters.Add(parameter);
            }
        }

        var body = ReadBody(operation, root);
        skipReason ??= body.SkipReason;
        foreach (var property in body.Properties)
        {
            if (property.UnsupportedReason is { } unsupported)
            {
                skipReason ??= unsupported;
            }
        }

        if (skipReason is not null)
        {
            return new ProbeOperation(method, route, parameters.ToImmutableArray(), false, skipReason);
        }

        parameters.AddRange(body.Properties);
        return new ProbeOperation(method, route, parameters.ToImmutableArray(), body.HasBody, null);
    }

    private static JsonElement ResolveParameter(JsonElement parameter, JsonElement root)
    {
        if (parameter.ValueKind != JsonValueKind.Object || !TryString(parameter, "$ref", out var reference))
        {
            return parameter;
        }

        const string Prefix = "#/components/parameters/";
        if (!reference.StartsWith(Prefix, StringComparison.Ordinal) ||
            !root.TryGetProperty("components", out var components) ||
            components.ValueKind != JsonValueKind.Object ||
            !components.TryGetProperty("parameters", out var parameters) ||
            parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty(reference[Prefix.Length..], out var target) ||
            target.ValueKind != JsonValueKind.Object)
        {
            return default;
        }

        return target;
    }

    private static ProbeParameter? ReadParameter(JsonElement parameter, JsonElement root)
    {
        if (parameter.ValueKind != JsonValueKind.Object ||
            !TryString(parameter, "name", out var name) ||
            !TryString(parameter, "in", out var place))
        {
            return null;
        }

        var location = place switch
        {
            "path" => ProbeLocation.Path,
            "query" => ProbeLocation.Query,
            _ => (ProbeLocation?)null,
        };
        if (location is null)
        {
            return null;
        }

        var required = location == ProbeLocation.Path || (parameter.TryGetProperty("required", out var flag) && flag.ValueKind == JsonValueKind.True);
        var schema = parameter.TryGetProperty("schema", out var declaredSchema) ? Resolve(declaredSchema, root) : default;
        return Describe(name, location.Value, required, schema);
    }

    private static (bool HasBody, string? SkipReason, ImmutableArray<ProbeParameter> Properties) ReadBody(JsonElement operation, JsonElement root)
    {
        if (!operation.TryGetProperty("requestBody", out var requestBody) || requestBody.ValueKind != JsonValueKind.Object)
        {
            return (false, null, ImmutableArray<ProbeParameter>.Empty);
        }

        if (!requestBody.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.Object ||
            !content.TryGetProperty("application/json", out var media) ||
            media.ValueKind != JsonValueKind.Object ||
            !media.TryGetProperty("schema", out var declared))
        {
            return (false, "the request body is not declared as JSON", ImmutableArray<ProbeParameter>.Empty);
        }

        var schema = Resolve(declared, root);
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return (false, "the request body schema cannot be read", ImmutableArray<ProbeParameter>.Empty);
        }

        if (schema.TryGetProperty("allOf", out _) || schema.TryGetProperty("oneOf", out _) || schema.TryGetProperty("anyOf", out _))
        {
            return (false, "the request body is composed with allOf, oneOf, or anyOf", ImmutableArray<ProbeParameter>.Empty);
        }

        if (!schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
        {
            return (false, "the request body has no object properties", ImmutableArray<ProbeParameter>.Empty);
        }

        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema.TryGetProperty("required", out var requiredNames) && requiredNames.ValueKind == JsonValueKind.Array)
        {
            foreach (var name in requiredNames.EnumerateArray())
            {
                if (name.ValueKind == JsonValueKind.String)
                {
                    required.Add(name.GetString()!);
                }
            }
        }

        var described = ImmutableArray.CreateBuilder<ProbeParameter>();
        foreach (var property in properties.EnumerateObject())
        {
            described.Add(Describe(property.Name, ProbeLocation.Body, required.Contains(property.Name), Resolve(property.Value, root)));
        }

        return (true, null, described.ToImmutable());
    }

    private static ProbeParameter Describe(string name, ProbeLocation location, bool required, JsonElement schema)
    {
        var type = TryString(schema, "type", out var declaredType) ? declaredType : null;
        var sample = SampleOf(schema, type);
        if (type != "integer")
        {
            return new ProbeParameter(name, location, required, ImmutableArray.Create(sample), null, null, null);
        }

        var minimum = LowerBound(schema);
        var maximum = UpperBound(schema);
        var candidates = IntegerCandidates(minimum, maximum).Select(static value => (JsonNode)JsonValue.Create(value)!).ToImmutableArray();
        return new ProbeParameter(name, location, required, candidates, minimum, maximum, UnsupportedConstraint(name, schema));
    }

    private static string? UnsupportedConstraint(string name, JsonElement schema)
    {
        return schema.ValueKind == JsonValueKind.Object &&
            (schema.TryGetProperty("enum", out _) || schema.TryGetProperty("multipleOf", out _))
                ? "parameter '" + name + "' has an enum or multipleOf constraint, which the probe does not model"
                : null;
    }

    private static ImmutableArray<long> IntegerCandidates(long? minimum, long? maximum)
    {
        var candidates = new List<long>();
        if (minimum is { } low && maximum is { } high)
        {
            candidates.Add((long)Math.Floor(((decimal)low + high) / 2m));
            candidates.Add(low < high ? low + 1 : low);
            candidates.Add(low < high ? high - 1 : high);
            candidates.Add(low);
            candidates.Add(high);
            return candidates.Where(value => value >= low && value <= high).Distinct().ToImmutableArray();
        }

        if (minimum is { } onlyLow)
        {
            candidates.Add(onlyLow < long.MaxValue ? onlyLow + 1 : onlyLow);
            candidates.Add(onlyLow);
            return candidates.Distinct().ToImmutableArray();
        }

        if (maximum is { } onlyHigh)
        {
            candidates.Add(onlyHigh > long.MinValue ? onlyHigh - 1 : onlyHigh);
            candidates.Add(onlyHigh);
            return candidates.Distinct().ToImmutableArray();
        }

        return [1];
    }

    private static JsonNode SampleOf(JsonElement schema, string? type)
    {
        if (schema.ValueKind == JsonValueKind.Object &&
            schema.TryGetProperty("enum", out var values) &&
            values.ValueKind == JsonValueKind.Array &&
            values.GetArrayLength() > 0)
        {
            return JsonNode.Parse(values[0].GetRawText())!;
        }

        return type switch
        {
            "boolean" => JsonValue.Create(true)!,
            "number" => JsonValue.Create(1L)!,
            _ => JsonValue.Create("sample")!,
        };
    }

    private static long? LowerBound(JsonElement schema)
    {
        decimal? lower = null;
        if (schema.TryGetProperty("minimum", out var minimum) &&
            minimum.ValueKind == JsonValueKind.Number &&
            minimum.TryGetDecimal(out var declared))
        {
            lower = Math.Ceiling(declared);
            if (schema.TryGetProperty("exclusiveMinimum", out var flag) && flag.ValueKind == JsonValueKind.True)
            {
                lower = Math.Floor(declared) + 1;
            }
        }

        if (schema.TryGetProperty("exclusiveMinimum", out var exclusive) &&
            exclusive.ValueKind == JsonValueKind.Number &&
            exclusive.TryGetDecimal(out var above))
        {
            var firstAbove = Math.Floor(above) + 1;
            lower = lower is { } current ? Math.Max(current, firstAbove) : firstAbove;
        }

        return ToLong(lower);
    }

    private static long? UpperBound(JsonElement schema)
    {
        decimal? upper = null;
        if (schema.TryGetProperty("maximum", out var maximum) &&
            maximum.ValueKind == JsonValueKind.Number &&
            maximum.TryGetDecimal(out var declared))
        {
            upper = Math.Floor(declared);
            if (schema.TryGetProperty("exclusiveMaximum", out var flag) && flag.ValueKind == JsonValueKind.True)
            {
                upper = Math.Ceiling(declared) - 1;
            }
        }

        if (schema.TryGetProperty("exclusiveMaximum", out var exclusive) &&
            exclusive.ValueKind == JsonValueKind.Number &&
            exclusive.TryGetDecimal(out var below))
        {
            var lastBelow = Math.Ceiling(below) - 1;
            upper = upper is { } current ? Math.Min(current, lastBelow) : lastBelow;
        }

        return ToLong(upper);
    }

    private static long? ToLong(decimal? value)
    {
        return value is { } whole && whole >= long.MinValue && whole <= long.MaxValue ? (long)whole : null;
    }

    private static JsonElement Resolve(JsonElement schema, JsonElement root)
    {
        if (schema.ValueKind != JsonValueKind.Object || !TryString(schema, "$ref", out var reference))
        {
            return schema;
        }

        const string Prefix = "#/components/schemas/";
        if (!reference.StartsWith(Prefix, StringComparison.Ordinal) ||
            !root.TryGetProperty("components", out var components) ||
            components.ValueKind != JsonValueKind.Object ||
            !components.TryGetProperty("schemas", out var schemas) ||
            schemas.ValueKind != JsonValueKind.Object ||
            !schemas.TryGetProperty(reference[Prefix.Length..], out var target) ||
            target.ValueKind != JsonValueKind.Object ||
            target.TryGetProperty("$ref", out _))
        {
            return default;
        }

        return target;
    }

    private static bool TryString(JsonElement element, string property, out string value)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(property, out var found) &&
            found.ValueKind == JsonValueKind.String)
        {
            value = found.GetString()!;
            return true;
        }

        value = string.Empty;
        return false;
    }
}
