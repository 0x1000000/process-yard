using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;
using ProcessYard.Core.Validation;
using Xunit;

namespace ProcessYard.Core.Tests;

public sealed class CoreTests
{
    [Fact]
    public void AppUrlCanOpenOnlyWhileRunning()
    {
        var urlStates = Enum.GetValues<ProcessState>()
        .Where(static state => new RunSnapshot(
                "app",
                "app",
                state,
                null,
                null,
                0
            ).CanOpenUrl
        );

        Assert.Equal([ProcessState.Running], urlStates);
    }

    [Theory]
    [InlineData("", "ps")]
    [InlineData(",\"scriptType\":\"ps\"", "ps")]
    [InlineData(",\"scriptType\":\"bash\"", "bash")]
    public void CatalogReadsAndWritesPreparationScriptType(string field, string expectedType)
    {
        var json = $$"""
                     {"groups":[{"id":"group","name":"Group","preparationSteps":[
                         {"id":"prepare","name":"Prepare","script":"exit 17"{{field}}}
                     ]}],"applications":[]}
                     """;
        var catalog = Assert.IsType<Catalog>(System.Text.Json.JsonSerializer.Deserialize(json, ProcessYardJson.Default.Catalog));
        var step = Assert.Single(Assert.Single(catalog.Groups).PreparationSteps);
        Assert.Equal(expectedType, step.ScriptType);
        Assert.Equal("exit 17", step.Script);
        if (expectedType == "ps")
        {
            CatalogValidation.Validate(catalog);
            using var saved = System.Text.Json.JsonDocument.Parse(
                System.Text.Json.JsonSerializer.Serialize(catalog, ProcessYardJson.Default.Catalog)
            );
            var writtenStep = saved.RootElement.GetProperty("groups")[0].GetProperty("preparationSteps")[0];
            Assert.Equal("ps", writtenStep.GetProperty("scriptType").GetString());
            Assert.Equal("exit 17", writtenStep.GetProperty("script").GetString());
        }
        else
        {
            Assert.Throws<CatalogValidationException>(() => CatalogValidation.Validate(catalog));
        }
    }

    [Fact]
    public void CatalogDefaultsToStandardPrivilegesAndRoundTripsElevationOptIns()
    {
        var catalog = Read(
            """
            {"groups":[{"id":"folder","name":"Folder","preparationSteps":[
              {"id":"folder-prep","name":"Folder Prep","script":"exit 0","inheritElevation":true}
            ]}],"applications":[{"id":"app","name":"App","launchStep":
              {"id":"launch","name":"Launch","executable":"app.exe","inheritElevation":true},
              "preparationSteps":[{"id":"prep","name":"Prep","script":"exit 0"}],
              "cleanupSteps":[{"id":"cleanup","name":"Cleanup","script":"exit 0","inheritElevation":true}]
            }]}
            """
        );
        AssertElevations(catalog);
        AssertElevations(Read(System.Text.Json.JsonSerializer.Serialize(catalog, ProcessYardJson.Default.Catalog)));
        Assert.False(
            Assert.IsType<Launch>(
                    Assert.Single(
                            Read(
                                    """
                                    {"groups":[],"applications":[{"id":"app","name":"App","launchStep":
                                      {"id":"launch","name":"Launch","executable":"app.exe"}}]}
                                    """
                                )
                                .Applications
                        )
                        .LaunchStep
                )
                .InheritElevation
        );

        static Catalog Read(string json)
            => Assert.IsType<Catalog>(System.Text.Json.JsonSerializer.Deserialize(json, ProcessYardJson.Default.Catalog));

        static void AssertElevations(Catalog result)
        {
            Assert.True(Assert.Single(Assert.Single(result.Groups).PreparationSteps).InheritElevation);
            var app = Assert.Single(result.Applications);
            Assert.True(Assert.IsType<Launch>(app.LaunchStep).InheritElevation);
            Assert.False(Assert.Single(app.PreparationSteps).InheritElevation);
            Assert.True(Assert.Single(app.CleanupSteps).InheritElevation);
        }
    }

