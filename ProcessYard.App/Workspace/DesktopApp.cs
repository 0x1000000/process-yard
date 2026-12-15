using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using ProcessYard.App.Actions.Enums;
using ProcessYard.App.Hosting;
using ProcessYard.App.Settings;
using ProcessYard.App.Workspace.Status;

namespace ProcessYard.App.Workspace;

internal sealed partial class DesktopApp(
    ManagerOwner? owner,
    string settingsPath,
    string? startupError,
    string defaultCatalogPath,
    DesktopLogging? logging = null
#if DEBUG
    ,
    bool showDebugWorkspace = false
#endif
) : Application
{
    private const int CommandAvailabilityRefreshIntervalMilliseconds = 250;

    public static ThemeVariant WarmLight { get; } = new(DesktopThemeNames.WarmLight, ThemeVariant.Light);

    static DesktopApp()
    {
        Control.RequestBringIntoViewEvent.AddClassHandler<ComboBox>(static (combo, args) =>
            {
                // Popup items can scroll their own list without moving the surrounding form.
                if (combo.IsDropDownOpen)
                {
                    args.Handled = true;
                }
            }
        );
    }

    private readonly string _preferencesPath = Path.Combine(Path.GetDirectoryName(settingsPath)!, DesktopPreferences.FileName);

    private DesktopPreferences _preferences = new();
    private WorkspaceNavigation? _navigation;
    private DesktopWindow? _window;
    private DesktopTray? _tray;
    private DesktopAppearance? _appearance;
    private bool _exiting;
    private Action<string>? _applyOverviewViewMode;

    private WorkspaceNavigation Navigation
        => this._navigation ?? throw new InvalidOperationException("Desktop is not initialized.");

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        this._preferences = DesktopPreferences.Load(this._preferencesPath, logging?.Factory.CreateLogger<DesktopApp>());
        this.ApplyTheme();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (this.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            this.InitializeDesktop(desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }

    internal async void RequestShutdown()
    {
        if (this.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop || this._window is null ||
            this._exiting || !await this.Navigation.CanLeavePageAsync(this._window.Show))
        {
            return;
        }

        this.SaveWindowPreferences();
        this._exiting = true;

        try
        {
            // Dashboard commands may still be finishing on this dispatcher.
            if (owner is not null)
            {
                await owner.DisposeAsync();
            }
        }
        finally
        {
            desktop.Shutdown();
        }
    }

    private void InitializeDesktop(IClassicDesktopStyleApplicationLifetime desktop)
    {
        desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnExplicitShutdown;
        this._window = new DesktopWindow(desktop, this._preferences);
        var window = this._window.Window;
        var statusBar = new StatusBar(owner?.Mcp);
        this._appearance = this.CreateAppearance(statusBar);
        var settings = new SettingsPageFactory(
            settingsPath: settingsPath,
            defaultCatalogPath: defaultCatalogPath,
            logging: logging,
            mcp: owner?.Mcp,
            appearance: this._appearance
        );
        var shell = new DesktopShell(statusBar);
        this._navigation = new WorkspaceNavigation(shell, settings, this.ExecuteWorkspaceActionAsync);
        this.Navigation.SetDashboard(this.BuildDashboard(window, owner?.Catalog, owner?.Applications));
        window.Content = shell;
#if DEBUG
        if (showDebugWorkspace)
        {
            desktop.MainWindow = window;
        }
#endif

        this._tray = new DesktopTray(
            icon: window.Icon ?? throw new InvalidOperationException("Missing desktop icon."),
            owner: owner,
            appearance: this._appearance,
            execute: this.ExecuteWorkspaceActionAsync
        );
        this._tray.Attach(this);
        this.WireLifetime(desktop, window, shell);

        if (owner is not null)
        {
            AutoStart.Schedule(owner, logging?.Factory.CreateLogger<DesktopApp>(), () => this._exiting);
        }
    }

    private DesktopAppearance CreateAppearance(StatusBar statusBar)
    {
        return new DesktopAppearance(statusBar, () => this._preferences, this.UpdateAppearance);
    }

    private void UpdateAppearance(DesktopPreferences updated)
    {
        var previous = this._preferences;
        this._preferences = updated;

        if (previous.Theme != updated.Theme)
        {
            this.ApplyTheme();
        }

        if (previous.OverviewViewMode != updated.OverviewViewMode)
        {
            this._applyOverviewViewMode?.Invoke(updated.OverviewViewMode);
        }

        this.SaveWindowPreferences();
    }

    private void WireLifetime(IClassicDesktopStyleApplicationLifetime desktop, Window window, DesktopShell shell)
    {
        window.Closing += (_, args) =>
        {
            if (this._exiting)
            {
                return;
            }

            args.Cancel = true;
            SaveWindowPreferences();
            window.Hide();
        };
        var notifications = new LifecycleNotifications(
            shell,
            owner?.Applications,
            () => !this._exiting && this._preferences.Notifications
        );
        desktop.Exit += (_, _) =>
        {
            notifications.Dispose();
            this._tray?.Dispose();
        };
    }

    private async Task ExecuteWorkspaceActionAsync(WorkspaceActionId action)
    {
        if (!Enum.IsDefined(action))
        {
            throw new ArgumentOutOfRangeException(nameof(action));
        }

        Func<Task> execute = action switch
        {
            WorkspaceActionId.ShowWindow => () =>
            {
                this._window?.Show();
                return Task.CompletedTask;
            },
            WorkspaceActionId.OpenApplications => this.Navigation.OpenAppsAsync,
            WorkspaceActionId.OpenSettings => this.Navigation.OpenSettingsAsync,
            WorkspaceActionId.OpenAbout => this.Navigation.OpenAboutAsync,
            WorkspaceActionId.ToggleLifecycleNotifications => () =>
            {
                this._appearance?.ToggleNotifications();
                return Task.CompletedTask;
            },
            WorkspaceActionId.Exit => () =>
            {
                this.RequestShutdown();
                return Task.CompletedTask;
            }
        };
        await execute();
    }

    private void SaveWindowPreferences()
    {
        if (this._window is not null)
        {
            this._preferences = this._window.Capture(this._preferences);
        }

        try
        {
            this._preferences.Save(this._preferencesPath);
            this._tray?.ReportSaveError(null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logging?.Factory.CreateLogger<DesktopApp>()
                .LogError(
                    "Desktop preferences could not be saved ({ErrorType}, {ErrorCode})",
                    exception.GetType().Name,
                    exception.HResult
                );
            this._tray?.ReportSaveError(exception.Message);
        }
    }

    private void ApplyTheme() => this.RequestedThemeVariant = this._preferences.Theme switch
    {
        DesktopThemeNames.Light => ThemeVariant.Light,
        DesktopThemeNames.WarmLight => WarmLight,
        DesktopThemeNames.Dark => ThemeVariant.Dark,
        _ => ThemeVariant.Default
    };

    internal static Button Command(
        string label,
        Func<Task> execute,
        Func<string?>? unavailable = null,
        Func<string?>? hint = null)
    {
        var button = new Button { Content = label, Classes = { "command" } };
        var busy = false;

        if (unavailable is not null)
        {
            var timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(CommandAvailabilityRefreshIntervalMilliseconds)
            };
            timer.Tick += (_, _) => Update();
            button.AttachedToVisualTree += (_, _) =>
            {
                Update();
                timer.Start();
            };
            button.DetachedFromVisualTree += (_, _) => timer.Stop();
        }

        button.Click += async (_, _) =>
        {
            busy = true;
            Update();

            try
            {
                await execute();
            }
            finally
            {
                busy = false;
                Update();
            }
        };
        Update();
        return button;

        void Update()
        {
            var reason = unavailable?.Invoke();
            button.IsEnabled = !busy && reason is null;
            SetCommandHint(button, busy ? "Command in progress." : reason ?? hint?.Invoke() ?? $"{label}.");
        }
    }

    internal static void SetCommandHint(Control control, string? hint)
    {
        if (!ToolTip.GetShowOnDisabled(control))
        {
            ToolTip.SetShowOnDisabled(control, true);
            ToolTip.SetPlacement(control, PlacementMode.Bottom);
            control.PointerExited += static (sender, _) =>
            {
                if (sender is Control hovered && ToolTip.GetIsOpen(hovered))
                {
                    ToolTip.SetIsOpen(hovered, false);
                }
            };
            control.GotFocus += static (sender, args) =>
            {
                if (sender is Control focused && focused.IsFocused &&
                    args.NavigationMethod != Avalonia.Input.NavigationMethod.Pointer && ToolTip.GetTip(focused) is not null)
                {
                    ToolTip.SetIsOpen(focused, true);
                }
            };
            control.LostFocus += static (sender, _) =>
            {
                if (sender is Control blurred && !blurred.IsFocused)
                {
                    ToolTip.SetIsOpen(blurred, false);
                }
            };
        }

        if (Equals(ToolTip.GetTip(control), hint))
        {
            return;
        }

        ToolTip.SetTip(control, hint);
        Avalonia.Automation.AutomationProperties.SetHelpText(control, hint ?? "");
    }

    internal static SelectableTextBlock Text(string value) => new() { Text = value, TextWrapping = TextWrapping.Wrap };
}