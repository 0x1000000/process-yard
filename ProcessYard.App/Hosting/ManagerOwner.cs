using ProcessYard.Core;
using ProcessYard.Core.Runtime;

namespace ProcessYard.App.Hosting;

internal sealed class ManagerOwner(ManagerSession session, McpServer mcp) : IAsyncDisposable
{
    private Task? _disposal;

    internal McpServer Mcp { get; } = mcp;

    internal CatalogStore Catalog => session.Catalog;

    internal RuntimeManager Runtime => session.Runtime;

    internal ManagedApplications Applications { get; } = new(session.Catalog, session.Runtime);

    internal void DisposeAfterDesktopExit()
    {
        // The dispatcher has stopped pumping messages. Cleanup must not capture its synchronization context.
        Task.Run(async () => await this.DisposeAsync()).GetAwaiter().GetResult();
    }

    public ValueTask DisposeAsync() => new(this._disposal ??= this.DisposeCoreAsync());

    private async Task DisposeCoreAsync()
    {
        try
        {
            await this.Mcp.DisposeAsync();
        }
        finally
        {
            await session.DisposeAsync();
        }
    }
}
