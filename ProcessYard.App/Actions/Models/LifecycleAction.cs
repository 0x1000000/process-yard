using ProcessYard.App.Actions.Enums;

namespace ProcessYard.App.Actions.Models;

internal readonly record struct LifecycleAction(CatalogActionId Id, string Label, int Count, LifecycleAppearance Appearance)
{
    public string CountLabel => FormattableString.Invariant($"{this.Label} ({this.Count})");
}