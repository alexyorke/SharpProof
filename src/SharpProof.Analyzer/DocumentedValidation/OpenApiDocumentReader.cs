namespace SharpProof.Analyzer;

internal sealed record OpenApiSchema(long? Minimum, long? Maximum, bool Nullable, bool Unknown);

internal sealed class OpenApiOperationSource
{
    public OpenApiOperationSource(
        string document,
        ImmutableDictionary<(string Name, string Source), OpenApiSchema> parameters,
        ImmutableDictionary<string, OpenApiSchema> body,
        ImmutableDictionary<string, OpenApiSchema> bodyElements)
    {
        Document = RepositoryParameterGuard.NotNull(document, nameof(document));
        Parameters = RepositoryParameterGuard.NotNull(parameters, nameof(parameters));
        Body = RepositoryParameterGuard.NotNull(body, nameof(body));
        BodyElements = RepositoryParameterGuard.NotNull(bodyElements, nameof(bodyElements));
    }

    public string Document { get; }

    public ImmutableDictionary<(string Name, string Source), OpenApiSchema> Parameters { get; }

    public ImmutableDictionary<string, OpenApiSchema> Body { get; }

    public ImmutableDictionary<string, OpenApiSchema> BodyElements { get; }
}

internal enum DeclarationLocation
{
    Parameter,
    RequestBody,
    RequestBodyElement
}

internal enum DeclarationScope
{
    Members,
    Parameters,
    Body,
    Elements
}

internal sealed class NamedSchema
{
    public NamedSchema(string document, OpenApiSchema schema, DeclarationLocation location)
    {
        Document = RepositoryParameterGuard.NotNull(document, nameof(document));
        Schema = RepositoryParameterGuard.NotNull(schema, nameof(schema));
        Location = location;
    }

    public string Document { get; }

    public OpenApiSchema Schema { get; }

    public DeclarationLocation Location { get; }
}

internal sealed class OpenApiDocument
{
    private readonly ImmutableDictionary<string, ImmutableArray<OpenApiOperationSource>> _operations;

    internal OpenApiDocument(ImmutableDictionary<string, ImmutableArray<OpenApiOperationSource>> operations, int documentCount)
    {
        _operations = RepositoryParameterGuard.NotNull(operations, nameof(operations));
        DocumentCount = documentCount;
    }

    internal int DocumentCount { get; }

    internal ImmutableArray<NamedSchema> Declarations(string verb, string route, string name, DeclarationScope scope, string? binding = null)
    {
        verb = RepositoryParameterGuard.NotNull(verb, nameof(verb));
        route = RepositoryParameterGuard.NotNull(route, nameof(route));
        name = RepositoryParameterGuard.NotNull(name, nameof(name));
        return scope switch
        {
            DeclarationScope.Elements => SchemasIn(verb, route, name, DeclarationLocation.RequestBodyElement),
            DeclarationScope.Parameters => SchemasIn(verb, route, name, DeclarationLocation.Parameter, binding),
            DeclarationScope.Body => SchemasIn(verb, route, name, DeclarationLocation.RequestBody),
            _ => SchemasIn(verb, route, name, DeclarationLocation.Parameter)
                .AddRange(SchemasIn(verb, route, name, DeclarationLocation.RequestBody))
        };
    }

    internal ImmutableArray<NamedSchema> ParameterSchemas(string verb, string route, string name)
    {
        verb = RepositoryParameterGuard.NotNull(verb, nameof(verb));
        route = RepositoryParameterGuard.NotNull(route, nameof(route));
        name = RepositoryParameterGuard.NotNull(name, nameof(name));
        return SchemasIn(verb, route, name, DeclarationLocation.Parameter);
    }

    internal bool TryGetParameter(string verb, string route, string name, out OpenApiSchema schema)
    {
        var found = ParameterSchemas(verb, route, name);
        if (found.IsEmpty)
        {
            schema = new OpenApiSchema(null, null, false, true);
            return false;
        }

        schema = found[0].Schema;
        return true;
    }

    internal static string Key(string verb, string route)
    {
        verb = RepositoryParameterGuard.NotNull(verb, nameof(verb));
        route = RepositoryParameterGuard.NotNull(route, nameof(route));
        return verb.ToUpperInvariant() + " " + route.ToUpperInvariant();
    }

