using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using ProcessYard.Core;
using ProcessYard.Core.Runtime;
using ProcessYard.Windows.Processes;

namespace ProcessYard.Windows;

public sealed class WindowsProcessRunner : IProcessRunner
{
    private const int PowerShellNotFoundExitCode = 1;
    private const string ConsoleEncodingValue = "console";
    private static readonly TimeSpan GracePeriod = TimeSpan.FromSeconds(3);
    private readonly string? consoleBreakHelper;
    private readonly PowerShellLocator powerShellLocator;

    public WindowsProcessRunner(string? consoleBreakHelper = null)
        : this(consoleBreakHelper, PowerShellLocator.Shared)
    {
    }

    internal WindowsProcessRunner(string? consoleBreakHelper, PowerShellLocator powerShellLocator)
    {
        this.consoleBreakHelper = consoleBreakHelper;
        this.powerShellLocator = powerShellLocator;
    }

    public async Task<int?> PrepareAsync(
        Preparation step,
        Action<OutputStream, string> output,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var executable = await this.powerShellLocator.LocateAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (executable is null)
        {
            output(OutputStream.Stderr, "PowerShell was not found. Install PowerShell 7 or make pwsh.exe available on PATH, then restart ProcessYard.");
            return PowerShellNotFoundExitCode;
        }
        var script = "$ProgressPreference = 'SilentlyContinue'; " + step.Script;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var start = CreateStartInfo(executable, step.WorkingDirectory, step.Environment);
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", encoded })
        {
            start.ArgumentList.Add(argument);
        }

        if (step.Mode == PreparationMode.Detached)
        {
            start.RedirectStandardOutput = false;
            start.RedirectStandardError = false;
            using var detached = Process.Start(start) ?? throw new InvalidOperationException("PowerShell did not start.");
            return null;
        }

        return await this.RunAsync(start, ShutdownMode.CtrlBreak, static () => { }, output, cancellationToken);
    }

    public Task<int> LaunchAsync(Launch launch, Action<OutputStream, string> output, CancellationToken cancellationToken)
        => this.LaunchAsync(launch, static () => { }, output, cancellationToken);

    public Task<int> LaunchAsync(
        Launch launch,
        Action started,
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

        return this.RunAsync(
            start,
            launch.Shutdown,
            started,
            output,
            cancellationToken,
            batch
        );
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
        Action started,
        Action<OutputStream, string> output,
        CancellationToken cancellationToken,
        bool batch = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var job = new ProcessJob();
        using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        using var outputPipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        using var errorPipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var privateConsole = shutdown == ShutdownMode.CtrlBreak && consoleBreakHelper is not null;
        using var process = JobProcessLauncher.Start(
            start,
            job,
            input,
            outputPipe,
            errorPipe,
            privateConsole
        );
        input.DisposeLocalCopyOfClientHandle();
        if (!batch)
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
            started();
            stdout = Task.Run(() => DrainAsync(outputReader, OutputStream.Stdout));
            stderr = Task.Run(() => DrainAsync(errorReader, OutputStream.Stderr));
            await exited.WaitAsync(cancellationToken);
            job.Dispose();
            await Task.WhenAll(stdout, stderr).WaitAsync(cancellationToken);
            return process.ExitCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!process.HasExited && shutdown == ShutdownMode.CloseWindow && process.CloseMainWindow())
            {
                if (await Task.WhenAny(exited, Task.Delay(GracePeriod)) != exited)
                {
                    output(OutputStream.Manager, "The window did not close; terminating the owned process tree.");
                }
            }
            else if (privateConsole && !process.HasExited)
            {
                using var grace = new CancellationTokenSource(GracePeriod);
                try
                {
                    await ConsoleBreak.SendAsync(consoleBreakHelper!, process, grace.Token);
                    if (batch && !process.HasExited)
                    {
                        await input.WriteAsync("Y\r\n"u8.ToArray(), grace.Token);
                        input.Dispose();
                    }

                    await exited.WaitAsync(grace.Token);
                }
                catch (Exception exception) when (exception is Win32Exception or IOException or OperationCanceledException)
                {
                    output(OutputStream.Manager, "Graceful console shutdown failed; terminating the owned process tree.");
                }
            }

            throw;
        }
        finally
        {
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
