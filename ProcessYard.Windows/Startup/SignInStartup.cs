using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;

namespace ProcessYard.Windows.Startup;

public static class SignInStartup
{
    public const string PreviousElevationSwitch = "--elevate-at-sign-in";
    public const string ElevatedStartupSwitch = "--elevated-startup";

    public const string AdministratorRequiredMessage
        = "Run ProcessYard as administrator to change administrator startup settings.";

    private const string QueryOperation = "query";
    private const string EnableOperation = "enable";
    private const string EnableWithElevationOperation = "enable-with-elevation";
    private const string DisableOperation = "disable";
    private const int CommandTimeoutSeconds = 15;

    private const string AccountVariable = "PROCESSYARD_STARTUP_ACCOUNT";
    private const string ExecutableVariable = "PROCESSYARD_STARTUP_PATH";
    private const string OperationVariable = "PROCESSYARD_STARTUP_OPERATION";

    private const string Script = $$"""
                                    $ErrorActionPreference = 'Stop'
                                    $account = $env:{{AccountVariable}}
                                    $taskName = 'ProcessYard-' + $account
                                    $path = $env:{{ExecutableVariable}}
                                    try {
                                        $service = New-Object -ComObject 'Schedule.Service'
                                        $service.Connect()
                                        $folder = $service.GetFolder('\')
                                        $task = $null
                                        try {
                                            $task = $folder.GetTask($taskName)
                                        } catch {
                                            $failure = $_.Exception
                                            while ($failure.InnerException) { $failure = $failure.InnerException }
                                            if ($failure.HResult -ne -2147024894) { throw }
                                        }
                                        $requestsElevation = $null -ne $task -and $task.Definition.Actions.Count -eq 1 -and
                                            $task.Definition.Actions.Item(1).Arguments -cin @('{{PreviousElevationSwitch}}', '{{ElevatedStartupSwitch}}')
                                        $matchesLocation = $null -ne $task -and
                                            $task.Definition.Actions.Count -eq 1 -and
                                            $task.Definition.Actions.Item(1).Path -eq $path -and
                                            ($requestsElevation -or [string]::IsNullOrEmpty($task.Definition.Actions.Item(1).Arguments)) -and
                                            $task.Definition.Actions.Item(1).WorkingDirectory -eq [IO.Path]::GetDirectoryName($path)
                                        $isElevated = $null -ne $task -and $task.Definition.Principal.RunLevel -eq 1
                                        $operation = $env:{{OperationVariable}}
                                        switch ($operation) {
                                            '{{QueryOperation}}' {
                                                if ($null -eq $task) { '{{SignInStartupStates.Disabled}}'; exit 0 }
                                                if (-not $matchesLocation) {
                                                    '{{SignInStartupStates.Moved}}'
                                                } elseif (-not $task.Enabled) {
                                                    '{{SignInStartupStates.Disabled}}'
                                                } elseif ($isElevated) {
                                                    '{{SignInStartupStates.EnabledWithElevation}}'
                                                } elseif ($requestsElevation) {
                                                    '{{SignInStartupStates.PendingElevation}}'
                                                } else { '{{SignInStartupStates.Enabled}}' }
                                            }
                                            { $_ -eq '{{EnableOperation}}' -or $_ -eq '{{EnableWithElevationOperation}}' } {
                                                $enableWithElevation = $operation -eq '{{EnableWithElevationOperation}}'
                                                if ($null -ne $task -and -not $matchesLocation) {
                                                    '{{SignInStartupStates.Moved}}'
                                                    exit 0
                                                }
                                                $definition = $service.NewTask(0)
                                                $definition.RegistrationInfo.Description = 'Start ProcessYard at sign-in for this account'
                                                $definition.Principal.UserId = $account
                                                $definition.Principal.LogonType = 3
                                                $definition.Principal.RunLevel = [int]$enableWithElevation
                                                $definition.Settings.Enabled = $true
                                                $definition.Settings.DisallowStartIfOnBatteries = $false
                                                $definition.Settings.StopIfGoingOnBatteries = $false
                                                $definition.Settings.ExecutionTimeLimit = 'PT0S'
                                                $trigger = $definition.Triggers.Create(9)
                                                $trigger.UserId = $account
                                                $trigger.Enabled = $true
                                                $action = $definition.Actions.Create(0)
                                                $action.Path = $path
                                                if ($enableWithElevation) { $action.Arguments = '{{ElevatedStartupSwitch}}' }
                                                $action.WorkingDirectory = [IO.Path]::GetDirectoryName($path)
                                                $registrationFlags = if ($null -eq $task) { 2 } else { 4 }
                                                $null = $folder.RegisterTaskDefinition($taskName, $definition, $registrationFlags, $account, $null, 3, $null)
                                                if ($enableWithElevation) { '{{SignInStartupStates.EnabledWithElevation}}' } else { '{{SignInStartupStates.Enabled}}' }
                                            }
                                            '{{DisableOperation}}' {
                                                if ($null -ne $task) { $folder.DeleteTask($taskName, 0) }
                                                '{{SignInStartupStates.Disabled}}'
                                            }
                                            default { throw 'Unknown startup operation.' }
                                        }
                                    } catch {
                                        [Console]::Error.WriteLine($_.Exception.Message)
                                        exit 1
                                    }
                                    """;

