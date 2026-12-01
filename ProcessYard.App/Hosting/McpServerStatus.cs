using System.Net;
using System.Net.Sockets;
using ProcessYard.Core.Preferences;

namespace ProcessYard.App.Hosting;

internal sealed class McpServerStatus(string binding)
{
    private long _requests;

    internal IPEndPoint? Endpoint { get; private set; } = ParseEndpoint(binding);

    internal void SetBinding(string binding) => this.Endpoint = ParseEndpoint(binding);

    internal McpListenerState State { get; set; }

    internal long Requests => Interlocked.Read(ref this._requests);

    internal void CountRequest() => Interlocked.Increment(ref this._requests);

#pragma warning disable CS8524 // The server assigns only named listener states.
    internal static string Label(McpListenerState state) => state switch
    {
        McpListenerState.Listening => "Listening",
        McpListenerState.PortError => "Port Error",
        McpListenerState.InvalidToken => "Invalid MCP token",
        McpListenerState.Disabled => "Disabled"
    };
#pragma warning restore CS8524

    private static IPEndPoint? ParseEndpoint(string binding) =>
        ManagerSettingsValidation.TryGetBinding(binding, out var address, out var port) && address is not null
            ? new(address, port)
            : null;

    internal static bool IsPortError(Exception exception) =>
        exception is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied
            or SocketError.AddressNotAvailable } ||
        exception.InnerException is { } cause && IsPortError(cause);
}
