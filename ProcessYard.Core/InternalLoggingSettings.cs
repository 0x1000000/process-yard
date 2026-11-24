using Microsoft.Extensions.Logging;

namespace ProcessYard.Core;

public sealed record InternalLoggingSettings(
    bool Enabled = false,
    LogLevel MinimumLevel = LogLevel.Information,
    int MaxFileSizeMiB = InternalLoggingSettings.DefaultMaxFileSizeMiB,
    int RetainedFileCount = InternalLoggingSettings.DefaultRetainedFileCount)
{
    public const int DefaultMaxFileSizeMiB = 10;
    public const int DefaultRetainedFileCount = 5;
}