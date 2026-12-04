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
    public void IncludesPackageSpecificAndBareAliases()
    {
        var aliases = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "WindowsApps"
        );
        var package = Path.Combine(aliases, "Microsoft.PowerShell_8wekyb3d8bbwe");
        var path = string.Join(Path.PathSeparator, package, aliases);

        var candidates = PowerShellLocator.GetCandidates(path);

        Assert.Contains(Path.Combine(aliases, "pwsh.exe"), candidates);
        Assert.Contains(Path.Combine(package, "pwsh.exe"), candidates);
    }

    [Theory]
    [InlineData("Windows error 5: Access is denied.")]
    [InlineData("Timed out after 5 seconds.")]
    [InlineData("Exited with code 17.")]
    [InlineData("Unexpected version output.")]
    public async Task RejectsUnsupportedVersionsAndCachesLegacyFallback(string failure)
    {
        string[] paths = ["older", "newest", "same-version", "NEWEST"];
        var versions = new Dictionary<string, Version> { ["older"] = new(6, 0), ["legacy"] = new(5, 1) };
        var checkedPaths = new List<string>();
        var locator = new PowerShellLocator(
            () => paths,
            path =>
            {
                checkedPaths.Add(path);
                return Task.FromResult<(Version?, string?)>(
                    path is "older" or "legacy" ? (versions[path], null) : (null, failure)
                );
            },
            "legacy"
        );

        var result = await locator.LocateAsync(CancellationToken.None);
        Assert.Same(result, await locator.LocateAsync(CancellationToken.None));
        Assert.Equal("legacy", result.Executable);
        Assert.Equal(["older", "newest", "same-version", "legacy"], checkedPaths);
        Assert.Equal(
            [
                "PowerShell version probe failed for 'older': Unsupported version 6.0.",
                $"PowerShell version probe failed for 'newest': {failure}",
                $"PowerShell version probe failed for 'same-version': {failure}"
            ],
            result.Diagnostics
        );
    }

    [Fact]
    public async Task RanksModernCandidatesBeforeProbingLegacy()
    {
        var versions = new Dictionary<string, Version> { ["older"] = new(7, 4), ["first"] = new(7, 6), ["second"] = new(7, 6) };
        var locator = new PowerShellLocator(
            static () => ["older", "first", "second"],
            path => Task.FromResult<(Version?, string?)>((versions[path], null)),
            "legacy"
        );

        var first = await locator.LocateAsync(CancellationToken.None);
        var second = await Assert.IsType<Lazy<Task<PowerShellLocator.Selection>>>(first.Next).Value;
        var third = await Assert.IsType<Lazy<Task<PowerShellLocator.Selection>>>(second.Next).Value;
        Assert.Equal(new[] { "first", "second", "older" }, new[] { first.Executable, second.Executable, third.Executable });
    }

    [Fact]
    public async Task SharesDiscoveryWhenOneWaiterCancels()
    {
        var pending = new TaskCompletionSource<(Version?, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var locator = new PowerShellLocator(static () => [], _ => pending.Task, "legacy");
        using var cancellation = new CancellationTokenSource();
        var cancelled = locator.LocateAsync(cancellation.Token);
        var remaining = locator.LocateAsync(CancellationToken.None);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        pending.SetResult((new(5, 1), null));
        Assert.Equal("legacy", (await remaining).Executable);
        Assert.Same(await remaining, await locator.LocateAsync(CancellationToken.None));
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
            var runner = new WindowsProcessRunner();
            Assert.Equal((new Version(7, 6, 1), (string?)null), await runner.ProbePowerShellAsync(stable));
            var elapsed = Stopwatch.StartNew();
            var results = await Task.WhenAll(runner.ProbePowerShellAsync(preview), runner.ProbePowerShellAsync(unresponsive))
                .WaitAsync(TimeSpan.FromSeconds(15));
            Assert.All(results, static result => Assert.Null(result.Version));
            Assert.Equal("Timed out after 5 seconds.", results[1].Failure);
            Assert.True(elapsed.Elapsed >= TimeSpan.FromSeconds(4));
        }
        finally
        {
            for (var attempt = 1;; attempt++)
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
    public async Task MissingPowerShellReportsManagerOutputAndExitCodeOne(PreparationMode mode)
    {
        var probes = 0;
        var locator = new PowerShellLocator(
            static () => [],
            _ =>
            {
                probes++;
                return Task.FromResult<(Version?, string?)>((null, "Windows error 5: Access is denied."));
            },
            "legacy"
        );
        var runner = new WindowsProcessRunner(null, locator);
        var preparation = new Preparation("script", "Script", "exit 0", Mode: mode);
        var directory = Directory.CreateTempSubdirectory("ProcessYardMissingShell");
        try
        {
            var catalog = await CatalogStore.OpenAsync(ManagerSession.DefaultCatalogPath(directory.FullName));
            var entry = new Entry(
                "target",
                "Target",
                null,
                null,
                [preparation],
                RunApplication: false
            );
            await catalog.CommitAsync(current => CatalogEdits.SaveEntry(current, entry));
            await using var runtime = new RuntimeManager(catalog, runner, new());
            await runtime.StartAsync(entry.Id).WaitAsync(TimeSpan.FromSeconds(10));

            var step = Assert.Single(runtime.Describe(entry.Id)!.Steps!);
            Assert.Equal(ProcessState.Failed, step.State);
            Assert.Equal(1, step.ExitCode);
            var lines = runtime.ReadOutput(entry.Id, preparation.Id)!.Entries;
            Assert.Collection(
                lines.Take(3),
                line =>
                {
                    Assert.Equal(OutputStream.Manager, line.Stream);
                    Assert.Equal("PowerShell version probe failed for 'legacy': Windows error 5: Access is denied.", line.Text);
                },
                line =>
                {
                    Assert.Equal(OutputStream.Manager, line.Stream);
                    Assert.Equal(
                        "No usable PowerShell executable was found. Check the probe diagnostics and retry after fixing the PowerShell installation.",
                        line.Text
                    );
                },
                line =>
                {
                    Assert.Equal(OutputStream.Manager, line.Stream);
                    Assert.Equal("Preparation step 'Script' exited with code 1.", line.Text);
                }
            );
            Assert.Null((await locator.LocateAsync(CancellationToken.None)).Executable);
            Assert.Equal(2, probes);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LegacyFallbackSuppressesFailedCandidateInManagerOutput()
    {
        var legacy = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var locator = new PowerShellLocator(
            static () => ["alias"],
            path => Task.FromResult<(Version?, string?)>(
                path == legacy ? (new Version(5, 1), null) : (null, "Windows error 5: Access is denied.")
            ),
            legacy
        );
        var runner = new WindowsProcessRunner(null, locator);
        var output = new List<(OutputStream Stream, string Text)>();

        var exitCode = await runner.PrepareAsync(
                new Preparation("script", "Script", "exit 0"),
                (stream, text) => output.Add((stream, text)),
                CancellationToken.None
            )
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain(output, static line => line.Stream == OutputStream.Manager);
    }
}