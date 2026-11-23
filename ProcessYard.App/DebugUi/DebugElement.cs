namespace ProcessYard.App.DebugUi;

internal sealed record DebugElement(
    string Id,
    string Kind,
    string? Label,
    bool Enabled,
    double? X,
    double? Y,
    double Width,
    double Height);