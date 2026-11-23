using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using ProcessYard.App.Workspace;
using ProcessYard.Core.Automation;

namespace ProcessYard.App.Settings;

internal sealed class McpInteractionPage : WorkspacePage
{
    private readonly TextBlock _status = new();
    private readonly SelectableTextBlock _output = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private const int RefreshIntervalSeconds = 1;
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(RefreshIntervalSeconds) };
    private readonly Button _follow = new() { Content = "Pause follow" };
    private readonly ScrollViewer _scroll;
    private readonly McpInteractionLog? _interactions;
    private bool _following = true;

    internal McpInteractionPage(McpInteractionLog? interactions)
    {
        this._interactions = interactions;
        var copy = new Button { Content = "Copy" };
        DesktopApp.SetCommandHint(copy, "Copy the displayed MCP interaction log to the clipboard.");
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(this._output.Text ?? "");
            }
        };
        var clear = new Button { Content = "Clear" };
        DesktopApp.SetCommandHint(clear, "Clear the recorded MCP interactions.");
        clear.Click += (_, _) =>
        {
            this._interactions?.Clear();
            this.Read();
        };
        UpdateFollowHint();
        this._follow.Click += (_, _) =>
        {
            this._following = !this._following;
            this._follow.Content = this._following ? "Pause follow" : "Resume follow";
            UpdateFollowHint();
            if (this._following)
            {
                this.Read();
                this.ScrollToLatest();
                this._refresh.Start();
            }
            else
            {
                this._refresh.Stop();
            }
        };
        var content = new DockPanel { Margin = new Thickness(16), LastChildFill = true };
        var controls = new StackPanel
        {
            Children =
            {
                this._status,
                new TextBlock { Text = "Interaction details can contain application paths and output." },
                new ActionStrip { Children = { copy, clear, this._follow } }
            }
        };
        DockPanel.SetDock(controls, Dock.Top);
        content.Children.Add(controls);
        this._scroll = new ScrollViewer { Content = this._output };
        content.Children.Add(this._scroll);
        this.BuildPage("MCP interactions", content);
        this._refresh.Tick += (_, _) => this.Read();
        this.AttachedToVisualTree += (_, _) =>
        {
            if (this._following)
            {
                this._refresh.Start();
            }

            this.Read();
        };
        this.DetachedFromVisualTree += (_, _) => this._refresh.Stop();

        void UpdateFollowHint() => DesktopApp.SetCommandHint(
            this._follow,
            this._following
                ? "Pause automatic refresh and scrolling of the MCP interaction log."
                : "Refresh the MCP interaction log and follow new entries."
        );
    }

    private void Read()
    {
        var entries = this._interactions?.Read() ?? [];
        this._status.Text = this._interactions is null ? "Automation disabled" : "Automation enabled";
        var text = string.Join(
            Environment.NewLine + Environment.NewLine,
            entries.Select(static entry => string.Create(
                    CultureInfo.InvariantCulture,
                    $"[{entry.Timestamp:O}] {entry.Operation} {entry.Tool} · request {entry.RequestId} · {entry.DurationMilliseconds:F1} ms · {(entry.Succeeded ? "Success" : "Failure")}\n{entry.Arguments}\n{entry.Result}{(entry.Truncated ? "\n[truncated]" : "")}"
                )
            )
        );
        if (this._output.Text != text)
        {
            this._output.Text = text;
            if (this._following)
            {
                this.ScrollToLatest();
            }
        }
    }

    private void ScrollToLatest()
        => Dispatcher.UIThread.Post(
            () =>
            {
                if (this._following)
                {
                    this._scroll.ScrollToEnd();
                }
            },
            DispatcherPriority.Background
        );
}