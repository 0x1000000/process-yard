using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace ProcessYard.Core.Preferences;

public static class ManagerSettingsStore
{
    private const int TokenSizeBytes = 32;

    public static string GenerateToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(TokenSizeBytes));

    public static async Task<ManagerSettings> OpenAsync(string path, ILoggerFactory? logging = null)
    {
        var settings = new ManagerSettings();
        try
        {
            await using var input = File.OpenRead(path);
            settings = await JsonSerializer.DeserializeAsync(input, ProcessYardJson.Default.ManagerSettings) ??
                       throw new JsonException("Settings cannot be null.");
        }
        catch (FileNotFoundException)
        {
        }
        catch (JsonException)
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
            File.Move(path, Path.Combine(directory, $"settings.{DateTimeOffset.UtcNow:yyyyMMddHHmmssfffffff}.invalid.json"));
            logging?.CreateLogger(nameof(ManagerSettingsStore)).LogError("Invalid settings were archived and defaults restored");
        }

        if (settings.Token is null)
        {
            settings = settings with { Token = GenerateToken() };
            await SaveAsync(path, settings);
        }

        return settings;
    }

    public static async Task SaveAsync(string path, ManagerSettings settings, ILoggerFactory? logging = null)
    {
        if (ManagerSettingsValidation.Validate(settings) is { } error)
        {
            logging?.CreateLogger(nameof(ManagerSettingsStore)).LogWarning("Profile settings save rejected by validation");
            throw new ArgumentException(error, nameof(settings));
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var temporary = Path.Combine(directory, $".settings-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(output, settings, ProcessYardJson.Default.ManagerSettings);
                output.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
            logging?.CreateLogger(nameof(ManagerSettingsStore)).LogInformation("Profile settings saved");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logging?.CreateLogger(nameof(ManagerSettingsStore))
                .LogError("Profile settings save failed ({ErrorCode})", exception.HResult);
            throw;
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}