using Microsoft.Extensions.Logging;
using ProcessYard.App.Hosting;
using ProcessYard.Core;
using ProcessYard.Core.Preferences;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;
using ProcessYard.Windows;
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

    [Fact]
    public async Task ManagedProcessErrorsStayInItsOutput()
    {
        var profile = Directory.CreateTempSubdirectory("ProcessYardProcessLogging");
        try
        {
            using var logging = new DesktopLogging(profile.FullName);
            logging.Apply(new(Enabled: true, MinimumLevel: LogLevel.Warning));
            var store = await CatalogStore.OpenAsync(ManagerSession.DefaultCatalogPath(profile.FullName));
            const int exitCode = 7;
            var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
            var launch = new Launch("launch", "Launch", executable, ["echo", "7"]);
            var app = new Entry(
                "app",
                "Application",
                null,
                null,
                [],
                LaunchStep: launch
            );
            var missing = app with
            {
                Id = "missing", LaunchStep = launch with { Executable = Path.Combine(profile.FullName, "missing.exe") }
            };
            await store.CommitAsync(_ => new([], [app, missing]));
            await using var runtime = new RuntimeManager(
                store,
                new WindowsProcessRunner(),
                new(),
                logging.Factory.CreateLogger<RuntimeManager>()
            );
            var timeout = TimeSpan.FromSeconds(15);

            await runtime.StartAsync(app.Id).WaitAsync(timeout);
            await runtime.WaitForStatusAsync(app.Id, [ProcessState.Failed], 0, timeout, CancellationToken.None);
            Assert.Equal(exitCode, runtime.Get(app.Id)?.ExitCode);
            var output = Assert.Single(
                runtime.ReadOutput(app.Id, launch.Id)!.Entries,
                static line => line.Stream == OutputStream.Stderr
            );
            Assert.Equal(OutputStream.Stderr, output.Stream);
            Assert.Equal("final stderr", output.Text);

            Assert.False((await runtime.StartAsync(missing.Id).WaitAsync(timeout)).Succeeded);
            Assert.Equal(ProcessState.Failed, runtime.Get(missing.Id)?.State);
            Assert.Null(runtime.Get(missing.Id)?.ProcessId);
            logging.Apply(null);
            Assert.False(Directory.Exists(logging.DirectoryPath) && Directory.GetFiles(logging.DirectoryPath).Length != 0);
        }
        finally
        {
            profile.Delete(recursive: true);
        }
    }

    [Fact]
    public void PowerShellDiscoveryFailuresAreLogged()
    {
        WithProfile(logging =>
            {
                logging.Apply(new(Enabled: true, MinimumLevel: LogLevel.Warning));
                const string failure = "Unexpected version output.";
                var locator = new PowerShellLocator(
                    static () => ["candidate"],
                    static path => Task.FromResult<(Version?, string?)>(
                        path == "legacy" ? (new Version(5, 1), null) : (null, failure)
                    ),
                    "legacy",
                    logging.Factory.CreateLogger("PowerShellDiscovery")
                );

                var selection = locator.LocateAsync(CancellationToken.None).GetAwaiter().GetResult();
                Assert.Equal("legacy", selection.Executable);
                var diagnostic = Assert.Single(selection.Diagnostics);
                Assert.Equal($"PowerShell version probe failed for 'candidate': {failure}", diagnostic);
                logging.Apply(null);
                var file = Assert.Single(Directory.GetFiles(logging.DirectoryPath));
                Assert.EndsWith($"[WRN] PowerShellDiscovery {diagnostic}", Assert.Single(File.ReadAllLines(file)));
            }
        );
    }

    [Fact]
    public void PowerShellDiscoveryLogsAnErrorWhenNoShellIsUsable()
    {
        WithProfile(logging =>
            {
                logging.Apply(new(Enabled: true, MinimumLevel: LogLevel.Error));
                var locator = new PowerShellLocator(
                    static () => [],
                    static _ => Task.FromResult<(Version?, string?)>((null, "Executable was not found.")),
                    "legacy",
                    logging.Factory.CreateLogger("PowerShellDiscovery")
                );

                var selection = locator.LocateAsync(CancellationToken.None).GetAwaiter().GetResult();
                Assert.Null(selection.Executable);
                logging.Apply(null);
                Assert.True(Directory.Exists(logging.DirectoryPath), "PowerShell discovery did not log an error.");
                var file = Assert.Single(Directory.GetFiles(logging.DirectoryPath));
                Assert.EndsWith(
                    "[ERR] PowerShellDiscovery ProcessYard could not find a usable PowerShell executable",
                    Assert.Single(File.ReadAllLines(file))
                );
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