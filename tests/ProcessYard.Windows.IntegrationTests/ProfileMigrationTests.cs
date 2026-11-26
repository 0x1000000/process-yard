using ProcessYard.App.Settings;
using ProcessYard.Core;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class ProfileMigrationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void MovesOnlyMissingSettingsAndRemovesOnlyAnEmptyLegacyDirectory(bool keepDesktop, bool keepSettings)
    {
        var root = Directory.CreateTempSubdirectory(nameof(ProfileMigrationTests));
        try
        {
            var legacy = root.CreateSubdirectory("legacy").FullName;
            var current = root.CreateSubdirectory("current").FullName;
            var oldDesktop = Path.Combine(legacy, DesktopPreferences.FileName);
            var oldSettings = Path.Combine(legacy, ProfileFileNames.ManagerSettings);
            var newDesktop = Path.Combine(current, DesktopPreferences.FileName);
            var newSettings = Path.Combine(current, ProfileFileNames.ManagerSettings);
            File.WriteAllText(oldDesktop, "old desktop");
            File.WriteAllText(oldSettings, "old settings");
            if (keepDesktop)
            {
                File.WriteAllText(newDesktop, "current desktop");
            }

            if (keepSettings)
            {
                File.WriteAllText(newSettings, "current settings");
            }

            ProfileMigration.MoveSettings(legacy, current);
            ProfileMigration.RemoveEmptyDirectory(legacy);

            Assert.Equal(keepDesktop ? "current desktop" : "old desktop", File.ReadAllText(newDesktop));
            Assert.Equal(keepSettings ? "current settings" : "old settings", File.ReadAllText(newSettings));
            Assert.Equal(keepDesktop ? "old desktop" : null, File.Exists(oldDesktop) ? File.ReadAllText(oldDesktop) : null);
            Assert.Equal(keepSettings ? "old settings" : null, File.Exists(oldSettings) ? File.ReadAllText(oldSettings) : null);
            Assert.Equal(keepDesktop || keepSettings, Directory.Exists(legacy));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
