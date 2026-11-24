using System.Collections.Immutable;
using ProcessYard.Core.Validation;

namespace ProcessYard.Core;

public sealed record LinkedGroupFile(
    Guid RegistrationId,
    string Path,
    string? Namespace,
    string? RootId,
    bool Permanent,
    string? Error);

internal sealed record LinkedCatalog(
    CatalogDocumentStore Store,
    string ReferencePath,
    bool Permanent,
    CatalogDocument? Document,
    Catalog? Projection,
    (long Length, DateTime WriteTime)? Stamp,
    string? Error)
{
    internal Guid RegistrationId { get; init; } = Guid.NewGuid();

    internal LinkedGroupFile Status => new(
        this.RegistrationId,
        this.Store.Path,
        this.Document?.Namespace,
        this.Projection?.Groups.Single(static group => group.GroupBehavior?.GroupId is null).Id,
        this.Permanent,
        this.Error
    );

    internal static Catalog Project(CatalogDocument document)
    {
        if (!document.GroupReferences.IsDefault)
        {
            throw new InvalidDataException("A group file cannot contain group references.");
        }

        var ns = document.Namespace;
        if (ns is not null && !CatalogValidation.IsValidId(ns))
        {
            throw new InvalidDataException("The namespace must be a valid ID when specified.");
        }

        var catalog = document.Definitions;
        CatalogValidation.Validate(catalog, allowSourcePaths: true);
        if (catalog.Groups.Count(static group => group.GroupBehavior?.GroupId is null) != 1 ||
            catalog.Applications.Any(static entry => entry.GroupBehavior?.GroupId is null))
        {
            throw new InvalidDataException("A group file must contain one root group with all applications beneath it.");
        }

        return ns is null ? catalog : Map(catalog, id => $"{ns}:{id}");
    }

    internal static Catalog Map(Catalog catalog, Func<string, string> map)
    {
        return new(
            catalog.Groups.Select(group => CatalogGroupIdentity.Preserve(
                        group,
                        group with { Id = map(group.Id), GroupBehavior = PlacementOf(group.GroupBehavior) }
                    )
                )
                .ToImmutableArray(),
            catalog.Applications.Select(entry => CatalogEntryIdentity.Preserve(
                        entry,
                        entry with
                        {
                            Id = map(entry.Id),
                            TargetId = entry.TargetId is { } target ? map(target) : null,
                            GroupBehavior = PlacementOf(entry.GroupBehavior)
                        }
                    )
                )
                .ToImmutableArray()
        );

        Placement? PlacementOf(Placement? placement) => placement?.GroupId is { } parent
            ? placement with { GroupId = map(parent) }
            : placement;
    }
}