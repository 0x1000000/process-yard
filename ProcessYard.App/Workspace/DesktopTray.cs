using Avalonia;
using Avalonia.Controls;
using ProcessYard.App.Actions.Enums;
using ProcessYard.App.Hosting;

namespace ProcessYard.App.Workspace;

internal sealed class DesktopTray : IDisposable
{
    private const string TrayHint = "ProcessYard. Right-click for app controls and settings.";
    private readonly TrayIcon _tray;
    private readonly TrayCatalog? _catalog;

    internal DesktopTray(
        WindowIcon icon,
        ManagerOwner? owner,
        DesktopAppearance appearance,
        Func<WorkspaceActionId, Task> execute)
    {
        var open = new NativeMenuItem("Open");
        var exit = new NativeMenuItem("Exit");
        var menu = new NativeMenu();
        menu.Items.Add(open);
        appearance.AddTrayItems(menu, execute);

        var settings = new NativeMenuItem("Settings");
        settings.Click += async (_, _) =>
        {
            await execute(WorkspaceActionId.ShowWindow);
            await execute(WorkspaceActionId.OpenSettings);
        };
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(settings);

        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exit);

        if (owner is not null)
        {
            this._catalog = new TrayCatalog(menu, owner);
        }

        this._tray = new TrayIcon { Icon = icon, ToolTipText = TrayHint, Menu = menu, IsVisible = true };
        open.Click += async (_, _) => await execute(WorkspaceActionId.ShowWindow);
        this._tray.Clicked += async (_, _) => await execute(WorkspaceActionId.ShowWindow);
        exit.Click += async (_, _) => await execute(WorkspaceActionId.Exit);
    }

    internal void Attach(Application application) => TrayIcon.SetIcons(application, new TrayIcons { this._tray });

    internal void ReportSaveError(string? error)
        => this._tray.ToolTipText = error is null ? TrayHint : $"ProcessYard · Could not save desktop preferences: {error}";

    public void Dispose()
    {
        this._catalog?.Dispose();
        this._tray.Dispose();
    }
}