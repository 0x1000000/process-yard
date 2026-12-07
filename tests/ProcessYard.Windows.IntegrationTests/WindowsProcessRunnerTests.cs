using System.Collections.Concurrent;
using System.Collections.Immutable;
using ProcessYard.Core;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class WindowsProcessRunnerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopSendsExitCommandAndFallsBackIfTheProcessStaysOpen(bool readsInput)
    {
        const string finalLine = "closed normally";
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
        var launch = new Launch(
            "launch",
            "Launch",
            fixture,
            readsInput ? ["relay"] : ["hold", "ignore"],
            Shutdown: ShutdownMode.SendStdinLine
        )
        {
            ExitCommand = "exit:" + finalLine
        };
        using var stop = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new ConcurrentQueue<(OutputStream Stream, string Text)>();
        var run = new WindowsProcessRunner().LaunchWithInputAsync(
            launch,
            static (_, writeInput) => Assert.Null(writeInput),
            (stream, text) =>
            {
                output.Enqueue((stream, text));
                if (stream == OutputStream.Stdout && text.StartsWith("ready", StringComparison.Ordinal))
                {
                    ready.TrySetResult();
                }
            },
            stop.Token
        );

        try
        {
            await ready.Task.WaitAsync(deadline.Token);
        }
        finally
        {
            await stop.CancelAsync();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(deadline.Token));
        if (readsInput)
        {
            Assert.Equal((OutputStream.Stdout, finalLine), Assert.Single(output, static line => line.Text == finalLine));
            Assert.DoesNotContain(output, static line => line.Stream == OutputStream.Manager);
        }
        else
        {
            Assert.Equal(
                (OutputStream.Manager, "Stdin shutdown timed out; terminating the owned process tree."),
                Assert.Single(output, static line => line.Stream == OutputStream.Manager)
            );
        }
    }

    [Fact]
    public async Task FailingPreparationIsRunOnceAndPreservesItsExitCode()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var output = new ConcurrentQueue<(OutputStream, string)>();
        var step = new Preparation("failure", "Failure", "[Console]::Error.WriteLine('failed once'); exit 17");
        var runner = new WindowsProcessRunner();

        Assert.Equal(17, await runner.PrepareAsync(step, (stream, line) => output.Enqueue((stream, line)), deadline.Token));
        Assert.Equal((OutputStream.Manager, "failed once"), Assert.Single(output, static line => line.Item2 == "failed once"));
    }

    [Fact]
    public async Task PreparationSyntaxErrorProducesManagerOutput()
    {
        var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var locator = new PowerShellLocator(static () => [], new WindowsProcessRunner().ProbePowerShellAsync, shell);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var output = new ConcurrentQueue<(OutputStream Stream, string Text)>();
        var step = new Preparation("syntax", "Syntax failure", "if (");
        var runner = new WindowsProcessRunner(null, locator);

        Assert.Equal(1, await runner.PrepareAsync(step, (stream, text) => output.Enqueue((stream, text)), deadline.Token));
        Assert.All(output, static line => Assert.Equal(OutputStream.Manager, line.Stream));
        Assert.Contains(output, static line => line.Text.Contains("IfStatementMissingCondition", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FallsBackAfterQualifiedPowerShellCannotBeCreated()
    {
        var unavailable = Path.Combine(AppContext.BaseDirectory, $"missing-{Guid.NewGuid():N}.exe");
        var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var checkedCandidates = new List<string>();
        var locator = new PowerShellLocator(
            () => [unavailable],
            path =>
            {
                checkedCandidates.Add(path);
                return Task.FromResult<(Version?, string?)>((path == unavailable ? new(7, 7) : new(5, 1), null));
            },
            shell
        );
        var runner = new WindowsProcessRunner(null, locator);
        var output = new ConcurrentQueue<(OutputStream Stream, string Text)>();
        var step = new Preparation("fallback", "Fallback", "Write-Output 'ran once'");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        for (var run = 0; run < 2; run++)
        {
            Assert.Equal(0, await runner.PrepareAsync(step, (stream, text) => output.Enqueue((stream, text)), deadline.Token));
            var failure = Assert.Single(output, static line => line.Stream == OutputStream.Manager);
            Assert.StartsWith(
                $"PowerShell '{unavailable}' failed in '{Environment.CurrentDirectory}' (Wait): Windows error 2:",
                failure.Text,
                StringComparison.Ordinal
            );
            Assert.Equal(
                (OutputStream.Stdout, "ran once"),
                Assert.Single(output, static line => line.Stream == OutputStream.Stdout)
            );
            output.Clear();
        }

        Assert.Equal([unavailable, shell], checkedCandidates);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("utf-8")]
    public async Task PreparationCapturesUtf8WithoutAByteOrderMark(string? encoding)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var lines = new ConcurrentQueue<(OutputStream Stream, string Text)>();
        var step = new Preparation(
            "utf8",
            "UTF-8 output",
            """
            $text = [string][char]27 + '[32m' + [char]0x221A + ' Building...' + [char]27 + '[0m'
            $bytes = [Text.Encoding]::UTF8.GetBytes($text + [char]10)
            [Console]::OpenStandardOutput().Write($bytes, 0, $bytes.Length)
            [Console]::OpenStandardError().Write($bytes, 0, $bytes.Length)
            """,
            Environment: encoding is null
                ? null
                : ImmutableDictionary<string, string>.Empty.Add(EnvironmentVariableNames.OutputEncoding, encoding)
        );

        var exitCode = await new WindowsProcessRunner().PrepareAsync(
            step,
            (stream, line) => lines.Enqueue((stream, line)),
            deadline.Token
        );

        Assert.Equal(0, exitCode);
        const string expected = "\u001b[32m\u221a Building...\u001b[0m";
        Assert.Equal(
            [(OutputStream.Stdout, expected), (OutputStream.Manager, expected)],
            lines.Where(line => line.Text == expected).OrderBy(static line => line.Stream).ToArray()
        );
    }

    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    public async Task RealPreparationAndLaunchPreserveArgumentsAndDrainBothStreams(int exitCode)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var runner = new WindowsProcessRunner();
        var directory = Directory.CreateTempSubdirectory("ProcessYardRunner");
        try
        {
            var environment = ImmutableDictionary<string, string>.Empty.Add("PROCESS_YARD_FIXTURE_VALUE", "example value");
            var preparation = new Preparation(
                "prep",
                "Preparation",
                "[IO.File]::WriteAllText((Join-Path (Get-Location) 'prepared.txt'), $env:PROCESS_YARD_FIXTURE_VALUE)",
                WorkingDirectory: directory.FullName,
                Environment: environment
            );
            var lines = new ConcurrentQueue<(OutputStream Stream, string Text)>();

            Assert.Equal(
                0,
                await runner.PrepareAsync(preparation, (stream, line) => lines.Enqueue((stream, line)), deadline.Token)
            );
            Assert.Equal(
                "example value",
                await File.ReadAllTextAsync(Path.Combine(directory.FullName, "prepared.txt"), deadline.Token)
            );
            Assert.All(lines, static line => Assert.Equal(OutputStream.Manager, line.Stream));
            lines.Clear();

            var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
            var launch = new Launch(
                "launch",
                "Launch",
                executable,
                ["echo", exitCode.ToString(), "two words", ""],
                directory.FullName,
                environment
            );
            Assert.Equal(
                exitCode,
                await runner.LaunchAsync(launch, (stream, line) => lines.Enqueue((stream, line)), deadline.Token)
            );
            Assert.Equal(
                new[]
                {
                    "argument:two words",
                    "argument:",
                    $"directory:{directory.FullName}",
                    "environment:example value",
                    "final stdout"
                },
                lines.Where(static line => line.Stream == OutputStream.Stdout).Select(static line => line.Text)
            );
            Assert.Equal(
                (OutputStream.Stderr, "final stderr"),
                Assert.Single(lines, static line => line.Stream == OutputStream.Stderr)
            );
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunReapsOwnedChildWithoutStoppingUnrelatedInstance(bool naturalExit)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var directory = Directory.CreateTempSubdirectory("ProcessYardJob");
        var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
        var release = Path.Combine(directory.FullName, "release");
        var unrelatedStart
            = new System.Diagnostics.ProcessStartInfo(executable) { CreateNoWindow = true, UseShellExecute = false };
        unrelatedStart.ArgumentList.Add("wait-file");
        unrelatedStart.ArgumentList.Add(release);
        using var unrelated = System.Diagnostics.Process.Start(unrelatedStart)!;
        try
        {
            var arguments = naturalExit
                ? ImmutableArray.Create("tree", release, "exit-parent")
                : ImmutableArray.Create("tree", release);
            var childReported
                = new TaskCompletionSource<System.Diagnostics.Process>(TaskCreationOptions.RunContinuationsAsynchronously);
            var runner = new WindowsProcessRunner();
            var run = runner.LaunchAsync(
                new("tree", "Tree", executable, arguments),
                (stream, line) =>
                {
                    if (stream == OutputStream.Stdout && line.StartsWith("child:", StringComparison.Ordinal))
                    {
                        var pid = int.Parse(line.AsSpan("child:".Length), System.Globalization.CultureInfo.InvariantCulture);
                        var child = System.Diagnostics.Process.GetProcessById(pid);
                        if (!childReported.TrySetResult(child))
                        {
                            child.Dispose();
                        }
                    }
                },
                stop.Token
            );

            using var child = await childReported.Task.WaitAsync(deadline.Token);
            if (naturalExit)
            {
                Assert.Equal(0, await run.WaitAsync(deadline.Token));
            }
            else
            {
                Assert.False(child.HasExited);
                await stop.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(deadline.Token));
            }

            await child.WaitForExitAsync(deadline.Token);
            Assert.False(unrelated.HasExited);
        }
        finally
        {
            await stop.CancelAsync();
            if (!unrelated.HasExited)
            {
                unrelated.Kill();
                await unrelated.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AbruptOwnerExitClosesJobAndTerminatesGrandchild()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var directory = Directory.CreateTempSubdirectory("ProcessYardOwner");
        var release = Path.Combine(directory.FullName, "release");
        var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
        var start = new System.Diagnostics.ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        };
        start.ArgumentList.Add("host-tree");
        start.ArgumentList.Add(release);
        using var owner = System.Diagnostics.Process.Start(start)!;
        try
        {
            var line = await owner.StandardOutput.ReadLineAsync(deadline.Token);
            Assert.NotNull(line);
            Assert.StartsWith("child:", line);
            var pid = int.Parse(line.AsSpan("child:".Length), System.Globalization.CultureInfo.InvariantCulture);
            using var child = System.Diagnostics.Process.GetProcessById(pid);
            Assert.False(child.HasExited);

            owner.Kill(entireProcessTree: false);
            await owner.WaitForExitAsync(deadline.Token);
            await child.WaitForExitAsync(deadline.Token);
            Assert.True(child.HasExited);
        }
        finally
        {
            File.WriteAllText(release, "");
            if (!owner.HasExited)
            {
                owner.Kill();
                await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StopDeliversCtrlBreakAndDrainsTheHandlersOutput()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
        var runner = new WindowsProcessRunner(executable);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lines = new ConcurrentQueue<string>();
        var run = runner.LaunchAsync(
            new("console", "Console", executable, ["hold", "exit"]),
            (stream, line) =>
            {
                if (stream == OutputStream.Stdout)
                {
                    lines.Enqueue(line);
                    if (line.StartsWith("ready:", StringComparison.Ordinal))
                    {
                        ready.TrySetResult();
                    }
                }
            },
            stop.Token
        );
        try
        {
            await ready.Task.WaitAsync(deadline.Token);
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(deadline.Token));
        }

        Assert.Collection(
            lines,
            static line => Assert.StartsWith("ready:", line),
            static line => Assert.Equal("signal:ControlBreak", line)
        );
    }

    [Fact]
    public async Task StopAnswersTheBatchTerminationPromptBeforeTheGracePeriodExpires()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var directory = Directory.CreateTempSubdirectory("ProcessYardBatch");
        try
        {
            var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
            var batch = Path.Combine(directory.FullName, "hold file.cmd");
            await File.WriteAllTextAsync(
                batch,
                $"""
                 @echo off
                 echo arg:["%~1"]
                 "{executable}" hold exit
                 """,
                deadline.Token
            );
            var runner = new WindowsProcessRunner(executable);
            var lines = new ConcurrentQueue<(OutputStream Stream, string Text)>();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var run = runner.LaunchAsync(
                new("batch", "Batch", batch, ["two words & 100%"]),
                (stream, line) =>
                {
                    lines.Enqueue((stream, line));
                    if (line.StartsWith("ready:", StringComparison.Ordinal))
                    {
                        ready.TrySetResult();
                    }
                },
                stop.Token
            );
            try
            {
                var first = await Task.WhenAny(ready.Task, run).WaitAsync(deadline.Token);
                Assert.Same(ready.Task, first);
            }
            finally
            {
                await stop.CancelAsync();
                if (!run.IsCompletedSuccessfully)
                {
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(deadline.Token));
                }
            }

            Assert.Contains((OutputStream.Stdout, "arg:[\"two words & 100%\"]"), lines);
            Assert.DoesNotContain(lines, static line => line.Stream == OutputStream.Manager);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DetachedPowerShellPreparationSurvivesRuntimeDisposal()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var directory = Directory.CreateTempSubdirectory("ProcessYardDetached");
        System.Diagnostics.Process? detached = null;
        try
        {
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "catalog.json"));
            var step = new Preparation(
                "detach",
                "Detached",
                """
                [IO.File]::WriteAllText((Join-Path (Get-Location) 'ready.tmp'), [string]$PID)
                [IO.File]::Move((Join-Path (Get-Location) 'ready.tmp'), (Join-Path (Get-Location) 'ready'))
                $deadline = [DateTime]::UtcNow.AddSeconds(30)
                while (-not (Test-Path release) -and [DateTime]::UtcNow -lt $deadline) {
                    Start-Sleep -Milliseconds 25
                }
                """,
                WorkingDirectory: directory.FullName,
                Mode: PreparationMode.Detached
            );
            await store.CommitAsync(_ => new(
                    [],
                    [
                        new(
                            "script",
                            "Script",
                            null,
                            null,
                            [step],
                            RunApplication: false
                        )
                    ]
                )
            );

            await using (var runtime = new RuntimeManager(store, new WindowsProcessRunner(), new()))
            {
                var result = await runtime.StartAsync("script").WaitAsync(deadline.Token);
                Assert.True(result.Succeeded, result.Detail);
                var file = Path.Combine(directory.FullName, "ready");
                while (!File.Exists(file))
                {
                    await Task.Delay(25, deadline.Token);
                }

                await using var stream = new FileStream(
                    file,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete
                );
                using var reader = new StreamReader(stream);
                var pid = int.Parse(
                    await reader.ReadToEndAsync(deadline.Token),
                    System.Globalization.CultureInfo.InvariantCulture
                );
                detached = System.Diagnostics.Process.GetProcessById(pid);
                Assert.All(
                    runtime.ReadOutput("script", "detach")!.Entries,
                    static line => Assert.Equal(OutputStream.Manager, line.Stream)
                );
            }

            Assert.NotNull(detached);
            Assert.False(detached.HasExited);
        }
        finally
        {
            File.WriteAllText(Path.Combine(directory.FullName, "release"), "");
            if (detached is not null)
            {
                using (detached)
                {
                    await detached.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
            }

            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FailedExecutableCreationIsReportedAndTargetCanBeStartedAfterCorrection()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardMissingExecutable");
        try
        {
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "catalog.json"));
            var launch = new Launch("launch", "Launch", Path.Combine(directory.FullName, "missing.exe"), []);
            var entry = new Entry(
                "app",
                "Application",
                null,
                null,
                [],
                LaunchStep: launch
            );
            await store.CommitAsync(_ => new([], [entry]));
            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), new());
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));

            var failed = await runtime.StartAsync("app").WaitAsync(deadline.Token);
            Assert.False(failed.Succeeded);
            Assert.False(string.IsNullOrWhiteSpace(failed.Detail));
            Assert.Equal(ProcessState.Failed, runtime.Get("app")?.State);
            var failedStep = Assert.Single(runtime.Describe("app")!.Steps!);
            Assert.Equal(ProcessState.Failed, failedStep.State);
            Assert.Null(failedStep.ExitCode);
            Assert.True(failedStep.HasOutput);
            var diagnostic = Assert.Single(runtime.ReadOutput("app", launch.Id)!.Entries);
            Assert.Equal(OutputStream.Manager, diagnostic.Stream);
            Assert.Equal(failed.Detail, diagnostic.Text);

            var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
            await store.CommitAsync(document => CatalogEdits.SaveEntry(
                    document,
                    entry with { LaunchStep = launch with { Executable = executable, Arguments = ["echo", "0"] } },
                    entry.Id
                )
            );
            var before = runtime.Get("app")!.TransitionSequence;
            Assert.True((await runtime.StartAsync("app").WaitAsync(deadline.Token)).Succeeded);
            var completed = await runtime.WaitForStatusAsync(
                "app",
                [ProcessState.Completed],
                before,
                TimeSpan.FromSeconds(5),
                deadline.Token
            );
            Assert.Equal(WaitOutcome.Matched, completed?.Outcome);
            Assert.Equal(0, completed?.Observation?.Snapshot.ExitCode);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}