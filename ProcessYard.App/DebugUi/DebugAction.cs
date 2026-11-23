namespace ProcessYard.App.DebugUi;

internal sealed record DebugAction(
    string? Id,
    string? Operation,
    string? Text,
    int? Index,
    double? X,
    double? Y);