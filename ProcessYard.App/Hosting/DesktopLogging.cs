using Microsoft.Extensions.Logging;
using ProcessYard.Core;
using ProcessYard.Core.Preferences;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;

namespace ProcessYard.App.Hosting;

internal sealed class DesktopLogging : ILoggingFailureListener, IDisposable
{
    private const string LogDirectoryName = "Logs";
    private const string StartupLogFileName = "startup-.log";
    private const string OperationalLogFileName = "processyard-.log";
    private const int StartupRetainedFileCount = 1;
    private const long BytesPerMiB = 1024 * 1024;

    private const string OutputTemplate
        = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext} {Message:lj}{NewLine}";

    private readonly Lock _gate = new();
    private readonly LoggingLevelSwitch _level = new(LogEventLevel.Error);
    private Logger? _file;
    private bool _startup = true;
    private volatile bool _enabled = true;
    private string? _failure;

    internal DesktopLogging(string profile)
    {
        this.DirectoryPath = Path.Combine(profile, LogDirectoryName);
        var logger = new LoggerConfiguration().MinimumLevel.ControlledBy(this._level)
            .WriteTo.Sink(new ForwardingSink(this))
            .CreateLogger();
        this.Factory = LoggerFactory.Create(builder => builder
            .AddSerilog(logger, dispose: true)
            .AddFilter<SerilogLoggerProvider>((_, _) => this._enabled)
        );
    }

    internal string DirectoryPath { get; }

    internal ILoggerFactory Factory { get; }

    internal string? Failure => Volatile.Read(ref this._failure);

    internal void Apply(InternalLoggingSettings? settings)
    {
        lock (this._gate)
        {
            this.CloseFile();
            this._startup = false;
            this._enabled = false;
            if (settings is not { Enabled: true } || this.Failure is not null)
            {
                return;
            }

            if (ManagerSettingsValidation.ValidateLogging(settings) is not null)
            {
                this._failure = "Internal logging is disabled because its settings are invalid.";
                return;
            }

#pragma warning disable CS8524 // The configuration validator rejects unnamed values.
            this._level.MinimumLevel = settings.MinimumLevel switch
            {
                LogLevel.Trace => LogEventLevel.Verbose,
                LogLevel.Debug => LogEventLevel.Debug,
                LogLevel.Information => LogEventLevel.Information,
                LogLevel.Warning => LogEventLevel.Warning,
                LogLevel.Error => LogEventLevel.Error,
                LogLevel.Critical => LogEventLevel.Fatal,
                LogLevel.None => throw new InvalidOperationException("File logging requires a concrete minimum level.")
            };
#pragma warning restore CS8524
            this._enabled = true;
            this._file = this.OpenFile(OperationalLogFileName, settings.MaxFileSizeMiB, settings.RetainedFileCount);
        }
    }

    private void Emit(LogEvent logEvent)
    {
        lock (this._gate)
        {
            if (this.Failure is not null)
            {
                this.CloseFile();
                return;
            }

            if (this._startup)
            {
                if (logEvent.Level < LogEventLevel.Error)
                {
                    return;
                }

                this._file ??= this.OpenFile(
                    StartupLogFileName,
                    InternalLoggingSettings.DefaultMaxFileSizeMiB,
                    StartupRetainedFileCount
                );
            }

            this._file?.Write(logEvent);
            if (this.Failure is not null)
            {
                this.CloseFile();
            }
        }
    }

    public void OnLoggingFailed(
        object sender,
        LoggingFailureKind kind,
        string message,
        IReadOnlyCollection<LogEvent>? events,
        Exception? exception)
    {
        this._enabled = false;
        Volatile.Write(ref this._failure, "Internal logging stopped because ProcessYard could not write its log files.");
    }

    public void Dispose()
    {
        // The adapter owns the outer logger. Its sink is a non-owning forwarding delegate.
        this.Factory.Dispose();
        lock (this._gate)
        {
            this._startup = false;
            this.CloseFile();
        }
    }

    private Logger OpenFile(string fileName, int maxFileSizeMiB, int retainedFileCount)
        => new LoggerConfiguration().MinimumLevel.Verbose()
            .WriteTo.Fallible(
                sinks => sinks.File(
                    Path.Combine(this.DirectoryPath, fileName),
                    outputTemplate: OutputTemplate,
                    rollingInterval: RollingInterval.Day,
                    fileSizeLimitBytes: maxFileSizeMiB * BytesPerMiB,
                    rollOnFileSizeLimit: true,
                    retainedFileCountLimit: retainedFileCount
                ),
                this
            )
            .CreateLogger();

    private sealed class ForwardingSink(DesktopLogging owner) : ILogEventSink
    {
        public void Emit(LogEvent logEvent) => owner.Emit(logEvent);
    }

    private void CloseFile()
    {
        this._file?.Dispose();
        this._file = null;
    }
}