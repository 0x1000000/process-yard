using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using ProcessYard.Core;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class PlaygroundTests
{
    private const string FixtureEnvironment = "PROCESS_YARD_FIXTURE_VALUE";

    [Fact]
    public async Task AppliesMcpOptionsOnlyToTheRequestedRun()
    {
        await using var playground = await PlaygroundSession.OpenAsync();
        var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
        var groupEnvironment = ImmutableDictionary<string, string>.Empty.Add(FixtureEnvironment, "group");
        var savedEnvironment = groupEnvironment.SetItem(FixtureEnvironment, "saved");
        var launch = new Launch(
            "launch",
            "Launch",
            executable,
            ["hold-options", "saved argument"],
            Environment: savedEnvironment,
            Monitoring: MonitoringMode.StartupReadiness,
            StartupKeyword: new("READY"),
            StartupTimeoutSeconds: 10
        ) { EnableStandardInput = true };
        var preparation = new Preparation("prepare", "Prepare", $"Write-Output $env:{FixtureEnvironment}");
        var cleanup = preparation with { Id = "cleanup", Name = "Cleanup" };
        await playground.Store.CommitAsync(document => document with
            {
                Groups =
                [
                    .. document.Groups,
                    new Group("options", "Options", null, [preparation with { Id = "shared", Environment = groupEnvironment }])
                    {
                        Environment = groupEnvironment
                    }
                ],
                Applications =
                [
                    .. document.Applications,
                    new Entry(
                        "options-app",
                        "Options app",
                        null,
                        new("options"),
                        [preparation],
                        LaunchStep: launch,
                        CleanupSteps: [cleanup]
                    ),
                    new Entry("options-link", null, "options-app", new("options"), []),
                    new Entry(
                        "options-peer",
                        "Options peer",
                        null,
                        new("options"),
                        [],
                        LaunchStep: launch with { Arguments = default }
                    ),
                    new Entry(
                        "options-script",
                        "Options script",
                        null,
                        null,
                        [preparation],
                        RunApplication: false
                    ),
                    new Entry(
                        "options-batch",
                        "Options batch",
                        null,
                        null,
                        [],
                        LaunchStep: launch with { Executable = playground.PathTo("options.cmd"), Arguments = [] }
                    )
                ]
            }
        );
        var saved = playground.Store.Current;

        var discovery = await playground.DiscoverAsync();
        foreach (var name in new[] { "start_managed_app", "restart_managed_app" })
        {
            var schema = Assert.Single(discovery["tools"]!.AsArray(), tool => Text(tool!, "name") == name)!["inputSchema"]!;
            Assert.Equal("string", Text(schema["properties"]!["environment"]!["additionalProperties"]!, "type"));
            Assert.Equal("string", Text(schema["properties"]!["additionalArguments"]!["items"]!, "type"));
        }

        await playground.CallAsync(
            "start_managed_app",
            """{"id":"options-peer","environment":{"PROCESS_YARD_FIXTURE_VALUE":"peer"},"additionalArguments":["hold-options","peer argument"]}"""
        );
        var peerBefore = await SnapshotAsync("options-peer");
        await playground.CallAsync(
            "start_managed_app",
            """{"id":"options-link","environment":{"process_yard_fixture_value":"request-value"},"additionalArguments":["two words","quoted \"value\"",""]}"""
        );

        Assert.Equal(
            [
                "argument:saved argument", "argument:two words", "argument:quoted \"value\"", "argument:",
                "environment:request-value", "READY"
            ],
            await LinesAsync("options-app", "launch")
        );
        Assert.Equal(["request-value"], await LinesAsync("options-app", "prepare"));
        Assert.Equal(["group"], await LinesAsync("options-link", "options:shared"));
        Assert.Equal(["argument:peer argument", "environment:peer", "READY"], await LinesAsync("options-peer", "launch"));
        Assert.True(Sequence(await SnapshotAsync("options-peer")) > Sequence(peerBefore));

        var running = await SnapshotAsync("options-app");
        await playground.CallAsync(
            "restart_managed_app",
            """{"id":"options-link","wait":0,"environment":{"PROCESS_YARD_FIXTURE_VALUE":"reject-value"},"additionalArguments":["rejected\u0000argument"]}""",
            error: true
        );
        await playground.CallAsync(
            "restart_managed_app",
            """{"id":"options-link","wait":0,"environment":{"SECRET":["reject-value"]}}""",
            error: true
        );
        Assert.True(JsonNode.DeepEquals(running, await SnapshotAsync("options-app")));
        await playground.CallAsync(
            "start_managed_app",
            """{"id":"options-batch","wait":0,"additionalArguments":["batch\"quote"]}""",
            error: true
        );
        await playground.CallAsync(
            "start_managed_app",
            """{"id":"options-script","wait":0,"additionalArguments":["unsupported"]}""",
            error: true
        );
        await playground.CallAsync(
            "start_managed_app",
            """{"id":"options-script","environment":{"PROCESS_YARD_FIXTURE_VALUE":"script-value"}}"""
        );
        Assert.Equal(["script-value"], await LinesAsync("options-script", "prepare"));

        await playground.CallAsync("send_app_input", """{"id":"options-app","text":"exit"}""");
        Assert.Equal("Matched", Text(await WaitAsync(playground, "options-app", "Completed", Sequence(running)), "outcome"));
        Assert.Equal(["request-value"], await LinesAsync("options-app", "cleanup"));
        await playground.CallAsync(
            "restart_managed_app",
            """{"id":"options-link","environment":{"PROCESS_YARD_FIXTURE_VALUE":""},"additionalArguments":["restart argument"]}"""
        );
        Assert.Equal(
            ["argument:saved argument", "argument:restart argument", "environment:", "READY"],
            await LinesAsync("options-app", "launch")
        );
        await playground.CallAsync("restart_managed_app", """{"id":"options-link"}""");
        Assert.Equal(["argument:saved argument", "environment:saved", "READY"], await LinesAsync("options-app", "launch"));
        Assert.Same(saved, playground.Store.Current);

        var loggedCalls = playground.Diagnostics.Read()
            .Where(static entry => entry.Tool is "start_managed_app" or "restart_managed_app");
        Assert.Equal(9, loggedCalls.Count());
        Assert.All(
            loggedCalls,
            static entry =>
            {
                var arguments = JsonNode.Parse(entry.Arguments!)!;
                Assert.False(arguments.AsObject().ContainsKey("environment"));
                Assert.False(arguments.AsObject().ContainsKey("additionalArguments"));
                Assert.DoesNotContain("reject-value", entry.Result, StringComparison.Ordinal);
                Assert.DoesNotContain("rejected", entry.Result, StringComparison.Ordinal);
                Assert.DoesNotContain("script-value", entry.Result, StringComparison.Ordinal);
            }
        );

        async Task<JsonNode> SnapshotAsync(string id)
            => (await playground.CallAsync("get_managed_app", $$"""{"id":"{{id}}"}"""))["runtime"]!;

        async Task<string[]> LinesAsync(string id, string step)
        {
            var output = await playground.CallAsync("get_step_output", $$"""{"id":"{{id}}","stepId":"{{step}}"}""");
            return output["entries"]!.AsArray()
                .Where(static entry => Text(entry!, "stream") == "Stdout")
                .Select(static entry => entry!["text"]!.GetValue<string>())
                .ToArray();
        }
    }

    [Fact]
    public async Task RunsReadinessBuildAndLogScenariosThroughMcp()
    {
        await using var playground = await PlaygroundSession.OpenAsync();
        var discovery = await playground.DiscoverAsync();
        Assert.Contains(discovery["tools"]!.AsArray(), static tool => tool!["name"]!.GetValue<string>() == "list_definitions");
        var children = await playground.CallAsync("get_managed_app_group_children", """{"groupId":"parent"}""");
        Assert.Equal("nested", children["groups"]![0]!["id"]!.GetValue<string>());

        await playground.CallAsync("start_managed_app", """{"id":"prepare"}""");
        File.WriteAllText(playground.PathTo("fail-preparation"), "");
        await playground.CallAsync("start_managed_app", """{"id":"prepare"}""", error: true);
        Assert.Equal(["prepared", "prepared"], File.ReadAllLines(playground.PathTo("local-preparation")));

        await playground.CallAsync("start_managed_app", """{"id":"backend","wait":0}""");
        var timedOut = await WaitAsync(playground, "backend", "StartupTimedOut", after: 0);
        Assert.Equal("Matched", Text(timedOut, "outcome"));
        Assert.Equal(["prepared"], File.ReadAllLines(playground.PathTo("shared-preparation")));
        var addressFile = playground.PathTo("backend-address");
        await EventuallyAsync(() => Task.FromResult(File.Exists(addressFile)));
        var address = File.ReadAllText(addressFile);
        using var backend = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(5) };
        using var record = await backend.GetAsync("/record");
        record.EnsureSuccessStatusCode();
        await EventuallyAsync(async () => Text(await playground.CallAsync("get_log_file_path", """{"id":"backend"}"""), "path") ==
                                          playground.PathTo("requests-0000.log")
        );

        File.WriteAllText(playground.PathTo("release-readiness"), "");
        var ready = await WaitAsync(playground, "backend-link", "Running", Sequence(timedOut["snapshot"]!));
        Assert.Equal("Matched", Text(ready, "outcome"));
        Assert.Equal("backend", Text(ready["snapshot"]!, "targetId"));
        var output = await playground.CallAsync("get_step_output", """{"id":"backend-link","stepId":"launch","limit":1}""");
        var cursor = output["entries"]![0]!["sequence"]!.GetValue<long>();
        var nextPage = await playground.CallAsync(
            "get_step_output",
            $$"""{"id":"backend","stepId":"launch","afterSequence":{{cursor}},"limit":100}"""
        );
        Assert.All(nextPage["entries"]!.AsArray(), entry => Assert.True(entry!["sequence"]!.GetValue<long>() > cursor));
        Assert.Contains(
            output["entries"]!.AsArray().Concat(nextPage["entries"]!.AsArray()),
            static entry => Text(entry!, "text") == "READY"
        );
        await playground.CallAsync("clear_step_output", """{"id":"backend-link","stepId":"launch"}""");
        Assert.Empty(
            (await playground.CallAsync("get_step_output", """{"id":"backend","stepId":"launch"}"""))["entries"]!.AsArray()
        );

        using var rotation = await backend.GetAsync("/rotate");
        rotation.EnsureSuccessStatusCode();
        await EventuallyAsync(async ()
            => Text(await playground.CallAsync("get_log_file_path", """{"id":"backend-link"}"""), "path") ==
               playground.PathTo("requests-0001.log")
        );

        await playground.CallAsync("delete_definition", """{"kind":"application","id":"backend"}""", error: true);
        await playground.CallAsync("delete_definition", """{"kind":"link","id":"backend-link"}""");
        Assert.Equal(
            "Running",
            Text((await playground.CallAsync("get_managed_app", """{"id":"backend"}"""))["runtime"]!, "state")
        );
        await playground.CallAsync("stop_managed_app", """{"id":"backend"}""");
        var log = await playground.CallAsync("get_log_output", """{"id":"backend"}""");
        Assert.Equal("synthetic request 2", log["lines"]![0]!.GetValue<string>());
        var filteredLog = await playground.CallAsync("get_log_output", """{"id":"backend","lineRegex":"[eq]+","maxLines":1}""");
        Assert.Equal("synthetic request 2", Assert.Single(filteredLog["lines"]!.AsArray())!.GetValue<string>());
        var logSearch = await playground.CallAsync(
            "search_output",
            """{"id":"backend","pattern":"(?m)^synthetic request 2$","existsOnly":true}"""
        );
        Assert.True(logSearch["found"]!.GetValue<bool>());
        Assert.True(logSearch["complete"]!.GetValue<bool>());

        await playground.CallAsync("start_managed_app_group", """{"groupId":"parent","wait":0}""");
        var initial = await playground.CallAsync("get_managed_app", """{"id":"watcher"}""");
        var after = Sequence(initial["runtime"]!);
        foreach (var (input, state) in new[]
                 {
                     ("valid:first", "WaitingAfterSuccess"),
                     ("invalid:first", "WaitingAfterFailure"),
                     ("invalid:second", "WaitingAfterFailure"),
                     ("valid:corrected", "WaitingAfterSuccess")
                 })
        {
            var next = playground.PathTo("next-input");
            File.WriteAllText(next, input);
            File.Move(next, playground.PathTo("build-input"), overwrite: true);
            await EventuallyAsync(async () =>
                {
                    var item = (await playground.CallAsync("get_managed_app", """{"id":"watcher"}"""))["runtime"]!;
                    return Sequence(item) > after && Text(item, "state") == state;
                }
            );
            var observed = await WaitAsync(playground, "watcher", state, after, timeoutSeconds: 0);
            Assert.Equal("Matched", Text(observed, "outcome"));
            after = Sequence(observed["snapshot"]!);
        }

        var watcherOutput = await playground.CallAsync("get_step_output", """{"id":"watcher","stepId":"launch"}""");
        Assert.Single(
            watcherOutput["entries"]!.AsArray(),
            static entry => Text(entry!, "text")!.StartsWith("pid:", StringComparison.Ordinal)
        );
        Assert.Equal("TimedOut", Text(await WaitAsync(playground, "watcher", "WaitingAfterFailure", after, 0), "outcome"));
        await playground.CallAsync("stop_managed_app_group", """{"groupId":"parent"}""");
        await playground.CallAsync("start_managed_app", """{"id":"watcher","wait":0}""");
        await EventuallyAsync(async ()
            => Text((await playground.CallAsync("get_managed_app", """{"id":"watcher"}"""))["runtime"]!, "state") ==
               "WaitingAfterSuccess"
        );
        var finalOutput = await playground.CallAsync("get_step_output", """{"id":"watcher","stepId":"launch"}""");
        var pidLine = finalOutput["entries"]!.AsArray()
            .Select(static entry => Text(entry!, "text"))
            .OfType<string>()
            .Last(static line => line.StartsWith("pid:", StringComparison.Ordinal));
        using var watcher = Process.GetProcessById(int.Parse(pidLine.AsSpan("pid:".Length), CultureInfo.InvariantCulture));
        Assert.True((await playground.CallAsync("shutdown"))["accepted"]!.GetValue<bool>());
        await playground.Shutdown.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(watcher.HasExited);
    }

    [Fact]
    public async Task CommitsDefinitionChangesAndOmitsPayloadsFromDiagnostics()
    {
        await using var playground = await PlaygroundSession.OpenAsync();
        var catalog = await playground.CallAsync("list_definitions");
        Assert.Equal(
            ["parent", "nested", "links", "backend", "watcher", "prepare", "backend-link"],
            catalog.AsArray().Select(static item => Text(item!["definition"]!, "id"))
        );
        await playground.CallAsync(
            "create_definition",
            """{"kind":"group","definition":{"id":"extra","name":"Extra","groupBehavior":{"groupId":"parent"}}}"""
        );
        await playground.CallAsync(
            "update_definition",
            """{"kind":"application","id":"backend","patch":{"id":"server","watchLog":false,"launchStep":{"arguments":["replacement"]},"description":"private test description"}}"""
        );
        await playground.CallAsync(
            "update_definition",
            """{"kind":"application","id":"server","patch":{"launchStep":{"name":"Serve locally"},"description":null}}"""
        );
        var saved = (await playground.CallAsync("get_definition", """{"kind":"application","id":"server"}"""))["definition"]!;
        Assert.False(saved["watchLog"]!.GetValue<bool>());
        Assert.Equal("requests-*.log", Text(saved["logWatch"]!, "mask"));
        Assert.Null(saved["description"]);
        Assert.Equal(
            ["replacement"],
            saved["launchStep"]!["arguments"]!.AsArray().Select(static item => item!.GetValue<string>())
        );
        Assert.Equal("Serve locally", Text(saved["launchStep"]!, "name"));
        Assert.Equal("READY", Text(saved["launchStep"]!["startupKeyword"]!, "text"));
        var link = (await playground.CallAsync("get_definition", """{"kind":"link","id":"backend-link"}"""))["definition"]!;
        Assert.Equal("server", Text(link, "targetId"));
        Assert.Equal("links", Text(link["groupBehavior"]!, "groupId"));

        await playground.CallAsync("move_definition", """{"kind":"group","id":"extra","parentId":"parent","siblingIndex":0}""");
        var previous = playground.Store.Current;
        await playground.CallAsync(
            "move_definition",
            """{"kind":"group","id":"parent","parentId":"nested","siblingIndex":0}""",
            error: true
        );
        await playground.CallAsync(
            "move_definition",
            """{"kind":"group","id":"extra","parentId":null,"siblingIndex":99}""",
            error: true
        );
        await playground.CallAsync(
            "create_definition",
            """{"kind":"group","definition":{"id":"nested","name":"Duplicate"}}""",
            error: true
        );
        Assert.Same(previous, playground.Store.Current);

        var storage = playground.PathTo("managed-apps.json");
        var backup = playground.PathTo("catalog-backup.json");
        File.Move(storage, backup);
        Directory.CreateDirectory(storage);
        try
        {
            var failure = await playground.CallAsync(
                "update_definition",
                """{"kind":"group","id":"parent","patch":{"name":"Unsaved"}}""",
                error: true
            );
            Assert.Equal("The catalog could not be saved.", failure.GetValue<string>());
            Assert.Same(previous, playground.Store.Current);
        }
        finally
        {
            Directory.Delete(storage);
            File.Move(backup, storage);
        }

        await File.WriteAllTextAsync(playground.PathTo("build-input"), "valid:before-delete");
        await playground.Store.CommitAsync(document =>
            {
                var template = document.Applications.Single(static entry => entry.Id == "watcher");
                var edited = CatalogEdits.SaveEntry(
                    document,
                    template with { Id = "outside", Name = "Outside watcher", GroupBehavior = new("links") }
                );
                return CatalogEdits.SaveEntry(edited, new("outside-link", null, "outside", new("parent"), []));
            }
        );

        await playground.CallAsync("start_managed_app", """{"id":"outside","wait":0}""");
        await playground.CallAsync("start_managed_app", """{"id":"watcher","wait":0}""");
        await EventuallyAsync(async ()
            => Text((await playground.CallAsync("get_managed_app", """{"id":"watcher"}"""))["runtime"]!, "state") ==
            "WaitingAfterSuccess" && Text(
                (await playground.CallAsync("get_managed_app", """{"id":"outside"}"""))["runtime"]!,
                "state"
            ) == "WaitingAfterSuccess"
        );
        var output = await playground.CallAsync("get_step_output", """{"id":"watcher","stepId":"launch"}""");
        var pidLine = output["entries"]!.AsArray()
            .Select(static entry => Text(entry!, "text"))
            .OfType<string>()
            .Single(static line => line.StartsWith("pid:", StringComparison.Ordinal));
        using var watcher = Process.GetProcessById(int.Parse(pidLine.AsSpan("pid:".Length), CultureInfo.InvariantCulture));
        await playground.CallAsync("delete_definition", """{"kind":"group","id":"parent"}""");
        Assert.True(watcher.HasExited);
        var outside = (await playground.CallAsync("get_managed_app", """{"id":"outside"}"""))["runtime"]!;
        Assert.Equal("WaitingAfterSuccess", Text(outside, "state"));
        Assert.Equal(["links"], playground.Store.Current.Groups.Select(static group => group.Id));
        Assert.Equal(["prepare", "outside"], playground.Store.Current.Applications.Select(static entry => entry.Id));
        var reopened = await CatalogStore.OpenAsync(storage);
        Assert.Equal(["links"], reopened.Current.Groups.Select(static group => group.Id));
        Assert.Equal(
            playground.Store.Current.Applications.Select(static entry => entry.Id),
            reopened.Current.Applications.Select(static entry => entry.Id)
        );

        Assert.All(
            playground.Diagnostics.Read()
                .Where(static entry => entry.Tool is not ("start_managed_app" or "get_managed_app" or "get_step_output")),
            static entry =>
            {
                Assert.Null(entry.Arguments);
                Assert.Equal("", entry.Result);
            }
        );
    }

    private static string? Text(JsonNode node, string field) => node[field]?.GetValue<string>();

    private static long Sequence(JsonNode snapshot) => snapshot["transitionSequence"]!.GetValue<long>();

    private static Task<JsonNode> WaitAsync(
        PlaygroundSession playground,
        string id,
        string state,
        long after,
        int timeoutSeconds = 8)
        => playground.CallAsync(
            "wait_for_managed_app_status",
            $$"""{"id":"{{id}}","statuses":["{{state}}"],"afterTransition":{{after}},"timeoutSeconds":{{timeoutSeconds}}}"""
        );

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!await condition())
        {
            await Task.Delay(50, deadline.Token);
        }
    }
}