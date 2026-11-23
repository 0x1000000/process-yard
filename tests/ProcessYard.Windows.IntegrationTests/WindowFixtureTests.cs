using System.Collections.Concurrent;
using System.Diagnostics;
using ProcessYard.Core;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class WindowFixtureTests
{
    [Theory]
    [InlineData("accept")]
    [InlineData("refuse")]
    public async Task RunnerRequestsWindowCloseAndEscalatesOnlyWhenRefused(string mode)
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardWindow");
        try
        {
            var ready = Path.Combine(directory.FullName, "ready");
            var closed = Path.Combine(directory.FullName, "closed");
            var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Window", "ProcessYard.TestWindow.exe");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var output = new ConcurrentQueue<(OutputStream Stream, string Line)>();
            var runner = new WindowsProcessRunner();
            var run = runner.LaunchAsync(
                new("window", "Test Window", executable, [mode, ready, closed], Shutdown: ShutdownMode.CloseWindow),
                (stream, line) => output.Enqueue((stream, line)),
                stop.Token
            );
            try
            {
                var pid = int.Parse(
                    await WaitForFileAsync(ready, deadline.Token),
                    System.Globalization.CultureInfo.InvariantCulture
                );
                using var process = Process.GetProcessById(pid);
                Assert.False(process.HasExited);

                await stop.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(deadline.Token));
                Assert.True(process.HasExited);
                Assert.Equal("close requested", await WaitForFileAsync(closed, deadline.Token));
                if (mode == "accept")
                {
                    Assert.Empty(output);
                }
                else
                {
                    Assert.Equal(
                        (OutputStream.Manager, "The window did not close; terminating the owned process tree."),
                        Assert.Single(output)
                    );
                }
            }
            finally
            {
                await stop.CancelAsync();
                try
                {
                    await run.WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                }
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task ReplacementRespectsConcurrentLifecycleRequests(bool restart, bool cancelRestart, bool groupRestart)
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardGuiRestart");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ready = Path.Combine(directory.FullName, "ready");
            var close = Path.Combine(directory.FullName, "closed");
            var exe = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Window", "ProcessYard.TestWindow.exe");
            var launch = new Launch("launch", "Window", exe, ["refuse", ready, close], Shutdown: ShutdownMode.CloseWindow);
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "catalog.json"));
            await store.CommitAsync(_ => new(
                    [],
                    [
                        new(
                            "window",
                            "Window",
                            null,
                            null,
                            [],
                            LaunchStep: launch
                        )
                    ]
                )
            );
            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), new());
            Assert.True((await runtime.StartAsync("window").WaitAsync(deadline.Token)).Succeeded);
            using var first = Process.GetProcessById(
                int.Parse(await WaitForFileAsync(ready, deadline.Token), System.Globalization.CultureInfo.InvariantCulture)
            );
            File.Delete(ready);
            if (groupRestart)
            {
                var restarting = runtime.RestartActiveAsync();
                Assert.Equal(ProcessState.Stopping, runtime.Get("window")?.State);
                await runtime.StopFolderAsync().WaitAsync(deadline.Token);
                Assert.Empty(await restarting.WaitAsync(deadline.Token));
                Assert.True(first.HasExited);
                Assert.Equal(ProcessState.Stopped, runtime.Get("window")?.State);
                Assert.False(File.Exists(ready));
                return;
            }

            Task<WorkResult> replacement;
            if (restart)
            {
                replacement = runtime.RestartAsync("window");
                Assert.Equal(ProcessState.Stopping, runtime.Get("window")?.State);
                if (cancelRestart)
                {
                    await runtime.StopAsync("window").WaitAsync(deadline.Token);
                    Assert.False((await replacement.WaitAsync(deadline.Token)).Succeeded);
                    Assert.True(first.HasExited);
                    Assert.Equal(ProcessState.Stopped, runtime.Get("window")?.State);
                    Assert.False(File.Exists(ready));
                    return;
                }

                var competing = await runtime.RestartAsync("window").WaitAsync(deadline.Token);
                Assert.False(competing.Succeeded);
            }
            else
            {
                var stopping = runtime.StopAsync("window");
                Assert.Equal(ProcessState.Stopping, runtime.Get("window")?.State);
                replacement = runtime.StartAsync("window");
                Assert.False(replacement.IsCompleted);
                await stopping.WaitAsync(deadline.Token);
            }

            Assert.True((await replacement.WaitAsync(deadline.Token)).Succeeded);
            Assert.True(first.HasExited);
            using var second = Process.GetProcessById(
                int.Parse(await WaitForFileAsync(ready, deadline.Token), System.Globalization.CultureInfo.InvariantCulture)
            );
            Assert.NotEqual(first.Id, second.Id);
            Assert.False(second.HasExited);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<string> WaitForFileAsync(string path, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(path))
            {
                await using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete
                );
                using var reader = new StreamReader(stream);
                var contents = await reader.ReadToEndAsync(cancellationToken);
                if (contents.Length > 0)
                {
                    return contents;
                }
            }

            await Task.Delay(25, cancellationToken);
        }
    }
}