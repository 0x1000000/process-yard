using ProcessYard.App.Actions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using ProcessYard.App.Actions.Enums;
using ProcessYard.App.Hosting;
using ProcessYard.App.Settings;
using ProcessYard.App.Workspace.Status;
using ProcessYard.Core;
using ProcessYard.Core.Preferences;
using ProcessYard.Windows.Displays;
using ProcessYard.Windows.Startup;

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
    private const string TrayHint = "ProcessYard. Right-click for app controls and settings.";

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

    private static readonly string[] ThemeChoices =
        [DesktopThemeNames.System, DesktopThemeNames.Light, DesktopThemeNames.WarmLight, DesktopThemeNames.Dark];

    private static readonly string[] OverviewViewChoices = [OverviewViewModes.Tiles, OverviewViewModes.Grid];

    private readonly string _preferencesPath = Path.Combine(Path.GetDirectoryName(settingsPath)!, DesktopPreferences.FileName);

    private DesktopPreferences _preferences = new();
    private Action? _requestShutdown;
    private DesktopShell? _shell;
    private Control? _dashboard;
    private Action<string>? _applyOverviewViewMode;
    private bool _confirmingDeparture;

    internal void RequestShutdown() => this._requestShutdown?.Invoke();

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
            var assetBaseUri = new Uri($"avares://{typeof(DesktopApp).Assembly.GetName().Name}/");
            using var iconStream = AssetLoader.Open(new Uri("Assets/ProcessYard.ico", UriKind.Relative), assetBaseUri);
            var icon = new WindowIcon(iconStream);
            var exiting = false;
            var defaults = new DesktopPreferences();
            var window = new Window
            {
                Title = SignInStartup.IsProcessElevated() ? "ProcessYard (Administrator)" : "ProcessYard",
                Icon = icon,
                MinWidth = DesktopLayoutLimits.MinWindowWidth,
                MinHeight = DesktopLayoutLimits.MinWindowHeight,
                Width = Math.Max(
                    this._preferences.Width,
                    defaults.Width + Math.Max(0, this._preferences.NavigationWidth - defaults.NavigationWidth)
                ),
                Height = Math.Max(this._preferences.Height, defaults.Height),
                WindowState = WindowState.Normal
            };
            PixelPoint? savedPosition = this._preferences.X is { } x && this._preferences.Y is { } y
                ? new PixelPoint(x, y)
                : null;
            var savedMonitor = this._preferences.MonitorId is { Length: > 0 } savedMonitorId
                ? window.Screens.All.FirstOrDefault(screen => string.Equals(
                        savedMonitorId,
                        MonitorIdentity.GetDevicePath(screen.TryGetPlatformHandle()?.Handle ?? 0),
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                : null;
            var savedScreen = savedPosition is { } position
                ? window.Screens.All.FirstOrDefault(screen => screen.WorkingArea.Contains(position))
                : null;
            if ((savedMonitor ?? savedScreen ?? window.Screens.Primary) is { } screen)
            {
                // Leave room for the native window frame and keep the restored window inside the work area.
                const double frameAllowance = 48;
                var workArea = screen.WorkingArea;
                window.Width = Math.Min(window.Width, Math.Max(1, workArea.Width / screen.Scaling - frameAllowance));
                window.Height = Math.Min(window.Height, Math.Max(1, workArea.Height / screen.Scaling - frameAllowance));
                window.MinWidth = Math.Min(window.MinWidth, window.Width);
                window.MinHeight = Math.Min(window.MinHeight, window.Height);

                var sizeWithFrame = PixelSize.FromSize(
                    new Size(window.Width + frameAllowance, window.Height + frameAllowance),
                    screen.Scaling
                );
                var rightmost = Math.Max(workArea.X, workArea.Right - sizeWithFrame.Width);
                var bottommost = Math.Max(workArea.Y, workArea.Bottom - sizeWithFrame.Height);
                window.Position
                    = savedMonitor is not null && this._preferences.MonitorOffsetX is { } offsetX &&
                      this._preferences.MonitorOffsetY is { } offsetY
                        ?
                        new PixelPoint(
                            (int)Math.Clamp((long)workArea.X + offsetX, workArea.X, rightmost),
                            (int)Math.Clamp((long)workArea.Y + offsetY, workArea.Y, bottommost)
                        )
                        : Equals(savedScreen, screen) && savedPosition is { } saved
                            ? new PixelPoint(
                                Math.Clamp(saved.X, workArea.X, rightmost),
                                Math.Clamp(saved.Y, workArea.Y, bottommost)
                            )
                            : new PixelPoint(
                                workArea.X + (rightmost - workArea.X) / 2,
                                workArea.Y + (bottommost - workArea.Y) / 2
                            );
            }

            _ = new PointerHints(window);
            var statusBar = new StatusBar(owner?.Mcp);
            var shell = new DesktopShell(statusBar);
            this._shell = shell;
            this.SetDashboard(this.BuildDashboard(window, owner?.Catalog, owner?.Applications));
            shell.Page = this._dashboard;
            window.Content = shell;
#if DEBUG
            if (showDebugWorkspace)
            {
                desktop.MainWindow = window;
            }
#endif
            desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnExplicitShutdown;
            TrayIcon? tray = null;
            window.Closing += (_, args) =>
            {
                if (exiting)
                {
                    return;
                }

                args.Cancel = true;
                SaveWindowPreferences();
                window.Hide();
            };

            var open = new NativeMenuItem("Open");
            var exit = new NativeMenuItem("Exit");
            var menu = new NativeMenu();
            menu.Items.Add(open);

            var appearance = new NativeMenuItem("Appearance") { Menu = new NativeMenu() };
            ComboBox? themeField = null;
            ComboBox? overviewViewField = null;
            var themeItems = new Dictionary<string, NativeMenuItem>(StringComparer.Ordinal);
            foreach (var theme in ThemeChoices)
            {
                var choice = new NativeMenuItem(theme) { ToggleType = MenuItemToggleType.Radio };
                choice.Click += (_, _) => ExecuteAppearanceAction(AppearanceActionId.SetTheme, theme);
                appearance.Menu.Items.Add(choice);
                themeItems.Add(theme, choice);
            }

            statusBar.WireAppearanceButtons(ExecuteAppearanceAction);
            SynchronizeTheme();
            statusBar.SelectViewMode(this._preferences.OverviewViewMode);

            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(appearance);
            var notificationOption = new NativeMenuItem("Lifecycle notifications")
            {
                ToggleType = MenuItemToggleType.CheckBox, IsChecked = this._preferences.Notifications
            };
            CheckBox? notificationsField = null;
            notificationOption.Click += async (_, _)
                => await ExecuteWorkspaceActionAsync(WorkspaceActionId.ToggleLifecycleNotifications);
            menu.Items.Add(notificationOption);

            var settings = new NativeMenuItem("Settings");
            settings.Click += async (_, _) =>
            {
                ShowWindow();
                await ExecuteWorkspaceActionAsync(WorkspaceActionId.OpenSettings);
            };
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(settings);

            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(exit);
            if (owner is not null)
            {
                PopulateTrayCatalog(menu, owner, desktop);
            }

            tray = new TrayIcon { Icon = icon, ToolTipText = TrayHint, Menu = menu, IsVisible = true };
            open.Click += async (_, _) => await ExecuteWorkspaceActionAsync(WorkspaceActionId.ShowWindow);
            tray.Clicked += async (_, _) => await ExecuteWorkspaceActionAsync(WorkspaceActionId.ShowWindow);
            var notifications = new LifecycleNotifications(
                shell,
                owner?.Applications,
                () => !exiting && this._preferences.Notifications
            );
            this._requestShutdown = async () =>
            {
                if (exiting || !await this.CanLeavePageAsync(ShowWindow))
                {
                    return;
                }

                SaveWindowPreferences();
                exiting = true;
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
            };
            exit.Click += async (_, _) => await ExecuteWorkspaceActionAsync(WorkspaceActionId.Exit);
            desktop.Exit += (_, _) =>
            {
                notifications.Dispose();
                tray.Dispose();
            };
            TrayIcon.SetIcons(this, new TrayIcons { tray });
            shell.AppsButton.Click += async (_, _) => await ExecuteWorkspaceActionAsync(WorkspaceActionId.OpenApplications);
            shell.SettingsButton.Click += async (_, _) => await ExecuteWorkspaceActionAsync(WorkspaceActionId.OpenSettings);
            shell.AboutButton.Click += async (_, _) => await ExecuteWorkspaceActionAsync(WorkspaceActionId.OpenAbout);

            async Task OpenAppsAsync()
            {
                if (shell.Page is WorkspacePage && await this.CanLeavePageAsync())
                {
                    this.ShowDashboard();
                }
            }

            async Task OpenUtilityAsync<TPage>(Func<TPage> create) where TPage : WorkspacePage
            {
                if (shell.Page is TPage || !await this.CanLeavePageAsync())
                {
                    return;
                }

                var fromSettings = shell.Page is SettingsPage;
                this.ShowPage(create(), settings: fromSettings, returnTo: fromSettings ? OpenSettingsAsync : null);
            }

            async Task OpenAboutAsync()
            {
                if (shell.Page is not AboutPage && await this.CanLeavePageAsync())
                {
                    this.ShowPage(new AboutPage());
                }
            }

            async Task OpenSettingsAsync()
            {
                if (shell.Page is SettingsPage || !await this.CanLeavePageAsync())
                {
                    return;
                }

                var previous = shell.Page;
                ManagerSettings? current = null;
                string? loadError = null;
                try
                {
                    current = await ManagerSettingsStore.OpenAsync(settingsPath, logging?.Factory);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    logging?.Factory.CreateLogger<DesktopApp>()
                        .LogError(
                            "Settings page could not load profile settings ({ErrorType}, {ErrorCode})",
                            exception.GetType().Name,
                            exception.HResult
                        );
                    loadError = exception.Message;
                }

                if (!ReferenceEquals(previous, shell.Page))
                {
                    return;
                }

                var selection = new ComboBox { ItemsSource = ThemeChoices, SelectedItem = this._preferences.Theme };
                themeField = selection;
                selection.SelectionChanged += (_, _) =>
                {
                    if (selection.SelectedItem is string theme)
                    {
                        ExecuteAppearanceAction(AppearanceActionId.SetTheme, theme);
                    }
                };
                var overviewView = new ComboBox
                {
                    ItemsSource = OverviewViewChoices, SelectedItem = this._preferences.OverviewViewMode
                };
                overviewViewField = overviewView;
                overviewView.SelectionChanged += (_, _) =>
                {
                    if (overviewView.SelectedItem is string mode)
                    {
                        ExecuteAppearanceAction(AppearanceActionId.SetOverviewViewMode, mode);
                    }
                };
                var appearanceFields = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock { Text = "Appearance", Classes = { "section-title" } },
                        new FieldLabel(selection, "Theme", "Choose the color theme used by ProcessYard."),
                        selection,
                        new FieldLabel(
                            overviewView,
                            "View",
                            "Choose how applications and groups appear in the overview."
                        ),
                        overviewView
                    }
                };
                notificationsField = new CheckBox
                {
                    Content = "Show lifecycle notifications", IsChecked = this._preferences.Notifications
                };
                notificationsField.IsCheckedChanged += async (_, _) =>
                {
                    if ((notificationsField.IsChecked == true) != this._preferences.Notifications)
                    {
                        await ExecuteWorkspaceActionAsync(WorkspaceActionId.ToggleLifecycleNotifications);
                    }
                };
                appearanceFields.Children.Add(
                    FieldLabel.WithHelp(notificationsField, "Show desktop notifications for application lifecycle events.")
                );
                if (owner?.Mcp.Interactions is { } interactions)
                {
                    appearanceFields.Children.Add(
                        Command(
                            "MCP interactions",
                            () => OpenUtilityAsync<McpInteractionPage>(() => new McpInteractionPage(interactions)),
                            hint: () => "Open the MCP interaction log to inspect calls, results, errors, and durations."
                        )
                    );
                }

                if (Environment.ProcessPath is { } startupExecutable)
                {
                    appearanceFields.Children.Add(
                        Command(
                            "Windows sign-in",
                            () => OpenUtilityAsync<SignInStartupPage>(() => new SignInStartupPage(
                                    startupExecutable,
                                    logging?.Factory.CreateLogger<SignInStartupPage>()
                                )
                            ),
                            hint: () => "Manage automatic startup and administrator privileges at Windows sign-in."
                        )
                    );
                }

                this.ShowPage(
                    new SettingsPage(
                        appearanceFields,
                        current,
                        loadError,
                        defaultCatalogPath,
                        async updated =>
                        {
                            await ManagerSettingsStore.SaveAsync(settingsPath, updated, logging?.Factory);
                            return null;
                        },
                        logging?.DirectoryPath,
                        logging?.Factory.CreateLogger<SettingsPage>(),
                        owner?.Mcp
                    ),
                    settings: true
                );
            }

            void SetNotifications(bool enabled)
            {
                if (this._preferences.Notifications == enabled)
                {
                    return;
                }

                this._preferences = this._preferences with { Notifications = enabled };
                notificationOption.IsChecked = enabled;
                if (notificationsField is not null)
                {
                    notificationsField.IsChecked = enabled;
                }

                SaveWindowPreferences();
            }

            async Task ExecuteWorkspaceActionAsync(WorkspaceActionId action)
            {
                if (!Enum.IsDefined(action))
                {
                    throw new ArgumentOutOfRangeException(nameof(action));
                }

                Func<Task> execute = action switch
                {
                    WorkspaceActionId.ShowWindow => () =>
                    {
                        ShowWindow();
                        return Task.CompletedTask;
                    },
                    WorkspaceActionId.OpenApplications => OpenAppsAsync,
                    WorkspaceActionId.OpenSettings => OpenSettingsAsync,
                    WorkspaceActionId.OpenAbout => OpenAboutAsync,
                    WorkspaceActionId.ToggleLifecycleNotifications => () =>
                    {
                        SetNotifications(!this._preferences.Notifications);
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

            void ExecuteAppearanceAction(AppearanceActionId action, string value)
            {
                if (!Enum.IsDefined(action))
                {
                    throw new ArgumentOutOfRangeException(nameof(action));
                }

                Action<string> apply = action switch
                {
                    AppearanceActionId.SetTheme => SetTheme,
                    AppearanceActionId.SetOverviewViewMode => SetOverviewViewMode
                };
                apply(value);
            }

            void SetTheme(string theme)
            {
                if (this._preferences.Theme == theme)
                {
                    return;
                }

                this._preferences = this._preferences with { Theme = theme };
                this.ApplyTheme();
                SynchronizeTheme();
                if (themeField is not null)
                {
                    themeField.SelectedItem = theme;
                }

                SaveWindowPreferences();
            }

            void SynchronizeTheme()
            {
                statusBar.SelectTheme(this._preferences.Theme);
                foreach (var (name, item) in themeItems)
                {
                    item.IsChecked = name == this._preferences.Theme;
                }
            }

            void SetOverviewViewMode(string mode)
            {
                if (this._preferences.OverviewViewMode == mode)
                {
                    return;
                }

                this._preferences = this._preferences with { OverviewViewMode = mode };
                statusBar.SelectViewMode(mode);
                if (overviewViewField is not null)
                {
                    overviewViewField.SelectedItem = mode;
                }

                this._applyOverviewViewMode?.Invoke(mode);
                SaveWindowPreferences();
            }

            void SaveWindowPreferences()
            {
                if (window.IsVisible && window.WindowState == WindowState.Normal)
                {
                    var screen = window.Screens.ScreenFromWindow(window);
                    var monitorId = MonitorIdentity.GetDevicePath(screen?.TryGetPlatformHandle()?.Handle ?? 0);
                    var workArea = monitorId is not null ? screen?.WorkingArea : null;
                    var position = window.Position;
                    this._preferences = this._preferences with
                    {
                        Width = Math.Max(window.Bounds.Width, window.MinWidth),
                        Height = Math.Max(window.Bounds.Height, window.MinHeight),
                        X = position.X,
                        Y = position.Y,
                        Maximized = false,
                        MonitorId = monitorId,
                        MonitorOffsetX = position.X - workArea?.X,
                        MonitorOffsetY = position.Y - workArea?.Y
                    };
                }
                else if (this._preferences.Maximized)
                {
                    this._preferences = this._preferences with { Maximized = false };
                }

                try
                {
                    this._preferences.Save(this._preferencesPath);
                    if (tray is not null)
                    {
                        tray.ToolTipText = TrayHint;
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logging?.Factory.CreateLogger<DesktopApp>()
                        .LogError(
                            "Desktop preferences could not be saved ({ErrorType}, {ErrorCode})",
                            exception.GetType().Name,
                            exception.HResult
                        );
                    if (tray is not null)
                    {
                        tray.ToolTipText = $"ProcessYard · Could not save desktop preferences: {exception.Message}";
                    }
                }
            }

            void ShowWindow()
            {
                desktop.MainWindow ??= window;
                window.Show();
                if (window.WindowState == WindowState.Minimized)
                {
                    window.WindowState = WindowState.Normal;
                }

                window.Activate();
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void ApplyTheme() => this.RequestedThemeVariant = this._preferences.Theme switch
    {
        DesktopThemeNames.Light => ThemeVariant.Light,
        DesktopThemeNames.WarmLight => WarmLight,
        DesktopThemeNames.Dark => ThemeVariant.Dark,
        _ => ThemeVariant.Default
    };

    private void SetDashboard(Control dashboard)
    {
        var shell = this._shell!;
        if (ReferenceEquals(shell.Page, this._dashboard) && shell.Page is not WorkspacePage)
        {
            shell.Page = dashboard;
        }

        this._dashboard = dashboard;
    }

    private void ShowDashboard()
    {
        this._shell!.Page = this._dashboard;
        this._shell.UpdateNavigationSelection(false);
    }

    private void ShowPage(WorkspacePage page, bool settings = false, Func<Task>? returnTo = null)
    {
        var shell = this._shell!;
        shell.Page = page;
        shell.UpdateNavigationSelection(settings);
        page.Completed += async saved =>
        {
            if (ReferenceEquals(shell.Page, page) && (saved || await this.CanLeavePageAsync()))
            {
                if (returnTo is null)
                {
                    this.ShowDashboard();
                }
                else
                {
                    await returnTo();
                }
            }
        };
    }

    private async Task<bool> CanLeavePageAsync(Action? activate = null)
    {
        if (this._shell?.HasPrompt == true)
        {
            return false;
        }

        if (this._shell?.Page is not WorkspacePage page)
        {
            return true;
        }

        if (page.IsSaving || this._confirmingDeparture)
        {
            return false;
        }

        if (!page.HasChanges)
        {
            return true;
        }

        this._confirmingDeparture = true;
        try
        {
            activate?.Invoke();
            return await this._shell.ShowPromptAsync(
                "Discard changes",
                Text("Leave this page and discard your unsaved changes?"),
                "Discard",
                actionHint: "Leave this page and discard your unsaved changes."
            );
        }
        finally
        {
            this._confirmingDeparture = false;
        }
    }

    private static Button Command(string label, Func<Task> execute, Func<string?>? unavailable = null, Func<string?>? hint = null)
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

    private static SelectableTextBlock Text(string value) => new() { Text = value, TextWrapping = TextWrapping.Wrap };
}
