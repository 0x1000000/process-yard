using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ProcessYard.App.Hosting;
using ProcessYard.App.Settings;

namespace ProcessYard.App.Workspace;

internal sealed partial class DesktopShell : UserControl
{
    private const int McpCountRefreshMilliseconds = 250;

    private readonly (Button Button, string Theme)[] _themeButtons;

    internal DesktopShell(McpServer? mcp)
    {
        this.InitializeComponent();
        DesktopApp.SetCommandHint(this.AppsButton, "Show the application catalog and runtime details.");
        DesktopApp.SetCommandHint(this.SettingsButton, "Open Process Yard settings.");
        this._themeButtons =
        [
            (this.SystemTheme, DesktopThemeNames.System),
            (this.LightTheme, DesktopThemeNames.Light),
            (this.WarmLightTheme, DesktopThemeNames.WarmLight),
            (this.DarkTheme, DesktopThemeNames.Dark)
        ];
        DesktopApp.SetCommandHint(this.SystemTheme, "Follow the Windows theme.");
        DesktopApp.SetCommandHint(this.LightTheme, "Switch to the Light theme.");
        DesktopApp.SetCommandHint(this.WarmLightTheme, "Switch to the Warm Light theme.");
        DesktopApp.SetCommandHint(this.DarkTheme, "Switch to the Dark theme.");

        var mcpStatus = mcp?.Status;
        IDisposable? statusBinding = null;
        if (mcp is not null)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(McpCountRefreshMilliseconds) };
            timer.Tick += (_, _) => RefreshCount();
            this.AttachedToVisualTree += (_, _) =>
            {
                mcp.Changed += ServerChanged;
                RefreshServer();
                timer.Start();
            };
            this.DetachedFromVisualTree += (_, _) =>
            {
                mcp.Changed -= ServerChanged;
                timer.Stop();
            };
        }

        RefreshServer();

        void ServerChanged() => Dispatcher.UIThread.Post(RefreshServer);

        void RefreshServer()
        {
            this.McpEndpoint.Text = $"MCP Server (TCP Port: {mcpStatus?.Endpoint?.Port.ToString() ?? "—"})";
            var state = mcpStatus?.State ?? McpListenerState.Disabled;
#pragma warning disable CS8524 // The server assigns only named listener states.
            var brush = state switch
            {
                McpListenerState.Listening => "YardPositive",
                McpListenerState.PortError => "YardDanger",
                McpListenerState.Disabled => "YardMuted"
            };
#pragma warning restore CS8524
            this.McpStatusText.Text = mcp?.IsChanging == true ? "Updating…" : McpServerStatus.Label(state);
            statusBinding?.Dispose();
            statusBinding = this.McpStatusDot.Bind(Avalonia.Controls.Shapes.Shape.FillProperty, this.GetResourceObservable(brush));
            RefreshCount();
        }

        void RefreshCount() => this.McpRequestCount.Text = $"Session requests: {mcpStatus?.Requests ?? 0}";
    }

    internal Control? Page
    {
        get => this.Workspace.Content as Control;
        set => this.Workspace.Content = value;
    }

    internal bool HasPrompt => this.Prompt.IsVisible;

    internal void WireThemeButtons(Action<string> setTheme)
    {
        foreach (var (button, theme) in this._themeButtons)
        {
            button.Click += (_, _) => setTheme(theme);
        }
    }

    internal void SelectTheme(string theme)
    {
        foreach (var (button, choice) in this._themeButtons)
        {
            button.Classes.Set("selected", choice == theme);
        }
    }

    internal void ShowNotice(string? message)
    {
        this.NoticeText.Text = message;
        this.Notice.IsVisible = message is not null;
    }

    internal async Task<bool> ShowPromptAsync(
        string title,
        Control body,
        string action,
        Func<bool>? accept = null,
        bool showCancel = true,
        string? actionHint = null)
    {
        if (this.HasPrompt)
        {
            return false;
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirm = new Button { Content = action, Classes = { "command" } };
        DesktopApp.SetCommandHint(confirm, actionHint ?? $"{action} for {title.ToLowerInvariant()}.");
        confirm.Click += (_, _) =>
        {
            if (accept?.Invoke() != false)
            {
                completion.TrySetResult(true);
            }
        };
        var commands = new ActionStrip { Children = { confirm } };
        Button? cancel = null;
        if (showCancel)
        {
            cancel = new Button { Content = "Cancel", Classes = { "command" } };
            DesktopApp.SetCommandHint(cancel, "Dismiss this prompt and return to the current page (Esc).");
            cancel.Click += (_, _) => completion.TrySetResult(false);
            commands.Children.Add(cancel);
        }

        var content = new Grid { RowDefinitions = new("Auto,*,Auto"), RowSpacing = 12 };
        content.Children.Add(new TextBlock { Text = title, Classes = { "section-title" } });
        Grid.SetRow(body, 1);
        content.Children.Add(body);
        Grid.SetRow(commands, 2);
        content.Children.Add(commands);
        var card = new Border
        {
            Classes = { "card" },
            MaxWidth = 600,
            Margin = new Thickness(24),
            VerticalAlignment = VerticalAlignment.Center,
            Child = content
        };
        var overlay = new Border { Background = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0)), Child = card };
        overlay.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape)
            {
                args.Handled = true;
                completion.TrySetResult(false);
            }
        };
        var previousFocus = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        var firstButton = cancel ?? confirm;
        firstButton.Loaded += (_, _) => firstButton.Focus();
        this.ShellContent.IsEnabled = false;
        this.Prompt.Content = overlay;
        this.Prompt.IsVisible = true;
        try
        {
            return await completion.Task;
        }
        finally
        {
            this.Prompt.IsVisible = false;
            this.Prompt.Content = null;
            this.ShellContent.IsEnabled = true;
            previousFocus?.Focus();
        }
    }

    internal void SelectSettings(bool settings)
    {
        this.AppsButton.Classes.Set("selected", !settings);
        this.SettingsButton.Classes.Set("selected", settings);
    }
}
