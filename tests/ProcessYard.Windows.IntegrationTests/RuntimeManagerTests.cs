using ProcessYard.Core;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;
using ProcessYard.Core.Validation;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class RuntimeManagerTests
{
    [Fact]
    public async Task StartingLinkInAnotherGroupRunsDestinationPreparationAndKeepsTargetProcess()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardLinkPlacement");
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
            var home = new Group("home", "Home", null, [Record("home-build")]);
            var destination = new Group("destination", "Destination", null, [Record("destination-build")]);
            var app = new Entry(
                "app",
                "Application",
                null,
                new("home"),
                [Record("local-build")],
                LaunchStep: launch
            );
            var alias = new Entry("alias", null, "app", new("destination"), []);
            await store.CommitAsync(_ => new([home, destination], [app, alias]));
            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), new());
            var deadline = TimeSpan.FromSeconds(20);

            Assert.True((await runtime.StartAsync("app").WaitAsync(deadline)).Succeeded);
            var launchLine = Assert.Single(runtime.ReadOutput("app", "launch")!.Entries);
            Assert.StartsWith("ready:", launchLine.Text);
            var pid = int.Parse(launchLine.Text.AsSpan("ready:".Length), System.Globalization.CultureInfo.InvariantCulture);
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            var startedAt = runtime.Get("app")?.StartedAt;
            Assert.NotNull(startedAt);

            Assert.True((await runtime.StartAsync("alias").WaitAsync(deadline)).Succeeded);
            Assert.Equal(
                ["home-build", "local-build", "destination-build"],
                await File.ReadAllLinesAsync(Path.Combine(directory.FullName, "execution.txt"))
            );
            Assert.Equal("destination:destination-build", Assert.Single(runtime.GetSharedPreparationSteps("alias")).Id);
            Assert.Equal("home:home-build", Assert.Single(runtime.GetSharedPreparationSteps("app")).Id);
            Assert.Equal(launchLine, Assert.Single(runtime.ReadOutput("alias", "launch")!.Entries));
            Assert.Equal(startedAt, runtime.Get("alias")?.StartedAt);
            Assert.False(process.HasExited);

            await runtime.StopAsync("alias").WaitAsync(deadline);
            Assert.True(process.HasExited);
            Assert.Equal(ProcessState.Stopped, runtime.Get("app")?.State);

            Preparation Record(string id) => new(
                id,
                id,
                $"Add-Content -LiteralPath execution.txt -Value '{id}'",
                WorkingDirectory: directory.FullName
            );
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FolderStartsOneRealTargetAndStoppingItsAliasEndsTheOwnedProcess()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardRuntime");
        try
        {
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "managed-apps.json"));
            var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
            var preparation = new Preparation(
                "build",
                "Build",
                "Add-Content -LiteralPath build.txt -Value built; Write-Output 'shared build complete'",
                WorkingDirectory: directory.FullName
            );
            var group = new Group("folder", "Folder", null, [preparation]);
            var launch = new Launch(
                "launch",
                "Launch",
                executable,
                ["hold", "ignore"],
                Monitoring: MonitoringMode.StartupReadiness,
                StartupKeyword: new("ready:"),
                StartupTimeoutSeconds: 10
            );
            var app = new Entry(
                "app",
                "Application",
                null,
                new("folder"),
                [],
                Url: "http://127.0.0.1:5301/",
                LaunchStep: launch
            );
            var link = new Entry("link", null, "app", new("folder", AllowParallelStart: true), []);
            await store.CommitAsync(_ => new([group], [app, link]));

            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), new());
            var deadline = TimeSpan.FromSeconds(20);
            Assert.False(runtime.Get("link")?.CanOpenUrl);
            var observations = await runtime.StartFolderAsync("folder").WaitAsync(deadline);

            Assert.Equal(new[] { "app", "link" }, observations.Select(static observation => observation.Work.Occurrence.Id));
            Assert.All(observations, static observation => Assert.True(observation.Result.Succeeded, observation.Result.Detail));
            Assert.Equal(["built"], await File.ReadAllLinesAsync(Path.Combine(directory.FullName, "build.txt")));
            Assert.Equal(ProcessState.Running, runtime.Get("app")?.State);
            var alias = runtime.Get("link");
            Assert.Equal("link", alias?.Id);
            Assert.Equal("app", alias?.TargetId);
            Assert.Equal(ProcessState.Running, alias?.State);
            Assert.True(alias?.CanOpenUrl);

            Assert.True(alias?.CanStop);
            Assert.False(alias?.CanStart);
            var counts = GroupCounters.Build(store.Current, [runtime.Get("app")!, alias!])["folder"];
            Assert.Equal(2, counts.Rows);
            Assert.Equal(2, counts.Running);
            Assert.Equal(0, counts.Stopped);

            var sharedStep = Assert.Single(runtime.GetSharedPreparationSteps("link"));
            Assert.Equal("folder:build", sharedStep.Id);
            var sharedOutput = runtime.ReadOutput("app", sharedStep.Id)!.Entries;
            Assert.Equal(
                "shared build complete",
                Assert.Single(sharedOutput, static line => line.Stream == OutputStream.Stdout).Text
            );
            Assert.Equal(sharedOutput.ToArray(), runtime.ReadOutput("link", sharedStep.Id)!.Entries.ToArray());
            Assert.True(runtime.ClearOutput("link", sharedStep.Id));
            Assert.Empty(runtime.ReadOutput("app", sharedStep.Id)!.Entries);

            var targetOutput = runtime.ReadOutput("app", "launch");
            var aliasOutput = runtime.ReadOutput("link", "launch");
            Assert.NotNull(targetOutput);
            Assert.NotNull(aliasOutput);
            var ready = Assert.Single(targetOutput.Entries);
            Assert.Equal(ready, Assert.Single(aliasOutput.Entries));
            Assert.StartsWith("ready:", ready.Text);
            var pid = int.Parse(ready.Text["ready:".Length..], System.Globalization.CultureInfo.InvariantCulture);
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            Assert.False(process.HasExited);

            await runtime.RestartActiveAsync("folder").WaitAsync(deadline);
            Assert.True(process.HasExited);
            Assert.Equal(new[] { "built", "built" }, await File.ReadAllLinesAsync(Path.Combine(directory.FullName, "build.txt")));
            var restartedLine = Assert.Single(runtime.ReadOutput("link", "launch")!.Entries).Text;
            var restartedPid = int.Parse(restartedLine["ready:".Length..], System.Globalization.CultureInfo.InvariantCulture);
            using var restartedProcess = System.Diagnostics.Process.GetProcessById(restartedPid);
            Assert.NotEqual(pid, restartedPid);

            var catalogPath = Path.Combine(directory.FullName, "managed-apps.json");
            var before = await File.ReadAllBytesAsync(catalogPath);
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.DeleteEntryAsync("app"));
            Assert.Equal(before, await File.ReadAllBytesAsync(catalogPath));

            await store.CommitAsync(document => CatalogEdits.CopyEntry(document, "link"));
            var copy = Assert.Single(store.Current.Applications, static entry => entry.Id is not ("app" or "link"));
            Assert.Equal(link with { Id = copy.Id }, copy);
            await runtime.DeleteEntryAsync("link");
            Assert.Null(runtime.Get("link"));
            Assert.False(restartedProcess.HasExited);
            Assert.Equal(ProcessState.Running, runtime.Get(copy.Id)?.State);
            await runtime.StopAsync(copy.Id).WaitAsync(deadline);
            Assert.False(runtime.Get(copy.Id)?.CanOpenUrl);
            await runtime.DeleteEntryAsync("app");
            Assert.Empty((await CatalogStore.OpenAsync(catalogPath)).Current.Applications);

            Assert.True(restartedProcess.HasExited);
            Assert.True(process.HasExited);
            Assert.Null(runtime.Get("app"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RenamingRunningTargetKeepsItsProcessAndOutputControllableThroughAlias()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardRenameRunning");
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
            var app = new Entry(
                "app",
                "Application",
                null,
                null,
                [],
                LaunchStep: launch
            );
            var alias = new Entry("alias", null, "app", null, []);
            var group = new Group("destination", "Destination", null, []);
            await store.CommitAsync(_ => new([group], [app, alias]));
            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), new());
            var timeout = TimeSpan.FromSeconds(20);
            var started = await runtime.StartAsync("alias").WaitAsync(timeout);
            Assert.True(started.Succeeded, started.Detail);
            var before = Assert.IsType<RunSnapshot>(runtime.Get("alias"));
            var ready = Assert.Single(runtime.ReadOutput("alias", "launch")!.Entries);
            Assert.StartsWith("ready:", ready.Text);
            var pid = int.Parse(ready.Text.AsSpan("ready:".Length), System.Globalization.CultureInfo.InvariantCulture);
            using var process = System.Diagnostics.Process.GetProcessById(pid);

            var updated = await store.CommitAsync(document =>
                {
                    var renamed = CatalogEdits.SaveEntry(document, app with { Id = "renamed" }, app.Id);
                    return CatalogEdits.MoveEntry(renamed, "renamed", group.Id, 0);
                }
            );
            Assert.Equal(group.Id, Assert.Single(updated.Applications, entry => entry.Id == "renamed").GroupBehavior?.GroupId);
            Assert.Null(runtime.Get("app"));
            Assert.Equal(before with { TargetId = "renamed" }, runtime.Get("alias"));
            Assert.Equal(before with { Id = "renamed", TargetId = "renamed" }, runtime.Get("renamed"));
            Assert.Equal(ready with { TargetId = "renamed" }, Assert.Single(runtime.ReadOutput("alias", "launch")!.Entries));
            var history = await runtime.WaitForStatusAsync(
                "alias",
                [ProcessState.Running],
                0,
                TimeSpan.Zero,
                CancellationToken.None
            );
            Assert.Equal("alias", history?.Observation?.Snapshot.Id);
            Assert.Equal("renamed", history?.Observation?.Snapshot.TargetId);
            Assert.Equal(before.TransitionSequence, history?.Observation?.Sequence);
            Assert.False(process.HasExited);
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.DeleteEntryAsync("renamed"));

            await store.CommitAsync(document => CatalogEdits.SaveEntry(document, app));
            Assert.Equal(ProcessState.Stopped, runtime.Get("app")?.State);
            Assert.True((await runtime.StartAsync("app").WaitAsync(timeout)).Succeeded);
            var independent = Assert.Single(runtime.ReadOutput("app", "launch")!.Entries);
            Assert.NotEqual(ready.Text, independent.Text);

            await runtime.StopAsync("alias").WaitAsync(timeout);
            Assert.True(process.HasExited);
            Assert.Equal(ProcessState.Stopped, runtime.Get("renamed")?.State);
            Assert.Equal(ProcessState.Running, runtime.Get("app")?.State);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task InvalidCatalogEditsPreserveRunningTargetAndPersistedDefinitions()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardInvalidEdit");
        try
        {
            var catalogPath = Path.Combine(directory.FullName, "managed-apps.json");
            var store = await CatalogStore.OpenAsync(catalogPath);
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
            var group = new Group("folder", "Folder", null, []);
            var app = new Entry(
                "app",
                "Application",
                null,
                new("folder"),
                [],
                LaunchStep: launch
            );
            var link = new Entry("link", null, "app", new("folder"), []);
            var committed = await store.CommitAsync(_ => new([group], [app, link]));
            var before = await File.ReadAllBytesAsync(catalogPath);

            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), new());
            var started = await runtime.StartAsync("link").WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(started.Succeeded, started.Detail);
            var running = runtime.Get("link");
            Assert.Equal(ProcessState.Running, running?.State);
            var ready = Assert.Single(runtime.ReadOutput("link", "launch")!.Entries);
            Assert.StartsWith("ready:", ready.Text);
            var pid = int.Parse(ready.Text.AsSpan("ready:".Length), System.Globalization.CultureInfo.InvariantCulture);
            using var process = System.Diagnostics.Process.GetProcessById(pid);

            await RejectEditAsync(
                document => CatalogEdits.SaveEntry(document, app with { Id = "invalid id" }, app.Id),
                "applications[0].id"
            );
            await RejectEditAsync(document => CatalogEdits.SaveEntry(document, app with { Id = "LINK" }), "applications[2].id");
            await RejectEditAsync(
                document => CatalogEdits.SaveGroup(document, group with { GroupBehavior = new("folder") }, group.Id),
                "groups[folder].groupBehavior.groupId"
            );

            async Task RejectEditAsync(Func<Catalog, Catalog> edit, string field)
            {
                var error = await Assert.ThrowsAsync<CatalogValidationException>(() => store.CommitAsync(edit));
                Assert.Single(error.Errors, failure => failure.Field == field);
                Assert.Same(committed, store.Current);
                Assert.Equal(before, await File.ReadAllBytesAsync(catalogPath));
                Assert.Equal(running, runtime.Get("link"));
                Assert.Equal(ready, Assert.Single(runtime.ReadOutput("link", "launch")!.Entries));
                Assert.False(process.HasExited);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingPendingGroupWaitsForRealPreparationToExit(bool dispose)
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardSharedStop");
        try
        {
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "catalog.json"));
            var step = new Preparation(
                "hold",
                "Hold",
                """
                [IO.File]::WriteAllText((Join-Path (Get-Location) 'ready.tmp'), [string]$PID)
                [IO.File]::Move((Join-Path (Get-Location) 'ready.tmp'), (Join-Path (Get-Location) 'ready'))
                Start-Sleep -Seconds 120
                """,
                WorkingDirectory: directory.FullName
            );
            var member = new Entry(
                "member",
                "Member",
                null,
                new("folder"),
                [
                    new("local", "Local", "exit 9")
                ],
                RunApplication: false
            );
            await store.CommitAsync(_ => new([new("folder", "Folder", null, [step])], [member]));
            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), new());
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var operation = runtime.StartFolderAsync("folder");
            var ready = Path.Combine(directory.FullName, "ready");
            while (!File.Exists(ready))
            {
                await Task.Delay(25, deadline.Token);
            }

            using var readyStream = new FileStream(ready, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var readyReader = new StreamReader(readyStream);
            var pid = int.Parse(
                await readyReader.ReadToEndAsync(deadline.Token),
                System.Globalization.CultureInfo.InvariantCulture
            );
            readyReader.Dispose();
            using var preparation = System.Diagnostics.Process.GetProcessById(pid);
            Assert.False(preparation.HasExited);

            var pending = runtime.Get("member");
            Assert.NotNull(pending);
            Assert.True(pending.IsScheduled);
            Assert.Equal("Preparing group", pending.Activity);
            Assert.False(pending.CanStart);
            Assert.True(pending.CanStop);
            Assert.False(pending.CanRestart);
            Assert.Equal(ProcessState.Stopped, pending.State);

            if (dispose)
            {
                await runtime.DisposeAsync().AsTask().WaitAsync(deadline.Token);
            }
            else
            {
                await runtime.StopAsync("member").WaitAsync(deadline.Token);
            }

            Assert.True(preparation.HasExited);
            Assert.Empty(await operation.WaitAsync(deadline.Token));
            Assert.False(runtime.Get("member")?.IsScheduled);
            Assert.Equal(ProcessState.Stopped, runtime.Get("member")?.State);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AcceptedStartKeepsLaunchConfigurationAcrossConcurrentCatalogEdit()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardLaunchSnapshot");
        try
        {
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "catalog.json"));
            var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
            var launch = new Launch(
                "launch",
                "Launch",
                executable,
                ["echo", "0", "original"],
                WorkingDirectory: directory.FullName
            );
            var gate = new Preparation(
                "gate",
                "Gate",
                """
                [IO.File]::WriteAllText((Join-Path (Get-Location) 'ready'), '')
                while (-not [IO.File]::Exists((Join-Path (Get-Location) 'release'))) {
                    Start-Sleep -Milliseconds 25
                }
                """,
                WorkingDirectory: directory.FullName
            );
            var disabled = new Preparation("disabled", "Disabled", "exit 9", Enabled: false);
            var entry = new Entry(
                "app",
                "Application",
                null,
                null,
                [gate, disabled],
                LaunchStep: launch
            );
            await store.CommitAsync(_ => new([], [entry]));
            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), new());
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var start = runtime.StartAsync(entry.Id);
            var ready = Path.Combine(directory.FullName, "ready");
            while (!File.Exists(ready))
            {
                await Task.Delay(25, deadline.Token);
            }

            var revised = entry with { PreparationSteps = [], LaunchStep = launch with { Arguments = ["echo", "0", "revised"] } };
            await store.CommitAsync(document => CatalogEdits.SaveEntry(document, revised, entry.Id), deadline.Token);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "release"), "", deadline.Token);
            await AssertLaunchAsync(start, "original");
            await AssertLaunchAsync(runtime.StartAsync(entry.Id), "revised");

            async Task AssertLaunchAsync(Task<WorkResult> operation, string argument)
            {
                var result = await operation.WaitAsync(deadline.Token);
                Assert.True(result.Succeeded, result.Detail);
                while (runtime.Get(entry.Id)?.State is ProcessState.Preparing or ProcessState.Running)
                {
                    await Task.Delay(25, deadline.Token);
                }

                Assert.Equal(ProcessState.Completed, runtime.Get(entry.Id)?.State);
                var captured = runtime.ReadOutput(entry.Id, launch.Id)!.Entries;
                Assert.Equal(
                    [$"argument:{argument}", $"directory:{directory.FullName}"],
                    captured.Where(static line => line.Stream == OutputStream.Stdout).Take(2).Select(static line => line.Text)
                );
                Assert.Equal("final stderr", Assert.Single(captured, static line => line.Stream == OutputStream.Stderr).Text);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StartingOneEntryRestoresAffectedPeerBeforeLaunchingAndLeavesBoundaryPeerRunning()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardRestorePeers");
        try
        {
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "catalog.json"));
            var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
            var launch = new Launch(
                "launch",
                "Launch",
                executable,
                ["hold", "ignore"],
                Monitoring: MonitoringMode.StartupReadiness,
                StartupKeyword: new("ready:"),
                StartupTimeoutSeconds: 10
            );
            var group = new Group("folder", "Folder", null, [Step("shared")]);
            var boundary = new Group("boundary", "Boundary", new("folder", DisregardGroupSteps: true), []);
            var peer = new Entry(
                "peer",
                "Peer",
                null,
                new("folder"),
                [Step("peer")],
                LaunchStep: launch
            );
            var independent = new Entry(
                "independent",
                "Independent",
                null,
                new("boundary"),
                [Step("independent")],
                LaunchStep: launch
            );
            var requested = new Entry(
                "requested",
                "Requested",
                null,
                new("folder"),
                [Step("requested")],
                LaunchStep: launch
            );
            await store.CommitAsync(_ => new([group, boundary], [peer, independent, requested]));
            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), new());
            var limit = TimeSpan.FromSeconds(20);

            Assert.True((await runtime.StartAsync("peer").WaitAsync(limit)).Succeeded);
            Assert.True((await runtime.StartAsync("independent").WaitAsync(limit)).Succeeded);
            using var predecessor = ReadProcess("peer");
            using var unaffected = ReadProcess("independent");

            Assert.True((await runtime.StartAsync("requested").WaitAsync(limit)).Succeeded);
            using var replacement = ReadProcess("peer");
            Assert.True(predecessor.HasExited);
            Assert.NotEqual(predecessor.Id, replacement.Id);
            Assert.False(unaffected.HasExited);
            Assert.Equal(unaffected.Id, ReadPid("independent"));
            Assert.Equal(ProcessState.Running, runtime.Get("requested")?.State);
            Assert.NotNull(runtime.Get("requested")?.StartedAt);
            Assert.Null(runtime.Get("requested")?.FinishedAt);
            Assert.Equal(
                new[] { "shared", "peer", "independent", "shared", "peer", "requested" },
                await File.ReadAllLinesAsync(Path.Combine(directory.FullName, "execution.txt"))
            );

            Preparation Step(string id) => new(
                id,
                id,
                $"Add-Content -LiteralPath execution.txt -Value '{id}'",
                WorkingDirectory: directory.FullName
            );

            int ReadPid(string id)
            {
                var ready = Assert.Single(runtime.ReadOutput(id, "launch")!.Entries).Text;
                return int.Parse(ready.AsSpan("ready:".Length), System.Globalization.CultureInfo.InvariantCulture);
            }

            System.Diagnostics.Process ReadProcess(string id) => System.Diagnostics.Process.GetProcessById(ReadPid(id));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FailedSharedPreparationDoesNotOverwritePreviousScriptResult()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardScriptResult");
        try
        {
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "catalog.json"));
            var gate = new Preparation(
                "gate",
                "Shared gate",
                "if (Test-Path fail) { exit 9 }",
                WorkingDirectory: directory.FullName
            );
            var script = new Entry(
                "script",
                "Script",
                null,
                new("folder"),
                [new("local", "Local", "Write-Output ok")],
                RunApplication: false
            );
            await store.CommitAsync(_ => new([new("folder", "Folder", null, [gate])], [script]));
            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), new());
            var deadline = TimeSpan.FromSeconds(15);

            Assert.Equal(ScriptRunResult.NotRun, runtime.Get("script")?.ScriptResult);
            Assert.True((await runtime.StartAsync("script").WaitAsync(deadline)).Succeeded);
            Assert.Equal(ProcessState.Stopped, runtime.Get("script")?.State);
            Assert.Equal(ScriptRunResult.Succeeded, runtime.Get("script")?.ScriptResult);
            var previousOutput = runtime.ReadOutput("script", "local")!.Entries;
            Assert.Equal("ok", Assert.Single(previousOutput, static line => line.Stream == OutputStream.Stdout).Text);
            var previousStep = Assert.Single(runtime.Describe("script")!.Steps!, static step => step.Id == "local");

            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "fail"), "");
            Assert.False((await runtime.StartAsync("script").WaitAsync(deadline)).Succeeded);
            var snapshot = Assert.IsType<RunSnapshot>(runtime.Get("script"));
            Assert.Equal(ProcessState.Stopped, snapshot.State);
            Assert.Equal("Group preparation failed", snapshot.Activity);
            Assert.Equal("Group step 'Shared gate' exited with code 9.", snapshot.StatusHint);
            Assert.Equal(ScriptRunResult.Succeeded, snapshot.ScriptResult);
            Assert.Equal(previousOutput.ToArray(), runtime.ReadOutput("script", "local")!.Entries.ToArray());
            Assert.Equal(previousStep, Assert.Single(runtime.Describe("script")!.Steps!, static step => step.Id == "local"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(0, null, false)]
    [InlineData(9, "Preparation step 'Step' exited with code 9.", false)]
    [InlineData(null, "Preparation step 'Step' failed: Runner failed.", false)]
    [InlineData(null, null, true)]
    public async Task ExecutedStepsRecordElapsedTime(int? exitCode, string? diagnostic, bool cancel)
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardStepTime");
        try
        {
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "catalog.json"));
            var script = new Entry(
                "script", "Script", null, null,
                [new("step", "Step", "exit 0"), new("disabled", "Disabled", "exit 9", Enabled: false)],
                RunApplication: false
            );
            await store.CommitAsync(_ => new([], [script]));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var runner = new PreparationRunner(async token =>
            {
                entered.SetResult();
                if (cancel)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }

                return exitCode ?? throw new InvalidOperationException("Runner failed.");
            });
            await using var runtime = new RuntimeManager(store, runner, new());
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var start = runtime.StartAsync(script.Id);
            await entered.Task.WaitAsync(deadline.Token);
            if (cancel)
            {
                await runtime.StopAsync(script.Id).WaitAsync(deadline.Token);
            }

            await start.WaitAsync(deadline.Token);
            var steps = runtime.Describe(script.Id)!.Steps!;
            var step = Assert.Single(steps, static item => item.Id == "step");
            var elapsed = Assert.IsType<DateTimeOffset>(step.FinishedAt) - Assert.IsType<DateTimeOffset>(step.StartedAt);
            var elapsedLine = $"Elapsed time: {elapsed.Minutes}:{elapsed.Seconds:00}";
            string[] expected = diagnostic is null ? [elapsedLine] : [diagnostic, elapsedLine];
            var entries = runtime.ReadOutput(script.Id, step.Id)!.Entries;
            Assert.Equal(expected, entries.Select(static entry => entry.Text));
            Assert.All(entries, static entry => Assert.Equal(OutputStream.Manager, entry.Stream));
            var skipped = Assert.Single(steps, static item => item.Id == "disabled");
            Assert.Null(skipped.StartedAt);
            Assert.False(skipped.HasOutput);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class PreparationRunner(Func<CancellationToken, Task<int?>> prepare) : IProcessRunner
    {
        public Task<int?> PrepareAsync(Preparation step, Action<OutputStream, string> output, CancellationToken cancellationToken)
            => prepare(cancellationToken);

        public Task<int> LaunchAsync(
            Launch launch, Action started, Action<OutputStream, string> output, CancellationToken cancellationToken)
            => throw new InvalidOperationException("A script-only entry cannot launch an application.");
    }
}
