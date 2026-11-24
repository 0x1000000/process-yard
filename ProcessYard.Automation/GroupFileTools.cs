using System.Text.Json;
using ModelContextProtocol.Protocol;
using ProcessYard.Core;
using ProcessYard.Core.Validation;

namespace ProcessYard.Automation;

internal static class GroupFileTools
{
    private const string Add = "add_group_file";
    private const string PathParameter = "path";
    private const string ModeParameter = "mode";
    private const string Temporary = "temporary";
    private const string Permanent = "permanent";

    internal static Tool AddTool { get; } = new()
    {
        Name = Add,
        Description = "Register a group definition file for this session or persist its reference.",
        InputSchema = JsonSerializer.Deserialize(
            $$$"""{"type":"object","required":["{{{PathParameter}}}","{{{ModeParameter}}}"],"properties":{"{{{PathParameter}}}":{"type":"string"},"{{{ModeParameter}}}":{"enum":["{{{Temporary}}}","{{{Permanent}}}"]}},"additionalProperties":false}""",
            AutomationJson.Default.JsonElement
        )
    };

    internal static async ValueTask<CallToolResult> AddAsync(
        CatalogStore store,
        CallToolRequestParams call,
        CancellationToken cancellationToken)
    {
        if (call.Arguments is not { Count: 2 } args || !args.TryGetValue(PathParameter, out var pathValue) ||
            pathValue.ValueKind != JsonValueKind.String || pathValue.GetString() is not { } path ||
            !Path.IsPathFullyQualified(path) || !args.TryGetValue(ModeParameter, out var modeValue) ||
            modeValue.ValueKind != JsonValueKind.String || modeValue.GetString() is not (Temporary or Permanent))
        {
            return CatalogTools.Result("Supply an absolute path and mode temporary or permanent.", true);
        }

        try
        {
            await store.AddGroupFileAsync(path, modeValue.GetString() == Permanent, cancellationToken);
            return CatalogTools.Result("""{"accepted":true}""");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                                          or ArgumentException or CatalogValidationException or JsonException)
        {
            return CatalogTools.Result(error.Message, true);
        }
    }
}