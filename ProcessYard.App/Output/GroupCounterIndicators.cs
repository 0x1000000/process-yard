using Avalonia.Automation;
using Avalonia.Controls;
using ProcessYard.App.Workspace;
using ProcessYard.Core.Runtime;

namespace ProcessYard.App.Output;

internal sealed class GroupCounterIndicators : WrapPanel
{
    private const string StoppedStyleClass = "stopped-counter";

    private GroupCounters? _previous;

    internal GroupCounterIndicators()
    {
        this.ItemSpacing = 7;
        this.LineSpacing = 3;
        this.IsVisible = false;
    }

    internal void Update(GroupCounters counts)
    {
        if (this._previous is { } previous && previous.Rows == counts.Rows && previous.Running == counts.Running &&
            previous.Stopped == counts.Stopped && previous.Completed == counts.Completed && previous.Failed == counts.Failed &&
            previous.Preparing == counts.Preparing && previous.Scheduled == counts.Scheduled &&
            previous.Stopping == counts.Stopping && previous.WaitingAfterSuccess == counts.WaitingAfterSuccess &&
            previous.Cancelled == counts.Cancelled && previous.NotRun == counts.NotRun &&
            previous.HasApplication == counts.HasApplication)
        {
            return;
        }

        this._previous = counts;
        this.IsVisible = counts.Rows > 0;
        this.Children.Clear();
        var waiting = counts.WaitingAfterSuccess;
        var running = counts.Running - waiting;
        Add("StatusDot", "running", running, running == 0 ? "secondary" : "running", counts.HasApplication);
        Add("Stop", "stopped", counts.Stopped, counts.Stopped == 0 ? "secondary" : StoppedStyleClass, counts.HasApplication);
        Add("Pause", "waiting after success", waiting, "waiting");
        Add("Check", "completed", counts.Completed, "running");
        Add("Refresh", "pending or in progress", counts.Scheduled + counts.Preparing + counts.Stopping, "transition");
        Add("Failure", "failed", counts.Failed, "failed");
        Add("Cancel", "cancelled", counts.Cancelled, "secondary");
        Add("NotRun", "not run yet", counts.NotRun, "secondary");

        void Add(string icon, string state, int count, string style, bool showZero = false)
        {
            if (count <= 0 && !showZero)
            {
                return;
            }

            var label = $"{count} {state}";
            var glyph = InterfaceIcon.Create(icon);
            glyph.Classes.Add("tree-status-icon");
            glyph.Classes.Add(style);
            var text = new TextBlock
            {
                Text = count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Classes = { "secondary", style },
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            var indicator = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Focusable = true,
                Background = Avalonia.Media.Brushes.Transparent,
                Children = { glyph, text }
            };
            AutomationProperties.SetName(indicator, label);
            DesktopApp.SetCommandHint(
                indicator,
                state switch
                {
                    "waiting after success" => $"{count} still running after a success marker",
                    "pending or in progress" => $"{count} queued, preparing, or stopping",
                    _ => label
                }
            );
            this.Children.Add(indicator);
        }
    }
}