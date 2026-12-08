namespace ProcessYard.Core.Runtime;

internal static class BatchLaunch
{
    private const string CommandExtension = ".cmd";
    private const string BatchExtension = ".bat";

    internal const string InvalidArgument = "Batch arguments cannot contain quotes, NUL, or line breaks.";

    internal static bool IsBatchFile(string? executable)
        => Path.GetExtension(executable) is { } extension &&
           (extension.Equals(CommandExtension, StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(BatchExtension, StringComparison.OrdinalIgnoreCase));

    internal static bool IsValidArgument(string value) => value.AsSpan().IndexOfAny(['"', '\0', '\r', '\n']) < 0;
}
