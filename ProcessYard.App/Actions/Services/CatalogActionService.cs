using ProcessYard.App.Actions.Enums;
using ProcessYard.App.Actions.Models;
using ProcessYard.Core;
using ProcessYard.Core.Runtime;

namespace ProcessYard.App.Actions.Services;

internal sealed class CatalogActionService(RuntimeManager runtime)
{
    private const string DefaultLaunchStepId = "launch";

    private const string CreateApplicationLabel = "Create application";
    private const string CreateGroupLabel = "Create group";
    private const string AddLinkLabel = "Add link";
    private const string CreateGroupFileLabel = "Create group in file…";
    private const string LinkGroupFileLabel = "Link existing group file…";
    private const string CreateGroupFileHint = "Create a top-level group in its own JSON file and register it in this catalog.";

    private const string LinkGroupFileHint
        = "Add a group from an existing JSON file. Edits to the linked group save back to that file.";

    private const string ReloadGroupFileHint = "Stop this group's apps and load the latest definitions from disk.";
    private const string DeleteGroupLabel = "Delete group";

    public static IReadOnlyList<CatalogAction> GroupMenuActions(
        Group? group,
        CatalogStore? store,
        RuntimeManager? runtime,
        Func<CatalogActionSubject, CatalogActionId, Task> dispatch,
        Func<CatalogActionSubject, LifecycleAvailability>? read = null)
    {
        var subject = CatalogActionSubject.Folder(group?.Id);
        var actions = new List<CatalogAction>();
        if (runtime is not null)
        {
            actions.AddRange(
                DescribeLifecycle(
                    runtime,
                    subject,
                    "Start",
                    group?.Name ?? "All applications",
                    dispatch,
                    read
                )
            );
        }

        var groupName = group?.Name ?? "the catalog root";
        actions.Add(
            Action(
                CatalogActionId.CreateApplication,
                CreateApplicationLabel,
                $"Define a program or script to run from {groupName}. The entry is added when you save."
            )
        );
        actions.Add(
            Action(
                CatalogActionId.CreateGroup,
                CreateGroupLabel,
                group is null
                    ? "Add a top-level group to organize apps and links."
                    : $"Add a subgroup under {groupName} to organize apps and links."
            )
        );
        actions.Add(
            Action(
                CatalogActionId.AddLink,
                AddLinkLabel,
                $"Add a shortcut in {groupName} to an app defined in the same catalog file.",
                unavailable: ()
                    => store is not null && CatalogActionService.FindLinkTarget(store, subject.Id) is not null
                        ? null
                        : "Create an app in this catalog file first."
            )
        );

        if (group is null)
        {
            actions.Add(Action(CatalogActionId.CreateGroupFile, CreateGroupFileLabel, CreateGroupFileHint));
            actions.Add(Action(CatalogActionId.LinkGroupFile, LinkGroupFileLabel, LinkGroupFileHint));
        }
        else
        {
            actions.Add(
                Action(
                    CatalogActionId.Edit,
                    "Edit group",
                    $"Edit {group.Name}'s placement, shared environment variables, and preparation steps."
                )
            );
            if (store?.GetGroupFile(group.Id)?.RootId == group.Id)
            {
                actions.Add(Action(CatalogActionId.ReloadGroupFile, "Reload", ReloadGroupFileHint));
            }

            actions.Add(
                Action(
                    CatalogActionId.Delete,
                    DeleteGroupLabel,
                    $"Stop affected apps and remove {group.Name} and its contents from the catalog." +
                    (store?.GetGroupFile(group.Id)?.RootId == group.Id ? " The group file stays on disk." : "")
                )
            );
        }

        return CatalogActionService.Order(actions);

        CatalogAction Action(CatalogActionId id, string label, string? hint = null, Func<string?>? unavailable = null)
            => new(
                id,
                label,
                subject,
                dispatch,
                unavailable,
                hint
            );
    }

