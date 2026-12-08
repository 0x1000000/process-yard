using Avalonia;
using Microsoft.Extensions.Logging;
#if DEBUG
using ProcessYard.App.DebugUi;
#endif
using ProcessYard.App.Hosting;
using ProcessYard.App.Settings;
using ProcessYard.Core;
using ProcessYard.Core.Runtime;
using ProcessYard.Windows;
using ProcessYard.Windows.Startup;
using ConsoleBreak = ProcessYard.Windows.Processes.ConsoleBreak;

namespace ProcessYard.App;

internal static class Program
{
    private const string DesktopMutexName = @"Global\ProcessYard.Desktop";
    private const string ShutdownPipeProcessIdVariable = "PROCESS_YARD_SHUTDOWN_PIPE_PID";
    private const string DataDirectoryName = "process-yard";
    private const string LegacyDataDirectoryName = "ProcessYard";

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is [ConsoleBreak.HelperSwitch, var processId])
        {
            return ConsoleBreak.RunHelper(processId);
        }

        if (args is [SignInStartup.ElevatedStartupSwitch or SignInStartup.PreviousElevationSwitch])
        {
            args = [];
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var directory = Path.Combine(localAppData, DataDirectoryName);
        string? legacyDirectory = Path.Combine(localAppData, LegacyDataDirectoryName);
        var defaultCatalogPath = ManagerSession.DefaultCatalogPath(directory);
        string[] legacyCatalogPaths =
        [
            ManagerSession.DefaultCatalogPath(legacyDirectory),
            ManagerSession.DefaultCatalogPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
        ];
        var mutexName = DesktopMutexName;
#if DEBUG
        using var debugUi = DebugUiHost.Open(directory);
        if (debugUi is not null)
        {
            directory = debugUi.Profile;
            defaultCatalogPath = ManagerSession.DefaultCatalogPath(directory);
            legacyCatalogPaths = [];
            legacyDirectory = null;
            mutexName = debugUi.MutexName;
        }
#endif
        using var desktopMutex = TryClaimDesktop(mutexName);
        if (desktopMutex is null)
        {
            // Avalonia has not started yet, so use a native Windows dialog.
            StartupMessageBox.ShowInformation("ProcessYard", "ProcessYard is already running.");
            return 0;
        }

        using var logging = new DesktopLogging(directory);
        var logger = logging.Factory.CreateLogger(typeof(Program).FullName!);
        string? startupError = null;
        ManagerOwner? owner = null;
        using var shutdownPipe = ShutdownPipe.TryStart(
            ShutdownPipe.GetName(Environment.ProcessId),
            RequestShutdown,
            logging.Factory.CreateLogger<ShutdownPipe>()
        );
        Environment.SetEnvironmentVariable(
            ShutdownPipeProcessIdVariable,
            shutdownPipe is null ? null : Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)
        );
        try
        {
            if (legacyDirectory is not null)
            {
                ProfileMigration.MoveSettings(legacyDirectory, directory);
            }

            owner = StartOwnerAsync(
                    directory,
                    defaultCatalogPath,
                    legacyCatalogPaths,
                    RequestShutdown,
                    logging,
#if DEBUG
                    isolatedProfile: debugUi is not null
#else
                    isolatedProfile: false
#endif
                )
                .GetAwaiter()
                .GetResult();

            if (legacyDirectory is not null)
            {
                ProfileMigration.RemoveEmptyDirectory(legacyDirectory);
            }
        }
        catch (Exception exception)
        {
            logger.LogError("Manager startup failed ({ErrorType}, {ErrorCode})", exception.GetType().Name, exception.HResult);
            startupError = exception.Message;
        }

        try
        {
            logger.LogDebug("Initializing the desktop UI");
            var builder = AppBuilder.Configure(() => new Workspace.DesktopApp(
                        owner,
                        ManagerSession.SettingsPath(directory),
                        startupError,
                        defaultCatalogPath,
                        logging
#if DEBUG
                        ,
                        showDebugWorkspace: debugUi is not null
#endif
                    )
                )
                .UsePlatformDetect()
                .With(new Win32PlatformOptions { OverlayPopups = true });
#if DEBUG
            if (debugUi is not null)
            {
                return builder.StartWithClassicDesktopLifetime(args, desktop => desktop.Startup += (_, _) => debugUi.Start());
            }
#endif
            return builder.StartWithClassicDesktopLifetime(args);
        }
        catch (Exception exception)
        {
            logger.LogCritical("Desktop failed ({ErrorType}, {ErrorCode})", exception.GetType().Name, exception.HResult);
            throw;
        }
        finally
        {
            try
            {
                owner?.DisposeAfterDesktopExit();
                logger.LogInformation("Desktop stopped");
            }
            catch (Exception exception)
            {
                logger.LogError(
                    "Desktop shutdown failed ({ErrorType}, {ErrorCode})",
                    exception.GetType().Name,
                    exception.HResult
                );
                throw;
            }
        }
    }

    private static void RequestShutdown() => Avalonia.Threading.Dispatcher.UIThread.Post(static ()
        => (Application.Current as Workspace.DesktopApp)?.RequestShutdown()
    );

    private static Mutex? TryClaimDesktop(string name)
    {
        try
        {
            var mutex = new Mutex(false, name, out var created);
            if (created)
            {
                return mutex;
            }

            mutex.Dispose();
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task<ManagerOwner> StartOwnerAsync(
        string directory,
        string defaultCatalogPath,
        IReadOnlyList<string> legacyCatalogPaths,
        Action shutdown,
        DesktopLogging logging,
        bool isolatedProfile)
    {
        var session = await ManagerSession.OpenAsync(
            directory,
            new WindowsProcessRunner(Environment.ProcessPath, logging.Factory.CreateLogger<WindowsProcessRunner>()),
            defaultCatalogPath,
            legacyCatalogPaths,
            logging.Factory,
            settings =>
            {
                if (isolatedProfile && settings.DefinitionPath is not null)
                {
                    throw new InvalidOperationException(
                        $"The debug profile must use its own {ProfileFileNames.Catalog} catalog."
                    );
                }

                logging.Apply(settings.InternalLogging);
            }
        );
        var mcp = new McpServer(session, shutdown, logging.Factory);
        try
        {
            await mcp.StartAutomaticallyAsync();
            logging.Factory.CreateLogger(typeof(Program).FullName!).LogInformation("Desktop manager started");
            return new(session, mcp);
        }
        catch
        {
            await mcp.DisposeAsync();
            await session.DisposeAsync();
            throw;
        }
    }
}
