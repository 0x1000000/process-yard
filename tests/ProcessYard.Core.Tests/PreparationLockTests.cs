using System.Threading.Channels;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;
using Xunit;

namespace ProcessYard.Core.Tests;

public sealed class PreparationLockTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ReadyStepsQueueInDepthFirstOrderAndCancellationReleasesOnlyTheirLocks()
    {
        var root = new Group("root", "Root", null, [Step("shared")]);
        var nested = new Group("nested", "Nested", new(root.Id, AllowParallelStart: true), []);
        var first = App("first", nested.Id, Step("first-step", "database"));
        var second = App("second", root.Id, Step("second-step", " DATABASE , cache, Cache "));
        var third = App("third", root.Id, Step("third-step", "cache"));
        var free = App("free", root.Id, Step("free-step", "unrelated"));
        await WithRuntime(
            new([root, nested], [second, third, first, free]),
            async (runtime, runner) =>
            {
                // The nested branch comes first, even though its app is later in catalog order.
                // Put the multi-key waiter ahead of the cache-only waiter within the root.
                var start = runtime.StartFolderAsync(root.Id);
                (await runner.NextAsync("shared")).Finish(0);
                var runs = new[] { await runner.NextAsync(), await runner.NextAsync() };
                Assert.Equal(
                    new[] { "first-step", "free-step" },
                    runs.Select(static run => run.Id).Order(StringComparer.Ordinal)
                );
                AssertWaiting(runtime, second.Id, "DATABASE", stepIndex: 1);
                AssertWaiting(runtime, third.Id, "cache", stepIndex: 1);

                var stopBeforeCompletion = runtime.GetFolderActionAvailability(root.Id).StopCount;
                runs.Single(static run => run.Id == "free-step").Finish(0);
                using var deadline = new CancellationTokenSource(TestTimeout);
                while (runtime.Get(free.Id)?.ScriptResult != ScriptRunResult.Succeeded)
                {
                    await Task.Delay(10, deadline.Token);
                }

                var folderStartPending = !start.IsCompleted;
                var stopAfterCompletion = runtime.GetFolderActionAvailability(root.Id).StopCount;

                await runtime.StopAsync(second.Id).WaitAsync(TestTimeout);
                Assert.Equal(ProcessState.Stopped, runtime.Describe(second.Id)!.Steps![1].State);
                (await runner.NextAsync("third-step")).Finish(0);
                await runtime.StopAsync(first.Id).WaitAsync(TestTimeout);
                var results = await start.WaitAsync(TestTimeout);
                Assert.Equal(
                    new[] { first.Id, second.Id, third.Id, free.Id },
                    results.Select(static result => result.Work.Target.Id)
                );
                Assert.Equal(new[] { false, false, true, true }, results.Select(static result => result.Result.Succeeded));
                Assert.Equal(4, stopBeforeCompletion);
                Assert.True(folderStartPending);
                Assert.Equal(3, stopAfterCompletion);
            }
        );
    }

    [Fact]
    public async Task ParallelStartPreservesItemOrderWhenAnEarlierLockStepIsNotReady()
    {
        var root = new Group("root", "Root", null, []);
        var first = App("first", root.Id, Step("setup"), Step("first-lock", "db"));
        var second = App("second", root.Id, Step("second-lock", "DB"));
        var free = App("free", root.Id, Step("free-lock", "cache"));
        await WithRuntime(
            new([root], [first, second, free]),
            async (runtime, runner) =>
            {
                var start = runtime.StartFolderAsync(root.Id);
                try
                {
                    var ready = new[] { await runner.NextAsync(), await runner.NextAsync() };
                    Assert.Equal(
                        new[] { "free-lock", "setup" },
                        ready.Select(static run => run.Id).Order(StringComparer.Ordinal)
                    );
                    AssertWaiting(runtime, second.Id, "DB");

                    foreach (var run in ready)
                    {
                        run.Finish(0);
                    }

                    (await runner.NextAsync("first-lock")).Finish(0);
                    (await runner.NextAsync("second-lock")).Finish(0);
                    Assert.All(await start.WaitAsync(TestTimeout), static result => Assert.True(result.Result.Succeeded));
                }
                finally
                {
                    await runtime.StopFolderAsync(root.Id).WaitAsync(TestTimeout);
                }
            }
        );
    }

    [Fact]
    public async Task ParallelGroupPreparationReservesItsLockUntilAllGroupStepsFinish()
    {
        var group = new Group("group", "Group", new(AllowParallelStart: true), [Step("group-lock", "db"), Step("group-tail")]);
        var child = App("child", group.Id, Step("child-step"));
        var first = App("first", null, Step("first-lock", "DB"));
        var second = App("second", null, Step("second-lock", "db"));
        var free = App("free", null, Step("free-lock", "cache"));
        await WithRuntime(
            new([group], [child, first, second, free]),
            async (runtime, runner) =>
            {
                var start = runtime.StartFolderAsync();
                try
                {
                    var runs = new[] { await runner.NextAsync(), await runner.NextAsync() };
                    Assert.Equal(
                        new[] { "free-lock", "group-lock" },
                        runs.Select(static run => run.Id).Order(StringComparer.Ordinal)
                    );
                    AssertWaiting(runtime, first.Id, "DB");
                    AssertWaiting(runtime, second.Id, "db");
                    foreach (var run in runs)
                    {
                        run.Finish(0);
                    }

                    var tail = await runner.NextAsync("group-tail");
                    AssertWaiting(runtime, first.Id, "DB");
                    AssertWaiting(runtime, second.Id, "db");
                    tail.Finish(0);

                    var afterGroup = new[] { await runner.NextAsync(), await runner.NextAsync() };
                    Assert.Equal(
                        new[] { "child-step", "first-lock" },
                        afterGroup.Select(static run => run.Id).Order(StringComparer.Ordinal)
                    );
                    foreach (var run in afterGroup)
                    {
                        run.Finish(0);
                    }

                    (await runner.NextAsync("second-lock")).Finish(0);
                    Assert.All(await start.WaitAsync(TestTimeout), static result => Assert.True(result.Result.Succeeded));
                }
                finally
                {
                    await runtime.StopFolderAsync().WaitAsync(TestTimeout);
                }
            }
        );
    }

    [Fact]
    public async Task FailedPrerequisiteReleasesTheReservationForAnUnstartedGroup()
    {
        var parent = new Group("parent", "Parent", new(AllowParallelStart: true), [Step("parent-step")]);
        var nested = new Group("nested", "Nested", new(parent.Id, AllowParallelStart: true), [Step("nested-lock", "db")]);
        var child = App("child", nested.Id, Step("child-step"));
        var follower = App("follower", null, Step("follower-lock", "db"));
        await WithRuntime(
            new([parent, nested], [child, follower]),
            async (runtime, runner) =>
            {
                var start = runtime.StartFolderAsync();
                try
                {
                    var prerequisite = await runner.NextAsync("parent-step");
                    AssertWaiting(runtime, follower.Id, "db");
                    prerequisite.Finish(1);

                    (await runner.NextAsync("follower-lock")).Finish(0);
                    var results = await start.WaitAsync(TestTimeout);
                    Assert.Equal(new[] { false, true }, results.Select(static result => result.Result.Succeeded));
                    Assert.Equal(parent.Id, results[0].FailedPrerequisite);
                }
                finally
                {
                    await runtime.StopFolderAsync().WaitAsync(TestTimeout);
                }
            }
        );
    }

    [Fact]
    public async Task SeparateStartsShareReadyStepQueueAndSiblingRootsAndDetachedStepsCanProceed()
    {
        var root = new Group("root", "Root", null, []);
        var sibling = new Group("sibling", "Sibling", null, []);
        var first = App("first", root.Id, Step("setup"), Step("first-lock", "db, cache"));
        var second = App("second", root.Id, Step("second-lock", "DB"));
        var third = App("third", root.Id, Step("third-lock", "cache"));
        var other = App("other", sibling.Id, Step("other-lock", "db"));
        var detached = App("detached", root.Id, Step("detached-step", "db") with { Mode = PreparationMode.Detached });
        await WithRuntime(
            new([root, sibling], [first, second, third, other, detached]),
            async (runtime, runner) =>
            {
                var startFirst = runtime.StartAsync(first.Id);
                var setup = await runner.NextAsync("setup");
                var startSecond = runtime.StartAsync(second.Id);
                var hold = await runner.NextAsync("second-lock");
                setup.Finish(0);
                using var deadline = new CancellationTokenSource(TestTimeout);
                while (runtime.Describe(first.Id)!.Steps![1].State != ProcessState.WaitingForLock)
                {
                    await Task.Delay(10, deadline.Token);
                }

                AssertWaiting(runtime, first.Id, "db", stepIndex: 1);
                var startThird = runtime.StartAsync(third.Id);
                AssertWaiting(runtime, third.Id, "cache");
                var startOther = runtime.StartAsync(other.Id);
                (await runner.NextAsync("other-lock")).Finish(0);
                var startDetached = runtime.StartAsync(detached.Id);
                (await runner.NextAsync("detached-step")).Finish(null);
                hold.Finish(1);
                Assert.False((await startSecond.WaitAsync(TestTimeout)).Succeeded);
                (await runner.NextAsync("first-lock")).Finish(0);
                (await runner.NextAsync("third-lock")).Finish(0);

                foreach (var start in new[] { startFirst, startThird, startOther, startDetached })
                {
                    Assert.True((await start.WaitAsync(TestTimeout)).Succeeded);
                }
            }
        );
    }

    [Fact]
    public async Task SharedStepRunsOnceAndRemainsQueuedForOtherAppsWhenOneIsStopped()
    {
        var root = new Group("root", "Root", null, [Step("shared", "db")]);
        var holder = App("holder", root.Id, Step("holder-step", "db")) with
        {
            GroupBehavior = new(root.Id, IncludeInFolderActions: false, DisregardGroupSteps: true)
        };
        var first = App("first", root.Id, Step("first-step"));
        var second = App("second", root.Id, Step("second-step"));
        await WithRuntime(
            new([root], [holder, first, second]),
            async (runtime, runner) =>
            {
                var startHolder = runtime.StartAsync(holder.Id);
                await runner.NextAsync("holder-step");
                var start = runtime.StartFolderAsync(root.Id);
                AssertWaiting(runtime, first.Id, "db");
                AssertWaiting(runtime, second.Id, "db");

                await runtime.StopAsync(first.Id).WaitAsync(TestTimeout);
                AssertWaiting(runtime, second.Id, "db");
                await runtime.StopAsync(holder.Id).WaitAsync(TestTimeout);
                Assert.False((await startHolder.WaitAsync(TestTimeout)).Succeeded);
                var shared = await runner.NextAsync("shared");
                var sharedActive = runtime.Describe(second.Id)!.Steps!;
                Assert.Equal(
                    new[] { ("root:shared", ProcessState.Preparing), ("second-step", ProcessState.Stopped) },
                    sharedActive.Select(static step => (step.Id, step.State))
                );
                Assert.NotNull(sharedActive[0].StartedAt);
                Assert.Null(sharedActive[1].StartedAt);
                shared.Finish(0);

                var local = await runner.NextAsync("second-step");
                var localActive = runtime.Describe(second.Id)!.Steps!;
                Assert.Equal(
                    new[] { ("root:shared", ProcessState.Completed), ("second-step", ProcessState.Preparing) },
                    localActive.Select(static step => (step.Id, step.State))
                );
                Assert.NotNull(localActive[0].FinishedAt);
                Assert.NotNull(localActive[1].StartedAt);
                local.Finish(0);

                var results = await start.WaitAsync(TestTimeout);
                Assert.Equal(new[] { false, true }, results.Select(static result => result.Result.Succeeded));
                Assert.All(runtime.Describe(second.Id)!.Steps!, static step => Assert.Equal(ProcessState.Completed, step.State));
                Assert.False(runner.Started.Reader.TryRead(out _));
            }
        );
    }

    [Fact]
    public async Task LastCanceledConsumerRemovesItsSharedPreparationFromTheQueue()
    {
        var root = new Group("root", "Root", null, [Step("shared", "db, cache")]);
        var holder = App("holder", root.Id, Step("holder-step", "db")) with
        {
            GroupBehavior = new(root.Id, IncludeInFolderActions: false, DisregardGroupSteps: true)
        };
        var consumer = App("consumer", root.Id, Step("consumer-step"));
        var follower = App("follower", root.Id, Step("follower-step", "cache")) with
        {
            GroupBehavior = new(root.Id, IncludeInFolderActions: false, DisregardGroupSteps: true)
        };
        await WithRuntime(
            new([root], [holder, consumer, follower]),
            async (runtime, runner) =>
            {
                var startHolder = runtime.StartAsync(holder.Id);
                var active = await runner.NextAsync("holder-step");
                var group = runtime.StartFolderAsync(root.Id);
                AssertWaiting(runtime, consumer.Id, "db");
                var startFollower = runtime.StartAsync(follower.Id);
                AssertWaiting(runtime, follower.Id, "cache");

                await runtime.StopAsync(consumer.Id).WaitAsync(TestTimeout);
                (await runner.NextAsync("follower-step")).Finish(0);
                Assert.True((await startFollower.WaitAsync(TestTimeout)).Succeeded);
                Assert.Empty(await group.WaitAsync(TestTimeout));
                active.Finish(0);
                Assert.True((await startHolder.WaitAsync(TestTimeout)).Succeeded);
            }
        );
    }

    [Fact]
    public void CatalogWithoutLockKeysReadsPreparationWithNoLocks()
    {
        const string json = """
                            {"groups":[{"id":"group","name":"Group","preparationSteps":[{"id":"step","name":"Step","script":"exit 0"}]}],
                             "applications":[]}
                            """;

        var catalog = System.Text.Json.JsonSerializer.Deserialize(json, CatalogDocumentJson.Default.CatalogDocument);
        Assert.NotNull(catalog);
        var preparation = Assert.Single(Assert.Single(catalog.Groups).PreparationSteps);
        Assert.Null(preparation.LockKeys);
        Assert.Empty(preparation.GetLockKeys());
    }

    private static Preparation Step(string id, string? keys = null) => new(id, id, "exit 0") { LockKeys = keys };

    private static Entry App(string id, string? root, params Preparation[] steps)
        => new(
            id,
            id,
            null,
            new(root, AllowParallelStart: true),
            [.. steps],
            RunApplication: false
        );

    private static void AssertWaiting(RuntimeManager runtime, string id, string keys, int stepIndex = 0)
    {
        var step = runtime.Describe(id)!.Steps![stepIndex];
        Assert.Equal(ProcessState.WaitingForLock, step.State);
        Assert.Equal(keys, step.BlockingLockKeys);
        Assert.Null(step.StartedAt);
    }

    private static async Task WithRuntime(Catalog catalog, Func<RuntimeManager, ControlledRunner, Task> test)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "catalog.json");
            var store = await CatalogStore.OpenAsync(path);
            await store.CommitAsync(_ => catalog);
            store = await CatalogStore.OpenAsync(path);
            var runner = new ControlledRunner();
            await using var runtime = new RuntimeManager(store, runner, new());
            await test(runtime, runner);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class ControlledRunner : IProcessRunner
    {
        internal Channel<Execution> Started { get; } = Channel.CreateUnbounded<Execution>();

        internal async Task<Execution> NextAsync(string? expected = null)
        {
            using var deadline = new CancellationTokenSource(TestTimeout);
            var execution = await this.Started.Reader.ReadAsync(deadline.Token);
            if (expected is not null)
            {
                Assert.Equal(expected, execution.Id);
            }

            return execution;
        }

        public Task<int?> PrepareAsync(Preparation step, Action<OutputStream, string> output, CancellationToken cancellationToken)
        {
            var execution = new Execution(step.Id);
            Assert.True(this.Started.Writer.TryWrite(execution));
            return execution.Completion.Task.WaitAsync(cancellationToken);
        }

        public Task<int> LaunchAsync(
            Launch launch,
            Action started,
            Action<OutputStream, string> output,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("These applications only run preparation steps.");
    }

    private sealed class Execution(string id)
    {
        internal string Id { get; } = id;

        internal TaskCompletionSource<int?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Finish(int? exitCode) => this.Completion.SetResult(exitCode);
    }
}