    private static IEnumerable<CatalogAction> DescribeLifecycle(
        RuntimeManager runtime,
        CatalogActionSubject subject,
        string startLabel,
        string name,
        Func<CatalogActionSubject, CatalogActionId, Task> dispatch,
        Func<CatalogActionSubject, LifecycleAvailability>? read)
    {
        var service = new CatalogActionService(runtime);
        Func<LifecycleAvailability> readAvailability = () => read?.Invoke(subject) ?? service.DescribeLifecycle(subject);
        foreach (var action in Describe(readAvailability(), startLabel))
        {
            var id = action.Id;
            yield return new(
                id,
                action.Label,
                subject,
                dispatch,
                Hint: LifecycleHint(action, subject.IsEntry, name),
                Lifecycle: action,
                ReadAvailability: readAvailability,
                LifecycleHint: state => LifecycleHint(state, subject.IsEntry, name)
            );
        }
    }

    public static IReadOnlyList<CatalogAction> EntryMenuActions(
        Entry entry,
        Entry target,
        CatalogStore? store,
        RuntimeManager? runtime,
        Func<CatalogActionSubject, CatalogActionId, Task> dispatch,
        string rootName,
        Func<CatalogActionSubject, LifecycleAvailability>? read = null)
    {
        var subject = CatalogActionSubject.Entry(entry.Id);
        var isLink = entry.TargetId is not null;
        var targetName = target.Name ?? CatalogIds.Local(target.Id);
        var actions = new List<CatalogAction>();
        if (runtime is not null)
        {
            actions.AddRange(
                DescribeLifecycle(
                    runtime,
                    subject,
                    target.RunApplication ? "Start" : "Run",
                    targetName,
                    dispatch,
                    read
                )
            );
            actions.Add(
                Action(
                    CatalogActionId.Edit,
                    isLink ? "Edit link" : "Edit application",
                    hint: isLink
                        ? $"Edit the shortcut to {targetName}. You can change its target or where it appears in the catalog."
                        : $"Edit how {targetName} starts and stops, which scripts it runs, and what output it watches."
                )
            );
        }

        if (!isLink)
        {
            actions.Add(
                Action(CatalogActionId.CreateLink, "Create link", hint: $"Add a shortcut to {targetName} in this group.")
            );
        }

        actions.Add(
            Action(
                CatalogActionId.Copy,
                isLink ? "Copy link" : "Copy application",
                hint: isLink
                    ? $"Create another shortcut to {targetName} in this group."
                    : $"Create a separate copy of {targetName} in this group."
            )
        );
        actions.Add(
            Action(
                CatalogActionId.MoveToGroup,
                "Move to group…",
                () => store is not null &&
                      CatalogDestinations.ForMove(store, entry, store.GetDocumentCatalog(entry.Id), rootName).Count > 0
                    ? null
                    : "There are no other groups in this catalog file.",
                $"Move {(isLink ? "this shortcut" : targetName)} to another group in this catalog file."
            )
        );
        actions.Add(Action(CatalogActionId.CopyToGroup, "Copy to group…", hint: "Create a separate copy in the selected group."));
        actions.Add(
            Action(
                CatalogActionId.Delete,
                isLink ? "Delete link" : "Delete application",
                () => runtime is not { } manager ? "The manager is unavailable." :
                    isLink || manager.Get(entry.Id)?.CanStart == true ? null : "Stop the application before deleting it.",
                isLink ? "Remove this shortcut while keeping the target app." : "Remove the app definition and all links to it."
            )
        );
        return CatalogActionService.Order(actions);

        CatalogAction Action(CatalogActionId id, string label, Func<string?>? unavailable = null, string? hint = null)
            => new(
                id,
                label,
                subject,
                dispatch,
                unavailable,
                hint
            );
    }

    public static IReadOnlyList<CatalogAction> Order(IReadOnlyList<CatalogAction> actions)
        => actions.OrderBy(static action => action.Group).ThenBy(static action => Position(action.Id)).ToArray();

