using System.Text.Json.Serialization;

namespace ProcessYard.App.Settings;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    WriteIndented = true,
    RespectRequiredConstructorParameters = false
)]
[JsonSerializable(typeof(DesktopPreferences))]
internal partial class DesktopPreferencesJson : JsonSerializerContext;
