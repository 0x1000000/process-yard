using Microsoft.Extensions.Logging;

namespace ProcessYard.Windows;

internal sealed class PowerShellLocator(
    Func<IEnumerable<string>> candidates,
    Func<string, Task<(Version? Version, string? Failure)>> probe,
    string legacyExecutable,
    ILogger? logger = null)
{
    private const string PowerShellExecutable = "pwsh.exe";
    private const string PowerShellFolder = "PowerShell";
    private const string StableInstallationFolder = "7";
    private const string PathVariable = "PATH";
    private const string WindowsPowerShellFolder = "WindowsPowerShell";
    private const string WindowsPowerShellVersionFolder = "v1.0";
    private const int MinimumModernMajorVersion = 7;

    private readonly Lock discoveryLock = new();
    private Task<Selection>? discovery;

    internal static PowerShellLocator Create(
        Func<string, Task<(Version? Version, string? Failure)>> probe,
        ILogger? logger = null)
        => new(
            static () => GetCandidates(Environment.GetEnvironmentVariable(PathVariable) ?? string.Empty),
            probe,
            Path.Combine(
                Environment.SystemDirectory,
                WindowsPowerShellFolder,
                WindowsPowerShellVersionFolder,
                WindowsExecutableNames.PowerShell
            ),
            logger
        );

    internal Task<Selection> LocateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (this.discoveryLock)
        {
            if (this.discovery is null || (this.discovery.IsCompletedSuccessfully && this.discovery.Result.Executable is null))
            {
                this.discovery = Task.Run(this.FindAsync);
            }

            return this.discovery.WaitAsync(cancellationToken);
        }
    }

    private async Task<Selection> FindAsync()
    {
        var paths = candidates().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        logger?.LogDebug("Probing {CandidateCount} PowerShell candidates", paths.Length);
        var results = await Task.WhenAll(paths.Select(async path => (Path: path, Result: await probe(path))));
        var diagnostics = new List<string>();
        foreach (var (path, result) in results)
        {
            AddDiagnostic(
                diagnostics,
                path,
                result.Failure ?? (result.Version is { Major: < MinimumModernMajorVersion } version
                    ? $"Unsupported version {version}."
                    : null)
            );
        }

        var ranked = results.Where(static item => item.Result.Version is { Major: >= MinimumModernMajorVersion })
            .OrderByDescending(static item => item.Result.Version)
            .Select(static item => item.Path)
            .ToArray();
        return await SelectAsync(0, diagnostics);

        async Task<Selection> SelectAsync(int index, List<string> failures)
        {
            if (index < ranked.Length)
            {
                return new(ranked[index], failures.AsReadOnly(), new(() => Task.Run(() => SelectAsync(index + 1, []))));
            }

            var (version, failure) = await probe(legacyExecutable);
            AddDiagnostic(failures, legacyExecutable, failure);
            if (version is null)
            {
                logger?.LogError("ProcessYard could not find a usable PowerShell executable");
            }

            return new(version is null ? null : legacyExecutable, failures.AsReadOnly(), null);
        }

        void AddDiagnostic(List<string> failures, string path, string? failure)
        {
            if (failure is not null)
            {
                logger?.LogWarning("PowerShell version probe failed for '{PowerShellPath}': {Failure}", path, failure);
                failures.Add($"PowerShell version probe failed for '{path}': {failure}");
            }
        }
    }

    internal static IEnumerable<string> GetCandidates(string path)
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (Path.IsPathFullyQualified(programFiles))
        {
            yield return Path.Combine(programFiles, PowerShellFolder, StableInstallationFolder, PowerShellExecutable);
        }

        foreach (var entry in path.Split(Path.PathSeparator))
        {
            var directory = entry.Trim().Trim('"');
            if (Path.IsPathFullyQualified(directory))
            {
                yield return Path.Combine(directory, PowerShellExecutable);
            }
        }
    }

    internal sealed record Selection(string? Executable, IReadOnlyList<string> Diagnostics, Lazy<Task<Selection>>? Next);
}