    public static string LifecycleHint(LifecycleAction action, bool isEntry, string name)
    {
        if (isEntry)
        {
            return action.Id switch
            {
                CatalogActionId.Start when action.Label == "Run" => $"Run the scripts configured for {name}.",
                CatalogActionId.Start => $"Start {name}: run preparation, then launch the app.",
                CatalogActionId.Stop => $"Stop {name}'s current run or cancel its pending start.",
                CatalogActionId.Restart => $"Stop {name}, then run preparation and start it again.",
                CatalogActionId.CreateApplication or CatalogActionId.CreateGroup or CatalogActionId.AddLink
                    or CatalogActionId.CreateGroupFile or CatalogActionId.LinkGroupFile or CatalogActionId.ReloadGroupFile
                    or CatalogActionId.UnlinkGroupFile or CatalogActionId.Edit or CatalogActionId.CreateLink
                    or CatalogActionId.Copy or CatalogActionId.MoveToGroup or CatalogActionId.CopyToGroup
                    or CatalogActionId.Delete or CatalogActionId.OpenUrl => throw new ArgumentOutOfRangeException(nameof(action))
            };
        }

        return action.Id switch
        {
            CatalogActionId.Start => $"Start the {action.Count} eligible items in {name}.",
            CatalogActionId.Restart => $"Restart the {action.Count} active items eligible for restart in {name}.",
            CatalogActionId.Stop => $"Stop or cancel the {action.Count} active or pending runs in {name}.",
            CatalogActionId.CreateApplication or CatalogActionId.CreateGroup or CatalogActionId.AddLink
                or CatalogActionId.CreateGroupFile or CatalogActionId.LinkGroupFile or CatalogActionId.ReloadGroupFile
                or CatalogActionId.UnlinkGroupFile or CatalogActionId.Edit or CatalogActionId.CreateLink or CatalogActionId.Copy
                or CatalogActionId.MoveToGroup or CatalogActionId.CopyToGroup or CatalogActionId.Delete
                or CatalogActionId.OpenUrl => throw new ArgumentOutOfRangeException(nameof(action))
        };
    }

    private static int Position(CatalogActionId id)
        => id switch
        {
            CatalogActionId.Start or CatalogActionId.CreateApplication or CatalogActionId.CreateGroupFile
                or CatalogActionId.OpenUrl => 0,
            CatalogActionId.Restart or CatalogActionId.CreateGroup or CatalogActionId.LinkGroupFile or CatalogActionId.Edit => 1,
            CatalogActionId.Stop or CatalogActionId.AddLink or CatalogActionId.CreateLink => 2,
            CatalogActionId.ReloadGroupFile or CatalogActionId.Copy => 3,
            CatalogActionId.MoveToGroup or CatalogActionId.CopyToGroup or CatalogActionId.UnlinkGroupFile => 4,
            CatalogActionId.Delete => 5
        };

    public static Task CreateAsync(
        CatalogStore store,
        CatalogActionId action,
        string? groupId,
        Func<Group, Task> editGroup,
        Func<Entry, Task> editApplication,
        Func<Entry, Task> editLink)
    {
        if (groupId is not null && !store.Current.Groups.Any(group => StringComparer.OrdinalIgnoreCase.Equals(group.Id, groupId)))
        {
            return Task.CompletedTask;
        }

        var id = Guid.NewGuid().ToString("N");
        if (action == CatalogActionId.CreateGroup)
        {
            return editGroup(new(id, "", new(groupId), []));
        }

        if (action == CatalogActionId.AddLink)
        {
            var target = FindLinkTarget(store, groupId);
            return target is null ? Task.CompletedTask : editLink(new(id, null, target.Id, new(groupId), []));
        }

        if (action != CatalogActionId.CreateApplication)
        {
            throw new ArgumentOutOfRangeException(nameof(action));
        }

        var workingDirectory = store.GetGroupFile(groupId) is null ? null : CatalogStore.ConfigDirectoryToken;
        return editApplication(
            new(
                id,
                "",
                null,
                new(groupId),
                [],
                LaunchStep: new(DefaultLaunchStepId, "Launch", null, [], workingDirectory)
            )
        );
    }

    public static Entry? FindLinkTarget(CatalogStore store, string? groupId)
    {
        var path = store.GetGroupFile(groupId)?.Path;
        return store.Current.Applications.FirstOrDefault(entry
            => entry.TargetId is null && store.GetGroupFile(entry.Id)?.Path == path
        );
    }

