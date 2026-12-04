using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using ProcessYard.App.Hosting;
using ProcessYard.App.Actions;
using ProcessYard.App.Actions.Enums;
using ProcessYard.App.Actions.Models;
using ProcessYard.App.Actions.Services;
using ProcessYard.Core.Runtime;

namespace ProcessYard.App.Workspace;

internal sealed partial class DesktopApp
{
    private static void PopulateTrayCatalog(NativeMenu menu, ManagerOwner owner, IClassicDesktopStyleApplicationLifetime desktop)
    {
        const int catalogIndex = 1;
        var catalogItemCount = 0;
        var service = new CatalogActionService(owner.Runtime);
        var icons = Enum.GetValues<LifecycleAppearance>()
            .ToDictionary(static appearance => appearance, TrayLifecycleMenu.CreateIcon);
        var refreshActions = new List<Action>();
        var subscription = new CancellationTokenSource();
        var token = subscription.Token;
        RefreshCatalog();
        owner.Applications.CatalogChanged += OnCatalogChanged;
        desktop.Exit += (_, _) =>
        {
            owner.Applications.CatalogChanged -= OnCatalogChanged;
            subscription.Cancel();
            subscription.Dispose();
            foreach (var icon in icons.Values)
            {
                icon.Dispose();
            }
        };
        _ = WatchRuntimeAsync();

        void OnCatalogChanged() => Dispatcher.UIThread.Post(() =>
            {
                if (!token.IsCancellationRequested)
                {
                    RefreshCatalog();
                }
            }
        );

        async Task WatchRuntimeAsync()
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var change = owner.Applications.WaitForRuntimeChangeAsync(token);
                    await Dispatcher.UIThread.InvokeAsync(RefreshStates, DispatcherPriority.Normal, token);
                    await change;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
        }

        void RefreshStates()
        {
            foreach (var refresh in refreshActions)
            {
                refresh();
            }
        }

        void RefreshCatalog()
        {
            var catalog = owner.Catalog.Current;
            var groups = catalog.Groups.ToLookup(group => group.GroupBehavior?.GroupId, StringComparer.OrdinalIgnoreCase);
            var apps = owner.Applications.List(catalog)
                .ToLookup(row => row.Occurrence.GroupBehavior?.GroupId, StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < catalogItemCount; index++)
            {
                menu.Items.RemoveAt(catalogIndex);
            }

            catalogItemCount = 0;
            refreshActions.Clear();
            if (groups.Contains(null) || apps.Contains(null))
            {
                menu.Items.Insert(catalogIndex + catalogItemCount++, new NativeMenuItemSeparator());
                foreach (var entry in Entries(null))
                {
                    menu.Items.Insert(catalogIndex + catalogItemCount++, entry);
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
                        submenu,
                        CatalogActionSubject.Folder(group.Id),
                        "Start",
                        hasChildren ? new NativeMenuItemSeparator() : null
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

        NativeMenuItem AppMenu(ManagedApplicationRow app)
        {
            var submenu = new NativeMenu();
            AddLifecycle(submenu, CatalogActionSubject.Entry(app.Occurrence.Id), app.Target.RunApplication ? "Start" : "Run");
            return new NativeMenuItem(app.Name) { Menu = submenu };
        }

        void AddLifecycle(
            NativeMenu submenu,
            CatalogActionSubject subject,
            string startLabel,
            NativeMenuItemSeparator? separator = null)
        {
            refreshActions.Add(
                TrayLifecycleMenu.Add(
                    submenu,
                    () => service.Describe(subject, startLabel),
                    id => token.IsCancellationRequested ? Task.CompletedTask : service.ExecuteLifecycleAsync(subject, id, token),
                    separator,
                    appearance => icons[appearance]
                )
            );
        }
    }
}