using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;
using ProcessYard.Automation;
using ProcessYard.Core;
using ProcessYard.Core.Preferences;
using ProcessYard.Core.Runtime;

namespace ProcessYard.App.Hosting;

internal sealed class McpServer(
    ManagerSession session,
    Action shutdown,
    ILoggerFactory logging,
    bool elevated) : IAsyncDisposable
{
    private readonly SemaphoreSlim _transition = new(1);
    private readonly ILogger<McpServer> _logger = logging.CreateLogger<McpServer>();
    private WebApplication? _host;
    private ManagerSettings? _listeningSettings;
    private bool _disposed;

    internal event Action? Changed;

    internal McpServerStatus Status { get; } = new(session.Settings.Binding);

    internal McpInteractionLog Interactions { get; } = new(session.Settings.RetainedLines, session.Settings.RetainedCharacters);

    internal string? SessionToken { get; private set; }

    internal bool IsChanging { get; private set; }

    internal bool HasPendingListenerSettings(ManagerSettings saved) =>
        this._listeningSettings is { } active &&
        (active.Binding != saved.Binding || (!elevated && active.Token != saved.Token));

    internal Task StartAutomaticallyAsync() =>
        session.Settings.AutomationEnabled ? this.StartAsync(session.Settings) : Task.CompletedTask;

    internal async Task StartAsync(ManagerSettings saved)
    {
        // A queued start must finish even if desktop shutdown is waiting on the UI thread.
        await this._transition.WaitAsync().ConfigureAwait(false);
        try
        {
            if (this._disposed || this._host is not null)
            {
                return;
            }

            this.IsChanging = true;
            this.Status.SetBinding(saved.Binding);
            this.Changed?.Invoke();
            try
            {
                // The saved profile credential is readable by ordinary processes.
                var sessionToken = elevated ? ManagerSettingsStore.GenerateToken() : null;
                var settings = sessionToken is null ? saved : saved with { Token = sessionToken };
                // Publish the bind result and release the lifecycle gate without waiting for the UI thread.
                this._host = await AutomationHost.StartAsync(
                    session.Catalog, settings, session.Runtime, shutdown, this.Interactions, logging, this.Status.CountRequest
                ).ConfigureAwait(false);
                this._listeningSettings = saved;
                this.SessionToken = sessionToken;
                this.Status.State = McpListenerState.Listening;
                if (elevated)
                {
                    this._logger.LogInformation("MCP is listening with a temporary administrator-session token");
                }
            }
            catch (Exception exception) when (exception is IOException or SocketException && McpServerStatus.IsPortError(exception))
            {
                this.Status.State = McpListenerState.PortError;
                this._logger.LogError("MCP could not listen on TCP port {Port} ({ErrorCode})",
                    this.Status.Endpoint?.Port, exception.HResult);
            }
            catch (Exception exception)
            {
                this._logger.LogError("MCP could not start ({ErrorType}, {ErrorCode})",
                    exception.GetType().Name, exception.HResult);
                throw;
            }
            finally
            {
                this.IsChanging = false;
                this.Changed?.Invoke();
            }
        }
        finally
        {
            this._transition.Release();
        }
    }

    internal Task StopAsync() => this.StopAsync(dispose: false);

    public ValueTask DisposeAsync() => new(this.StopAsync(dispose: true));

    private async Task StopAsync(bool dispose)
    {
        // A queued stop may share this gate with disposal after the UI dispatcher stops.
        await this._transition.WaitAsync().ConfigureAwait(false);
        try
        {
            this._disposed |= dispose;
            if (this._host is not { } host)
            {
                return;
            }

            this.IsChanging = true;
            this.Changed?.Invoke();
            this._host = null;
            try
            {
                try
                {
                    // Continue to host disposal even if desktop shutdown is waiting synchronously.
                    await host.StopAsync().ConfigureAwait(false);
                }
                finally
                {
                    // Clear listener state and release the lifecycle gate without the UI dispatcher.
                    await host.DisposeAsync().ConfigureAwait(false);
                }

                this._logger.LogInformation("Local automation stopped");
            }
            catch (Exception exception)
            {
                this._logger.LogError("MCP could not stop ({ErrorType}, {ErrorCode})",
                    exception.GetType().Name, exception.HResult);
                throw;
            }
            finally
            {
                this._listeningSettings = null;
                this.SessionToken = null;
                this.Status.State = McpListenerState.Disabled;
                this.IsChanging = false;
                this.Changed?.Invoke();
            }
        }
        finally
        {
            this._transition.Release();
        }
    }
}
