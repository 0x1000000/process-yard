using ProcessYard.App.Actions.Enums;
using ProcessYard.App.Actions.Services;
using ProcessYard.Core.Runtime;

namespace ProcessYard.App.Actions.Models;

internal sealed record CatalogAction(
    CatalogActionId Id,
    string Label,
    CatalogActionSubject Subject,
    Func<CatalogActionSubject, CatalogActionId, Task> Dispatch,
    Func<string?>? Unavailable = null,
    string? Hint = null,
    LifecycleAction? Lifecycle = null,
    Func<LifecycleAvailability>? ReadAvailability = null,
    Func<LifecycleAction, string>? LifecycleHint = null)
{
    public CatalogActionGroup Group => CatalogActionService.GroupFor(this.Id);

    public bool Danger => this.Id == CatalogActionId.Delete;

    public Task Execute() => this.Dispatch(this.Subject, this.Id);
}