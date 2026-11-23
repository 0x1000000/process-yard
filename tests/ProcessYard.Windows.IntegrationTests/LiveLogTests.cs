using ProcessYard.Core;
using ProcessYard.Core.Logs;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class LiveLogTests
{
    [Fact]
    public async Task WatchKeepsCurrentFileOnTimestampTieAndNeverBackfillsFromOlderFiles()
    {
        var folder = Directory.CreateTempSubdirectory("ProcessYardLogSelection");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var token = deadline.Token;
            var older = Path.Combine(folder.FullName, "a.log");
            var newer = Path.Combine(folder.FullName, "b.log");
            var timestamp = DateTime.UtcNow.AddHours(-1);
            await File.WriteAllLinesAsync(older, ["earlier 1", "earlier 2", "earlier 3"], token);
            await File.WriteAllLinesAsync(newer, ["later"], token);
            File.SetLastWriteTimeUtc(older, timestamp);
            File.SetLastWriteTimeUtc(newer, timestamp);
            var store = await CatalogStore.OpenAsync(Path.Combine(folder.FullName, "catalog.json"));
            await store.CommitAsync(
                _ => new(
                    [],
                    [
                        new(
                            "target",
                            "Target",
                            null,
                            null,
                            [new("prep", "Prep", "exit 0")],
                            RunApplication: false,
                            WatchLog: true,
                            LogWatch: new("watch", folder.FullName, "*.log", 0, 3)
                        )
                    ]
                ),
                token
            );
            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), new());
            var initial = await ReadUntilAsync(older, "earlier 3");
            Assert.Equal(new[] { "earlier 1", "earlier 2", "earlier 3" }, initial.Lines.ToArray());

            var latest = timestamp.AddMinutes(1);
            File.SetLastWriteTimeUtc(newer, latest);
            var selected = await ReadUntilAsync(newer, "later");
            Assert.Equal("later", Assert.Single(selected.Lines));

            File.SetLastWriteTimeUtc(older, latest);
            var replacement = Path.Combine(folder.FullName, "replacement.tmp");
            await File.WriteAllLinesAsync(replacement, ["still selected"], token);
            File.SetLastWriteTimeUtc(replacement, latest);
            await ReplaceLogAsync(replacement, newer, token);
            var tied = await ReadUntilAsync(newer, "still selected");
            Assert.Equal("still selected", Assert.Single(tied.Lines));
            Assert.True(tied.Revision > selected.Revision);

            File.Delete(newer);
            var fallback = await ReadUntilAsync(older, "earlier 3");
            Assert.Equal(initial.Lines.ToArray(), fallback.Lines.ToArray());

            async Task<LogObservation> ReadUntilAsync(string path, string lastLine)
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (runtime.ReadLog("target") is { Status: "watching" } view && view.Path == path &&
                        view.Lines.LastOrDefault() == lastLine)
                    {
                        return view;
                    }

                    await Task.Delay(25, token);
                }
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StoppedTargetAndLinkShareWatchAndObserveReplacementWithPollingDisabled()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardLiveLog");
        try
        {
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "catalog.json"));
            var target = new Entry(
                "target",
                "Target",
                null,
                null,
                [new("prep", "Prep", "exit 0")],
                RunApplication: false,
                WatchLog: true,
                LogWatch: new("log", directory.FullName, "*.log", 0)
            );
            var alias = new Entry("alias", null, "target", null, []);
            var path = Path.Combine(directory.FullName, "current.log");
            await File.WriteAllLinesAsync(path, ["old generation", "old tail"]);
            await store.CommitAsync(_ => new([], [target, alias]));
            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), new());
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));

            var original = await WaitForLogAsync(static log => log.Lines.SequenceEqual(["old generation", "old tail"]));
            Assert.Equal("watching", original.Status);
            Assert.Equal(path, original.Path);
            Assert.Equal(ProcessState.Stopped, runtime.Get("target")?.State);

            var replacement = Path.Combine(directory.FullName, "replacement.tmp");
            await File.WriteAllLinesAsync(replacement, ["new generation", "new tail"], deadline.Token);
            await ReplaceLogAsync(replacement, path, deadline.Token);
            var current = await WaitForLogAsync(static log => log.Lines.SequenceEqual(["new generation", "new tail"]));
            Assert.True(current.Revision > original.Revision);
            Assert.Equal(current.Revision, runtime.ReadLog("target")?.Revision);
            Assert.Equal("new tail", Assert.Single(runtime.ReadLog("alias", 1)!.Lines));

            var sameTime = File.GetLastWriteTimeUtc(path);
            await File.WriteAllLinesAsync(replacement, ["new generation", "new tail"], deadline.Token);
            File.SetLastWriteTimeUtc(replacement, sameTime);
            await ReplaceLogAsync(replacement, path, deadline.Token);
            var sameTextReplacement = await WaitForLogAsync(log => log.Revision > current.Revision);
            Assert.Equal(current.Lines.ToArray(), sameTextReplacement.Lines.ToArray());
            Assert.Equal(sameTime, File.GetLastWriteTimeUtc(path));

            await store.CommitAsync(catalog => CatalogEdits.SaveEntry(catalog, target with { WatchLog = false }, target.Id));
            Assert.Equal("disabled", runtime.ReadLog("alias")?.Status);

            async Task<LogObservation> WaitForLogAsync(Func<LogObservation, bool> predicate)
            {
                while (true)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    if (runtime.ReadLog("alias") is { } observation && predicate(observation))
                    {
                        return observation;
                    }

                    await Task.Delay(25, deadline.Token);
                }
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task WatchRecoversFromMissingDirectoryAndExclusiveShareLockWithoutPolling()
    {
        var sandbox = Directory.CreateTempSubdirectory("ProcessYardLogRecovery");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var folder = Path.Combine(sandbox.FullName, "missing", "logs");
            var catalog = await CatalogStore.OpenAsync(Path.Combine(sandbox.FullName, "catalog.json"));
            await catalog.CommitAsync(_ => new(
                    [],
                    [
                        new(
                            "target",
                            "Target",
                            null,
                            null,
                            [new("prep", "Prep", "exit 0")],
                            RunApplication: false,
                            WatchLog: true,
                            LogWatch: new("watch", folder, "*.log", 0)
                        )
                    ]
                )
            );
            await using var runtime = new RuntimeManager(catalog, new WindowsProcessRunner(), new());
            var missing = await ReadUntilAsync(static view => view.Status == "unavailable" && view.Path is null);
            Assert.Empty(missing.Lines);

            Directory.CreateDirectory(folder);
            await ReadUntilAsync(static view => view.Status == "noMatch");
            var path = Path.Combine(folder, "session.log");
            await using (var locked = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await locked.WriteAsync("retained text"u8.ToArray(), deadline.Token);
                await locked.FlushAsync(deadline.Token);
                var unavailable = await ReadUntilAsync(view => view.Status == "unavailable" && view.Path == path);
                Assert.Empty(unavailable.Lines);
            }

            var recovered = await ReadUntilAsync(view => view.Status == "watching" && view.Path == path);
            Assert.Equal("retained text", Assert.Single(recovered.Lines));
            Assert.Equal(ProcessState.Stopped, runtime.Get("target")?.State);

            // The path stays the same while the writer replaces the file's contents under an exclusive handle.
            await using (var locked = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await locked.WriteAsync("replacement text"u8.ToArray(), deadline.Token);
                await locked.FlushAsync(deadline.Token);
                var unavailable = await ReadUntilAsync(view => view.Status == "unavailable" && view.Path == path);
                Assert.True(unavailable.Revision > recovered.Revision);
                Assert.Empty(unavailable.Lines);
                Assert.Equal(0, unavailable.RetainedCount);
            }

            var replacement = await ReadUntilAsync(view => view.Status == "watching" && view.Path == path);
            Assert.Equal("replacement text", Assert.Single(replacement.Lines));

            File.Delete(path);
            var removed = await ReadUntilAsync(static view => view.Status == "noMatch");
            Assert.Null(removed.Path);
            Assert.Empty(removed.Lines);

            async Task<LogObservation> ReadUntilAsync(Func<LogObservation, bool> predicate)
            {
                while (true)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    if (runtime.ReadLog("target") is { } current && predicate(current))
                    {
                        return current;
                    }

                    await Task.Delay(25, deadline.Token);
                }
            }
        }
        finally
        {
            sandbox.Delete(recursive: true);
        }
    }

    private static async Task ReplaceLogAsync(string replacement, string path, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                File.Move(replacement, path, overwrite: true);
                return;
            }
            catch (UnauthorizedAccessException) when (!token.IsCancellationRequested)
            {
                // Windows can refuse replacement while the watcher has the destination open.
                await Task.Delay(25, token);
            }
        }
    }
}