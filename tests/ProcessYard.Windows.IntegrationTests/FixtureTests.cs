using System.Diagnostics;
using ProcessYard.Core;
using ProcessYard.Core.Transitions;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class FixtureTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    public async Task ConsoleReportsExactArgumentsEnvironmentAndFinalStreams(int exitCode)
    {
        var start = ConsoleStart("echo", exitCode.ToString(), "two words", "", "quoted \"value\"");
        start.WorkingDirectory = AppContext.BaseDirectory;
        start.Environment["PROCESS_YARD_FIXTURE_VALUE"] = "fixture value";
        using var process = Process.Start(start)!;
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(Deadline);

            Assert.Equal(exitCode, process.ExitCode);
            Assert.Equal(
                new[]
                {
                    "argument:two words",
                    "argument:",
                    "argument:quoted \"value\"",
                    $"directory:{Path.TrimEndingDirectorySeparator(start.WorkingDirectory)}",
                    "environment:fixture value",
                    "final stdout",
                    ""
                },
                (await stdout.WaitAsync(Deadline)).Split(Environment.NewLine)
            );
            Assert.Equal($"final stderr{Environment.NewLine}", await stderr.WaitAsync(Deadline));
        }
        finally
        {
            await CleanUpAsync(process);
        }
    }

    [Fact]
    public async Task RealProcessStreamsDriveContinuousMonitoringAndKeepSeparateOutput()
    {
        var launch = new Launch(
            "launch",
            "Test console",
            "fixture.exe",
            [],
            Monitoring: MonitoringMode.ContinuousProcessing,
            Success: new("DONE", MarkerStream.Stdout),
            Error: new("FAILED", MarkerStream.Stderr)
        );
        var output = new OutputBuffer("fixture", launch.Id, 10, 1000);
        using var process = Process.Start(ConsoleStart("relay"))!;
        try
        {
            Assert.Equal("ready", await process.StandardOutput.ReadLineAsync().WaitAsync(Deadline));
            await process.StandardInput.WriteLineAsync("DONE");
            await process.StandardInput.WriteLineAsync("stderr:FAILED");
            await process.StandardInput.WriteLineAsync("exit");

            var success = await process.StandardOutput.ReadLineAsync().WaitAsync(Deadline);
            var failure = await process.StandardError.ReadLineAsync().WaitAsync(Deadline);
            Assert.NotNull(success);
            Assert.Equal("DONE", success);
            Assert.NotNull(failure);
            Assert.Equal("FAILED", failure);
            output.Append(OutputStream.Stdout, success, DateTimeOffset.UnixEpoch);
            output.Append(OutputStream.Stderr, failure, DateTimeOffset.UnixEpoch);

            Assert.Equal(
                ProcessState.WaitingAfterSuccess,
                OutputMarkers.Observe(launch, ProcessState.Processing, OutputStream.Stdout, success)
            );
            Assert.Equal(
                ProcessState.WaitingAfterFailure,
                OutputMarkers.Observe(launch, ProcessState.WaitingAfterSuccess, OutputStream.Stderr, failure)
            );
            Assert.Equal(
                new[] { OutputStream.Stdout, OutputStream.Stderr },
                output.Read().Entries.Select(static line => line.Stream)
            );
            await process.WaitForExitAsync().WaitAsync(Deadline);
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            await CleanUpAsync(process);
        }
    }

    private static ProcessStartInfo ConsoleStart(params string[] arguments)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        return start;
    }

    private static async Task CleanUpAsync(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(Deadline);
        }
    }
}