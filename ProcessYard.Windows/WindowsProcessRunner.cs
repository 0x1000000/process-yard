using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using Microsoft.Extensions.Logging;
using ProcessYard.Core;
using ProcessYard.Core.Runtime;
using ProcessYard.Windows.Processes;

namespace ProcessYard.Windows;

public sealed class WindowsProcessRunner : IProcessRunner
{
    private const int PowerShellNotFoundExitCode = 1;
    private const string VersionCommand = "$PSVersionTable.PSVersion.ToString()";
    private const int ProbeTimeoutSeconds = 5;
    private const int FileNotFoundError = 2;
    private const int PathNotFoundError = 3;
    private const int AccessDeniedError = 5;
    private const int BadExecutableFormatError = 193;
    private const int ExecutableMachineMismatchError = 216;
    private const int InvalidDirectoryError = 267;
    private const string ConsoleEncodingValue = "console";
    private static readonly TimeSpan GracePeriod = TimeSpan.FromSeconds(3);
    private readonly string? consoleBreakHelper;
    private readonly PowerShellLocator powerShellLocator;
    private readonly PowerShellLocator standardPowerShellLocator;
    private readonly ILogger<WindowsProcessRunner>? _logger;

    public WindowsProcessRunner(string? consoleBreakHelper = null, ILogger<WindowsProcessRunner>? logger = null)
    {
        this.consoleBreakHelper = consoleBreakHelper;
        this._logger = logger;
        this.powerShellLocator = PowerShellLocator.Create(this.ProbePowerShellAsync, logger);
        this.standardPowerShellLocator = PowerShellLocator.Create(
            executable => this.ProbePowerShellAsync(executable, reduceElevation: true),
            logger
        );
    }

    internal WindowsProcessRunner(string? consoleBreakHelper, PowerShellLocator powerShellLocator)
    {
        this.consoleBreakHelper = consoleBreakHelper;
        this.powerShellLocator = powerShellLocator;
        this.standardPowerShellLocator = powerShellLocator;
    }

