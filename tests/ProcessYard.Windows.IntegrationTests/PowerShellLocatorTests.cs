using System.Diagnostics;
using ProcessYard.Core;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;
using ProcessYard.Windows;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class PowerShellLocatorTests
{
    [Fact]
    public async Task ChoosesNewestVersionAndKeepsCandidateOrderOnTies()
    {
        string[] paths = ["standard", "older", "invalid", "newest", "same-version", "NEWEST"];
        var versions = new Dictionary<string, Version?>
        {
            ["standard"] = new(7, 4),
            ["older"] = new(7, 3),
            ["invalid"] = null,
            ["newest"] = new(7, 6),
            ["same-version"] = new(7, 6)
        };
        var locator = new PowerShellLocator(() => paths, static () => "legacy", path => Task.FromResult(versions[path]));

        Assert.Equal("newest", await locator.LocateAsync(CancellationToken.None));
        versions["standard"] = new(7, 6);
        locator = new(() => paths, static () => "legacy", path => Task.FromResult(versions[path]));
        Assert.Equal("standard", await locator.LocateAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SharesDiscoveryWhenOneWaiterCancelsAndCachesFallback()
    {
        var pending = new TaskCompletionSource<Version?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probes = new List<string>();
        var locator = new PowerShellLocator(
            static () => ["modern"],
            static () => "legacy",
            path =>
            {
                probes.Add(path);
                return path == "modern" ? pending.Task : Task.FromResult<Version?>(new(5, 1));
            });
        using var cancellation = new CancellationTokenSource();
        var cancelled = locator.LocateAsync(cancellation.Token);
        var remaining = locator.LocateAsync(CancellationToken.None);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        pending.SetResult(null);
        Assert.Equal("legacy", await remaining);
        Assert.Equal("legacy", await locator.LocateAsync(CancellationToken.None));
        Assert.Equal(["modern", "legacy"], probes);
    }

    [Fact]
    public async Task ProbeRejectsPreviewAndTimesOutAnUnresponsiveCandidate()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardShellProbe");
        try
        {
            var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console");
            foreach (var file in Directory.EnumerateFiles(fixture))
            {
                File.Copy(file, Path.Combine(directory.FullName, Path.GetFileName(file)));
            }

            var unresponsive = Path.Combine(directory.FullName, "ProcessYard.TestConsole.exe");
            var preview = Path.Combine(directory.FullName, "preview.exe");
            var stable = Path.Combine(directory.FullName, "stable.exe");
            File.Copy(unresponsive, preview);
            File.Copy(unresponsive, stable);
            Assert.Equal(new Version(7, 6, 1), await PowerShellLocator.ProbeAsync(stable));
            var elapsed = Stopwatch.StartNew();
            var results = await Task.WhenAll(PowerShellLocator.ProbeAsync(preview), PowerShellLocator.ProbeAsync(unresponsive))
                .WaitAsync(TimeSpan.FromSeconds(15));
            Assert.All(results, static version => Assert.Null(version));
            Assert.True(elapsed.Elapsed >= TimeSpan.FromSeconds(4));
        }
        finally
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    directory.Delete(recursive: true);
                    break;
                }
                catch (UnauthorizedAccessException) when (attempt < 10)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(100));
                }
            }
        }
    }

    [Theory]
    [InlineData(PreparationMode.Wait)]
    [InlineData(PreparationMode.Detached)]
    public async Task MissingPowerShellReportsStderrAndExitCodeOne(PreparationMode mode)
    {
        var probes = 0;
        var locator = new PowerShellLocator(static () => [], static () => "legacy", _ =>
        {
            probes++;
            return Task.FromResult<Version?>(null);
        });
        var runner = new WindowsProcessRunner(null, locator);
        var preparation = new Preparation("script", "Script", "exit 0", Mode: mode);
        var directory = Directory.CreateTempSubdirectory("ProcessYardMissingShell");
        try
        {
            var catalog = await CatalogStore.OpenAsync(ManagerSession.DefaultCatalogPath(directory.FullName));
            var entry = new Entry("target", "Target", null, null, [preparation], RunApplication: false);
            await catalog.CommitAsync(current => CatalogEdits.SaveEntry(current, entry));
            await using var runtime = new RuntimeManager(catalog, runner, new());
            await runtime.StartAsync(entry.Id).WaitAsync(TimeSpan.FromSeconds(10));

            var step = Assert.Single(runtime.Describe(entry.Id)!.Steps!);
            Assert.Equal(ProcessState.Failed, step.State);
            Assert.Equal(1, step.ExitCode);
            var line = Assert.Single(runtime.ReadOutput(entry.Id, preparation.Id)!.Entries);
            Assert.Equal(OutputStream.Stderr, line.Stream);
            Assert.Equal("PowerShell was not found. Install PowerShell 7 or make pwsh.exe available on PATH, then restart ProcessYard.", line.Text);
            Assert.Null(await locator.LocateAsync(CancellationToken.None));
            Assert.Equal(1, probes);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
