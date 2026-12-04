using System.Text.Json;
using System.Text.Json.Serialization;

namespace ProcessYard.App.Settings;

internal static class OverviewViewModes
{
    internal const string Tiles = "Tiles";
    internal const string Grid = "Grid";

    internal sealed class JsonConverter : JsonConverter<string>
    {
        public override bool HandleNull => true;

        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                return reader.GetString() is Grid ? Grid : Tiles;
            }

            reader.Skip();
            return Tiles;
        }

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
            => writer.WriteStringValue(value);
    }
}