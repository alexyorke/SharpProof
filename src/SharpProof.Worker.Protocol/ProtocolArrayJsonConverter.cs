using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace SharpProof.Worker.Protocol;

// The wire schema distinguishes an explicitly null array from an empty array
// while JsonRequired on each protocol property rejects omitted arrays.
internal sealed class ProtocolArrayJsonConverter : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert)
    {
        typeToConvert = RepositoryParameterGuard.NotNull(typeToConvert, nameof(typeToConvert));
        return typeToConvert.IsGenericType &&
            typeToConvert.GetGenericTypeDefinition() == typeof(ImmutableArray<>);
    }

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
    {
        typeToConvert = RepositoryParameterGuard.NotNull(typeToConvert, nameof(typeToConvert));
        options = RepositoryParameterGuard.NotNull(options, nameof(options));
        var elementType = typeToConvert.GetGenericArguments()[0];
        if (elementType == typeof(int))
        {
            return Int32ArrayConverter.Instance;
        }
        return (JsonConverter)Activator.CreateInstance(
            typeof(ArrayConverter<>).MakeGenericType(elementType))!;
    }

    private sealed class Int32ArrayConverter : JsonConverter<ImmutableArray<int>>
    {
        internal static Int32ArrayConverter Instance { get; } = new();

        public override bool HandleNull => true;

        public override ImmutableArray<int> Read(
            ref Utf8JsonReader reader /* SPINT001: all values valid - JSON token validity is checked before reading */,
            Type typeToConvert, JsonSerializerOptions options)
        {
            typeToConvert = RepositoryParameterGuard.NotNull(typeToConvert, nameof(typeToConvert));
            options = RepositoryParameterGuard.NotNull(options, nameof(options));
            if (reader.TokenType == JsonTokenType.Null)
            { return default; }
            if (reader.TokenType != JsonTokenType.StartArray)
            { throw new JsonException(); }
            var items = ImmutableArray.CreateBuilder<int>();
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray)
                { return items.ToImmutable(); }
                items.Add(reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var item)
                    ? item : throw new JsonException());
            }
            throw new JsonException();
        }

        public override void Write(
            Utf8JsonWriter writer,
            ImmutableArray<int> value /* SPINT001: all values valid - default is the wire null sentinel */,
            JsonSerializerOptions options)
        {
            writer = RepositoryParameterGuard.NotNull(writer, nameof(writer));
            options = RepositoryParameterGuard.NotNull(options, nameof(options));
            if (value.IsDefault)
            { writer.WriteNullValue(); return; }
            writer.WriteStartArray();
            foreach (var item in value)
            { writer.WriteNumberValue(item); }
            writer.WriteEndArray();
        }
    }

    private sealed class ArrayConverter<T> : JsonConverter<ImmutableArray<T>>
    {
        private JsonTypeInfo<T>? _elementTypeInfo;

        public ArrayConverter() { }

        public override bool HandleNull => true;

        public override ImmutableArray<T> Read(
            ref Utf8JsonReader reader /* SPINT001: all values valid - JSON token validity is checked before reading */,
            Type typeToConvert, JsonSerializerOptions options)
        {
            typeToConvert = RepositoryParameterGuard.NotNull(typeToConvert, nameof(typeToConvert));
            options = RepositoryParameterGuard.NotNull(options, nameof(options));
            if (reader.TokenType == JsonTokenType.Null)
            { return default; }
            if (reader.TokenType != JsonTokenType.StartArray)
            { throw new JsonException(); }
            var items = ImmutableArray.CreateBuilder<T>();
            JsonTypeInfo<T>? typeInfo = _elementTypeInfo;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray)
                { return items.ToImmutable(); }
                typeInfo ??= _elementTypeInfo = (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));
                items.Add(JsonSerializer.Deserialize(ref reader, typeInfo)!);
            }
            throw new JsonException();
        }

        public override void Write(
            Utf8JsonWriter writer,
            ImmutableArray<T> value /* SPINT001: all values valid - default is the wire null sentinel */,
            JsonSerializerOptions options)
        {
            writer = RepositoryParameterGuard.NotNull(writer, nameof(writer));
            options = RepositoryParameterGuard.NotNull(options, nameof(options));
            if (value.IsDefault)
            { writer.WriteNullValue(); return; }
            writer.WriteStartArray();
            if (!value.IsEmpty)
            {
                var typeInfo = _elementTypeInfo ??= (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));
                foreach (var item in value)
                { JsonSerializer.Serialize(writer, item, typeInfo); }
            }
            writer.WriteEndArray();
        }
    }
}
