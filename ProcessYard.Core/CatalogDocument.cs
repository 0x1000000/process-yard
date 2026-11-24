using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace ProcessYard.Core;

internal sealed record CatalogDocument(
    ImmutableArray<Group> Groups,
    ImmutableArray<Entry> Applications,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Namespace = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    ImmutableArray<GroupFileReference> GroupReferences = default)
{
    [JsonIgnore] internal Catalog Definitions => new(this.Groups, this.Applications);
}

internal sealed record GroupFileReference(string Path);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    WriteIndented = true,
    RespectRequiredConstructorParameters = false
)]
[JsonSerializable(typeof(CatalogDocument))]
internal partial class CatalogDocumentJson : JsonSerializerContext;