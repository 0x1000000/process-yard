using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ProcessYard.App.Actions;
using ProcessYard.App.Actions.Enums;
using ProcessYard.App.Actions.Models;
using ProcessYard.App.Actions.Services;
using ProcessYard.App.Hosting;
using ProcessYard.Core.Runtime;

namespace ProcessYard.App.Workspace;

internal sealed class TrayCatalog : IDisposable
{
    private const int CatalogIndex = 1;
    private readonly NativeMenu _menu;
    private readonly ManagerOwner _owner;
    private readonly CatalogActionService _service;

    private readonly Dictionary<LifecycleAppearance, Bitmap> _icons = Enum.GetValues<LifecycleAppearance>()
        .ToDictionary(static appearance => appearance, TrayLifecycleMenu.CreateIcon);

    private readonly List<Action> _refreshActions = [];
    private readonly CancellationTokenSource _subscription = new();
    private readonly CancellationToken _token;
    private int _catalogItemCount;

    internal TrayCatalog(NativeMenu menu, ManagerOwner owner)
    {
        this._menu = menu;
        this._owner = owner;
        this._service = new CatalogActionService(owner.Runtime);
        this._token = this._subscription.Token;
        this.RefreshCatalog();
        owner.Applications.CatalogChanged += this.OnCatalogChanged;
        _ = this.WatchRuntimeAsync();
    }

    public void Dispose()
    {
        this._owner.Applications.CatalogChanged -= this.OnCatalogChanged;
        this._subscription.Cancel();
        this._subscription.Dispose();

        foreach (var icon in this._icons.Values)
        {
            icon.Dispose();
        }
    }

    private void OnCatalogChanged() => Dispatcher.UIThread.Post(() =>
        {
            if (!this._token.IsCancellationRequested)
            {
                RefreshCatalog();
            }
        }
    );

    private async Task WatchRuntimeAsync()
    {
        try
        {
            while (!this._token.IsCancellationRequested)
            {
                var change = this._owner.Applications.WaitForRuntimeChangeAsync(this._token);
                await Dispatcher.UIThread.InvokeAsync(RefreshStates, DispatcherPriority.Normal, this._token);
                await change;
            }
        }
        catch (OperationCanceledException) when (this._token.IsCancellationRequested)
        {
        }
    }

    private void RefreshStates()
    {
        foreach (var refresh in this._refreshActions)
        {
            refresh();
        }
    }

    private void RefreshCatalog()
    {
        var catalog = this._owner.Catalog.Current;
        var groups = catalog.Groups.ToLookup(group => group.GroupBehavior?.GroupId, StringComparer.OrdinalIgnoreCase);
        var apps = this._owner.Applications.List(catalog)
            .ToLookup(row => row.Occurrence.GroupBehavior?.GroupId, StringComparer.OrdinalIgnoreCase);

        for (var index = 0; index < this._catalogItemCount; index++)
        {
            this._menu.Items.RemoveAt(CatalogIndex);
        }

        this._catalogItemCount = 0;
        this._refreshActions.Clear();

        if (groups.Contains(null) || apps.Contains(null))
        {
            this._menu.Items.Insert(CatalogIndex + this._catalogItemCount++, new NativeMenuItemSeparator());

            foreach (var entry in Entries(null))
            {
                this._menu.Items.Insert(CatalogIndex + this._catalogItemCount++, entry);
            }
        }

        RefreshStates();

        IEnumerable<NativeMenuItem> Entries(string? parentId)
        {
            foreach (var app in apps[parentId])
            {
                yield return AppMenu(app);
            }

            foreach (var group in groups[parentId])
            {
                var submenu = new NativeMenu();
                var hasChildren = groups.Contains(group.Id) || apps.Contains(group.Id);
                AddLifecycle(
                    submenu: submenu,
                    subject: CatalogActionSubject.Folder(group.Id),
                    startLabel: "Start",
                    separator: hasChildren ? new NativeMenuItemSeparator() : null
                );

                if (hasChildren)
                {
                    foreach (var entry in Entries(group.Id))
                    {
                        submenu.Items.Add(entry);
                    }
                }

                yield return new NativeMenuItem(group.Name) { Menu = submenu };
            }
        }
    }

    private NativeMenuItem AppMenu(ManagedApplicationRow app)
    {
        var submenu = new NativeMenu();
        AddLifecycle(submenu, CatalogActionSubject.Entry(app.Occurrence.Id), app.Target.RunApplication ? "Start" : "Run");
        return new NativeMenuItem(app.Name) { Menu = submenu };
    }

    private void AddLifecycle(
        NativeMenu submenu,
        CatalogActionSubject subject,
        string startLabel,
        NativeMenuItemSeparator? separator = null)
    {
        this._refreshActions.Add(
            TrayLifecycleMenu.Add(
                menu: submenu,
                describe: () => this._service.Describe(subject, startLabel),
                execute: id => this._token.IsCancellationRequested
                    ? Task.CompletedTask
                    : this._service.ExecuteLifecycleAsync(subject, id, this._token),
                separator: separator,
                iconFor: appearance => this._icons[appearance]
            )
        );
    }
}