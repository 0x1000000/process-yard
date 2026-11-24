using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;
using Xunit;

namespace ProcessYard.Core.Tests;

public sealed class GroupCountersTests
{
    [Fact]
    public void ParentCountsScriptOutcomesAcrossNestedGroups()
    {
        var parent = new Group("parent", "Parent", null, []);
        var child = new Group("child", "Child", new("parent"), []);
        var catalog = new Catalog(
            [parent, child],
            [
                Script("success"), Script("failure"), Script("cancelled"), Script("idle"),
                Script("queued"), Script("active"), Script("blocked"),
                new Entry("alias", null, "success", new("parent"), []),
                new Entry("app", "App", null, new("parent"), [])
            ]
        );
        var groups = GroupCounters.Build(
            catalog,
            [
                new(
                    "success",
                    "success",
                    ProcessState.Stopped,
                    null,
                    null,
                    1
                ) { ScriptResult = ScriptRunResult.Succeeded },
                new(
                    "alias",
                    "success",
                    ProcessState.Stopped,
                    null,
                    null,
                    1
                ) { ScriptResult = ScriptRunResult.Succeeded },
                new(
                    "failure",
                    "failure",
                    ProcessState.Failed,
                    9,
                    "Step failed",
                    1
                ) { ScriptResult = ScriptRunResult.Failed },
                new(
                    "cancelled",
                    "cancelled",
                    ProcessState.Stopped,
                    null,
                    null,
                    1
                ) { ScriptResult = ScriptRunResult.Cancelled },
                new(
                    "queued",
                    "queued",
                    ProcessState.Stopped,
                    null,
                    null,
                    1
                ) { IsScheduled = true, ScriptResult = ScriptRunResult.Succeeded },
                new(
                    "active",
                    "active",
                    ProcessState.Preparing,
                    null,
                    null,
                    1
                ) { ScriptResult = ScriptRunResult.Failed },
                new(
                    "blocked",
                    "blocked",
                    ProcessState.Stopped,
                    null,
                    null,
                    1
                ) { Activity = "Group preparation failed", ScriptResult = ScriptRunResult.Succeeded }
            ],
            out var root
        );

        Assert.Equal(1, groups["child"].Completed);
        foreach (var counts in new[] { groups["parent"], root })
        {
            Assert.Equal(9, counts.Rows);
            Assert.Equal(2, counts.Completed);
            Assert.Equal(2, counts.Failed);
            Assert.Equal(1, counts.Cancelled);
            Assert.Equal(1, counts.NotRun);
            Assert.Equal(1, counts.Stopped);
            Assert.Equal(1, counts.Scheduled);
            Assert.Equal(1, counts.ScriptsRunning);
            Assert.Equal(7, counts.LifecycleTotals[ProcessState.Stopped]);
        }

        static Entry Script(string id) => new(
            id,
            id,
            null,
            new("child"),
            [],
            RunApplication: false
        );
    }

    [Fact]
    public void ParentCountsEachDescendantRowInItsOwnPreparationState()
    {
        var parent = new Group("parent", "Parent", null, []);
        var child = new Group("child", "Child", new("parent"), []);
        var app = new Entry("app", "App", null, new("child"), []);
        var alias = new Entry("alias", null, "app", new("parent"), []);
        var queued = new Entry("queued", null, "app", new("child"), []);
        var readiness = new Entry("ready", "Ready", null, new("child"), []);
        var script = new Entry(
            "script",
            "Script",
            null,
            new("child"),
            [],
            RunApplication: false
        );
        var catalog = new Catalog([parent, child], [app, alias, queued, readiness, script]);

        var counts = GroupCounters.Build(
            catalog,
            [
                new(
                    "app",
                    "app",
                    ProcessState.Preparing,
                    null,
                    null,
                    1
                ),
                new(
                    "alias",
                    "app",
                    ProcessState.Preparing,
                    null,
                    null,
                    1
                ) { IsScheduled = true, Activity = "Preparing group" },
                new(
                    "queued",
                    "app",
                    ProcessState.Preparing,
                    null,
                    null,
                    1
                ) { IsScheduled = true },
                new(
                    "ready",
                    "ready",
                    ProcessState.AwaitingStartupKeyword,
                    null,
                    null,
                    1
                ),
                new(
                    "script",
                    "script",
                    ProcessState.Preparing,
                    null,
                    null,
                    1
                )
            ],
            out var root
        )["parent"];

        Assert.Equal(counts.Rows, root.Rows);
        Assert.Equal(counts.Preparing, root.Preparing);
        Assert.Equal(5, counts.Rows);
        Assert.Equal(4, counts.Preparing);
        Assert.Equal(1, counts.GroupPreparation);
        Assert.Equal(1, counts.ApplicationPreparation);
        Assert.Equal(1, counts.AwaitingReadiness);
        Assert.Equal(1, counts.ScriptsRunning);
        Assert.Equal(1, counts.Scheduled);
        Assert.Equal(4, counts.LifecycleTotals[ProcessState.Preparing]);
        Assert.Equal(1, counts.LifecycleTotals[ProcessState.AwaitingStartupKeyword]);
    }
}