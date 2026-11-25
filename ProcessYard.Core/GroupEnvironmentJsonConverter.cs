using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ProcessYard.Core;

internal sealed class GroupEnvironmentJsonConverter : JsonConverter<ImmutableDictionary<string, string>>
{
    public override ImmutableDictionary<string, string> Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Group environment must be an object.");
        }

        var environment = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String ||
                property.Value.GetString() is not { } variable ||
                !environment.TryAdd(property.Name, variable))
            {
                throw new JsonException("Supply each group environment variable once with a string value.");
            }
        }

        return environment.ToImmutable();
    }

    public override void Write(
        Utf8JsonWriter writer,
        ImmutableDictionary<string, string> value,
        JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (name, variable) in value)
        {
            writer.WriteString(name, variable);
        }

        writer.WriteEndObject();
    }
}
