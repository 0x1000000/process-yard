using System.Diagnostics;
using ProcessYard.Core;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class ContinuousMonitoringTests
{
    [Fact]
    public async Task RealProcessEvictsOldTransitionsAndEnforcesCursorBoundaries()
    {
        var folder = Directory.CreateTempSubdirectory("ProcessYardHistory");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var catalog = await CatalogStore.OpenAsync(Path.Combine(folder.FullName, "catalog.json"));
            var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
            var launch = new Launch(
                "launch",
                "Build loop",
                executable,
                ["history-cycles", "260"],
                Monitoring: MonitoringMode.ContinuousProcessing,
                Success: new("SUCCESS"),
                Error: new("ERROR")
            );
            await catalog.CommitAsync(_ => new(
                    [],
                    [
                        new(
                            "loop",
                            "Build loop",
                            null,
                            null,
                            [],
                            LaunchStep: launch
                        )
                    ]
                )
            );
            await using var runtime = new RuntimeManager(catalog, new WindowsProcessRunner(), new());
            Assert.True((await runtime.StartAsync("loop").WaitAsync(deadline.Token)).Succeeded);
            while (runtime.Get("loop")?.State != ProcessState.WaitingAfterSuccess)
            {
                await Task.Delay(25, deadline.Token);
            }

            var current = runtime.Get("loop")!;
            Assert.Equal(263, current.TransitionSequence);
            var oldestCursor = current.TransitionSequence - 256;
            foreach (var invalid in new[] { -1, oldestCursor - 1, current.TransitionSequence + 1 })
            {
                await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ReadAsync(invalid));
            }

            var first = await ReadAsync(oldestCursor);
            Assert.Equal(WaitOutcome.Matched, first?.Outcome);
            Assert.Equal(oldestCursor + 1, first?.Observation?.Sequence);
            Assert.Equal(ProcessState.WaitingAfterFailure, first?.Observation?.Snapshot.State);
            Assert.Equal(WaitOutcome.TimedOut, (await ReadAsync(current.TransitionSequence))?.Outcome);

            Task<TransitionResult<RunSnapshot>?> ReadAsync(long cursor) => runtime.WaitForStatusAsync(
                "loop",
                [ProcessState.WaitingAfterFailure],
                cursor,
                TimeSpan.Zero,
                deadline.Token
            );
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RepeatedErrorsRemainDistinctAndRecoverWithoutRelaunch()
    {
        var folder = Directory.CreateTempSubdirectory("ProcessYardCycles");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var catalog = await CatalogStore.OpenAsync(Path.Combine(folder.FullName, "catalog.json"));
            var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
            var launch = new Launch(
                "launch",
                "Build loop",
                executable,
                ["build-cycles"],
                Monitoring: MonitoringMode.ContinuousProcessing,
                Success: new("SUCCESS"),
                Error: new("ERROR")
            );
            await catalog.CommitAsync(_ => new(
                    [],
                    [
                        new(
                            "loop",
                            "Build loop",
                            null,
                            null,
                            [],
                            LaunchStep: launch
                        )
                    ]
                )
            );
            await using var runtime = new RuntimeManager(catalog, new WindowsProcessRunner(), new());

            Assert.True((await runtime.StartAsync("loop").WaitAsync(deadline.Token)).Succeeded);
            var firstSuccess = await WaitForAsync(ProcessState.WaitingAfterSuccess, 0);
            var firstFailure = await WaitForAsync(ProcessState.WaitingAfterFailure, firstSuccess.Sequence);
            var secondFailure = await WaitForAsync(ProcessState.WaitingAfterFailure, firstFailure.Sequence);
            var finalSuccess = await WaitForAsync(ProcessState.WaitingAfterSuccess, secondFailure.Sequence);

            Assert.Equal(firstSuccess.Sequence + 1, firstFailure.Sequence);
            Assert.Equal(firstFailure.Sequence + 1, secondFailure.Sequence);
            Assert.Equal(secondFailure.Sequence + 1, finalSuccess.Sequence);
            Assert.All(
                new[] { firstSuccess, firstFailure, secondFailure, finalSuccess },
                observation =>
                {
                    Assert.False(observation.Exited);
                    Assert.Equal(firstSuccess.Snapshot.StartedAt, observation.Snapshot.StartedAt);
                }
            );
            var output = runtime.ReadOutput("loop", "launch")!.Entries;
            Assert.Equal(
                new[] { "SUCCESS", "ordinary diagnostic", "ERROR", "ERROR", "final SUCCESS" },
                output.Skip(1).Select(static line => line.Text)
            );
            Assert.StartsWith("pid:", output[0].Text);
            using var process = Process.GetProcessById(
                int.Parse(output[0].Text.AsSpan(4), System.Globalization.CultureInfo.InvariantCulture)
            );
            Assert.False(process.HasExited);
            Assert.Equal(ProcessState.WaitingAfterSuccess, runtime.Get("loop")?.State);
            await runtime.StopAsync("loop").WaitAsync(deadline.Token);
            Assert.True(process.HasExited);

            async Task<Transition<RunSnapshot>> WaitForAsync(ProcessState state, long after)
            {
                var result = await runtime.WaitForStatusAsync("loop", [state], after, TimeSpan.FromSeconds(5), deadline.Token);
                Assert.Equal(WaitOutcome.Matched, result?.Outcome);
                return Assert.IsType<Transition<RunSnapshot>>(result?.Observation);
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}