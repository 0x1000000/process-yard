using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using ProcessYard.App.Hosting;
using ProcessYard.App.Settings;

namespace ProcessYard.App.Workspace.Status;

internal sealed partial class StatusBar : UserControl
{
    private const int McpCountRefreshMilliseconds = 250;

    private readonly (Button Button, string Theme)[] _themeButtons;

    internal StatusBar(McpServer? mcp)
    {
        this.InitializeComponent();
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
                McpListenerState.PortError or McpListenerState.InvalidToken => "YardDanger",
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
}
