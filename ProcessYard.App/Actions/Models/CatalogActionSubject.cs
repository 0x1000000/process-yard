using ProcessYard.App.Actions.Enums;

namespace ProcessYard.App.Actions.Models;

internal readonly record struct CatalogActionSubject
{
    public static CatalogActionSubject Entry(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        return new(CatalogActionSubjectKind.Entry, id);
    }

    public static CatalogActionSubject Folder(string? id)
        => id is null ? default : new(CatalogActionSubjectKind.Group, id);

    private CatalogActionSubject(CatalogActionSubjectKind kind, string id)
    {
        this.Kind = kind;
        this.Id = id;
    }

    public CatalogActionSubjectKind Kind { get; }

    public string? Id { get; }

    public bool IsEntry => this.Kind == CatalogActionSubjectKind.Entry;
}