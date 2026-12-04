using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using ProcessYard.App.Actions;
using ProcessYard.App.Actions.Enums;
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
        DesktopApp.SetCommandHint(this.SystemTheme, "Switch automatically when Windows changes between light and dark mode.");
        DesktopApp.SetCommandHint(this.LightTheme, "Use the Light theme even when the Windows theme changes.");
        DesktopApp.SetCommandHint(this.WarmLightTheme, "Use the Warm Light theme even when the Windows theme changes.");
        DesktopApp.SetCommandHint(this.DarkTheme, "Use the Dark theme even when the Windows theme changes.");
        DesktopApp.SetCommandHint(this.TilesView, "Show apps and groups as cards.");
        DesktopApp.SetCommandHint(this.GridView, "Show apps and groups in compact rows.");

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
            var brush = state switch
            {
                McpListenerState.Listening => "YardPositive",
                McpListenerState.PortError or McpListenerState.InvalidToken => "YardDanger",
                McpListenerState.Disabled => "YardMuted"
            };
            this.McpStatusText.Text = mcp?.IsChanging == true ? "Updating…" : McpServerStatus.Label(state);
            statusBinding?.Dispose();
            statusBinding = this.McpStatusDot.Bind(
                Avalonia.Controls.Shapes.Shape.FillProperty,
                this.GetResourceObservable(brush)
            );
            RefreshCount();
        }

        void RefreshCount() => this.McpRequestCount.Text = $"Session requests: {mcpStatus?.Requests ?? 0}";
    }

    internal void WireAppearanceButtons(Action<AppearanceActionId, string> execute)
    {
        foreach (var (button, theme) in this._themeButtons)
        {
            button.Click += (_, _) => execute(AppearanceActionId.SetTheme, theme);
        }

        this.TilesView.Click += (_, _) => execute(AppearanceActionId.SetOverviewViewMode, OverviewViewModes.Tiles);
        this.GridView.Click += (_, _) => execute(AppearanceActionId.SetOverviewViewMode, OverviewViewModes.Grid);
    }

    internal void SelectTheme(string theme)
    {
        foreach (var (button, choice) in this._themeButtons)
        {
            button.Classes.Set("selected", choice == theme);
        }
    }

    internal void SelectViewMode(string mode)
    {
        Select(this.TilesView, mode == OverviewViewModes.Tiles);
        Select(this.GridView, mode == OverviewViewModes.Grid);

        static void Select(Button button, bool selected)
        {
            button.Classes.Set("selected", selected);
            AutomationProperties.SetItemStatus(button, selected ? "Selected" : "");
        }
    }
}