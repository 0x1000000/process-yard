using ProcessYard.App.Settings;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class DesktopPreferencesTests
{
    private const string PreferencesFileName = "desktop.json";

    [Theory]
    [InlineData("Tiles")]
    [InlineData("Grid")]
    public void OverviewViewModeRoundTrips(string mode)
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, PreferencesFileName);
        var preferences = new DesktopPreferences(Theme: "Dark", OverviewViewMode: mode);

        preferences.Save(path);

        Assert.Equal(preferences, DesktopPreferences.Load(path));
    }

    [Theory]
    [InlineData("""{"theme":"Dark","navigationWidth":450}""")]
    [InlineData("""{"theme":"Dark","navigationWidth":450,"overviewViewMode":"unknown"}""")]
    [InlineData("""{"theme":"Dark","navigationWidth":450,"overviewViewMode":null}""")]
    [InlineData("""{"theme":"Dark","overviewViewMode":{"value":42},"navigationWidth":450}""")]
    public void MissingOrUnrecognizedOverviewViewModeUsesTiles(string json)
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, PreferencesFileName);
        File.WriteAllText(path, json);

        Assert.Equal(
            new DesktopPreferences(Theme: "Dark", NavigationWidth: 450, OverviewViewMode: "Tiles"),
            DesktopPreferences.Load(path)
        );
    }

    [Theory]
    [InlineData("System")]
    [InlineData("Light")]
    [InlineData("Warm Light")]
    [InlineData("Dark")]
    public void PreferencesRoundTripAndClampOutOfRangeGeometry(string theme)
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardDesktop");
        try
        {
            var path = Path.Combine(directory.FullName, "desktop.json");
            var preferences = new DesktopPreferences(
                theme,
                false,
                1210,
                760,
                -100,
                60,
                575,
                true,
                MonitorId: "test-monitor",
                MonitorOffsetX: -20,
                MonitorOffsetY: 60
            );
            preferences.Save(path);
            Assert.Equal(preferences, DesktopPreferences.Load(path));

            (preferences with { Theme = "invalid", Width = 10, Height = 20, NavigationWidth = 1000 }).Save(path);
            Assert.Equal(
                preferences with { Theme = "System", Width = 900, Height = 600, NavigationWidth = 700 },
                DesktopPreferences.Load(path)
            );
            Assert.Equal(path, Assert.Single(Directory.GetFiles(directory.FullName)));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void InvalidJsonReturnsDefaultsAndLeavesOriginalBytes()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardDesktopInvalid");
        try
        {
            var path = Path.Combine(directory.FullName, "desktop.json");
            const string malformed = "{ malformed";
            File.WriteAllText(path, malformed);
            Assert.Equal(new DesktopPreferences(), DesktopPreferences.Load(path));
            Assert.Equal(malformed, File.ReadAllText(path));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ProcessYardDesktop");

        internal string Path => this._directory.FullName;

        public void Dispose() => this._directory.Delete(recursive: true);
    }
}