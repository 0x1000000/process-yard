using System.Runtime.CompilerServices;

namespace ProcessYard.Core;

internal static class CatalogGroupIdentity
{
    private static readonly ConditionalWeakTable<Group, object> Keys = new();

    internal static object Get(Group group) => Keys.GetValue(group, static _ => new object());

    internal static Group Preserve(Group previous, Group replacement)
    {
        var copy = replacement with { };
        Keys.Add(copy, Get(previous));
        return copy;
    }
}