using System.Diagnostics;
using System.Globalization;
using ProcessYard.Core;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class FolderScopeTests
{
    [Fact]
    public async Task FailedPlacementDoesNotBlockAnIndependentLinkToTheSameTarget()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardLinkBoundary");
        try
        {
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "catalog.json"));
            var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
            var launch = new Launch(
                "launch",
                "Launch",
                executable,
                ["hold", "exit"],
                Monitoring: MonitoringMode.StartupReadiness,
                StartupKeyword: new("ready:"),
                StartupTimeoutSeconds: 10
            );
            var blocked = new Group("blocked", "Blocked", null, [new("build", "Build", "exit 9")]);
            var independent = new Group("independent", "Independent", null, []);
            var app = new Entry(
                "app",
                "Application",
                null,
                new("blocked"),
                [],
                LaunchStep: launch
            );
            var alias = new Entry("alias", null, "app", new("independent"), []);
            await store.CommitAsync(_ => new([blocked, independent], [app, alias]));
            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(executable), new());
            var timeout = TimeSpan.FromSeconds(15);

            var results = await runtime.StartFolderAsync().WaitAsync(timeout);
            Assert.Collection(
                results,
                static failed => Assert.Equal(
                    ("app", false, "blocked"),
                    (failed.Work.Occurrence.Id, failed.Result.Succeeded, failed.FailedPrerequisite)
                ),
                static succeeded => Assert.Equal(
                    ("alias", true, null),
                    (succeeded.Work.Occurrence.Id, succeeded.Result.Succeeded, succeeded.FailedPrerequisite)
                )
            );
            Assert.Equal("Group preparation failed", runtime.Get("app")?.Activity);
            Assert.Equal(ProcessState.Running, runtime.Get("alias")?.State);
            var ready = Assert.Single(runtime.ReadOutput("alias", "launch")!.Entries);
            Assert.Equal(ready, Assert.Single(runtime.ReadOutput("app", "launch")!.Entries));
            Assert.StartsWith("ready:", ready.Text);
            using var process
                = Process.GetProcessById(int.Parse(ready.Text.AsSpan("ready:".Length), CultureInfo.InvariantCulture));
            await runtime.StopAsync("alias").WaitAsync(timeout);
            Assert.True(process.HasExited);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FailedParentBuildSkipsDependentsAndBoundaryChildStillLaunches()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardFolderBoundary");
        try
        {
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "catalog.json"));
            var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
            var launch = new Launch(
                "launch",
                "Launch",
                executable,
                ["hold", "exit"],
                Monitoring: MonitoringMode.StartupReadiness,
                StartupKeyword: new("ready:"),
                StartupTimeoutSeconds: 10
            );
            var parent = new Group("parent", "Parent", null, [Record("parent-build", "exit 9")]);
            var child = new Group(
                "child",
                "Child",
                new("parent", AllowParallelStart: true, DisregardGroupSteps: true),
                [Record("child-build")]
            );
            var readyGate = Path.Combine(directory.FullName, "independent-ready");
            var independent = new Entry(
                "independent",
                "Independent",
                null,
                new("child"),
                [Record("independent-preparation")],
                LaunchStep: launch with
                {
                    Arguments = ["delayed-ready", readyGate], StartupKeyword = new("READY"), StartupTimeoutSeconds = 20
                }
            );
            var first = new Entry(
                "first",
                "First",
                null,
                new("parent"),
                [Record("first-preparation")],
                LaunchStep: launch
            );
            var second = new Entry(
                "second",
                "Second",
                null,
                new("parent"),
                [Record("second-preparation")],
                LaunchStep: launch
            );
            await store.CommitAsync(_ => new([parent, child], [independent, first, second]));
            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), new());
            var deadline = TimeSpan.FromSeconds(20);

            var pending = runtime.StartFolderAsync("parent");
            var independentState = await runtime.WaitForStatusAsync(
                "independent",
                [ProcessState.AwaitingStartupKeyword],
                0,
                TimeSpan.FromSeconds(10),
                CancellationToken.None
            );
            Assert.Equal(WaitOutcome.Matched, independentState?.Outcome);
            using (var statusDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                while (runtime.Get("first")?.IsScheduled == true || runtime.Get("second")?.IsScheduled == true)
                {
                    await Task.Delay(25, statusDeadline.Token);
                }
            }

            Assert.False(pending.IsCompleted);
            Assert.Equal("Group preparation failed", runtime.Get("first")?.Activity);
            Assert.Equal("Group preparation failed", runtime.Get("second")?.Activity);
            await runtime.StopAsync("first").WaitAsync(deadline);
            Assert.Equal(ProcessState.AwaitingStartupKeyword, runtime.Get("independent")?.State);
            Assert.False(pending.IsCompleted);
            await File.WriteAllTextAsync(readyGate, "");
            var results = await pending.WaitAsync(deadline);
            Assert.Collection(
                results,
                static result => Assert.Equal(
                    ("independent", true, null),
                    (result.Work.Occurrence.Id, result.Result.Succeeded, result.FailedPrerequisite)
                ),
                static result => Assert.Equal(
                    ("first", false, "parent"),
                    (result.Work.Occurrence.Id, result.Result.Succeeded, result.FailedPrerequisite)
                ),
                static result => Assert.Equal(
                    ("second", false, "parent"),
                    (result.Work.Occurrence.Id, result.Result.Succeeded, result.FailedPrerequisite)
                )
            );
            Assert.Equal(
                ["child-build.trace", "independent-preparation.trace", "parent-build.trace"],
                Directory.GetFiles(directory.FullName, "*.trace").Select(Path.GetFileName).Order(StringComparer.Ordinal)
            );
            Assert.Equal(["parent-build"], await File.ReadAllLinesAsync(Path.Combine(directory.FullName, "parent-build.trace")));
            Assert.Equal(ProcessState.Running, runtime.Get("independent")?.State);
            foreach (var id in new[] { "first", "second" })
            {
                var state = Assert.IsType<RunSnapshot>(runtime.Get(id));
                Assert.False(state.IsScheduled);
                Assert.Null(state.StartedAt);
                var build = Assert.Single(runtime.Describe(id)!.Steps!, static step => step.Id == "parent:parent-build");
                Assert.Equal(9, build.ExitCode);
                var output = Assert.Single(
                    runtime.ReadOutput(id, build.Id)!.Entries,
                    static line => line.Stream == OutputStream.Stdout
                );
                Assert.Equal("parent-build", output.Text);
            }

            Preparation Record(string id, string ending = "") => new(
                id,
                id,
                $"Add-Content -LiteralPath '{id}.trace' -Value '{id}'; Write-Output '{id}'; {ending}",
                WorkingDirectory: directory.FullName
            );
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ParallelEntryWaitsForSharedBuildButCanRunBeforeSiblingReadiness()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardFolderBarrier");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "catalog.json"), deadline.Token);
            var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
            var readinessGate = Path.Combine(directory.FullName, "emit-ready");
            var preparation = new Preparation(
                "build",
                "Build",
                """
                Add-Content -LiteralPath build-runs.txt -Value build
                while (-not (Test-Path -LiteralPath release-build)) { Start-Sleep -Milliseconds 25 }
                Set-Content -LiteralPath build-finished.txt -Value finished
                """,
                WorkingDirectory: directory.FullName
            );
            var group = new Group("folder", "Folder", null, [preparation]);
            var slowLaunch = new Launch(
                "launch",
                "Launch",
                executable,
                ["delayed-ready", readinessGate],
                Monitoring: MonitoringMode.StartupReadiness,
                StartupKeyword: new("READY"),
                StartupTimeoutSeconds: 20
            );
            var parallelLaunch = slowLaunch with { Arguments = ["hold", "exit"], StartupKeyword = new("ready:") };
            await store.CommitAsync(
                _ => new(
                    [group],
                    [
                        new(
                            "slow",
                            "Slow",
                            null,
                            new("folder"),
                            [],
                            LaunchStep: slowLaunch
                        ),
                        new(
                            "parallel",
                            "Parallel",
                            null,
                            new("folder", AllowParallelStart: true),
                            [],
                            LaunchStep: parallelLaunch
                        )
                    ]
                ),
                deadline.Token
            );
            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), new());

            var start = runtime.StartFolderAsync("folder");
            var buildRuns = Path.Combine(directory.FullName, "build-runs.txt");
            while (!File.Exists(buildRuns))
            {
                await Task.Delay(25, deadline.Token);
            }

            foreach (var id in new[] { "slow", "parallel" })
            {
                var queued = Assert.IsType<RunSnapshot>(runtime.Get(id));
                Assert.Equal(ProcessState.Stopped, queued.State);
                Assert.True(queued.IsScheduled);
                Assert.Null(queued.StartedAt);
            }

            var updatedGate = Path.Combine(directory.FullName, "updated-ready-gate");
            await store.CommitAsync(
                catalog =>
                {
                    var current = catalog.Applications.Single(static entry => entry.Id == "slow");
                    return CatalogEdits.SaveEntry(
                        catalog,
                        current with
                        {
                            LaunchStep = slowLaunch with
                            {
                                Id = "next-launch", Arguments = ["delayed-ready", updatedGate], StartupTimeoutSeconds = 40
                            }
                        },
                        "slow"
                    );
                },
                deadline.Token
            );

            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "release-build"), "", deadline.Token);
            var parallel = await runtime.WaitForStatusAsync(
                "parallel",
                [ProcessState.Running],
                0,
                TimeSpan.FromSeconds(10),
                deadline.Token
            );
            Assert.Equal(WaitOutcome.Matched, parallel?.Outcome);
            var slow = await runtime.WaitForStatusAsync(
                "slow",
                [ProcessState.AwaitingStartupKeyword],
                0,
                TimeSpan.FromSeconds(10),
                deadline.Token
            );
            Assert.Equal(WaitOutcome.Matched, slow?.Outcome);
            Assert.Equal(ProcessState.AwaitingStartupKeyword, runtime.Get("slow")?.State);
            Assert.Equal(20, runtime.Describe("slow")?.StartupTimeoutSeconds);
            Assert.False(start.IsCompleted);
            Assert.Equal(
                ["finished"],
                await File.ReadAllLinesAsync(Path.Combine(directory.FullName, "build-finished.txt"), deadline.Token)
            );

            await File.WriteAllTextAsync(readinessGate, "", deadline.Token);
            var results = await start.WaitAsync(deadline.Token);
            Assert.Equal(new[] { "slow", "parallel" }, results.Select(static result => result.Work.Occurrence.Id));
            Assert.All(results, static result => Assert.True(result.Result.Succeeded, result.Result.Detail));
            Assert.Equal(["build"], await File.ReadAllLinesAsync(buildRuns, deadline.Token));
            Assert.Equal(
                new[] { "delayed-ready", updatedGate },
                store.Current.Applications.Single(static entry => entry.Id == "slow").LaunchStep!.Arguments
            );
            Assert.False(File.Exists(updatedGate));
            Assert.Equal(ProcessState.Running, runtime.Get("slow")?.State);
            Assert.Equal("READY", runtime.ReadOutput("slow", "launch", limit: 1)?.Entries.Single().Text);
            Assert.Null(runtime.ReadOutput("slow", "next-launch"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FolderAndRootActionsHonorDifferentExclusionsWithRealProcesses()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardFolderScope");
        try
        {
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "catalog.json"));
            var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
            var launch = new Launch(
                "launch",
                "Launch",
                executable,
                ["hold", "exit"],
                Monitoring: MonitoringMode.StartupReadiness,
                StartupKeyword: new("ready:"),
                StartupTimeoutSeconds: 10
            );
            var folder = new Group("folder", "Folder", null, []);
            var excluded = new Group("excluded", "Excluded", new("folder", IncludeInFolderActions: false), []);
            var database = new Entry(
                "database",
                "Database",
                null,
                new("folder", IncludeInFolderActions: false),
                [],
                LaunchStep: launch
            );
            var worker = new Entry(
                "worker",
                "Worker",
                null,
                new("excluded"),
                [],
                LaunchStep: launch
            );
            await store.CommitAsync(_ => new([folder, excluded], [database, worker]));
            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), new());
            var deadline = TimeSpan.FromSeconds(20);

            Assert.Empty(await runtime.StartFolderAsync("folder").WaitAsync(deadline));
            Assert.Equal(ProcessState.Stopped, runtime.Get("database")?.State);
            Assert.Equal(ProcessState.Stopped, runtime.Get("worker")?.State);

            Assert.True((await runtime.StartAsync("database").WaitAsync(deadline)).Succeeded);
            var started = Assert.Single(await runtime.StartFolderAsync("excluded").WaitAsync(deadline));
            Assert.Equal("worker", started.Work.Occurrence.Id);
            Assert.True(started.Result.Succeeded, started.Result.Detail);
            using var databaseProcess = ReadProcess("database");
            using var workerProcess = ReadProcess("worker");

            await runtime.StopFolderAsync("folder").WaitAsync(deadline);
            Assert.True(databaseProcess.HasExited);
            Assert.False(workerProcess.HasExited);
            Assert.Equal(ProcessState.Stopped, runtime.Get("database")?.State);
            Assert.Equal(ProcessState.Running, runtime.Get("worker")?.State);

            Assert.True((await runtime.StartAsync("database").WaitAsync(deadline)).Succeeded);
            using var restartedDatabase = ReadProcess("database");
            await store.CommitAsync(catalog => CatalogEdits.SaveEntry(catalog, worker with { Id = "renamed-worker" }, worker.Id));
            await runtime.StopFolderAsync().WaitAsync(deadline);
            Assert.True(restartedDatabase.HasExited);
            Assert.True(workerProcess.HasExited);
            Assert.Equal(ProcessState.Stopped, runtime.Get("database")?.State);
            Assert.Equal(ProcessState.Stopped, runtime.Get("renamed-worker")?.State);

            Process ReadProcess(string id)
            {
                var ready = Assert.Single(runtime.ReadOutput(id, "launch")!.Entries).Text;
                Assert.StartsWith("ready:", ready);
                return Process.GetProcessById(int.Parse(ready.AsSpan("ready:".Length), CultureInfo.InvariantCulture));
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}