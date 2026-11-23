using System.Security.Cryptography;
using System.Text.Json;

namespace ProcessYard.Core.Preferences;

public static class ManagerSettingsStore
{
    private const int TokenSizeBytes = 32;

    public static string GenerateToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(TokenSizeBytes));

    public static async Task<ManagerSettings> OpenAsync(string path)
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
        }

        if (settings.Token is null)
        {
            settings = settings with { Token = GenerateToken() };
            await SaveAsync(path, settings);
        }

        return settings;
    }

    public static async Task SaveAsync(string path, ManagerSettings settings)
    {
        if (ManagerSettingsValidation.Validate(settings) is { } error)
        {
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
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