    private ImmutableArray<NamedSchema> SchemasIn(string verb, string route, string name, DeclarationLocation location, string? binding = null)
    {
        var found = ImmutableArray.CreateBuilder<NamedSchema>();
        if (_operations.TryGetValue(Key(verb, route), out var sources))
        {
            foreach (var source in sources)
            {
                if (location == DeclarationLocation.Parameter)
                {
                    var key = name.ToUpperInvariant();
                    var matches = source.Parameters.Where(pair => pair.Key.Name == key &&
                        (binding == null || pair.Key.Source == binding || pair.Key.Source.Length == 0)).ToArray();
                    if (matches.Length == 1)
                    { found.Add(new NamedSchema(source.Document, matches[0].Value, location)); }
                    continue;
                }
                var table = location == DeclarationLocation.RequestBody ? source.Body : source.BodyElements;
                if (table.TryGetValue(name, out var schema))
                {
                    found.Add(new NamedSchema(source.Document, schema, location));
                }
            }
        }

        return found.ToImmutable();
    }
}

internal static class OpenApiDocumentReader
{
    internal static readonly ImmutableArray<string> Verbs =
        ["get", "put", "post", "delete", "options", "head", "patch", "trace"];

    internal static string? HttpVerb(string? name) =>
        name is { Length: >= 3 } && Verbs.Contains(name, StringComparer.OrdinalIgnoreCase)
            ? name.ToUpperInvariant()
            : null;

    private const string SchemaReferencePrefix = "#/components/schemas/";

    private const int MaximumComposition = 3;

    internal static OpenApiDocument? Find(ImmutableArray<AdditionalText> files, CancellationToken cancellationToken)
    {
        RepositoryParameterGuard.RequireInitialized(files.IsDefault, nameof(files), "Array must be initialized.");
        var operations = ImmutableDictionary.CreateBuilder<string, ImmutableArray<OpenApiOperationSource>>(StringComparer.Ordinal);
        var documentCount = 0;
        foreach (var file in files.OrderBy(static file => file.Path, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!file.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                file.GetText(cancellationToken)?.ToString() is not { } text ||
                !JsonDocumentParser.TryParse(text, out var root) ||
                root is not Dictionary<string, object?> document ||
                !IsOpenApi3(document))
            {
                continue;
            }

            documentCount++;
            Read(document, System.IO.Path.GetFileName(file.Path), operations);
        }

        return documentCount == 0 ? null : new OpenApiDocument(operations.ToImmutable(), documentCount);
    }

    private static bool IsOpenApi3(Dictionary<string, object?> document)
    {
        return document.TryGetValue("openapi", out var version) &&
            version is string versionText &&
            versionText.StartsWith("3.", StringComparison.Ordinal);
    }

    private static void Read(
        Dictionary<string, object?> document,
        string name,
        ImmutableDictionary<string, ImmutableArray<OpenApiOperationSource>>.Builder operations)
    {
        var schemas = ComponentSchemas(document);
        if (document.TryGetValue("paths", out var paths) && paths is Dictionary<string, object?> pathItems)
        {
            foreach (var entry in pathItems)
            {
                var path = entry.Key;
                if (entry.Value is not Dictionary<string, object?> item)
                {
                    continue;
                }

                var inherited = Parameters(item, schemas);
                foreach (var verb in Verbs)
                {
                    if (item.TryGetValue(verb, out var operation) && operation is Dictionary<string, object?> body)
                    {
                        var key = OpenApiDocument.Key(verb, HttpEntryCatalog.NormalizeRoute(path));
                        var source = new OpenApiOperationSource(
                            name,
                            inherited.SetItems(Parameters(body, schemas)),
                            RequestBody(body, schemas),
                            RequestBodyElements(body, schemas));
                        operations[key] = operations.TryGetValue(key, out var existing)
                            ? existing.Add(source)
                            : ImmutableArray.Create(source);
                    }
                }
            }
        }
    }

    private static Dictionary<string, object?>? ComponentSchemas(Dictionary<string, object?> document)
    {
        return document.TryGetValue("components", out var components) &&
            components is Dictionary<string, object?> componentMap &&
            componentMap.TryGetValue("schemas", out var schemas) &&
            schemas is Dictionary<string, object?> schemaMap
                ? schemaMap
                : null;
    }

