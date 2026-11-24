using ProcessYard.Core;

namespace ProcessYard.Automation;

internal static class AutomationCatalogIds
{
    internal static (string? Id, string? Error) Resolve(Catalog catalog, string? id, string? kind = null)
    {
        if (id is null || !string.Equals(id, CatalogIds.Local(id), StringComparison.Ordinal))
        {
            return (id, null);
        }

        var candidates = kind == AutomationItemKinds.Group
            ? catalog.Groups.Select(static group => group.Id)
            : catalog.Applications.Where(entry => kind is null ||
                                                  (entry.TargetId is null
                                                      ? AutomationItemKinds.Application
                                                      : AutomationItemKinds.Link) == kind
                )
                .Select(static entry => entry.Id);
        var matches = candidates.Where(candidate => StringComparer.OrdinalIgnoreCase.Equals(CatalogIds.Local(candidate), id))
            .ToArray();
        return matches.Length > 1
            ? (null, $"ID '{id}' is ambiguous. Use one of these IDs: {string.Join(", ", matches)}.")
            : (matches.FirstOrDefault() ?? id, null);
    }
}