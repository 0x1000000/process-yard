using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Principal;
using System.Text;
using ProcessYard.Core;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class ProcessElevationTests
{
    private const string ReadIdentity = """
                                        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
                                        $principal = [Security.Principal.WindowsPrincipal]::new($identity)
                                        $report = "$($identity.User.Value):$($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))"
                                        """;

    private const string DetachedOutputFile = "identity.txt";
    private const string OutputPathVariable = "PROCESS_YARD_IDENTITY_OUTPUT";
    private const string BatchFile = "identity.cmd";
    private const string ConsoleFixtureExecutable = "ProcessYard.TestConsole.exe";
    private const int LaunchExitCode = 17;

    private static readonly string PowerShell = Path.Combine(
        Environment.SystemDirectory,
        "WindowsPowerShell",
        "v1.0",
        "powershell.exe"
    );

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ExecutablesAndBatchFilesUseTheConfiguredPrivileges(bool inheritElevation, bool batch)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var directory = Directory.CreateTempSubdirectory("ProcessYardLaunchElevation");
        try
        {
            var command = Encode(
                ReadIdentity + $"""

                                [Console]::WriteLine($report)
                                [Console]::Error.WriteLine('fixture stderr')
                                exit {LaunchExitCode}
                                """
            );
            var executable = PowerShell;
            string[] arguments = ["-NoProfile", "-EncodedCommand", command];
            if (batch)
            {
                executable = Path.Combine(directory.FullName, BatchFile);
                await File.WriteAllTextAsync(
                    executable,
                    $"""
                     @"{PowerShell}" -NoProfile -EncodedCommand {command}
                     @exit /b %errorlevel%
                     """,
                    deadline.Token
                );
                arguments = [];
            }

            var launch = new Launch("launch", "Launch", executable, [.. arguments], WorkingDirectory: directory.FullName)
            {
                InheritElevation = inheritElevation
            };
            var lines = new ConcurrentQueue<(OutputStream Stream, string Text)>();
            var runner = new WindowsProcessRunner();
            Assert.Equal(
                LaunchExitCode,
                await runner.LaunchAsync(launch, (stream, line) => lines.Enqueue((stream, line)), deadline.Token)
            );
            Assert.Equal(
                ExpectedIdentity(inheritElevation),
                Assert.Single(lines, static line => line.Stream == OutputStream.Stdout).Text
            );
            Assert.Contains((OutputStream.Stderr, "fixture stderr"), lines);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, PreparationMode.Wait)]
    [InlineData(false, PreparationMode.Detached)]
    [InlineData(true, PreparationMode.Wait)]
    [InlineData(true, PreparationMode.Detached)]
    public async Task PreparationUsesTheConfiguredPrivileges(bool inheritElevation, PreparationMode mode)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var directory = Directory.CreateTempSubdirectory("ProcessYardScriptElevation");
        try
        {
            var output = Path.Combine(directory.FullName, DetachedOutputFile);
            var script = ReadIdentity + (mode == PreparationMode.Wait
                ? $"\n[Console]::WriteLine($report); exit {LaunchExitCode}"
                : $"\n$path = $env:{OutputPathVariable}; [IO.File]::WriteAllText(\"$path.tmp\", $report); " +
                  "[IO.File]::Move(\"$path.tmp\", $path)");
            var environment = ImmutableDictionary<string, string>.Empty.Add(OutputPathVariable, output);
            var preparation = new Preparation("prep", "Prep", script, Environment: environment, Mode: mode)
            {
                InheritElevation = inheritElevation
            };
            var lines = new ConcurrentQueue<(OutputStream Stream, string Text)>();
            var runner = new WindowsProcessRunner(
                Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", ConsoleFixtureExecutable)
            );
            var result = await runner.PrepareAsync(preparation, (stream, line) => lines.Enqueue((stream, line)), deadline.Token);
            if (mode == PreparationMode.Wait)
            {
                Assert.Equal(LaunchExitCode, result);
                Assert.Equal(
                    ExpectedIdentity(inheritElevation),
                    Assert.Single(lines, static line => line.Stream == OutputStream.Stdout).Text
                );
            }
            else
            {
                Assert.Null(result);
                while (!File.Exists(output))
                {
                    await Task.Delay(25, deadline.Token);
                }

                Assert.Equal(ExpectedIdentity(inheritElevation), await File.ReadAllTextAsync(output, deadline.Token));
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
    public async Task FolderPreparationAndCleanupKeepTheirOwnSettings(bool inheritFolderElevation)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var directory = Directory.CreateTempSubdirectory("ProcessYardFolderElevation");
        try
        {
            var identityScript = ReadIdentity + "\n[Console]::WriteLine($report)";
            var group = new Group(
                "folder",
                "Folder",
                null,
                [new("prepare", "Prepare", identityScript) { InheritElevation = inheritFolderElevation }]
            );
            var app = new Entry(
                "app",
                "App",
                null,
                new(GroupId: group.Id),
                [],
                LaunchStep: new("launch", "Launch", PowerShell, ["-NoProfile", "-Command", "exit 0"]),
                CleanupSteps: [new("cleanup", "Cleanup", identityScript) { InheritElevation = !inheritFolderElevation }]
            );
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "catalog.json"));
            await store.CommitAsync(_ => new([group], [app]));
            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), new());

            await runtime.StartAsync(app.Id).WaitAsync(deadline.Token);
            var result = await runtime.WaitForStatusAsync(
                app.Id,
                [ProcessState.Completed],
                0,
                TimeSpan.FromSeconds(20),
                deadline.Token
            );
            Assert.Equal(WaitOutcome.Matched, result?.Outcome);
            Assert.Equal(
                ExpectedIdentity(inheritFolderElevation),
                Assert.Single(
                        runtime.ReadOutput(app.Id, "folder:prepare")!.Entries,
                        static line => line.Stream == OutputStream.Stdout
                    )
                    .Text
            );
            Assert.Equal(
                ExpectedIdentity(!inheritFolderElevation),
                Assert.Single(runtime.ReadOutput(app.Id, "cleanup")!.Entries, static line => line.Stream == OutputStream.Stdout)
                    .Text
            );
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string Encode(string script) => Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

    private static string ExpectedIdentity(bool inheritElevation)
    {
        using var identity = WindowsIdentity.GetCurrent();
        return
            $"{identity.User!.Value}:{inheritElevation && new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)}";
    }
}