    public static Task<SignInStartupStatus> InspectAsync(string executable) => RunAsync(QueryOperation, executable);

    public static Task<SignInStartupStatus> SetEnabledAsync(bool enabled, string executable)
        => RunAsync(enabled ? EnableOperation : DisableOperation, executable);

    public static bool IsProcessElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static bool IsInstallationProtected(string executable)
    {
        if (Path.GetDirectoryName(executable) is not { } directory)
        {
            return false;
        }

        try
        {
            TrustedStartupLocation.VerifyLaunchLocation(directory, directory: true);
            TrustedStartupLocation.VerifyLaunchLocation(executable, directory: false);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static Task<SignInStartupStatus> ApplyAsync(bool enabled, bool elevate, string executable, bool wasElevated)
    {
        var enableWithElevation = enabled && elevate;
        if ((enableWithElevation || wasElevated) && !IsProcessElevated())
        {
            return Task.FromResult(new SignInStartupStatus(SignInStartupStates.Unavailable, AdministratorRequiredMessage));
        }

        return enableWithElevation ? RunAsync(EnableWithElevationOperation, executable) : SetEnabledAsync(enabled, executable);
    }

    private static async Task<SignInStartupStatus> RunAsync(string operation, string executable)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.IsSystem || identity.User is not { } account)
        {
            return new(SignInStartupStates.Unavailable, "Sign-in startup requires an interactive user account.");
        }

        try
        {
            var powershell = Path.Combine(
                Environment.SystemDirectory,
                "WindowsPowerShell",
                "v1.0",
                WindowsExecutableNames.PowerShell
            );
            var start = new ProcessStartInfo(powershell)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var argument in new[]
                     {
                         "-NoLogo",
                         "-NoProfile",
                         "-NonInteractive",
                         "-EncodedCommand",
                         Convert.ToBase64String(Encoding.Unicode.GetBytes(Script))
                     })
            {
                start.ArgumentList.Add(argument);
            }

            start.Environment[AccountVariable] = account.Value;
            start.Environment[ExecutableVariable] = executable;
            start.Environment[OperationVariable] = operation;

            using var process = Process.Start(start);
            if (process is null)
            {
                return new(SignInStartupStates.Unavailable, "Windows PowerShell did not start.");
            }

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(CommandTimeoutSeconds));
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = process.StandardError.ReadToEndAsync(deadline.Token);
            try
            {
                await process.WaitForExitAsync(deadline.Token);
                var status = (await output).Trim();
                var detail = (await errors).Trim();
                return process.ExitCode == 0 && status is SignInStartupStates.Enabled or SignInStartupStates.EnabledWithElevation
                    or SignInStartupStates.Disabled or SignInStartupStates.Moved or SignInStartupStates.PendingElevation
                    ? new(status)
                    : new(
                        SignInStartupStates.Unavailable,
                        detail.Length == 0 ? "Task Scheduler did not return a valid status." : detail
                    );
            }
            finally
            {
                if (!process.HasExited)
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch (InvalidOperationException) when (process.HasExited)
                    {
                    }

                    await process.WaitForExitAsync();
                }

                await Task.WhenAll(output, errors);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return new(SignInStartupStates.Unavailable, exception.Message);
        }
        catch (OperationCanceledException)
        {
            return new(
                SignInStartupStates.Unavailable,
                "Task Scheduler did not respond. Open Windows sign-in settings again to check the current task."
            );
        }
    }
}