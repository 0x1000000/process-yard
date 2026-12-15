using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using ProcessYard.App.Actions.Enums;
using ProcessYard.App.Actions.Models;
using ProcessYard.App.Actions.Services;
using ProcessYard.App.Hosting;
using ProcessYard.Core;

namespace ProcessYard.App.Workspace;

internal static class AutoStart
{
    internal static void Schedule(ManagerOwner owner, ILogger? logger, Func<bool> isExiting)
    {
        Dispatcher.UIThread.Post(() =>
            {
                if (isExiting())
                {
                    return;
                }

                var actions = new CatalogActionService(owner.Runtime);
                var topology = new CatalogTopology(owner.Catalog.Current);

                foreach (var (id, isGroup) in topology.AutoStartItems())
                {
                    // Dispatch in tree order without waiting for earlier preparations or launches.
                    _ = StartItemAsync(isGroup ? CatalogActionSubject.Folder(id) : CatalogActionSubject.Entry(id));
                }

                async Task StartItemAsync(CatalogActionSubject subject)
                {
                    try
                    {
                        await actions.ExecuteLifecycleAsync(subject, CatalogActionId.Start, CancellationToken.None);
                    }
                    catch (OperationCanceledException) when (isExiting())
                    {
                        // Shutdown cancels active starts.
                    }
                    catch (Exception exception)
                    {
                        logger?.LogError(exception, "Auto Start failed for {ItemId}", subject.Id);
                    }
                }
            }
        );
    }
}