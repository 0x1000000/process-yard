using System.IO.Enumeration;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace ProcessYard.Core.Logs;

internal sealed class LogMonitor : IAsyncDisposable
{
    private readonly LogWatch _definition;
    private readonly int _characterLimit;
    private readonly ILogger? _logger;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(1);
    private readonly Task _worker;
    private LogFileStamp? _stamp;
    private int? _lastFailureCode;

    private LogObservation _current = new(
        "unavailable",
        null,
        0,
        null,
        [],
        0,
        false
    );

    internal LogMonitor(LogWatch definition, int characterLimit, ILogger? logger = null)
    {
        this._definition = definition;
        this._characterLimit = characterLimit;
        this._logger = logger;
        this._worker = Task.Run(this.WatchAsync);
    }

    internal LogObservation Current => Volatile.Read(ref this._current);

    public async ValueTask DisposeAsync()
    {
        await this._stop.CancelAsync();
        await this._worker;
        this._stop.Dispose();
    }

    private async Task WatchAsync()
    {
        var token = this._stop.Token;
        FileSystemWatcher? watcher = null;
        string? watchRoot = null;
        try
        {
            var notified = true;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var root = this.FindExistingRoot();
                    var recursive = !string.Equals(root, this._definition.Folder, StringComparison.OrdinalIgnoreCase);
                    if (root != watchRoot || watcher is null || !watcher.EnableRaisingEvents)
                    {
                        watcher?.Dispose();
                        watcher = null;
                        watcher = this.CreateWatcher(root, recursive);
                        watchRoot = root;
                    }

                    await this.RefreshAsync(notified, token);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    this.ReportUnavailable(exception, this.Current.Path);
                }

                var retry = this.Current.Status == "unavailable" || watcher is null;
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                if (this._definition.PollingSeconds > 0 || retry)
                {
                    wait.CancelAfter(TimeSpan.FromSeconds(retry ? 1 : Math.Min(this._definition.PollingSeconds, 86_400)));
                }

                try
                {
                    await this._changes.Reader.ReadAsync(wait.Token);
                    notified = true;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    notified = false;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            watcher?.Dispose();
        }
    }

    private string? FindExistingRoot()
    {
        var root = Path.TrimEndingDirectorySeparator(this._definition.Folder);
        while (!Directory.Exists(root))
        {
            var parent = Path.GetDirectoryName(root);
            if (parent is null)
            {
                return null;
            }

            root = parent;
        }

        return root;
    }

    private FileSystemWatcher? CreateWatcher(string? root, bool recursive)
    {
        if (root is null)
        {
            return null;
        }

        var watcher = new FileSystemWatcher(root)
        {
            IncludeSubdirectories = recursive,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite |
                           NotifyFilters.Size | NotifyFilters.CreationTime
        };
        watcher.Changed += (_, _) => this._changes.Writer.TryWrite(true);
        watcher.Created += (_, _) => this._changes.Writer.TryWrite(true);
        watcher.Deleted += (_, _) => this._changes.Writer.TryWrite(true);
        watcher.Renamed += (_, _) => this._changes.Writer.TryWrite(true);
        watcher.Error += (_, args) =>
        {
            var error = args.GetException();
            this._logger?.LogWarning(
                "Log watch {WatchId} could not receive file notifications ({ErrorType}, {ErrorCode})",
                this._definition.Id,
                error.GetType().Name,
                error.HResult
            );
            this._changes.Writer.TryWrite(true);
        };
        watcher.EnableRaisingEvents = true;
        return watcher;
    }

    private async Task RefreshAsync(bool notified, CancellationToken token)
    {
        var previous = this.Current;
        var selected = new DirectoryInfo(this._definition.Folder).EnumerateFiles()
            .Where(file => FileSystemName.MatchesSimpleExpression(this._definition.Mask, file.Name, ignoreCase: true))
            .OrderByDescending(static file => file.LastWriteTimeUtc)
            .ThenByDescending(file => string.Equals(file.FullName, previous.Path, StringComparison.OrdinalIgnoreCase))
            .ThenBy(static file => file.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static file => file.Name, StringComparer.Ordinal)
            .FirstOrDefault();
        if (selected is null)
        {
            this._stamp = null;
            this.Publish("noMatch", null, new([], false));
            return;
        }

        try
        {
            await using var file = LogTailReader.Open(selected.FullName);
            var stamp = LogFileStamp.Read(file.SafeFileHandle);
            var samePath = string.Equals(previous.Path, selected.FullName, StringComparison.OrdinalIgnoreCase);
            if (!notified && previous.Status == "watching" && samePath && this._stamp == stamp)
            {
                return;
            }

            var generationChanged = samePath && this._stamp is { } before && !before.SameFile(stamp);
            var tail = await LogTailReader.ReadAsync(file, this._definition.RetainedLines, this._characterLimit, token);
            this._stamp = stamp;
            this.Publish("watching", selected.FullName, tail, forceRevision: generationChanged);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An unreadable path may now refer to a replacement file.
            this.ReportUnavailable(exception, selected.FullName);
        }
    }

    private void ReportUnavailable(Exception error, string? path)
    {
        if (this._lastFailureCode != error.HResult)
        {
            this._logger?.LogWarning(
                "Log watch {WatchId} could not refresh ({ErrorType}, {ErrorCode})",
                this._definition.Id,
                error.GetType().Name,
                error.HResult
            );
            this._lastFailureCode = error.HResult;
        }

        this.Publish("unavailable", path, new([], false));
    }

    private void Publish(string status, string? path, LogTail tail, bool forceRevision = false)
    {
        if (status != "unavailable")
        {
            this._lastFailureCode = null;
        }

        var previous = this.Current;
        if (!forceRevision && status == previous.Status && path == previous.Path && tail.Truncated == previous.Truncated &&
            tail.Lines.SequenceEqual(previous.Lines))
        {
            return;
        }

        Volatile.Write(
            ref this._current,
            new(
                status,
                path,
                previous.Revision + 1,
                DateTimeOffset.UtcNow,
                tail.Lines,
                tail.Lines.Length,
                tail.Truncated
            )
        );
    }
}