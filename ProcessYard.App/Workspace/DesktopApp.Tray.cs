using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using ProcessYard.App.Hosting;
using ProcessYard.Core.Runtime;

namespace ProcessYard.App.Workspace;

internal sealed partial class DesktopApp
{
    private static void PopulateTrayCatalog(NativeMenu menu, ManagerOwner owner, IClassicDesktopStyleApplicationLifetime desktop)
    {
        const int catalogIndex = 1;
        var catalogItemCount = 0;
        var appActions = new List<(string Id, NativeMenuItem Start, NativeMenuItem Stop)>();
        var subscription = new CancellationTokenSource();
        var token = subscription.Token;
        RefreshCatalog();
        owner.Applications.CatalogChanged += OnCatalogChanged;
        desktop.Exit += (_, _) =>
        {
            owner.Applications.CatalogChanged -= OnCatalogChanged;
            subscription.Cancel();
            subscription.Dispose();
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
            foreach (var (id, start, stop) in appActions)
            {
                var snapshot = owner.Runtime.Get(id);
                start.IsEnabled = snapshot?.CanStart == true;
                stop.IsEnabled = snapshot?.CanStop == true;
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
            appActions.Clear();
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
                    submenu.Items.Add(Action("Start included", async () => await owner.Runtime.StartFolderAsync(group.Id)));
                    submenu.Items.Add(Action("Stop group", async () => await owner.Runtime.StopFolderAsync(group.Id)));
                    if (groups.Contains(group.Id) || apps.Contains(group.Id))
                    {
                        submenu.Items.Add(new NativeMenuItemSeparator());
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
            var id = app.Occurrence.Id;
            var submenu = new NativeMenu();
            var start = Action(
                "Start",
                async () =>
                {
                    if (owner.Runtime.Get(id)?.CanStart == true)
                    {
                        await owner.Runtime.StartAsync(id);
                    }
                }
            );
            var stop = Action(
                "Stop",
                async () =>
                {
                    if (owner.Runtime.Get(id)?.CanStop == true)
                    {
                        await owner.Runtime.StopAsync(id);
                    }
                }
            );
            appActions.Add((id, start, stop));
            submenu.Items.Add(start);
            submenu.Items.Add(stop);
            return new NativeMenuItem(app.Name) { Menu = submenu };
        }

        static NativeMenuItem Action(string label, Func<Task> run)
        {
            var item = new NativeMenuItem(label);
            item.Click += async (_, _) => await run();
            return item;
        }
    }
}