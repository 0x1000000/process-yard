using Avalonia.Threading;
using ProcessYard.Core.Runtime;

namespace ProcessYard.App.Settings;

internal sealed class LifecycleNotifications : IDisposable
{
    private const int ObserveIntervalMilliseconds = 750;
    private static readonly TimeSpan DisplayDuration = TimeSpan.FromSeconds(3);
    private readonly Workspace.DesktopShell _shell;
    private readonly ManagedApplications? _applications;
    private readonly Func<bool> _enabled;
    private readonly LifecycleNoticeTracker _tracker = new();
    private readonly DispatcherTimer _observe = new() { Interval = TimeSpan.FromMilliseconds(ObserveIntervalMilliseconds) };
    private readonly DispatcherTimer _dismiss = new() { Interval = DisplayDuration };

    internal LifecycleNotifications(Workspace.DesktopShell shell, ManagedApplications? applications, Func<bool> enabled)
    {
        this._shell = shell;
        this._applications = applications;
        this._enabled = enabled;
        this._observe.Tick += (_, _) => this.Observe();
        this._dismiss.Tick += (_, _) => this.ClearNotice();
        this.Observe();
        this._observe.Start();
    }

    public void Dispose()
    {
        this._observe.Stop();
        this.ClearNotice();
    }

    private void Observe()
    {
        if (this._applications is not { } applications)
        {
            return;
        }

        var rows = applications.List();
        var observations = rows.Select(row => applications.ReadRuntime(row.Occurrence.Id)).OfType<RunSnapshot>();
        var notices = this._tracker.Observe(observations, this._enabled());
        if (notices.Count == 0)
        {
            return;
        }

        var names = rows.Where(static row => row.Occurrence.TargetId is null)
            .ToDictionary(static row => row.Occurrence.Id, static row => row.Name, StringComparer.OrdinalIgnoreCase);
        this.Show(
            string.Join(
                Environment.NewLine,
                notices.Select(notice => $"{names.GetValueOrDefault(notice.TargetId, notice.TargetId)}: {notice.Message}")
            )
        );
    }

    private void Show(string message)
    {
        this.ClearNotice();
        if (!this._shell.IsEffectivelyVisible)
        {
            return;
        }

        this._shell.ShowNotice(message);
        this._dismiss.Start();
    }

    private void ClearNotice()
    {
        this._dismiss.Stop();
        this._shell.ShowNotice(null);
    }
}