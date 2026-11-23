using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace ProcessYard.Windows;

internal sealed class PowerShellLocator(
    Func<IEnumerable<string>> candidates,
    Func<string> fallback,
    Func<string, Task<Version?>> probe)
{
    private const string PowerShellExecutable = "pwsh.exe";
    private const string PowerShellFolder = "PowerShell";
    private const string StableInstallationFolder = "7";
    private const string PathVariable = "PATH";
    private const string WindowsPowerShellFolder = "WindowsPowerShell";
    private const string WindowsPowerShellVersionFolder = "v1.0";
    private const string VersionCommand = "$PSVersionTable.PSVersion.ToString()";
    private const int MinimumModernMajorVersion = 7;
    private const int ProbeTimeoutSeconds = 5;

    internal static PowerShellLocator Shared { get; } = new(
        GetCandidates,
        static () => Path.Combine(Environment.SystemDirectory, WindowsPowerShellFolder,
            WindowsPowerShellVersionFolder, WindowsExecutableNames.PowerShell),
        ProbeAsync);

    private readonly Lazy<Task<string?>> executable = new(() => Task.Run(() => FindAsync(candidates, fallback, probe)));

    internal Task<string?> LocateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return this.executable.Value.WaitAsync(cancellationToken);
    }

    private static async Task<string?> FindAsync(
        Func<IEnumerable<string>> candidates,
        Func<string> fallback,
        Func<string, Task<Version?>> probe)
    {
        var paths = candidates().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var versions = await Task.WhenAll(paths.Select(probe));
        Version? bestVersion = null;
        string? bestPath = null;
        for (var index = 0; index < paths.Length; index++)
        {
            var version = versions[index];
            if (version is { Major: >= MinimumModernMajorVersion } && version > bestVersion)
            {
                bestPath = paths[index];
                bestVersion = version;
            }
        }

        if (bestPath is not null)
        {
            return bestPath;
        }

        var legacyPath = fallback();
        return await probe(legacyPath) is not null ? legacyPath : null;
    }

    private static IEnumerable<string> GetCandidates()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (Path.IsPathFullyQualified(programFiles))
        {
            yield return Path.Combine(programFiles, PowerShellFolder, StableInstallationFolder, PowerShellExecutable);
        }

        var path = Environment.GetEnvironmentVariable(PathVariable) ?? string.Empty;
        foreach (var entry in path.Split(Path.PathSeparator))
        {
            var directory = entry.Trim().Trim('"');
            if (Path.IsPathFullyQualified(directory))
            {
                yield return Path.Combine(directory, PowerShellExecutable);
            }
        }
    }

    internal static async Task<Version?> ProbeAsync(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("-NoLogo");
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(VersionCommand)));

        using var process = new Process { StartInfo = start };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(ProbeTimeoutSeconds));
        try
        {
            if (!process.Start())
            {
                return null;
            }

            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(output, process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token),
                process.WaitForExitAsync(timeout.Token));
            return process.ExitCode == 0 && Version.TryParse((await output).Trim(), out var version) ? version : null;
        }
        catch (Win32Exception)
        {
            return null;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            catch (InvalidOperationException)
            {
                // The probe exited after the timeout.
            }
            catch (Win32Exception)
            {
                // The probe could not be terminated.
            }

            return null;
        }
    }
}