    private static ImmutableDictionary<(string Name, string Source), OpenApiSchema> Parameters(
        Dictionary<string, object?> operation,
        Dictionary<string, object?>? schemas)
    {
        var parameters = ImmutableDictionary.CreateBuilder<(string Name, string Source), OpenApiSchema>();
        if (!operation.TryGetValue("parameters", out var list) || list is not List<object?> items)
        {
            return parameters.ToImmutable();
        }

        foreach (var item in items)
        {
            if (item is not Dictionary<string, object?> parameter ||
                !parameter.TryGetValue("name", out var name) ||
                name is not string parameterName)
            {
                continue;
            }

            var source = parameter.TryGetValue("in", out var location) && location is string text ? text : string.Empty;
            parameters[(parameterName.ToUpperInvariant(), source)] = parameter.TryGetValue("schema", out var schema)
                ? ReadSchema(schema, schemas)
                : new OpenApiSchema(null, null, false, true);
        }

        return parameters.ToImmutable();
    }

    private static ImmutableDictionary<string, OpenApiSchema> RequestBody(
        Dictionary<string, object?> operation,
        Dictionary<string, object?>? schemas)
    {
        var properties = ImmutableDictionary.CreateBuilder<string, OpenApiSchema>(StringComparer.OrdinalIgnoreCase);
        if (JsonBodySchema(operation, schemas) is { } body)
        {
            AddProperties(body, schemas, properties, depth: 0);
        }

        return properties.ToImmutable();
    }

    private static ImmutableDictionary<string, OpenApiSchema> RequestBodyElements(
        Dictionary<string, object?> operation,
        Dictionary<string, object?>? schemas)
    {
        var properties = ImmutableDictionary.CreateBuilder<string, OpenApiSchema>(StringComparer.OrdinalIgnoreCase);
        if (JsonBodySchema(operation, schemas) is { } body &&
            body.TryGetValue("items", out var items) &&
            Resolve(items, schemas) is { } element)
        {
            AddProperties(element, schemas, properties, depth: 0);
        }

        return properties.ToImmutable();
    }

    private static void AddProperties(
        Dictionary<string, object?> schema,
        Dictionary<string, object?>? schemas,
        ImmutableDictionary<string, OpenApiSchema>.Builder properties,
        int depth)
    {
        if (depth > MaximumComposition)
        {
            return;
        }

        if (schema.TryGetValue("properties", out var declared) && declared is Dictionary<string, object?> propertySchemas)
        {
            foreach (var property in propertySchemas)
            {
                AddProperty(properties, property.Key, ReadSchema(property.Value, schemas));
            }
        }

        if (schema.TryGetValue("allOf", out var parts) && parts is List<object?> items)
        {
            foreach (var item in items)
            {
                if (Resolve(item, schemas) is { } part)
                {
                    AddProperties(part, schemas, properties, depth + 1);
                }
            }
        }
    }

    private static void AddProperty(
        ImmutableDictionary<string, OpenApiSchema>.Builder properties,
        string name,
        OpenApiSchema schema)
    {
        properties[name] = properties.TryGetValue(name, out _)
            ? new OpenApiSchema(null, null, false, true)
            : schema;
    }

    private static Dictionary<string, object?>? JsonBodySchema(
        Dictionary<string, object?> operation,
        Dictionary<string, object?>? schemas)
    {
        if (!operation.TryGetValue("requestBody", out var requestBody) ||
            requestBody is not Dictionary<string, object?> body ||
            !body.TryGetValue("content", out var content) ||
            content is not Dictionary<string, object?> media)
        {
            return null;
        }

        foreach (var entry in media)
        {
            if (entry.Key.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) &&
                entry.Value is Dictionary<string, object?> mediaType &&
                mediaType.TryGetValue("schema", out var schema))
            {
                return Resolve(schema, schemas);
            }
        }

