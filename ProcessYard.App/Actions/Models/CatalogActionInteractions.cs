using ProcessYard.App.Actions.Enums;
using ProcessYard.Core;

namespace ProcessYard.App.Actions.Models;

internal sealed record CatalogActionInteractions(
    Func<CatalogActionId, string?, Task> Create,
    Func<CatalogActionId, Task> RegisterGroupFile,
    Func<CatalogActionSubject, Task> Edit,
    Func<LinkedGroupFile, CatalogActionId, Task> ChangeLinkedGroup,
    Func<string, Task> DeleteEntry,
    Func<Group, Task> DeleteGroup,
    Func<Entry, Task> EditLink,
    Func<Func<Task>, Task> ChangeCatalog,
    Func<string, CatalogActionId, Task> ChooseDestination,
    Func<CatalogActionSubject, Task> OpenUrl);