    public async Task<int?> PrepareAsync(
        Preparation step,
        Action<OutputStream, string> output,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var reduceElevation = ProcessLaunchToken.RequiresReduction(step.InheritElevation);
        var locator = reduceElevation ? this.standardPowerShellLocator : this.powerShellLocator;
        var selection = await locator.LocateAsync(cancellationToken);
        var probeDiagnostics = new List<string>(selection.Diagnostics);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (selection.Executable is not { } executable)
            {
                foreach (var diagnostic in probeDiagnostics)
                {
                    output(OutputStream.Manager, diagnostic);
                }

                output(
                    OutputStream.Manager,
                    "No usable PowerShell executable was found. Check the probe diagnostics and retry after fixing the PowerShell installation."
                );
                return PowerShellNotFoundExitCode;
            }

            var start = CreatePowerShellStartInfo(
                executable,
                "$ProgressPreference = 'SilentlyContinue'; " + step.Script,
                step.WorkingDirectory,
                step.Environment
            );
            try
            {
                if (step.Mode == PreparationMode.Detached)
                {
                    start.RedirectStandardOutput = false;
                    start.RedirectStandardError = false;
                    if (reduceElevation)
                    {
                        using var token = ProcessLaunchToken.CreateStandard();
                        JobProcessLauncher.StartDetached(start, token);
                    }
                    else
                    {
                        using var detached = Process.Start(start) ??
                                             throw new InvalidOperationException("PowerShell did not start.");
                    }

                    return null;
                }

                return await this.RunAsync(
                    start,
                    ShutdownMode.CtrlBreak,
                    static (_, _) => { },
                    output,
                    cancellationToken,
                    reduceElevation,
                    errorStream: OutputStream.Manager
                );
            }
            catch (Win32Exception exception) when (selection.Next is { } next &&
                                                   (exception is ProcessCreationException ||
                                                    step.Mode == PreparationMode.Detached) &&
                                                   exception.NativeErrorCode is FileNotFoundError or AccessDeniedError
                                                       or BadExecutableFormatError or ExecutableMachineMismatchError)
            {
                // CreateProcess failed before the script could run. It is safe to try another shell.
                this._logger?.LogWarning(
                    "PowerShell launch failed for preparation {StepId}, retrying ({ErrorCode})",
                    step.Id,
                    exception.NativeErrorCode
                );
                output(OutputStream.Manager, DescribeLaunchFailure(executable, start, step.Mode, exception));
                cancellationToken.ThrowIfCancellationRequested();
                selection = await next.Value.WaitAsync(cancellationToken);
                probeDiagnostics.AddRange(selection.Diagnostics);
            }
            catch (Exception exception) when (exception is Win32Exception or IOException or InvalidOperationException
                                                  or UnauthorizedAccessException)
            {
                throw new InvalidOperationException(DescribeLaunchFailure(executable, start, step.Mode, exception), exception);
            }
        }
    }

    public Task<int> LaunchAsync(Launch launch, Action<OutputStream, string> output, CancellationToken cancellationToken)
        => this.LaunchAsync(launch, static () => { }, output, cancellationToken);

    public Task<int> LaunchAsync(
        Launch launch,
        Action started,
        Action<OutputStream, string> output,
        CancellationToken cancellationToken)
        => this.LaunchWithProcessIdAsync(launch, _ => started(), output, cancellationToken);

    public Task<int> LaunchWithProcessIdAsync(
        Launch launch,
        Action<int?> started,
        Action<OutputStream, string> output,
        CancellationToken cancellationToken)
        => this.LaunchWithInputAsync(launch, (id, _) => started(id), output, cancellationToken);

    public async Task<int> LaunchWithInputAsync(
        Launch launch,
        Action<int?, Func<string, CancellationToken, Task<bool>>?> started,
        Action<OutputStream, string> output,
        CancellationToken cancellationToken)
    {
        var executable = launch.Executable ?? throw new InvalidOperationException("Executable is required.");
        var extension = Path.GetExtension(executable);
        var batch = extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                    extension.Equals(".bat", StringComparison.OrdinalIgnoreCase);
        var start = CreateStartInfo(
            batch ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : executable,
            launch.WorkingDirectory,
            launch.Environment
        );
        if (batch)
        {
            var path = Path.GetFullPath(
                executable,
                string.IsNullOrEmpty(start.WorkingDirectory)
                    ? Environment.CurrentDirectory
                    : Path.GetFullPath(start.WorkingDirectory)
            );
            var arguments = launch.Arguments.IsDefault ? [] : launch.Arguments;
            var command = new StringBuilder("/d /v:off /s /c \"");
            AppendBatchArgument(path);
            foreach (var argument in arguments)
            {
                command.Append(' ');
                AppendBatchArgument(argument);
            }

            start.Arguments = command.Append('"').ToString();

            void AppendBatchArgument(string argument)
            {
                if (argument.IndexOfAny(['"', '\0', '\r', '\n']) >= 0)
                {
                    throw new ArgumentException("Batch arguments cannot contain quotes, NUL, or line breaks.");
                }

                var key = $"ProcessYardBatch_{Guid.NewGuid():N}";
                start.Environment[key] = argument;
                command.Append("\"%").Append(key).Append("%\"");
            }
        }
        else if (!launch.Arguments.IsDefault)
        {
            foreach (var argument in launch.Arguments)
            {
                start.ArgumentList.Add(argument);
            }
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reduceElevation = ProcessLaunchToken.RequiresReduction(launch.InheritElevation);
            return await this.RunAsync(
                start,
                launch.Shutdown,
                started,
                output,
                cancellationToken,
                reduceElevation,
                batch,
                enableStandardInput: launch.EnableStandardInput,
                exitCommand: launch.ExitCommand
            );
        }
        catch (ProcessCreationException exception) when (!batch && IsExternalStartFailure(exception))
        {
            // Only classify clear errors from the configured executable or directory. Batch launch uses our command wrapper.
            throw new ManagedProcessStartException(exception.Message, exception);
        }
    }

    internal Task<(Version? Version, string? Failure)> ProbePowerShellAsync(string executable)
        => this.ProbePowerShellAsync(executable, reduceElevation: false);

    private async Task<(Version? Version, string? Failure)> ProbePowerShellAsync(string executable, bool reduceElevation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(ProbeTimeoutSeconds));
        var start = CreatePowerShellStartInfo(executable, VersionCommand, null, null);
        var outputLines = 0;
        string? versionOutput = null;
        string? firstError = null;
        try
        {
            var exitCode = await this.RunAsync(
                start,
                ShutdownMode.CtrlBreak,
                static (_, _) => { },
                (stream, line) =>
                {
                    if (stream == OutputStream.Stdout)
                    {
                        outputLines++;
                        versionOutput = line;
                    }
                    else
                    {
                        firstError ??= line;
                    }
                },
                timeout.Token,
                reduceElevation,
                gracefulCancellation: false
            );

            if (exitCode != 0)
            {
                return (null, $"Exited with code {exitCode}. {firstError}".TrimEnd());
            }

            // Startup diagnostics can accompany a successful probe.
            return outputLines == 1 && Version.TryParse(versionOutput, out var version)
                ? (version, null)
                : (null, $"Unexpected version output. {firstError}".TrimEnd());
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return (null, $"Timed out after {ProbeTimeoutSeconds} seconds.");
        }
        catch (ProcessCreationException exception) when (exception.NativeErrorCode is FileNotFoundError or PathNotFoundError)
        {
            return (null, null);
        }
        catch (Exception exception) when (exception is Win32Exception or IOException or InvalidOperationException
                                              or UnauthorizedAccessException or ArgumentException)
        {
            return (null, DescribeProcessFailure(exception));
        }
    }

    private static bool IsExternalStartFailure(Win32Exception exception) => exception.NativeErrorCode is FileNotFoundError
        or PathNotFoundError or BadExecutableFormatError or ExecutableMachineMismatchError or InvalidDirectoryError;

    private static string DescribeLaunchFailure(
        string executable,
        ProcessStartInfo start,
        PreparationMode mode,
        Exception exception)
    {
        var directory = string.IsNullOrEmpty(start.WorkingDirectory) ? Environment.CurrentDirectory : start.WorkingDirectory;
        return $"PowerShell '{executable}' failed in '{directory}' ({mode}): {DescribeProcessFailure(exception)}";
    }

    private static string DescribeProcessFailure(Exception exception)
        => exception is Win32Exception native ? $"Windows error {native.NativeErrorCode}: {native.Message}" : exception.Message;

    private static ProcessStartInfo CreatePowerShellStartInfo(
        string executable,
        string script,
        string? directory,
        IReadOnlyDictionary<string, string>? environment)
    {
        var start = CreateStartInfo(executable, directory, environment);
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", encoded })
        {
            start.ArgumentList.Add(argument);
        }

        return start;
    }

    private static ProcessStartInfo CreateStartInfo(
        string executable,
        string? directory,
        IReadOnlyDictionary<string, string>? environment)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = directory ?? ""
        };

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                start.Environment[key] = value;
            }
        }

        return start;
    }

    private async Task<int> RunAsync(
        ProcessStartInfo start,
        ShutdownMode shutdown,
        Action<int?, Func<string, CancellationToken, Task<bool>>?> started,
        Action<OutputStream, string> output,
        CancellationToken cancellationToken,
        bool reduceElevation,
        bool batch = false,
        OutputStream errorStream = OutputStream.Stderr,
        bool gracefulCancellation = true,
        bool enableStandardInput = false,
        string? exitCommand = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var job = new ProcessJob();
        using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        using var outputPipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        using var errorPipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var privateConsole = shutdown == ShutdownMode.CtrlBreak && this.consoleBreakHelper is not null;
        using var token = reduceElevation ? ProcessLaunchToken.CreateStandard() : null;
        using var process = JobProcessLauncher.Start(
            start,
            job,
            input,
            outputPipe,
            errorPipe,
            privateConsole,
            token
        );
        input.DisposeLocalCopyOfClientHandle();
        // Exit commands use stdin internally, even when the caller cannot send input.
        var inputWriter = enableStandardInput || shutdown == ShutdownMode.SendStdinLine ? new ProcessInputWriter(input) : null;
        if (!batch && inputWriter is null)
        {
            input.Dispose();
        }

        outputPipe.DisposeLocalCopyOfClientHandle();
        errorPipe.DisposeLocalCopyOfClientHandle();
        var outputEncoding = start.Environment.TryGetValue(EnvironmentVariableNames.OutputEncoding, out var requestedEncoding) &&
                             string.Equals(requestedEncoding, ConsoleEncodingValue, StringComparison.OrdinalIgnoreCase)
            ? Console.OutputEncoding
            : Encoding.UTF8;
        using var outputReader = new StreamReader(outputPipe, outputEncoding);
        using var errorReader = new StreamReader(errorPipe, outputEncoding);
        var exited = process.WaitForExitAsync();
        Task stdout = Task.CompletedTask;
        Task stderr = Task.CompletedTask;
        try
        {
            started(process.Id, enableStandardInput && inputWriter is not null ? inputWriter.WriteLineAsync : null);
            stdout = Task.Run(() => DrainAsync(outputReader, OutputStream.Stdout));
            stderr = Task.Run(() => DrainAsync(errorReader, errorStream));
            await exited.WaitAsync(cancellationToken);
            job.Dispose();
            await Task.WhenAll(stdout, stderr).WaitAsync(cancellationToken);
            return process.ExitCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (gracefulCancellation && !process.HasExited && shutdown == ShutdownMode.CloseWindow && process.CloseMainWindow())
            {
                if (await Task.WhenAny(exited, Task.Delay(GracePeriod)) != exited)
                {
                    this._logger?.LogWarning(
                        "Graceful window shutdown timed out for PID {ProcessId}, terminating the process tree",
                        process.Id
                    );
                    output(OutputStream.Manager, "The window did not close; terminating the owned process tree.");
                }
            }
            else if (gracefulCancellation && !process.HasExited && shutdown == ShutdownMode.SendStdinLine &&
                     inputWriter is not null && exitCommand is not null)
            {
                using var grace = new CancellationTokenSource(GracePeriod);
                try
                {
                    if (await inputWriter.WriteExitCommandAsync(exitCommand, grace.Token))
                    {
                        await exited.WaitAsync(grace.Token);
                    }
                    else if (!process.HasExited)
                    {
                        output(OutputStream.Manager, "Could not send the exit command; terminating the owned process tree.");
                    }
                }
                catch (OperationCanceledException) when (grace.IsCancellationRequested)
                {
                    output(OutputStream.Manager, "Stdin shutdown timed out; terminating the owned process tree.");
                }
            }
            else if (gracefulCancellation && privateConsole && !process.HasExited)
            {
                using var grace = new CancellationTokenSource(GracePeriod);
                try
                {
                    await ConsoleBreak.SendAsync(this.consoleBreakHelper!, process, grace.Token);
                    if (batch && !process.HasExited)
                    {
                        if (inputWriter is null)
                        {
                            await input.WriteAsync("Y\r\n"u8.ToArray(), grace.Token);
                        }
                        else
                        {
                            await inputWriter.WriteLineAsync("Y", grace.Token);
                        }

                        input.Dispose();
                    }

                    await exited.WaitAsync(grace.Token);
                }
                catch (Exception exception) when (exception is Win32Exception or IOException or OperationCanceledException or TimeoutException)
                {
                    this._logger?.LogWarning(
                        "Graceful console shutdown failed for PID {ProcessId}, terminating the process tree ({ErrorType}, {ErrorCode})",
                        process.Id,
                        exception.GetType().Name,
                        exception.HResult
                    );
                    output(OutputStream.Manager, "Graceful console shutdown failed; terminating the owned process tree.");
                }
            }

            throw;
        }
        finally
        {
            inputWriter?.Close();
            job.Dispose();
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    // A natural exit raced with termination.
                }
            }

            await exited;
            await Task.WhenAll(stdout, stderr);
        }

        async Task DrainAsync(StreamReader reader, OutputStream stream)
        {
            try
            {
                while (await reader.ReadLineAsync() is { } line)
                {
                    output(stream, line);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Cancellation closes capture after the owned run is stopped.
            }
        }
    }
}