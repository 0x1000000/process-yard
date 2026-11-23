namespace ProcessYard.Core;

public static class CatalogIds
{
    private const char Separator = ':';

    public static string Local(string id) => id[(id.IndexOf(Separator) + 1)..];

    public static string Qualify(string? ns, string id) => string.IsNullOrWhiteSpace(ns) ? id : $"{ns}{Separator}{id}";
}
