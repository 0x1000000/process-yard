using System.ComponentModel;
using Microsoft.Extensions.Logging;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace ProcessYard.App.Hosting;

internal sealed class ShutdownPipe : IDisposable
{
    private const string PipeNamePrefix = "ProcessYard.Shutdown.";
    private const byte ShutdownRequest = 1;
    private const int RequestTimeoutSeconds = 5;
    private const int TokenElevationInformationClass = 20;

    private readonly CancellationTokenSource _stop = new();
    private readonly Task _listener;

    private ShutdownPipe(NamedPipeServerStream pipe, bool elevated, Action shutdown, ILogger? logger)
    {
        this._listener = ListenAsync(pipe, elevated, shutdown, this._stop.Token, logger);
    }

    internal static string GetName(int processId) => PipeNamePrefix + processId.ToString(
        System.Globalization.CultureInfo.InvariantCulture
    );

    internal static ShutdownPipe? TryStart(string name, Action shutdown, ILogger? logger = null)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User ?? throw new InvalidOperationException("The process has no Windows user SID.");
            var elevated = IsElevated(identity);
            var security = new PipeSecurity();
            security.AddAccessRule(
                new PipeAccessRule(
                    new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                    PipeAccessRights.FullControl,
                    AccessControlType.Deny
                )
            );
            security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
            var pipe = NamedPipeServerStreamAcl.Create(
                name,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                0,
                0,
                security
            );
            return new ShutdownPipe(pipe, elevated, shutdown, logger);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            logger?.LogError("Shutdown pipe could not start ({ErrorType}, {ErrorCode})", error.GetType().Name, error.HResult);
            return null;
        }
    }

    public void Dispose()
    {
        this._stop.Cancel();
        this._listener.GetAwaiter().GetResult();
        this._stop.Dispose();
    }

    private static async Task ListenAsync(
        NamedPipeServerStream pipe,
        bool elevated,
        Action shutdown,
        CancellationToken cancellationToken,
        ILogger? logger)
    {
        using (pipe)
        {
            try
            {
                var request = new byte[1];
                while (true)
                {
                    // Keep accepting shutdown requests independently of the desktop dispatcher.
                    await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        timeout.CancelAfter(TimeSpan.FromSeconds(RequestTimeoutSeconds));
                        // Validate the request on the pipe worker. The shutdown callback posts to the UI thread.
                        if (await pipe.ReadAsync(request, timeout.Token).ConfigureAwait(false) == 1 &&
                            request[0] == ShutdownRequest && IsMatchingClient(pipe, elevated))
                        {
                            logger?.LogDebug("Shutdown pipe accepted a request");
                            shutdown();
                        }
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        // An idle client must release the pipe for the next request.
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
                    {
                        logger?.LogWarning(
                            "Shutdown pipe could not handle a request ({ErrorType}, {ErrorCode})",
                            error.GetType().Name,
                            error.HResult
                        );
                    }
                    finally
                    {
                        pipe.Disconnect();
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The desktop is exiting.
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logger?.LogError(
                    "Shutdown pipe stopped unexpectedly ({ErrorType}, {ErrorCode})",
                    error.GetType().Name,
                    error.HResult
                );
            }
        }
    }

    private static bool IsMatchingClient(NamedPipeServerStream pipe, bool elevated)
    {
        var matches = false;
        pipe.RunAsClient(() =>
            {
                using var identity = WindowsIdentity.GetCurrent(ifImpersonating: true);
                matches = identity is not null && IsElevated(identity) == elevated;
            }
        );
        return matches;
    }

    private static bool IsElevated(WindowsIdentity identity)
    {
        if (!GetTokenInformation(identity.AccessToken, TokenElevationInformationClass, out var elevated, sizeof(int), out _))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return elevated != 0;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        SafeAccessTokenHandle token,
        int informationClass,
        out int information,
        int length,
        out int returnLength);
}