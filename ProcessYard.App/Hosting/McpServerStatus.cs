using System.Net;
using System.Net.Sockets;
using ProcessYard.Core.Preferences;

namespace ProcessYard.App.Hosting;

internal sealed class McpServerStatus(string binding)
{
    private long _requests;

    internal IPEndPoint? Endpoint { get; } =
        ManagerSettingsValidation.TryGetBinding(binding, out var address, out var port) && address is not null
            ? new(address, port)
            : null;

    internal McpListenerState State { get; set; }

    internal long Requests => Interlocked.Read(ref this._requests);

    internal void CountRequest() => Interlocked.Increment(ref this._requests);

    internal static bool IsPortError(Exception exception) =>
        exception is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied
            or SocketError.AddressNotAvailable } ||
        exception.InnerException is { } cause && IsPortError(cause);
}
