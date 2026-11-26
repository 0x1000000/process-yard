using System.Net;
using Microsoft.Extensions.Logging;

namespace ProcessYard.Core.Preferences;

public static class ManagerSettingsValidation
{
    public static bool TryGetBinding(string text, out IPAddress? address, out int port)
    {
        address = null;
        port = 0;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var binding) || binding.Scheme != Uri.UriSchemeHttp ||
            !IPAddress.TryParse(binding.IdnHost.Trim('[', ']'), out var ip) || !IPAddress.IsLoopback(ip) ||
            binding.Port is < 1 or > 65535 || binding.AbsolutePath != "/" || binding.UserInfo.Length != 0 ||
            binding.Query.Length != 0 || binding.Fragment.Length != 0)
        {
            return false;
        }

        address = ip;
        port = binding.Port;
        return true;
    }

    public static bool IsValidToken(string? token) => token is { Length: >= 24 } &&
                                                      token.All(static character => character is >= '!' and <= '~') &&
                                                      !token.Contains("change-me", StringComparison.OrdinalIgnoreCase) &&
                                                      !token.Contains("placeholder", StringComparison.OrdinalIgnoreCase);

    public static string? Validate(ManagerSettings settings)
    {
        if (!TryGetBinding(settings.Binding, out _, out _))
        {
            return "Enter an HTTP binding on a numeric loopback address, including its port.";
        }

        if (!IsValidToken(settings.Token))
        {
            return "Enter a bearer token of at least 24 printable ASCII characters, without spaces or placeholders.";
        }

        if (settings.DefinitionPath is { } path && (!Path.IsPathFullyQualified(path) || !string.Equals(
                Path.GetExtension(path),
                ".json",
                StringComparison.OrdinalIgnoreCase
            )))
        {
            return "Choose an absolute path to a JSON definition file.";
        }

        if (settings.RetainedLines <= 0 || settings.RetainedCharacters <= 0)
        {
            return "Console line and character retention must both be positive.";
        }

        if (!PreparationLockTimeout.IsValid(settings.PreparationLockTimeoutTenths))
        {
            return PreparationLockTimeout.ValidationMessage;
        }

        return settings.InternalLogging is { } logging ? ValidateLogging(logging) : null;
    }

    public static string? ValidateLogging(InternalLoggingSettings logging)
    {
        if (logging.MinimumLevel is < LogLevel.Trace or > LogLevel.Critical)
        {
            return "Choose a valid minimum log level.";
        }

        if (logging.MaxFileSizeMiB <= 0 || logging.RetainedFileCount <= 0)
        {
            return "Log file size and retention must both be positive.";
        }

        return null;
    }
}