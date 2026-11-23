using System.Text.Json.Serialization;

namespace ProcessYard.App.DebugUi;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DebugWindow[]))]
[JsonSerializable(typeof(DebugElement[]))]
[JsonSerializable(typeof(DebugAction))]
internal sealed partial class DebugUiJson : JsonSerializerContext;