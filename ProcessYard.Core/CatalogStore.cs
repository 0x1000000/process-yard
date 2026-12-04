using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ProcessYard.Core.Validation;

namespace ProcessYard.Core;

public sealed class CatalogStore
{
    public const string ConfigDirectoryVariable = "PROCESS_YARD_CONFIG_DIR";
    public const string ConfigDirectoryToken = "%" + ConfigDirectoryVariable + "%";

    public static async Task<CatalogStore> OpenAsync(
        string path,
        CancellationToken cancellationToken = default,
        ILoggerFactory? logging = null)
    {
        var logger = logging?.CreateLogger<CatalogStore>();
        var source = new CatalogDocumentStore(Path.GetFullPath(path), logger);
        CatalogDocument document;
        try
        {
            document = await source.ReadAsync(cancellationToken);
        }
        catch (FileNotFoundException)
        {
            logger?.LogDebug("No catalog file found, starting with an empty catalog");
            document = new([], []);
        }
        catch (DirectoryNotFoundException)
        {
            logger?.LogDebug("No catalog directory found, starting with an empty catalog");
            document = new([], []);
        }

        CatalogValidation.Validate(document.Definitions);
        var store = new CatalogStore(source, document, logger);
        foreach (var reference in document.GroupReferences.IsDefault ? [] : document.GroupReferences)
        {
            var referencePath = reference?.Path ?? "";
            var linked = new CatalogDocumentStore(referencePath, logger);
            try
            {
                linked = new(store.ResolvePath(referencePath), logger);
                store._links = store._links.Add(await store.LoadAsync(linked, referencePath, true, null, cancellationToken));
            }
            catch (Exception error) when (IsSourceFailure(error) || error is ArgumentException or NotSupportedException)
            {
                logger?.LogWarning(
                    "Linked catalog could not load ({ErrorType}, {ErrorCode})",
                    error.GetType().Name,
                    error.HResult
                );
                store._links = store._links.Add(
                    new(
                        linked,
                        referencePath,
                        true,
                        null,
                        null,
                        null,
                        error.Message
                    )
                );
            }
        }

        store.Publish();
        logger?.LogInformation(
            "Catalog loaded with {ApplicationCount} applications and {GroupCount} groups",
            store.Current.Applications.Length,
            store.Current.Groups.Length
        );
        return store;
    }

    private readonly CatalogDocumentStore _source;
    private readonly ILogger<CatalogStore>? _logger;
    private readonly SemaphoreSlim _writer = new(1);
    private CatalogDocument _document;
    private ImmutableArray<LinkedCatalog> _links = [];
    private Snapshot _snapshot;

    private CatalogStore(CatalogDocumentStore source, CatalogDocument document, ILogger<CatalogStore>? logger)
    {
        this._source = source;
        this._logger = logger;
        this._document = document;
        this._snapshot = new(document.Definitions, document.Definitions, [], []);
    }

    internal event Action? Committed;

    public Catalog Current => Volatile.Read(ref this._snapshot).Catalog;

    public ImmutableArray<LinkedGroupFile> GroupFiles => Volatile.Read(ref this._snapshot).Links;

    internal string? ResolveSourcePath(string id, string? path)
        => path is not null && this.GetGroupFile(id) is { } source
            ? path.Replace(ConfigDirectoryToken, Path.GetDirectoryName(source.Path)!, StringComparison.OrdinalIgnoreCase)
            : path;

    internal Preparation ResolvePreparation(string id, Preparation step)
        => this.GetGroupFile(id) is { } source
            ? step with
            {
                WorkingDirectory = this.ResolveSourcePath(id, step.WorkingDirectory),
                Environment = WithSourceEnvironment(step.Environment, source)
            }
            : step;

