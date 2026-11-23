namespace ProcessYard.Core;

public sealed record CatalogDocumentEdit(string? OwnerId, Func<Catalog, Catalog> Apply);