    public static Task EditAsync(
        CatalogStore store,
        CatalogActionSubject subject,
        Func<Group, Task> editGroup,
        Func<Entry, Task> editApplication,
        Func<Entry, Task> editLink)
    {
        var catalog = store.Current;
        if (subject.Kind == CatalogActionSubjectKind.Group)
        {
            var group = catalog.Groups.FirstOrDefault(item => StringComparer.OrdinalIgnoreCase.Equals(item.Id, subject.Id));
            return group is null ? Task.CompletedTask : editGroup(group);
        }

        if (subject.Kind != CatalogActionSubjectKind.Entry)
        {
            return Task.CompletedTask;
        }

        var entry = catalog.Applications.FirstOrDefault(item => StringComparer.OrdinalIgnoreCase.Equals(item.Id, subject.Id));
        if (entry is null)
        {
            return Task.CompletedTask;
        }

        return entry.TargetId is null ? editApplication(entry) : editLink(entry);
    }

    public static Entry? CreateLinkDraft(CatalogStore store, string targetId, string? groupId)
    {
        var target = store.Current.Applications.FirstOrDefault(item => StringComparer.OrdinalIgnoreCase.Equals(item.Id, targetId)
        );
        if (target is null || target.TargetId is not null ||
            store.GetGroupFile(target.Id)?.Path != store.GetGroupFile(groupId)?.Path)
        {
            return null;
        }

        return new(Guid.NewGuid().ToString("N"), null, target.Id, new(groupId), []);
    }