    internal Launch ResolveLaunch(string id, Launch step)
        => this.GetGroupFile(id) is { } source
            ? step with
            {
                Executable = this.ResolveSourcePath(id, step.Executable),
                WorkingDirectory = this.ResolveSourcePath(id, step.WorkingDirectory),
                Environment = WithSourceEnvironment(step.Environment, source)
            }
            : step;

    public LinkedGroupFile? GetGroupFile(string? id)
        => FindLinkedSource(Volatile.Read(ref this._snapshot).Sources, id)?.Status;

    public Catalog GetDocumentCatalog(string? id)
    {
        var snapshot = Volatile.Read(ref this._snapshot);
        return FindLinkedSource(snapshot.Sources, id)?.Projection ?? snapshot.Primary;
    }

    public void CheckSource(string? id)
    {
        if (FindLinkedSource(Volatile.Read(ref this._snapshot).Sources, id) is { } link)
        {
            EnsureCurrent(link);
        }
    }

    public Task<Catalog> CommitAsync(
        string? ownerId,
        Func<Catalog, Catalog> edit,
        CancellationToken cancellationToken = default,
        Catalog? expectedSource = null)
        => this.CommitScopedAsync(ownerId, edit, cancellationToken, expectedSource);

    internal bool CanReorderGroupFile(string sourceId, string? destinationId, CatalogDropPosition position)
        => TryGetGroupFileMove(
            Volatile.Read(ref this._snapshot).Sources,
            sourceId,
            destinationId,
            position,
            out _,
            out _
        );

    internal async Task ReorderGroupFileAsync(
        string sourceId,
        string? destinationId,
        CatalogDropPosition position,
        CancellationToken cancellationToken = default)
    {
        await this._writer.WaitAsync(cancellationToken);
        try
        {
            if (!TryGetGroupFileMove(
                    this._links,
                    sourceId,
                    destinationId,
                    position,
                    out var source,
                    out var destination
                ) || source == destination)
            {
                return;
            }

            var links = this._links.RemoveAt(source).Insert(destination, this._links[source]);
            if (this._links[source].Permanent && !links.Where(static link => link.Permanent)
                    .SequenceEqual(this._links.Where(static link => link.Permanent)))
            {
                await this.SaveReferencesAsync(links, cancellationToken);
            }

            this._links = links;
            this.Publish();
        }
        finally
        {
            this._writer.Release();
        }

        this.Committed?.Invoke();
    }

    public async Task<ImmutableArray<CatalogSaveResult>> CommitBatchAsync(
        IReadOnlyList<CatalogDocumentEdit> edits,
        CancellationToken cancellationToken = default)
    {
        var results = ImmutableArray.CreateBuilder<CatalogSaveResult>(edits.Count);
        await this._writer.WaitAsync(cancellationToken);
        try
        {
            foreach (var edit in edits)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = this._source.Path;
                try
                {
                    var link = this.FindOwner(edit.OwnerId);
                    path = link?.Store.Path ?? path;
                    await this.SaveEditAsync(link, edit.Apply, cancellationToken);
                    results.Add(new(path, null));
                }
                catch (Exception error) when (IsSourceFailure(error) ||
                                              error is ArgumentException or InvalidOperationException or KeyNotFoundException)
                {
                    if (error is not (IOException or UnauthorizedAccessException))
                    {
                        this._logger?.LogWarning(
                            "Catalog batch edit rejected ({ErrorType}, {ErrorCode})",
                            error.GetType().Name,
                            error.HResult
                        );
                    }

                    results.Add(new(path, error.Message));
                }
            }
        }
        finally
        {
            if (results.Any(static result => result.Error is null))
            {
                this.Publish();
                this._writer.Release();
                this.Committed?.Invoke();
            }
            else
            {
                this._writer.Release();
            }
        }