    [Fact]
    public void OutputPagingUsesLatestWithoutCursorAndNextWithCursor()
    {
        var buffer = new OutputBuffer("target", "launch", 10, 100);
        for (var index = 0; index < 50; index++)
            buffer.Append(OutputStream.Stdout, "", DateTimeOffset.UnixEpoch);
        Assert.Equal(new long[] { 48, 49, 50 }, buffer.Read(limit: 3).Entries.Select(line => line.Sequence));
        Assert.Equal(new long[] { 43, 44, 45 }, buffer.Read(after: 42, limit: 3).Entries.Select(line => line.Sequence));
        Assert.True(buffer.Read().Truncated);
        buffer.Clear();
        buffer.Append(OutputStream.Stderr, "hello", DateTimeOffset.UnixEpoch);
        var page = buffer.Read();
        Assert.False(page.Truncated);
        Assert.Equal(51, Assert.Single(page.Entries).Sequence);
    }

    [Fact]
    public void LinkPlacementGovernsPrerequisitesAndStopTargetsAreShared()
    {
        var prepare = new Preparation("prepare", "Prepare", "exit 0");
        var home = new Group("home", "Home", null, [prepare]);
        var destination = new Group("dest", "Destination", new("home", DisregardGroupSteps: true), [prepare]);
        var app = new Entry(
            "app",
            "Application",
            null,
            new("home", IncludeInFolderActions: false),
            [prepare],
            RunApplication: false
        );
        var link = new Entry("link", null, "app", new("dest"), []);
        var catalog = new Catalog([home, destination], [app, link]);
        CatalogValidation.Validate(catalog);

        var topology = new CatalogTopology(catalog);
        var start = topology.IndividualStart("LINK");
        Assert.Equal("app", start.Target.Id);
        Assert.Equal("dest", Assert.Single(start.Prerequisites).Id);
        Assert.Equal("app", Assert.Single(topology.FolderStopTargets("home")).Id);
    }

    [Fact]
    public void FolderActionsPreserveCatalogOrderAndDifferentStartAndStopRules()
    {
        var prepare = new Preparation("prepare", "Prepare", "exit 0");
        var outer = new Group("outer", "Outer", null, [prepare]);
        var inner = new Group("inner", "Inner", new("OUTER"), [prepare]);
        var skipped = new Group("skipped", "Skipped", new("outer", IncludeInFolderActions: false), []);
        var app = new Entry(
            "app",
            "Application",
            null,
            new("outer", IncludeInFolderActions: false),
            [prepare],
            RunApplication: false
        );
        var other = app with { Id = "other", GroupBehavior = new("skipped") };
        var link = new Entry("link", null, "APP", new("INNER"), []);
        var topology = new CatalogTopology(new([outer, skipped, inner], [other, app, link]));

        var outerBranch = Assert.Single(topology.FolderStart().Children);
        var innerBranch = Assert.Single(outerBranch.Children);
        var work = Assert.Single(innerBranch.Children).Work;
        Assert.NotNull(work);
        Assert.Equal("link", work.Occurrence.Id);
        Assert.Equal(new[] { "outer", "inner" }, work.Prerequisites.Select(static group => group.Id));
        Assert.Equal(new[] { "app" }, topology.FolderStopTargets("OUTER").Select(static entry => entry.Id));
        Assert.Equal(
            new[] { "other", "app" },
            topology.FolderStopTargets("outer", unconditional: true).Select(static entry => entry.Id)
        );
    }

