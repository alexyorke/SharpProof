namespace SharpProof.Analyzer;

// The constraints one OpenAPI schema declares. Minimum and Maximum are null when the schema
// sets no bound. Unknown marks a schema this reader cannot read exactly, such as a $ref, a
// composed schema, a non-integer bound, or a boolean exclusive flag.
internal sealed record OpenApiSchema(long? Minimum, long? Maximum, bool Nullable, bool Unknown);

// One operation of one named document: the schemas of its parameters, the properties of its
// JSON request body, and the properties of the elements of a request body that is an array.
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

// Where a declared schema comes from: a parameter, the request body, or an element of a request
// body that is an array.
internal enum DeclarationLocation
{
    Parameter,
    RequestBody,
    RequestBodyElement
}

// FastEndpoints binds parameters and body properties on the same request object.
// For other handlers the two namespaces are separate.
internal enum DeclarationScope
{
    Members,
    Parameters,
    Body,
    Elements
}

// A schema together with the name of the document that declares it and where it is declared.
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

// The schemas of every OpenAPI 3 document in the build, keyed by HTTP verb and route. A route
// two documents both declare keeps both, since a versioned API serves the same handler under
// each version's document, and each declaration is compared.
internal sealed class OpenApiDocument
{
    private readonly ImmutableDictionary<string, ImmutableArray<OpenApiOperationSource>> _operations;

    internal OpenApiDocument(ImmutableDictionary<string, ImmutableArray<OpenApiOperationSource>> operations, int documentCount)
    {
        _operations = RepositoryParameterGuard.NotNull(operations, nameof(operations));
        DocumentCount = documentCount;
    }

    internal int DocumentCount { get; }

    // The declarations a handler's members are compared with, for the operation and parameter name.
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
        // ASP.NET Core matches routes case-insensitively, and [controller] keeps the case
        // the controller is declared with, so a path that differs only by case is the same
        // endpoint.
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

// Reads every OpenAPI 3 document among the build's additional files, in path order. A JSON file
// whose root declares an openapi 3.x version is a document; one that does not parse, or is not
// an OpenAPI 3 document, is skipped, so nothing is compared with it.
internal static class OpenApiDocumentReader
{
    private static readonly ImmutableArray<string> Verbs =
        ["get", "put", "post", "delete", "options", "head", "patch", "trace"];

    private const string SchemaReferencePrefix = "#/components/schemas/";

    // How deep a schema's allOf composition is followed. Deeper composition is not read.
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

                var inherited = Parameters(item);
                foreach (var verb in Verbs)
                {
                    if (item.TryGetValue(verb, out var operation) && operation is Dictionary<string, object?> body)
                    {
                        var key = OpenApiDocument.Key(verb, HttpEntryCatalog.NormalizeRoute(path));
                        var source = new OpenApiOperationSource(
                            name,
                            inherited.SetItems(Parameters(body)),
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

    private static ImmutableDictionary<(string Name, string Source), OpenApiSchema> Parameters(Dictionary<string, object?> operation)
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
                ? ReadSchema(schema)
                : new OpenApiSchema(null, null, false, true);
        }

        return parameters.ToImmutable();
    }

    // The properties of an operation's JSON request body. A body schema, or a schema it composes
    // with allOf, that cannot be read here declares nothing more.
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

    // The properties of the elements of a request body that is an array of objects.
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

    // Adds the properties an object schema declares, and those of the schemas it composes with
    // allOf. A property two composed schemas both declare is constrained by both, so it is
    // recorded as unknown rather than as either one.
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
                AddProperty(properties, property.Key, ReadSchema(property.Value));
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

    // A local component reference is followed once. Anything else, including a reference to a
    // reference, is left unread.
    private static Dictionary<string, object?>? Resolve(object? schema, Dictionary<string, object?>? schemas)
    {
        if (schema is not Dictionary<string, object?> direct)
        {
            return null;
        }

        if (!direct.TryGetValue("$ref", out var reference))
        {
            return direct;
        }

        return reference is string referenceText &&
            referenceText.StartsWith(SchemaReferencePrefix, StringComparison.Ordinal) &&
            schemas is not null &&
            schemas.TryGetValue(referenceText.Substring(SchemaReferencePrefix.Length), out var target) &&
            target is Dictionary<string, object?> resolved &&
            !resolved.ContainsKey("$ref")
                ? resolved
                : null;
    }

    private static OpenApiSchema ReadSchema(object? value)
    {
        // A reference, or a schema composed with allOf, anyOf, oneOf, or not, is not read
        // exactly here, so it is unknown rather than unbounded.
        if (value is not Dictionary<string, object?> schema ||
            schema.ContainsKey("$ref") ||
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

        // OpenAPI 3.1 gives an exclusive bound as a number. In 3.0 a boolean
        // modifies the sibling bound: false changes nothing, and true is not modeled.
        if (schema.TryGetValue("exclusiveMinimum", out var exclusiveMinimum) && !IsFalse(exclusiveMinimum))
        {
            unknown |= !TryExclusive(exclusiveMinimum, ref minimum, 1);
        }

        if (schema.TryGetValue("exclusiveMaximum", out var exclusiveMaximum) && !IsFalse(exclusiveMaximum))
        {
            unknown |= !TryExclusive(exclusiveMaximum, ref maximum, -1);
        }

        // Only compare a finite schema when its allowed integers form one
        // exact interval. Its extrema alone cannot describe gaps in the set.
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
        // A finite schema may exclude null even when the type permits it.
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

        // An exclusive bound at the edge of long has no adjacent integer to admit.
        if (adjustment > 0 ? integer == long.MaxValue : integer == long.MinValue)
        {
            return false;
        }

        // In 3.1 both constraints apply when an inclusive bound is also present.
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
