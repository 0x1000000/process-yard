using System.Text.Json;

namespace ProcessYard.Core.Preferences;

public sealed record DesktopPreferences(
    string Theme = DesktopThemeNames.System,
    bool Notifications = true,
    double Width = 1680,
    double Height = 900,
    int? X = null,
    int? Y = null,
    double NavigationWidth = 320,
    bool Maximized = false)
{
    private const double MaxWindowDimension = 8192;

    public static DesktopPreferences Load(string path)
    {
        try
        {
            using var input = File.OpenRead(path);
            var saved = JsonSerializer.Deserialize(input, ProcessYardJson.Default.DesktopPreferences);
            if (saved is null)
            {
                return new();
            }

            return saved with
            {
                Theme = saved.Theme is DesktopThemeNames.Light or DesktopThemeNames.WarmLight or DesktopThemeNames.Dark ? saved.Theme : DesktopThemeNames.System,
                Width = Math.Clamp(saved.Width, DesktopLayoutLimits.MinWindowWidth, MaxWindowDimension),
                Height = Math.Clamp(saved.Height, DesktopLayoutLimits.MinWindowHeight, MaxWindowDimension),
                NavigationWidth = Math.Clamp(saved.NavigationWidth, DesktopLayoutLimits.MinNavigationWidth, DesktopLayoutLimits.MaxNavigationWidth)
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public void Save(string path)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".desktop-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, this, ProcessYardJson.Default.DesktopPreferences);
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