        return results.ToImmutable();
    }

    public Task<Catalog> CopyEntryAsync(string entryId, string? destinationGroupId, CancellationToken cancellationToken = default)
    {
        return this.CommitScopedAsync(
            destinationGroupId,
            destination =>
            {
                var entry = this.Current.Applications.Single(entry => StringComparer.OrdinalIgnoreCase.Equals(entry.Id, entryId));
                if (entry.TargetId is { } target &&
                    !destination.Applications.Any(item => StringComparer.OrdinalIgnoreCase.Equals(item.Id, target)))
                {
                    throw new InvalidOperationException("The link target must be in the destination document.");
                }

                var original = entry with
                {
                    GroupBehavior = (entry.GroupBehavior ?? new()) with { GroupId = destinationGroupId }
                };
                var copy = CatalogEdits.CopyEntry(new([], [original]), original.Id).Applications[^1];
                if (this.GetGroupFile(destinationGroupId) is not null)
                {
                    copy = copy with
                    {
                        PreparationSteps
                        = copy.PreparationSteps.IsDefault
                            ? []
                            : copy.PreparationSteps.Select(static step
                                    => string.IsNullOrWhiteSpace(step.WorkingDirectory)
                                        ? step with { WorkingDirectory = ConfigDirectoryToken }
                                        : step
                                )
                                .ToImmutableArray(),
                        CleanupSteps
                        = copy.CleanupSteps.IsDefault
                            ? default
                            : copy.CleanupSteps.Select(static step
                                    => string.IsNullOrWhiteSpace(step.WorkingDirectory)
                                        ? step with { WorkingDirectory = ConfigDirectoryToken }
                                        : step
                                )
                                .ToImmutableArray(),
                        LaunchStep = copy.LaunchStep is { } launch && string.IsNullOrWhiteSpace(launch.WorkingDirectory)
                            ? launch with { WorkingDirectory = ConfigDirectoryToken }
                            : copy.LaunchStep
                    };
                }
                else if (this.GetGroupFile(entryId) is not null)
                {
                    copy = copy with
                    {
                        PreparationSteps
                        = copy.PreparationSteps.IsDefault
                            ? []
                            : copy.PreparationSteps.Select(step => step with
                                    {
                                        WorkingDirectory = this.ResolveSourcePath(entryId, step.WorkingDirectory)
                                    }
                                )
                                .ToImmutableArray(),
                        CleanupSteps
                        = copy.CleanupSteps.IsDefault
                            ? default
                            : copy.CleanupSteps.Select(step => step with
                                    {
                                        WorkingDirectory = this.ResolveSourcePath(entryId, step.WorkingDirectory)
                                    }
                                )
                                .ToImmutableArray(),
                        LaunchStep = copy.LaunchStep is { } launch
                            ? launch with
                            {
                                Executable = this.ResolveSourcePath(entryId, launch.Executable),
                                WorkingDirectory = this.ResolveSourcePath(entryId, launch.WorkingDirectory)
                            }
                            : null,
                        LogWatch = copy.LogWatch is { } watch
                            ? watch with { Folder = this.ResolveSourcePath(entryId, watch.Folder)! }
                            : null
                    };
                }

                return CatalogEdits.SaveEntry(destination, copy);
            },
            cancellationToken
        );
    }

    internal async Task ChangeGroupFileAsync(
        Guid registrationId,
        bool reload,
        Func<Catalog?, Func<Task>, Task> transition,
        CancellationToken cancellationToken,
        string? newNamespace = null,
        Group? updatedRoot = null,
        Catalog? expectedSource = null)
    {
        await this._writer.WaitAsync(cancellationToken);
        try
        {
            var existing = this._links.FirstOrDefault(link => link.RegistrationId == registrationId) ??
                           throw new KeyNotFoundException("The group file is not registered.");
            if (expectedSource is not null && !ReferenceEquals(expectedSource, existing.Projection))
            {
                throw new InvalidOperationException(
                    "This group was updated after the editor opened. Reopen the editor before saving."
                );
            }

            var changesNamespace = false;
            LinkedCatalog? replacement = reload
                ? (await this.LoadAsync(
                        new(this.ResolvePath(existing.ReferencePath), this._logger),
                        existing.ReferencePath,
                        existing.Permanent,
                        existing,
                        cancellationToken
                    )) with
                    {
                        RegistrationId = registrationId
                    }
                : null;
            if (newNamespace is not null)
            {
                EnsureCurrent(existing);
                var source = existing.Document ?? throw new InvalidOperationException("The group file is not loaded.");
                var ns = string.IsNullOrWhiteSpace(newNamespace) ? null : newNamespace;
                changesNamespace = !string.Equals(ns, source.Namespace, StringComparison.Ordinal);
                var edited = source.Definitions;
                if (updatedRoot is not null)
                {
                    var root = edited.Groups.Single(static group => group.GroupBehavior?.GroupId is null);
                    edited = CatalogEdits.SaveGroup(edited, updatedRoot with { Id = CatalogIds.Local(updatedRoot.Id) }, root.Id);
                }

                var document = source with
                {
                    Namespace = ns,
                    Groups = edited.Groups,
                    Applications = changesNamespace
                        ? edited.Applications.Select(static entry => entry with { }).ToImmutableArray()
                        : edited.Applications
                };
                var projection = LinkedCatalog.Project(document);
                this.ValidateLink(existing.Store, document, projection, existing);
                replacement = existing with { Document = document, Projection = projection };
            }

            if (newNamespace is not null && !changesNamespace)
            {
                await ApplyAsync();
            }
            else
            {
                await transition(existing.Projection, ApplyAsync);
            }

            async Task ApplyAsync()
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (replacement is not null)
                {
                    EnsureCurrent(replacement);
                    if (newNamespace is not null)
                    {
                        await existing.Store.SaveAsync(
                            replacement.Document!,
                            cancellationToken,
                            beforeReplace: () => EnsureCurrent(existing)
                        );
                        replacement = replacement with { Stamp = existing.Store.ReadStamp() };
                    }
                }

                if (replacement is null)
                {
                    await this.RemoveGroupFileAsync(existing, cancellationToken);
                }
                else
                {
                    this._links = this._links.Replace(existing, replacement);
                }

                this.Publish();
            }
        }
        finally
        {
            this._writer.Release();
        }

        this.Committed?.Invoke();
    }

    public async Task AddGroupFileAsync(string path, bool permanent, CancellationToken cancellationToken = default)
    {
        await this._writer.WaitAsync(cancellationToken);
        try
        {
            var source = new CatalogDocumentStore(this.ResolvePath(path), this._logger);
            var existing = this._links.FirstOrDefault(link => SamePath(link.Store.Path, source.Path));
            if (existing is not null && (!permanent || existing.Permanent))
            {
                throw new InvalidDataException("This group file is already registered.");
            }

            var linked = existing is null
                ? await this.LoadAsync(source, path, permanent, null, cancellationToken)
                : existing with { Permanent = true };
            var links = existing is null ? this._links.Add(linked) : this._links.Replace(existing, linked);
            if (permanent)
            {
                await this.SaveReferencesAsync(links, cancellationToken);
            }

            this._links = links;
            this.Publish();
        }
        finally
        {
            this._writer.Release();
        }

        this.Committed?.Invoke();
    }

    public async Task CreateGroupFileAsync(
        string path,
        string name,
        string? groupNamespace = null,
        CancellationToken cancellationToken = default)
    {
        var source = new CatalogDocumentStore(this.ResolvePath(path), this._logger);
        var group = new Group(Guid.NewGuid().ToString("N"), name, null, []);
        var document = new CatalogDocument([group], [], string.IsNullOrWhiteSpace(groupNamespace) ? null : groupNamespace);
        var projection = LinkedCatalog.Project(document);
        await this._writer.WaitAsync(cancellationToken);
        try
        {
            this.ValidateLink(source, document, projection, null);
            await source.SaveAsync(document, cancellationToken, overwrite: false);
            var linked = new LinkedCatalog(
                source,
                path,
                true,
                document,
                projection,
                source.ReadStamp(),
                null
            );
            var links = this._links.Add(linked);
            try
            {
                await this.SaveReferencesAsync(links, cancellationToken);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new IOException(
                    $"The group file was created at '{source.Path}', but its reference could not be saved.",
                    error
                );
            }

            this._links = links;
            this.Publish();
        }
        finally
        {
            this._writer.Release();
        }

        this.Committed?.Invoke();
    }

    public Task<Catalog> CommitAsync(Func<Catalog, Catalog> edit, CancellationToken cancellationToken = default)
        => this.CommitScopedAsync(null, edit, cancellationToken);

    public Task DeleteGroupAsync(string id, CancellationToken cancellationToken = default)
        => this.DeleteGroupAsync(id, static (_, publish) => publish(), cancellationToken);

    internal async Task DeleteGroupAsync(
        string id,
        Func<Catalog?, Func<Task>, Task> transition,
        CancellationToken cancellationToken)
    {
        await this._writer.WaitAsync(cancellationToken);
        try
        {
            var linked = this.FindOwner(id);
            var previous = linked?.Projection ?? this._document.Definitions;
            if (linked is not null && StringComparer.OrdinalIgnoreCase.Equals(
                    previous.Groups.Single(static group => group.GroupBehavior?.GroupId is null).Id,
                    id
                ))
            {
                await transition(
                    previous,
                    async () =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await this.RemoveGroupFileAsync(linked, cancellationToken);
                        this.Publish();
                    }
                );
            }
            else
            {
                if (linked is not null)
                {
                    EnsureCurrent(linked);
                }

                var edited = CatalogEdits.DeleteGroup(previous, id);
                var remaining = edited.Applications.Select(static entry => entry.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var removed = previous with
                {
                    Applications = previous.Applications.RemoveAll(entry => remaining.Contains(entry.Id))
                };
                await transition(
                    removed,
                    async () =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await this.SaveEditAsync(linked, _ => edited, cancellationToken);
                        this.Publish();
                    }
                );
            }
        }
        finally
        {
            this._writer.Release();
        }

        this.Committed?.Invoke();
    }

    private async Task<Catalog> CommitScopedAsync(
        string? ownerId,
        Func<Catalog, Catalog> edit,
        CancellationToken cancellationToken,
        Catalog? expectedSource = null)
    {
        Catalog snapshot;
        await this._writer.WaitAsync(cancellationToken);
        try
        {
            var link = this.FindOwner(ownerId);
            if (link is not null && expectedSource is not null && !ReferenceEquals(expectedSource, link.Projection))
            {
                throw new InvalidOperationException(
                    "This group was updated after the editor opened. Reopen the editor before saving."
                );
            }

            await this.SaveEditAsync(link, edit, cancellationToken);
            this.Publish();
            snapshot = this.Current;
        }
        finally
        {
            this._writer.Release();
        }

        this.Committed?.Invoke();
        return snapshot;
    }

    private LinkedCatalog? FindOwner(string? id)
    {
        var link = FindLinkedSource(this._links, id);
        if (link is null && id?.Contains(':') == true)
        {
            throw new KeyNotFoundException($"The linked definition '{id}' is not loaded.");
        }

        return link;
    }

    private async Task SaveEditAsync(LinkedCatalog? linked, Func<Catalog, Catalog> edit, CancellationToken cancellationToken)
    {
        var previous = linked?.Projection ?? this._document.Definitions;
        if (linked is null)
        {
            var candidate = edit(previous);
            CatalogValidation.Validate(candidate);
            ValidateDistinctDocuments(candidate, this._links, null);
            candidate = CatalogEntryIdentity.Preserve(previous, candidate);
            var primary = this._document with { Groups = candidate.Groups, Applications = candidate.Applications };
            await this._source.SaveAsync(primary, cancellationToken);
            this._document = primary;
            return;
        }

        EnsureCurrent(linked);
        var edited = CatalogEntryIdentity.Preserve(previous, edit(previous));
        var sourceDocument = linked.Document!;
        var prefix = sourceDocument.Namespace is { } ns ? ns + ":" : null;

        string LocalId(string id) => prefix is not null && id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? id[prefix.Length..]
            : id;

        var local = prefix is null ? edited : LinkedCatalog.Map(edited, LocalId);
        var document = sourceDocument with { Groups = local.Groups, Applications = local.Applications };
        var projection = LinkedCatalog.Project(document);
        this.ValidateLink(linked.Store, document, projection, linked);
        var previousRoot = previous.Groups.Single(static group => group.GroupBehavior?.GroupId is null);
        var root = projection.Groups.Single(static group => group.GroupBehavior?.GroupId is null);
        if (!ReferenceEquals(CatalogGroupIdentity.Get(previousRoot), CatalogGroupIdentity.Get(root)))
        {
            throw new InvalidOperationException("The linked root must remain in its source file.");
        }

        await linked.Store.SaveAsync(document, cancellationToken, beforeReplace: () => EnsureCurrent(linked));
        this._links = this._links.Replace(
            linked,
            linked with { Document = document, Projection = projection, Stamp = linked.Store.ReadStamp() }
        );
    }

    private async Task RemoveGroupFileAsync(LinkedCatalog linked, CancellationToken cancellationToken)
    {
        var links = this._links.Remove(linked);
        if (linked.Permanent)
        {
            await this.SaveReferencesAsync(links, cancellationToken);
        }

        this._links = links;
    }

    private async Task SaveReferencesAsync(ImmutableArray<LinkedCatalog> links, CancellationToken cancellationToken)
    {
        var document = this._document with
        {
            GroupReferences = links.Where(static link => link.Permanent)
                .Select(static link => new GroupFileReference(link.ReferencePath))
                .ToImmutableArray()
        };
        await this._source.SaveAsync(document, cancellationToken);
        this._document = document;
    }

    private async Task<LinkedCatalog> LoadAsync(
        CatalogDocumentStore source,
        string reference,
        bool permanent,
        LinkedCatalog? replacing,
        CancellationToken cancellationToken)
    {
        var stamp = source.ReadStamp();
        var document = await source.ReadAsync(cancellationToken);
        var projection = LinkedCatalog.Project(document);
        this.ValidateLink(source, document, projection, replacing);
        if (stamp != source.ReadStamp())
        {
            throw new IOException($"'{source.Path}' changed while it was being read.");
        }

        return new(
            source,
            reference,
            permanent,
            document,
            projection,
            stamp,
            null
        );
    }

    private void ValidateLink(CatalogDocumentStore source, CatalogDocument document, Catalog projection, LinkedCatalog? replacing)
    {
        if (SamePath(this._source.Path, source.Path) || this._links.Any(link
                => link != replacing && (replacing is null || link.Projection is not null) &&
                   SamePath(link.Store.Path, source.Path)
            ))
        {
            throw new InvalidDataException("This catalog path is already registered.");
        }

        if (document.Namespace is { } ns && this._links.Any(link
                => link != replacing && StringComparer.OrdinalIgnoreCase.Equals(link.Document?.Namespace, ns)
            ))
        {
            throw new InvalidDataException($"The namespace '{document.Namespace}' is already registered.");
        }

        ValidateDistinctDocuments(projection, this._links, replacing);
        ValidateDistinctDocuments(projection, this._document.Definitions);
    }

    private static void ValidateDistinctDocuments(
        Catalog candidate,
        ImmutableArray<LinkedCatalog> links,
        LinkedCatalog? replacing)
    {
        foreach (var link in links)
        {
            if (link != replacing && link.Projection is { } projection)
            {
                ValidateDistinctDocuments(candidate, projection);
            }
        }
    }

    private static void ValidateDistinctDocuments(Catalog candidate, Catalog other)
    {
        var collision = DefinitionIds(candidate)
            .Intersect(DefinitionIds(other), StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        if (collision is not null)
        {
            throw new InvalidDataException($"The ID '{collision}' is already registered.");
        }
    }

    private static LinkedCatalog? FindLinkedSource(ImmutableArray<LinkedCatalog> links, string? id)
        => id is null
            ? null
            : links.FirstOrDefault(link
                => link.Projection is { } projection && DefinitionIds(projection).Contains(id, StringComparer.OrdinalIgnoreCase)
            );

    private static bool TryGetGroupFileMove(
        ImmutableArray<LinkedCatalog> links,
        string sourceId,
        string? destinationId,
        CatalogDropPosition position,
        out int source,
        out int destination)
    {
        source = -1;
        destination = -1;
        if (position is not (CatalogDropPosition.Before or CatalogDropPosition.After) || destinationId is null ||
            StringComparer.OrdinalIgnoreCase.Equals(sourceId, destinationId))
        {
            return false;
        }

        for (var index = 0; index < links.Length; index++)
        {
            var root = links[index].Status.RootId;
            if (StringComparer.OrdinalIgnoreCase.Equals(root, sourceId))
            {
                source = index;
            }
            else if (StringComparer.OrdinalIgnoreCase.Equals(root, destinationId))
            {
                destination = index;
            }
        }

        if (source < 0 || destination < 0)
        {
            return false;
        }

        destination += (position == CatalogDropPosition.After ? 1 : 0) - (source < destination ? 1 : 0);
        return true;
    }

    private static IEnumerable<string> DefinitionIds(Catalog catalog)
        => catalog.Groups.Select(static group => group.Id).Concat(catalog.Applications.Select(static entry => entry.Id));

    private string ResolvePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Supply a group file path.", nameof(path));
        }

        return Path.GetFullPath(path, Path.GetDirectoryName(this._source.Path)!);
    }

    private void Publish()
    {
        var loaded = this._links.Where(static link => link.Projection is not null).ToArray();
        var catalog = new Catalog(
            this._document.Groups.AddRange(loaded.SelectMany(static link => link.Projection!.Groups)),
            this._document.Applications.AddRange(loaded.SelectMany(static link => link.Projection!.Applications))
        );
        Volatile.Write(
            ref this._snapshot,
            new(
                catalog,
                this._document.Definitions,
                this._links.Select(static link => link.Status).ToImmutableArray(),
                this._links
            )
        );
    }

    private static bool SamePath(string first, string second) => StringComparer.OrdinalIgnoreCase.Equals(first, second);

    private static ImmutableDictionary<string, string> WithSourceEnvironment(
        ImmutableDictionary<string, string>? environment,
        LinkedGroupFile source)
        => (environment ?? ImmutableDictionary<string, string>.Empty)
            .RemoveRange(
                environment?.Keys.Where(static key => StringComparer.OrdinalIgnoreCase.Equals(key, ConfigDirectoryVariable)) ?? []
            )
            .Add(ConfigDirectoryVariable, Path.GetDirectoryName(source.Path)!);

    private static void EnsureCurrent(LinkedCatalog linked)
    {
        if (linked.Stamp != linked.Store.ReadStamp())
        {
            throw new GroupFileChangedException(linked.RegistrationId, linked.Store.Path);
        }
    }

    private static bool IsSourceFailure(Exception error) => error is IOException or UnauthorizedAccessException or JsonException
        or CatalogValidationException or InvalidDataException;

    private sealed record Snapshot(
        Catalog Catalog,
        Catalog Primary,
        ImmutableArray<LinkedGroupFile> Links,
        ImmutableArray<LinkedCatalog> Sources);
}