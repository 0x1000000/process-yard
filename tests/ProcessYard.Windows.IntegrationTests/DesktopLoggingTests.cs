using Microsoft.Extensions.Logging;
using ProcessYard.App.Hosting;
using ProcessYard.Core;
using ProcessYard.Core.Preferences;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class DesktopLoggingTests
{
    [Fact]
    public void StartupIsLazyAndDisabledProfilePreservesStartupErrorsOnly()
    {
        WithProfile(logging =>
            {
                var logger = logging.Factory.CreateLogger("StartupTest");
                logger.LogWarning("Filtered startup warning");
                Assert.False(Directory.Exists(logging.DirectoryPath));
                logger.LogError("Startup failure {Code}", 17);
                logging.Apply(null);
                Assert.False(logger.IsEnabled(LogLevel.Error));
                logger.LogError("Filtered operational error");
                var file = Assert.Single(Directory.GetFiles(logging.DirectoryPath));
                Assert.StartsWith("startup-", Path.GetFileName(file), StringComparison.Ordinal);
                Assert.EndsWith("[ERR] StartupTest Startup failure 17", Assert.Single(File.ReadAllLines(file)));
            }
        );
    }

    [Fact]
    public void SettingsRecoveryIsLoggedBeforeOperationalLoggingIsDisabled()
    {
        WithProfile(logging =>
            {
                var settingsPath = Path.Combine(Path.GetDirectoryName(logging.DirectoryPath)!, ProfileFileNames.ManagerSettings);
                const string malformed = "{ synthetic-secret";
                File.WriteAllText(settingsPath, malformed);
                var settings = ManagerSettingsStore.OpenAsync(settingsPath, logging.Factory).GetAwaiter().GetResult();
                logging.Apply(settings.InternalLogging);

                var startupFile = Assert.Single(Directory.GetFiles(logging.DirectoryPath));
                Assert.EndsWith(
                    "[ERR] ManagerSettingsStore Invalid settings were archived and defaults restored",
                    Assert.Single(File.ReadAllLines(startupFile))
                );
                Assert.Equal(
                    malformed,
                    File.ReadAllText(
                        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(settingsPath)!, "settings.*.invalid.json"))
                    )
                );
            }
        );
    }

    [Theory]
    [InlineData(LogLevel.Information, false)]
    [InlineData(LogLevel.Debug, true)]
    public void OperationalLevelsIncludeErrorsAndSelectDebug(LogLevel minimum, bool includesDebug)
    {
        WithProfile(logging =>
            {
                var logger = logging.Factory.CreateLogger("LevelTest");
                logging.Apply(new(true, minimum));
                Assert.Equal(includesDebug, logger.IsEnabled(LogLevel.Debug));
                Assert.True(logger.IsEnabled(LogLevel.Information));
                Assert.True(logger.IsEnabled(LogLevel.Error));
            }
        );
    }

    [Fact]
    public void ExistingLoggerUsesConfiguredLevelAndPrunesRolledFiles()
    {
        WithProfile(logging =>
            {
                var logger = logging.Factory.CreateLogger("RotationTest");
                logging.Apply(new(true, LogLevel.Warning, MaxFileSizeMiB: 1, RetainedFileCount: 2));
                Assert.False(logger.IsEnabled(LogLevel.Information));
                logger.LogInformation("Filtered information event");

                var payload = new string('x', 600 * 1024);
                for (var index = 0; index < 8; index++)
                {
                    logger.LogWarning("Event {Index} {Payload}", index, payload);
                }

                Assert.Null(logging.Failure);
                logging.Apply(null);
                var files = Directory.GetFiles(logging.DirectoryPath, "processyard-*.log").Order().ToArray();
                Assert.Equal(2, files.Length);
                Assert.Collection(
                    File.ReadAllLines(files[0]),
                    line => Assert.EndsWith($"[WRN] RotationTest Event 4 {payload}", line),
                    line => Assert.EndsWith($"[WRN] RotationTest Event 5 {payload}", line)
                );
                Assert.Collection(
                    File.ReadAllLines(files[1]),
                    line => Assert.EndsWith($"[WRN] RotationTest Event 6 {payload}", line),
                    line => Assert.EndsWith($"[WRN] RotationTest Event 7 {payload}", line)
                );
            }
        );
    }

    [Fact]
    public void UnavailableDirectoryDisablesTheSink()
    {
        WithProfile(logging =>
            {
                File.WriteAllText(logging.DirectoryPath, "A file occupies the log directory");
                logging.Apply(new(Enabled: true));
                var logger = logging.Factory.CreateLogger("FileFailure");
                logger.LogInformation("Attempt to write");
                Assert.NotNull(logging.Failure);
                Assert.False(logger.IsEnabled(LogLevel.Error));
            }
        );
    }

    private static void WithProfile(Action<DesktopLogging> check)
    {
        var profile = Directory.CreateTempSubdirectory("ProcessYardLogging");
        try
        {
            using var logging = new DesktopLogging(profile.FullName);
            check(logging);
        }
        finally
        {
            profile.Delete(recursive: true);
        }
    }
}