        return null;
    }

    private static Dictionary<string, object?>? Resolve(object? schema, Dictionary<string, object?>? schemas)
    {
        if (schema is not Dictionary<string, object?> current)
        {
            return null;
        }

        HashSet<string>? visited = null;
        while (current.TryGetValue("$ref", out var reference))
        {
            if (current.Count > 1 ||
                reference is not string referenceText ||
                !referenceText.StartsWith(SchemaReferencePrefix, StringComparison.Ordinal) ||
                schemas is null)
            {
                return null;
            }

            var targetName = referenceText.Substring(SchemaReferencePrefix.Length);
            visited ??= new HashSet<string>(StringComparer.Ordinal);
            if (!visited.Add(targetName) ||
                !schemas.TryGetValue(targetName, out var target) ||
                target is not Dictionary<string, object?> resolved)
            {
                return null;
            }

            current = resolved;
        }

        return current;
    }

    private static OpenApiSchema ReadSchema(object? value, Dictionary<string, object?>? schemas)
    {
        if (Resolve(value, schemas) is not { } schema ||
            schema.ContainsKey("allOf") ||
            schema.ContainsKey("anyOf") ||
            schema.ContainsKey("oneOf") ||
            schema.ContainsKey("not"))
        {
            return new OpenApiSchema(null, null, false, true);
        }

        long? minimum = null;
        long? maximum = null;
        var minimumRead = TryBound(schema, "minimum", ref minimum);
        var maximumRead = TryBound(schema, "maximum", ref maximum);
        var unknown = !minimumRead || !maximumRead;

        if (schema.TryGetValue("exclusiveMinimum", out var exclusiveMinimum) && !IsFalse(exclusiveMinimum))
        {
            unknown |= !TryExclusive(exclusiveMinimum, ref minimum, 1);
        }

        if (schema.TryGetValue("exclusiveMaximum", out var exclusiveMaximum) && !IsFalse(exclusiveMaximum))
        {
            unknown |= !TryExclusive(exclusiveMaximum, ref maximum, -1);
        }

        if (schema.TryGetValue("const", out var constant) || schema.ContainsKey("enum"))
        {
            var allowed = new HashSet<long>();
            var values = schema.TryGetValue("enum", out var entries) ? entries as List<object?> : [constant];
            foreach (var entry in values ?? [])
            {
                if (entry is not JsonNumber number || !TryInteger(number, out var integer))
                { unknown = true; }
                else if ((minimum == null || integer >= minimum) && (maximum == null || integer <= maximum))
                { allowed.Add(integer); }
            }
            if (allowed.Count == 0 || schema.ContainsKey("const") && schema.ContainsKey("enum"))
            { unknown = true; }
            else
            {
                minimum = allowed.Min();
                maximum = allowed.Max();
                unknown |= (decimal)maximum.Value - minimum.Value + 1 != allowed.Count;
            }
        }

        var nullable = (schema.TryGetValue("nullable", out var nullableFlag) && nullableFlag is true) ||
            (schema.TryGetValue("type", out var type) && type is List<object?> types && types.Contains("null"));
        nullable &= (!schema.TryGetValue("const", out var literal) || literal == null) &&
            (!schema.TryGetValue("enum", out var options) || options is List<object?> choices && choices.Contains(null));
        return new OpenApiSchema(minimum, maximum, nullable, unknown);
    }

    private static bool TryBound(Dictionary<string, object?> schema, string key, ref long? bound)
    {
        if (!schema.TryGetValue(key, out var value))
        {
            return true;
        }

        if (value is JsonNumber number && TryInteger(number, out var integer))
        {
            bound = integer;
            return true;
        }

        return false;
    }

    private static bool IsFalse(object? value)
    {
        return value is false;
    }

    private static bool TryExclusive(object? value, ref long? bound, long adjustment)
    {
        if (value is not JsonNumber number || !TryInteger(number, out var integer))
        {
            return false;
        }

        if (adjustment > 0 ? integer == long.MaxValue : integer == long.MinValue)
        {
            return false;
        }

        var candidate = integer + adjustment;
        if (bound == null || (adjustment > 0 ? candidate > bound : candidate < bound))
        {
            bound = candidate;
        }
        return true;
    }

    private static bool TryInteger(JsonNumber number, out long value)
    {
        value = 0;
        return number.Text.IndexOfAny(['.', 'e', 'E']) < 0 &&
            long.TryParse(number.Text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }
}
