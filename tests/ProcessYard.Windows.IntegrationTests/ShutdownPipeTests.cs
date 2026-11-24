using System.IO.Pipes;
using System.Security.Principal;
using ProcessYard.App.Hosting;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class ShutdownPipeTests
{
    private const byte ShutdownRequest = 1;
    private const int TimeoutSeconds = 5;

    [Fact]
    public async Task OccupiedPipeNameLeavesExistingListenerAvailable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TimeoutSeconds));
        var name = $"ProcessYard.Shutdown.Test.{Guid.NewGuid():N}";
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = ShutdownPipe.TryStart(name, () => requested.SetResult());
        Assert.NotNull(listener);
        using var duplicate = ShutdownPipe.TryStart(name, static () => { });
        Assert.Null(duplicate);

        using var client = new NamedPipeClientStream(
            ".",
            name,
            PipeDirection.InOut,
            PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification
        );
        await client.ConnectAsync(timeout.Token);
        await client.WriteAsync(new byte[] { ShutdownRequest }, timeout.Token);
        await requested.Task.WaitAsync(timeout.Token);
    }
}