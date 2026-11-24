using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using ProcessYard.Automation;
using ProcessYard.Core;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class RuntimeReadinessTests
{
    [Fact]
    public async Task CallerDeadlineReadinessDeadlineAndLateMarkerObserveOneRealProcess()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardReadiness");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "catalog.json"));
            var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
            var readyGate = Path.Combine(directory.FullName, "emit-ready");
            var launch = new Launch(
                "launch",
                "Launch",
                executable,
                ["delayed-ready", readyGate],
                Monitoring: MonitoringMode.StartupReadiness,
                StartupKeyword: new("READY"),
                StartupTimeoutSeconds: 4
            );
            await store.CommitAsync(
                _ => new(
                    [],
                    [
                        new(
                            "app",
                            "Application",
                            null,
                            null,
                            [],
                            LaunchStep: launch
                        ),
                        new("alias", null, "app", null, [])
                    ]
                ),
                deadline.Token
            );

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var settings = new ManagerSettings(
                Binding: $"http://127.0.0.1:{port}",
                Token: Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            );
            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), settings);
            await using var host = await AutomationHost.StartAsync(store, settings, runtime);
            using var client = new HttpClient { BaseAddress = new Uri(settings.Binding) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);

            using var pending = await client.PostAsync("/api/v1/managed-apps/alias/start?wait=1", null, deadline.Token);
            Assert.Equal(HttpStatusCode.Accepted, pending.StatusCode);
            Assert.Equal("/api/v1/managed-apps/alias", pending.Headers.Location?.OriginalString);
            using var body = JsonDocument.Parse(await pending.Content.ReadAsStringAsync(deadline.Token));
            Assert.Contains(
                body.RootElement.GetProperty("snapshot").GetProperty("state").GetString(),
                new[] { "Preparing", "AwaitingStartupKeyword" }
            );

            var timedOut = await runtime.WaitForStatusAsync(
                "alias",
                [ProcessState.StartupTimedOut],
                0,
                TimeSpan.FromSeconds(10),
                deadline.Token
            );
            Assert.Equal(WaitOutcome.Matched, timedOut?.Outcome);
            var timeoutEvent = Assert.IsType<Transition<RunSnapshot>>(timedOut?.Observation);
            Assert.Equal("alias", timeoutEvent.Snapshot.Id);
            Assert.False(timeoutEvent.Exited);
            var timedOutLines = runtime.ReadOutput("app", "launch")!.Entries;
            var pidLine = Assert.Single(timedOutLines, static line => line.Stream == OutputStream.Stdout);
            var diagnostic = Assert.Single(timedOutLines, static line => line.Stream == OutputStream.Manager);
            Assert.Equal("The startup keyword was not observed before the deadline.", diagnostic.Text);
            Assert.StartsWith("pid:", pidLine.Text);
            using var process = Process.GetProcessById(int.Parse(pidLine.Text.AsSpan(4), CultureInfo.InvariantCulture));
            Assert.False(process.HasExited);
            Assert.Equal(process.Id, runtime.Get("app")?.ProcessId);
            Assert.Equal(process.Id, runtime.Get("alias")?.ProcessId);

            await File.WriteAllTextAsync(readyGate, "", deadline.Token);
            var ready = await runtime.WaitForStatusAsync(
                "alias",
                [ProcessState.Running],
                timeoutEvent.Sequence,
                TimeSpan.FromSeconds(10),
                deadline.Token
            );
            Assert.Equal(WaitOutcome.Matched, ready?.Outcome);
            Assert.Equal("app", ready?.Observation?.Snapshot.TargetId);
            Assert.Equal(timeoutEvent.Snapshot.StartedAt, ready?.Observation?.Snapshot.StartedAt);
            Assert.Equal(process.Id, runtime.Get("app")?.ProcessId);
            Assert.False(process.HasExited);
            Assert.Equal(
                new[] { pidLine.Text, diagnostic.Text, "READY" },
                runtime.ReadOutput("alias", "launch")!.Entries.Select(static line => line.Text)
            );

            using var stopped = await client.PostAsync("/api/v1/managed-apps/app/stop", null, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);
            Assert.True(process.HasExited);
            Assert.Null(runtime.Get("app")?.ProcessId);
            var historical = await runtime.WaitForStatusAsync(
                "alias",
                [ProcessState.StartupTimedOut],
                0,
                TimeSpan.Zero,
                deadline.Token
            );
            var oldSnapshot = Assert.IsType<Transition<RunSnapshot>>(historical?.Observation).Snapshot;
            Assert.Equal("alias", oldSnapshot.Id);
            Assert.Equal(4, oldSnapshot.StartupTimeoutSeconds);
            var oldStep = Assert.Single(oldSnapshot.Steps!);
            Assert.Equal(ProcessState.StartupTimedOut, oldStep.State);
            Assert.True(oldStep.HasOutput);
            Assert.Null(oldStep.FinishedAt);
            Assert.Equal(ProcessState.Stopped, Assert.Single(runtime.Describe("app")!.Steps!).State);

            File.Delete(readyGate);
            var beforeStart = runtime.Get("app")!.TransitionSequence;
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var waitingRequest = client.PostAsync("/api/v1/managed-apps/alias/start?wait=20", null, caller.Token);
            var waiting = await runtime.WaitForStatusAsync(
                "app",
                [ProcessState.AwaitingStartupKeyword],
                beforeStart,
                TimeSpan.FromSeconds(5),
                deadline.Token
            );
            Assert.Equal(WaitOutcome.Matched, waiting?.Outcome);
            var restartedPid = Assert.IsType<int>(runtime.Get("app")?.ProcessId);
            Assert.NotEqual(process.Id, restartedPid);
            Assert.False(waitingRequest.IsCompleted);
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                {
                    using var response = await waitingRequest;
                }
            );

            await File.WriteAllTextAsync(readyGate, "", deadline.Token);
            var completedAfterDisconnect = await runtime.WaitForStatusAsync(
                "app",
                [ProcessState.Running],
                beforeStart,
                TimeSpan.FromSeconds(5),
                deadline.Token
            );
            Assert.Equal(WaitOutcome.Matched, completedAfterDisconnect?.Outcome);
            var remainingOutput = runtime.ReadOutput("alias", "launch")!.Entries;
            Assert.Equal(2, remainingOutput.Length);
            Assert.Equal("READY", remainingOutput[1].Text);
            Assert.StartsWith("pid:", remainingOutput[0].Text);
            using var retainedProcess = Process.GetProcessById(
                int.Parse(remainingOutput[0].Text.AsSpan(4), CultureInfo.InvariantCulture)
            );
            Assert.False(retainedProcess.HasExited);
            Assert.Equal(retainedProcess.Id, restartedPid);
            await runtime.StopAsync("alias").WaitAsync(deadline.Token);
            Assert.True(retainedProcess.HasExited);
            Assert.Null(runtime.Get("alias")?.ProcessId);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}