    public static Uri? ResolveOpenUrl(Entry target)
        => Uri.TryCreate(target.Url, UriKind.Absolute, out var uri) &&
           (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && uri.Host.Length > 0
            ? uri
            : null;

    public async Task OpenUrlAsync(
        CatalogStore store,
        string occurrenceId,
        Func<Uri, Task<bool>> launch,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entries = store.Current.Applications;
        var occurrence = entries.FirstOrDefault(item => StringComparer.OrdinalIgnoreCase.Equals(item.Id, occurrenceId));
        if (occurrence is null || runtime.Get(occurrenceId)?.CanOpenUrl != true)
        {
            return;
        }

        var target = occurrence.TargetId is { } targetId
            ? entries.FirstOrDefault(item => StringComparer.OrdinalIgnoreCase.Equals(item.Id, targetId))
            : occurrence;
        if (target is not null && ResolveOpenUrl(target) is { } uri)
        {
            await launch(uri);
        }
    }

    public static GridActionPlacement GridPlacementFor(CatalogActionId id)
    {
        if (!Enum.IsDefined(id))
        {
            throw new ArgumentOutOfRangeException(nameof(id));
        }

        return id switch
        {
            CatalogActionId.Start or CatalogActionId.Restart or CatalogActionId.Stop or CatalogActionId.CreateApplication
                or CatalogActionId.CreateGroupFile or CatalogActionId.LinkGroupFile or CatalogActionId.Edit
                or CatalogActionId.Delete or CatalogActionId.UnlinkGroupFile => GridActionPlacement.Inline,
            CatalogActionId.CreateGroup or CatalogActionId.AddLink or CatalogActionId.ReloadGroupFile
                or CatalogActionId.CreateLink or CatalogActionId.Copy
                or CatalogActionId.MoveToGroup => GridActionPlacement.Overflow,
            CatalogActionId.OpenUrl => GridActionPlacement.AfterName,
            CatalogActionId.CopyToGroup => GridActionPlacement.Hidden
        };
    }

    public static bool IsVisibleInMenu(CatalogActionId id, bool isGridOverflow)
    {
        if (isGridOverflow)
        {
            return GridPlacementFor(id) == GridActionPlacement.Overflow;
        }

        if (!Enum.IsDefined(id))
        {
            throw new ArgumentOutOfRangeException(nameof(id));
        }

        return id switch
        {
            CatalogActionId.CreateApplication or CatalogActionId.MoveToGroup => false,
            CatalogActionId.Start or CatalogActionId.Restart or CatalogActionId.Stop or CatalogActionId.CreateGroup
                or CatalogActionId.AddLink or CatalogActionId.CreateGroupFile or CatalogActionId.LinkGroupFile
                or CatalogActionId.Edit or CatalogActionId.ReloadGroupFile or CatalogActionId.UnlinkGroupFile
                or CatalogActionId.Delete or CatalogActionId.CreateLink or CatalogActionId.Copy or CatalogActionId.CopyToGroup
                or CatalogActionId.OpenUrl => true
        };
    }

    public static CatalogActionGroup GroupFor(CatalogActionId id)
    {
        if (!Enum.IsDefined(id))
        {
            throw new ArgumentOutOfRangeException(nameof(id));
        }

        return id switch
        {
            CatalogActionId.Start or CatalogActionId.Restart or CatalogActionId.Stop => CatalogActionGroup.Lifecycle,
            CatalogActionId.CreateApplication or CatalogActionId.CreateGroup or CatalogActionId.AddLink => CatalogActionGroup
                .Creation,
            CatalogActionId.CreateGroupFile or CatalogActionId.LinkGroupFile => CatalogActionGroup.GroupFiles,
            CatalogActionId.Edit or CatalogActionId.ReloadGroupFile or CatalogActionId.UnlinkGroupFile or CatalogActionId.Delete
                or CatalogActionId.CreateLink or CatalogActionId.Copy or CatalogActionId.MoveToGroup
                or CatalogActionId.CopyToGroup or CatalogActionId.OpenUrl => CatalogActionGroup.Management
        };
    }

    public IReadOnlyList<LifecycleAction> Describe(CatalogActionSubject subject, string startLabel)
        => Describe(this.DescribeLifecycle(subject), startLabel);

    public static IReadOnlyList<LifecycleAction> Describe(LifecycleAvailability counts, string startLabel)
    {
        return
        [
            new(CatalogActionId.Start, startLabel, counts.StartCount, LifecycleAppearance.Start),
            new(CatalogActionId.Restart, "Restart", counts.RestartCount, LifecycleAppearance.Restart),
            new(CatalogActionId.Stop, "Stop", counts.StopCount, LifecycleAppearance.Stop)
        ];
    }

    public LifecycleAvailability DescribeLifecycle(CatalogActionSubject subject)
        => subject.IsEntry
            ? LifecycleAvailability.ForEntry(runtime.Get(subject.Id!))
            : runtime.GetFolderActionAvailability(subject.Id);

    public static Task CopyEntryAsync(CatalogStore store, string entryId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entry = store.Current.Applications.FirstOrDefault(item => StringComparer.OrdinalIgnoreCase.Equals(item.Id, entryId));
        return entry is null
            ? Task.CompletedTask
            : store.CopyEntryAsync(entryId, entry.GroupBehavior?.GroupId, cancellationToken);
    }

    public async Task DeleteEntryAsync(
        CatalogStore store,
        string entryId,
        Func<string, Task<bool>> confirm,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entry = FindEntry();
        if (entry is null || !CanDelete(entry))
        {
            return;
        }

        var isLink = entry.TargetId is not null;
        var message = isLink
            ? $"Delete link {CatalogIds.Local(entry.Id)}? Its target is kept."
            : $"Delete {entry.Name}? Links to this application will also be removed.";
        if (!await confirm(message))
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (FindEntry() == entry && CanDelete(entry))
        {
            await runtime.DeleteEntryAsync(entryId, expectedLink: isLink, cancellationToken);
        }

        Entry? FindEntry()
            => store.Current.Applications.FirstOrDefault(item => StringComparer.OrdinalIgnoreCase.Equals(item.Id, entryId));

        bool CanDelete(Entry item) => item.TargetId is not null || runtime.Get(item.Id)?.CanStart == true;
    }

    public async Task DeleteGroupAsync(
        CatalogStore store,
        string groupId,
        Func<string, Task<bool>> confirm,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var group = FindGroup();
        if (group is null)
        {
            return;
        }

        var source = store.GetGroupFile(groupId);
        var message = source?.RootId == groupId
            ? $"Remove {group.Name} and all its contents from this catalog? Its apps will stop. The file will stay on disk.\n{source.Path}"
            : $"Delete {group.Name} and all its contents? Apps being deleted will stop.";
        if (await confirm(message) && FindGroup() == group && store.GetGroupFile(groupId) == source)
        {
            await runtime.DeleteGroupAsync(groupId, cancellationToken);
        }

        Group? FindGroup()
            => store.Current.Groups.FirstOrDefault(item => StringComparer.OrdinalIgnoreCase.Equals(item.Id, groupId));
    }

    public async Task ChangeGroupFileAsync(
        CatalogStore store,
        Guid registrationId,
        CatalogActionId action,
        Func<string, Task<bool>> confirm,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = FindSource();
        if (source is null || !await confirm(source.Path) || FindSource() != source)
        {
            return;
        }

        if (action == CatalogActionId.ReloadGroupFile)
        {
            await runtime.ReloadGroupFileAsync(registrationId, cancellationToken);
        }
        else if (action == CatalogActionId.UnlinkGroupFile)
        {
            await runtime.UnlinkGroupFileAsync(registrationId, cancellationToken);
        }
        else
        {
            throw new ArgumentOutOfRangeException(nameof(action));
        }

        LinkedGroupFile? FindSource() => store.GroupFiles.FirstOrDefault(item => item.RegistrationId == registrationId);
    }

    public static async Task ExecuteDestinationAsync(
        CatalogStore store,
        string entryId,
        CatalogActionId action,
        string rootLabel,
        Func<IReadOnlyList<(string? Id, string Label)>, Task<int?>> choose,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var move = action == CatalogActionId.MoveToGroup;
        if (!move && action != CatalogActionId.CopyToGroup)
        {
            throw new ArgumentOutOfRangeException(nameof(action));
        }

        var entry = FindEntry();
        if (entry is null)
        {
            return;
        }

        var document = store.GetDocumentCatalog(entryId);
        var destinations = GetDestinations(entry, document);
        if (destinations.Count == 0 || await choose(destinations) is not { } index)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var destinationId = destinations[index].Id;
        if (FindEntry() is not { } currentEntry || !GetDestinations(currentEntry, store.GetDocumentCatalog(entryId))
                .Any(destination => StringComparer.OrdinalIgnoreCase.Equals(destination.Id, destinationId)))
        {
            return;
        }

        if (move)
        {
            await store.CommitAsync(
                entryId,
                current => CatalogEdits.MoveRelative(current, false, entryId, destinationId, CatalogDropPosition.Into),
                cancellationToken,
                expectedSource: document
            );
        }
        else
        {
            await store.CopyEntryAsync(entryId, destinationId, cancellationToken);
        }

        Entry? FindEntry()
            => store.Current.Applications.FirstOrDefault(item => StringComparer.OrdinalIgnoreCase.Equals(item.Id, entryId));

        IReadOnlyList<(string? Id, string Label)> GetDestinations(Entry item, Catalog source)
            => move
                ? CatalogDestinations.ForMove(store, item, source, rootLabel)
                : CatalogDestinations.ForCopy(store, item, rootLabel);
    }

    public static Task ExecuteAsync(
        CatalogStore? store,
        RuntimeManager? runtime,
        CatalogActionSubject subject,
        CatalogActionId id,
        CatalogActionInteractions interactions,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entry = subject.IsEntry
            ? store?.Current.Applications.FirstOrDefault(item => StringComparer.OrdinalIgnoreCase.Equals(item.Id, subject.Id))
            : null;
        var group = subject.Kind == CatalogActionSubjectKind.Group
            ? store?.Current.Groups.FirstOrDefault(item => StringComparer.OrdinalIgnoreCase.Equals(item.Id, subject.Id))
            : null;

        return id switch
        {
            CatalogActionId.Start or CatalogActionId.Restart or CatalogActionId.Stop => runtime is not null
                ? new CatalogActionService(runtime).ExecuteLifecycleAsync(subject, id, cancellationToken)
                : Task.CompletedTask,
            CatalogActionId.CreateApplication or CatalogActionId.CreateGroup or CatalogActionId.AddLink => interactions.Create(
                id,
                subject.Id
            ),
            CatalogActionId.CreateGroupFile or CatalogActionId.LinkGroupFile => interactions.RegisterGroupFile(id),
            CatalogActionId.Edit => interactions.Edit(subject),
            CatalogActionId.ReloadGroupFile or CatalogActionId.UnlinkGroupFile => group is not null &&
                                                                                  store?.GetGroupFile(group.Id) is { } source &&
                                                                                  source.RootId == group.Id
                ? interactions.ChangeLinkedGroup(source, id)
                : Task.CompletedTask,
            CatalogActionId.Delete => entry is not null ? interactions.DeleteEntry(entry.Id) :
                group is not null ? interactions.DeleteGroup(group) : Task.CompletedTask,
            CatalogActionId.CreateLink => store is not null && entry is not null &&
                                          CatalogActionService.CreateLinkDraft(store, entry.Id, entry.GroupBehavior?.GroupId) is
                                              { } draft
                ? interactions.EditLink(draft)
                : Task.CompletedTask,
            CatalogActionId.Copy => store is not null && entry is not null
                ? interactions.ChangeCatalog(() => CopyEntryAsync(store, entry.Id, cancellationToken))
                : Task.CompletedTask,
            CatalogActionId.MoveToGroup or CatalogActionId.CopyToGroup => entry is null
                ? Task.CompletedTask
                : interactions.ChooseDestination(entry.Id, id),
            CatalogActionId.OpenUrl => interactions.OpenUrl(subject)
        };
    }

    public Task ExecuteLifecycleAsync(CatalogActionSubject subject, CatalogActionId action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(action))
        {
            throw new ArgumentOutOfRangeException(nameof(action));
        }

        if (this.ReadCount(subject, action) == 0)
        {
            return Task.CompletedTask;
        }

        return action switch
        {
            CatalogActionId.Start => subject.IsEntry ? runtime.StartAsync(subject.Id!) : runtime.StartFolderAsync(subject.Id),
            CatalogActionId.Restart => subject.IsEntry
                ? runtime.RestartAsync(subject.Id!)
                : runtime.RestartActiveAsync(subject.Id),
            CatalogActionId.Stop => subject.IsEntry ? runtime.StopAsync(subject.Id!) : runtime.StopFolderAsync(subject.Id),
            CatalogActionId.CreateApplication or CatalogActionId.CreateGroup or CatalogActionId.AddLink
                or CatalogActionId.CreateGroupFile or CatalogActionId.LinkGroupFile or CatalogActionId.Edit
                or CatalogActionId.UnlinkGroupFile or CatalogActionId.ReloadGroupFile or CatalogActionId.Delete
                or CatalogActionId.CreateLink or CatalogActionId.Copy or CatalogActionId.MoveToGroup
                or CatalogActionId.CopyToGroup or CatalogActionId.OpenUrl => throw new ArgumentOutOfRangeException(nameof(action))
        };
    }

    public int ReadCount(CatalogActionSubject subject, CatalogActionId action)
        => CountFor(this.DescribeLifecycle(subject), action);

    public static int CountFor(LifecycleAvailability availability, CatalogActionId action)
    {
        return action switch
        {
            CatalogActionId.Start => availability.StartCount,
            CatalogActionId.Restart => availability.RestartCount,
            CatalogActionId.Stop => availability.StopCount,
            CatalogActionId.CreateApplication or CatalogActionId.CreateGroup or CatalogActionId.AddLink
                or CatalogActionId.CreateGroupFile or CatalogActionId.LinkGroupFile or CatalogActionId.Edit
                or CatalogActionId.UnlinkGroupFile or CatalogActionId.ReloadGroupFile or CatalogActionId.Delete
                or CatalogActionId.CreateLink or CatalogActionId.Copy or CatalogActionId.MoveToGroup
                or CatalogActionId.CopyToGroup or CatalogActionId.OpenUrl => throw new ArgumentOutOfRangeException(nameof(action))
        };
    }
}