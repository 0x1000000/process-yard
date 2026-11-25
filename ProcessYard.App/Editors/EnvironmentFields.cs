using System.Collections.Immutable;

namespace ProcessYard.App.Editors;

internal static class EnvironmentFields
{
    internal const string InvalidOverride = "Enter each environment variable once as NAME=value.";

    internal static string Format(ImmutableDictionary<string, string>? variables) => variables is null
        ? ""
        : string.Join("\n", variables.Select(static pair => $"{pair.Key}={pair.Value}"));

    internal static bool TryRead(
        string? text,
        ImmutableDictionary<string, string>? original,
        out ImmutableDictionary<string, string>? variables)
    {
        var value = (text ?? "").Replace("\r\n", "\n", StringComparison.Ordinal);
        if (value == Format(original).Replace("\r\n", "\n", StringComparison.Ordinal))
        {
            variables = original;
            return true;
        }

        var parsed = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in value.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = line.IndexOf('=');
            var name = separator < 0 ? "" : line[..separator].Trim();
            if (name.Length == 0 || line.Contains('\0') || !parsed.TryAdd(name, line[(separator + 1)..]))
            {
                variables = null;
                return false;
            }
        }

        variables = parsed.Count == 0 ? null : parsed.ToImmutable();
        return true;
    }
}
