using System.Collections.Concurrent;
using Xunit;

namespace ProcessYard.Core.Tests;

public sealed class SchedulingTests
{
    [Fact]
    public async Task ParallelSiblingSharesPreparationAndBypassesSerialReadinessWait()
    {
        var group = new Group("folder", "Folder", null, [new("build", "Build", "exit 0")]);
        var first = MakeEntry("first", new("folder"));
        var second = MakeEntry("second", new("folder"));
        var parallel = MakeEntry("parallel", new("folder", AllowParallelStart: true));
        var catalog = new Catalog([group], [first, second, parallel]);
        var entered = new ConcurrentQueue<string>();
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parallelStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var preparations = 0;
        var executor = new TestExecutor(
            _ =>
            {
                Interlocked.Increment(ref preparations);
                return Task.FromResult(new WorkResult(true));
            },
            async occurrence =>
            {
                var id = occurrence.Occurrence.Id;
                entered.Enqueue(id);
                if (id == "first")
                {
                    await releaseFirst.Task;
                }

                if (id == "parallel")
                {
                    parallelStarted.SetResult();
                }

                return new WorkResult(true);
            }
        );
        var operation = new StartScheduler(executor).RunAsync(new CatalogTopology(catalog).FolderStart("folder"));
        try
        {
            await parallelStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new[] { "first", "parallel" }, entered);
            Assert.Equal(1, preparations);
        }
        finally
        {
            releaseFirst.SetResult();
        }

        var observations = await operation;
        Assert.Equal(new[] { "first", "second", "parallel" }, observations.Select(item => item.Work.Occurrence.Id));
        Assert.Equal(new[] { "first", "parallel", "second" }, entered);
    }

    [Fact]
    public async Task FailedSharedPreparationSkipsDependentsAndLeavesIndependentBranchRunnable()
    {
        var parent = new Group("parent", "Parent", null, [new("build", "Build", "exit 9")]);
        var child = new Group(
            "child",
            "Child",
            new("parent", AllowParallelStart: true, DisregardGroupSteps: true),
            [new("setup", "Setup", "exit 0")]
        );
        var first = MakeEntry("first", new("parent"));
        var second = MakeEntry("second", new("parent", AllowParallelStart: true));
        var independent = MakeEntry("independent", new("child"));
        var preparations = new ConcurrentQueue<string>();
        var launches = new ConcurrentQueue<string>();
        var executor = new TestExecutor(
            group =>
            {
                preparations.Enqueue(group.Id);
                return Task.FromResult(new WorkResult(group.Id == "child"));
            },
            occurrence =>
            {
                launches.Enqueue(occurrence.Occurrence.Id);
                return Task.FromResult(new WorkResult(true));
            }
        );

        var results = await new StartScheduler(executor)
            .RunAsync(new CatalogTopology(new([parent, child], [first, second, independent])).FolderStart("parent"))
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { "child", "parent" }, preparations.Order());
        Assert.Equal("independent", Assert.Single(launches));
        Assert.Collection(
            results,
            static observation => Assert.Equal(
                ("independent", true, null),
                (observation.Work.Occurrence.Id, observation.Result.Succeeded, observation.FailedPrerequisite)
            ),
            static observation => Assert.Equal(
                ("first", false, "parent"),
                (observation.Work.Occurrence.Id, observation.Result.Succeeded, observation.FailedPrerequisite)
            ),
            static observation => Assert.Equal(
                ("second", false, "parent"),
                (observation.Work.Occurrence.Id, observation.Result.Succeeded, observation.FailedPrerequisite)
            )
        );
    }

    private static Entry MakeEntry(string id, Placement placement) => new(
        id,
        id,
        null,
        placement,
        [new("run", "Run", "exit 0")],
        RunApplication: false
    );

    private sealed class TestExecutor(Func<Group, Task<WorkResult>> prepare, Func<StartOccurrence, Task<WorkResult>> start)
        : IStartExecutor
    {
        public Task<WorkResult> PrepareGroupAsync(Group group, CancellationToken cancellationToken) => prepare(group);

        public Task<WorkResult> StartTargetAsync(StartOccurrence occurrence, CancellationToken cancellationToken)
            => start(occurrence);
    }
}