    [Fact]
    public void MovingAnEntryUsesSiblingPositionsInAnInterleavedCatalog()
    {
        var moved = new Entry("moved", "Moved", null, null, []);
        var first = moved with { Id = "first", GroupBehavior = new("PARENT") };
        var unrelated = moved with { Id = "unrelated" };
        var last = first with { Id = "last" };
        var catalog = new Catalog([], [moved, first, unrelated, last]);

        Assert.Equal(
            new[] { "first", "unrelated", "moved", "last" },
            CatalogEdits.MoveEntry(catalog, "moved", "parent", 1).Applications.Select(static entry => entry.Id)
        );
        Assert.Equal(
            new[] { "first", "unrelated", "last", "moved" },
            CatalogEdits.MoveEntry(catalog, "moved", "parent", 2).Applications.Select(static entry => entry.Id)
        );
        Assert.Throws<ArgumentOutOfRangeException>(() => CatalogEdits.MoveEntry(catalog, "moved", "parent", 3));
    }

    [Fact]
    public async Task InvalidCatalogCommitLeavesDiskAndSnapshotUnchanged()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardTest");
        var path = Path.Combine(directory.FullName, "managed-apps.json");
        try
        {
            var store = await CatalogStore.OpenAsync(path);
            var before = await store.CommitAsync(_ => new([new("one", "One", null, [])], []));
            var bytes = await File.ReadAllBytesAsync(path);
            await Assert.ThrowsAsync<CatalogValidationException>(()
                => store.CommitAsync(catalog => CatalogEdits.MoveGroup(catalog, "one", "one", 0))
            );
            Assert.Same(before, store.Current);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StatusWaitReturnsFirstMatchingRetainedTransition()
    {
        var history = new TransitionHistory<string>();
        history.Publish(ProcessState.Processing, "processing");
        history.Publish(ProcessState.WaitingAfterFailure, "first");
        history.Publish(ProcessState.WaitingAfterFailure, "second");
        var result = await history.WaitAsync([ProcessState.WaitingAfterFailure], 1, TimeSpan.Zero);
        Assert.Equal(WaitOutcome.Matched, result.Outcome);
        Assert.Equal("first", result.Observation?.Snapshot);
    }

    [Fact]
    public async Task CancelledStatusWaitDoesNotReturnRetainedMatchOrConsumeHistory()
    {
        var history = new TransitionHistory<string>();
        var ready = history.Publish(ProcessState.Running, "ready");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => history.WaitAsync(
                [ProcessState.Running],
                0,
                TimeSpan.Zero,
                cancellation.Token
            )
        );

        var result = await history.WaitAsync([ProcessState.Running], 0, TimeSpan.Zero);
        Assert.Equal(new TransitionResult<string>(WaitOutcome.Matched, ready), result);
    }

    [Fact]
    public void RightmostMarkerWinsWithProcessingBreakingTies()
    {
        var launch = new Launch(
            "launch",
            "Launch",
            "test.exe",
            [],
            Monitoring: MonitoringMode.ContinuousProcessing,
            Success: new("OK"),
            Error: new("ERR"),
            Processing: new("ERR", MarkerStream.Stderr)
        );
        Assert.Equal(
            ProcessState.Processing,
            OutputMarkers.Observe(launch, ProcessState.WaitingAfterSuccess, OutputStream.Stderr, "OK \u001b[31mERR\u001b[0m")
        );
        Assert.Equal(
            ProcessState.WaitingAfterFailure,
            OutputMarkers.Observe(launch, ProcessState.WaitingAfterSuccess, OutputStream.Stdout, "OK ERR")
        );
        Assert.Null(OutputMarkers.Observe(launch, ProcessState.WaitingAfterSuccess, OutputStream.Stdout, "diagnostic"));
    }

    [Fact]
    public async Task LogTailPreservesBlankAndUnterminatedUtf16Lines()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "old\r\n\r\nfinal", System.Text.Encoding.BigEndianUnicode);
            var tail = await LogTailReader.ReadAsync(path, 2, 5);
            Assert.True(tail.Truncated);
            Assert.Equal(new[] { "", "final" }, tail.Lines);

            var overBudget = await LogTailReader.ReadAsync(path, 2, 4);
            Assert.True(overBudget.Truncated);
            Assert.Empty(overBudget.Lines);
        }
        finally
        {
            File.Delete(path);
        }
    }
}