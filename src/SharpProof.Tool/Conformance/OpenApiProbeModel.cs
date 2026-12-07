using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SharpProof.Tool;

// Where a probed value is sent: a path or query parameter, or a property of a JSON object body.
internal enum ProbeLocation
{
    Path,
    Query,
    Body
}

// One value the probe sends: its name and location, whether it is required, the values a valid request may
// carry in the order the sample search tries them, and the integer range its schema declares. Minimum and
// Maximum are null when the schema declares no bound on that side, or when the schema is not an integer.
// UnsupportedReason is set when the schema has a constraint the probe does not model, so the operation is
// skipped rather than judged.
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

    // The values a valid request may carry for this parameter, most typical first.
    public ImmutableArray<JsonNode> Candidates { get; }

    public JsonNode Sample => Candidates[0];

    public long? Minimum { get; }

    public long? Maximum { get; }

    public string? UnsupportedReason { get; }
}

// One operation of the document. SkipReason is set when the probe cannot build a valid request for it,
// so the operation is reported as skipped rather than probed on a guess.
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

// Reads the operations of an OpenAPI 3 document: path and query parameters, including parameters that are
// references to components, and the properties of a JSON object request body. Only local component references
// are followed. A composed body, a body that is not a JSON object, an unreadable reference, and a constraint
// the probe does not model are each skipped with their reason.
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

                // An operation's own parameter replaces a path-level one of the same name and location.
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

    // A parameter may be a reference to a component parameter, which is followed once. A reference that cannot be
    // followed returns a default element, which the caller reports as unreadable.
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

    // A header or cookie parameter is neither varied nor sent, so it is not read.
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

    // An enumeration or a multiple constrains which integers are valid beyond the bounds, so a bound probed on its
    // own could be rejected for that reason. The probe does not model them, so the operation is skipped.
    private static string? UnsupportedConstraint(string name, JsonElement schema)
    {
        return schema.ValueKind == JsonValueKind.Object &&
            (schema.TryGetProperty("enum", out _) || schema.TryGetProperty("multipleOf", out _))
                ? "parameter '" + name + "' has an enum or multipleOf constraint, which the probe does not model"
                : null;
    }

    // Sample values strictly inside the declared range, most typical first: the midpoint, then values next to
    // each bound. A service stricter than its document can reject some of them, so the sample search tries the
    // next. The midpoint is taken in decimal to avoid overflow.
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

    // A value a valid request can carry: the first enumerated value when the schema enumerates them, and
    // otherwise a plain value of the declared type.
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

    // The smallest integer the schema admits. OpenAPI 3.0 marks an exclusive minimum with a boolean beside the
    // inclusive one; OpenAPI 3.1 gives the exclusive minimum as a number. A fractional bound admits the integers
    // beyond it, so a minimum of 1.5 admits 2 onward. Every numeric read checks the JSON kind first.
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

    // The largest integer the schema admits, read as LowerBound reads the minimum.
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

    // A bound outside the range of a long cannot be probed, so it is treated as absent.
    private static long? ToLong(decimal? value)
    {
        return value is { } whole && whole >= long.MinValue && whole <= long.MaxValue ? (long)whole : null;
    }

    // A local component reference is followed once. Any other reference is left unresolved, and an
    // unresolved schema is reported as unreadable by its caller.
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
