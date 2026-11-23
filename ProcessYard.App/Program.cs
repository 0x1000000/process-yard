using Avalonia;
#if DEBUG
using ProcessYard.App.DebugUi;
#endif
using ProcessYard.App.Hosting;
using ProcessYard.Automation;
using ProcessYard.Core;
using ProcessYard.Core.Automation;
using ProcessYard.Core.Runtime;
using ProcessYard.Windows;
using ProcessYard.Windows.Startup;
using ConsoleBreak = ProcessYard.Windows.Processes.ConsoleBreak;

namespace ProcessYard.App;

internal static class Program
{
    private const string DesktopMutexName = @"Global\ProcessYard.Desktop";
    private const string ShutdownPipeProcessIdVariable = "PROCESS_YARD_SHUTDOWN_PIPE_PID";

    private static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ProcessYard"
    );

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is [ConsoleBreak.HelperSwitch, var processId])
        {
            return ConsoleBreak.RunHelper(processId);
        }

        var elevatedStartup = args is [SignInStartup.ElevatedStartupSwitch];
        if (elevatedStartup || args is [SignInStartup.PreviousElevationSwitch])
        {
            args = [];
        }

        var directory = DataDirectory;
        var defaultCatalogPath = ManagerSession.DefaultCatalogPath(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "process-yard")
        );
        string[] legacyCatalogPaths =
        [
            ManagerSession.DefaultCatalogPath(directory),
            ManagerSession.DefaultCatalogPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
        ];
        var mutexName = DesktopMutexName;
#if DEBUG
        using var debugUi = DebugUiHost.Open(DataDirectory);
        if (debugUi is not null)
        {
            directory = debugUi.Profile;
            defaultCatalogPath = ManagerSession.DefaultCatalogPath(directory);
            legacyCatalogPaths = [];
            mutexName = debugUi.MutexName;
        }
#endif
        using var desktopMutex = TryClaimDesktop(mutexName);
        if (desktopMutex is null)
        {
            return 0;
        }

        string? startupError = null;
        ManagerOwner? owner = null;
        using var shutdownPipe = ShutdownPipe.TryStart(ShutdownPipe.GetName(Environment.ProcessId), RequestShutdown);
        Environment.SetEnvironmentVariable(
            ShutdownPipeProcessIdVariable,
            shutdownPipe is null ? null : Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)
        );
        try
        {
            owner = StartOwnerAsync(
                    directory,
                    defaultCatalogPath,
                    legacyCatalogPaths,
                    RequestShutdown,
                    elevatedStartup
                )
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception exception)
        {
            startupError = exception.Message;
        }

        try
        {
            var builder = AppBuilder.Configure(() =>
                    new Workspace.DesktopApp(owner, ManagerSession.SettingsPath(directory), startupError, defaultCatalogPath
#if DEBUG
                        , showDebugWorkspace: debugUi is not null
#endif
                    ))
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
        finally
        {
            owner?.DisposeAfterDesktopExit();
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
                return mutex;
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
        bool elevatedStartup)
    {
        var session = await ManagerSession.OpenAsync(
            directory,
            new WindowsProcessRunner(Environment.ProcessPath),
            defaultCatalogPath,
            legacyCatalogPaths
        );
        // The ordinary profile's MCP token can be read without administrator privileges.
        var settings = elevatedStartup ? session.Settings with { AutomationEnabled = false } : session.Settings;
        var interactions = settings.AutomationEnabled
            ? new McpInteractionLog(settings.RetainedLines, settings.RetainedCharacters)
            : null;
        try
        {
            var automation = settings.AutomationEnabled
                ? await AutomationHost.StartAsync(session.Catalog, settings, session.Runtime, shutdown, interactions)
                : null;
            return new(session, automation, interactions);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }
}
