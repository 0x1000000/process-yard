using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ProcessYard.App.Hosting;
using ProcessYard.Automation;
using ProcessYard.Core;
using ProcessYard.Core.Preferences;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class RuntimeHttpTests
{
    [Fact]
    public async Task HttpStartsReadsAndStopsRealProcessThroughAlias()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardRuntimeHttp");
        try
        {
            var definitionPath = Path.Combine(directory.FullName, "integration-catalog.json");
            var store = await CatalogStore.OpenAsync(definitionPath);
            var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
            var launch = new Launch(
                "launch",
                "Launch",
                executable,
                ["hold", "ignore"],
                Monitoring: MonitoringMode.StartupReadiness,
                StartupKeyword: new("ready:"),
                StartupTimeoutSeconds: 10
            );
            var preparation = new Preparation(
                "build",
                "Build",
                "Add-Content -LiteralPath build.txt -Value built; Write-Output 'build complete'",
                WorkingDirectory: directory.FullName
            );
            var group = new Group("folder", "Folder", null, [preparation]);
            var child = new Group("child", "Child", new("folder"), []);
            await store.CommitAsync(_ => new(
                    [group, child],
                    [
                        new(
                            "app",
                            "Application",
                            null,
                            new("child"),
                            [],
                            LaunchStep: launch
                        ),
                        new("alias", null, "app", new("folder"), [])
                    ]
                )
            );
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var settings = new ManagerSettings(
                Binding: $"http://127.0.0.1:{port}",
                Token: Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
                DefinitionPath: definitionPath
            );
            await ManagerSettingsStore.SaveAsync(ManagerSession.SettingsPath(directory.FullName), settings);
            using var logging = new DesktopLogging(directory.FullName);
            logging.Apply(new(Enabled: true, MinimumLevel: LogLevel.Debug));
            await using var session = await ManagerSession.OpenAsync(
                directory.FullName,
                new WindowsProcessRunner(),
                definitionPath,
                [],
                logging.Factory
            );
            Assert.Equal(settings, session.Settings);
            var runtime = session.Runtime;
            var shutdownRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var host = await AutomationHost.StartAsync(
                session.Catalog,
                session.Settings,
                runtime,
                RequestShutdown,
                logging: logging.Factory
            );
            using var client = new HttpClient { BaseAddress = new(settings.Binding), Timeout = TimeSpan.FromSeconds(20) };

            const string targetPath = "/api/v1/managed-apps/app";
            const string aliasPath = "/api/v1/managed-apps/alias";
            const string syntheticHeader = "synthetic-denied-header";
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", syntheticHeader);
            using var denied = await client.PostAsync($"{aliasPath}/start", null);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            Assert.Equal(ProcessState.Stopped, runtime.Get("app")?.State);
            using var deniedReference = await client.GetAsync("/scalar");
            using var deniedDocument = await client.GetAsync("/openapi/v1.json");
            Assert.Equal(HttpStatusCode.Unauthorized, deniedReference.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, deniedDocument.StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);
            using var reference = await client.GetAsync("/scalar");
            Assert.Equal(HttpStatusCode.OK, reference.StatusCode);
            Assert.Equal("text/html", reference.Content.Headers.ContentType?.MediaType);
            using var openApi = await client.GetAsync("/openapi/v1.json");
            openApi.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await openApi.Content.ReadAsStringAsync());
            Assert.Equal(
                "bearer",
                document.RootElement.GetProperty("components")
                    .GetProperty("securitySchemes")
                    .GetProperty("bearer")
                    .GetProperty("scheme")
                    .GetString()
            );
            var parameters = document.RootElement.GetProperty("paths")
                .GetProperty("/api/v1/managed-apps/{id}/steps/{stepId}/output")
                .GetProperty("get")
                .GetProperty("parameters")
                .EnumerateArray();
            var limitSchema = Assert.Single(parameters, static parameter => parameter.GetProperty("name").GetString() == "limit")
                .GetProperty("schema");
            Assert.Equal(1, limitSchema.GetProperty("minimum").GetInt32());
            Assert.Equal(5000, limitSchema.GetProperty("maximum").GetInt32());
            Assert.Equal(500, limitSchema.GetProperty("default").GetInt32());
            using var unknownDocument = await client.GetAsync("/openapi/unknown.json");
            Assert.Equal(HttpStatusCode.NotFound, unknownDocument.StatusCode);

            using var invalid = await client.PostAsync($"{aliasPath}/start?wait=-1", null);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

            using var started = await client.PostAsync($"{aliasPath}/start", null);
            Assert.Equal(HttpStatusCode.OK, started.StatusCode);
            using var startedBody = JsonDocument.Parse(await started.Content.ReadAsStringAsync());
            var snapshot = startedBody.RootElement.GetProperty("snapshot");
            Assert.Equal("alias", snapshot.GetProperty("id").GetString());
            Assert.Equal("app", snapshot.GetProperty("targetId").GetString());
            Assert.Equal("Running", snapshot.GetProperty("state").GetString());

            Assert.Equal("StartupReadiness", snapshot.GetProperty("outputMonitoringMode").GetString());
            Assert.Equal(10, snapshot.GetProperty("startupTimeoutSeconds").GetInt32());
            var observedSteps = snapshot.GetProperty("steps").EnumerateArray().ToArray();
            Assert.Equal(
                new[] { "folder:build", "launch" },
                observedSteps.Select(static step => step.GetProperty("id").GetString())
            );
            Assert.Equal("Completed", observedSteps[0].GetProperty("state").GetString());
            Assert.Equal(0, observedSteps[0].GetProperty("exitCode").GetInt32());
            Assert.Equal(JsonValueKind.String, observedSteps[0].GetProperty("finishedAt").ValueKind);
            Assert.True(observedSteps[1].GetProperty("isLaunch").GetBoolean());
            Assert.Equal("Running", observedSteps[1].GetProperty("state").GetString());
            Assert.True(observedSteps[1].GetProperty("hasOutput").GetBoolean());
            Assert.Equal("disabled", snapshot.GetProperty("logWatch").GetProperty("status").GetString());

            using var output = await client.GetAsync($"{targetPath}/steps/launch/output?limit=1");
            output.EnsureSuccessStatusCode();
            using var page = JsonDocument.Parse(await output.Content.ReadAsStringAsync());
            var ready = Assert.Single(page.RootElement.GetProperty("entries").EnumerateArray()).GetProperty("text").GetString();
            Assert.NotNull(ready);
            Assert.StartsWith("ready:", ready);
            var pid = int.Parse(ready["ready:".Length..], System.Globalization.CultureInfo.InvariantCulture);
            using var process = System.Diagnostics.Process.GetProcessById(pid);

            using var buildOutput = await CallMcpAsync(
                """
                {"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"get_step_output","arguments":{"id":"alias","stepId":"folder:build","limit":2}}}
                """
            );
            var buildEntries = buildOutput.RootElement.GetProperty("entries");
            Assert.Equal(2, buildEntries.GetArrayLength());
            Assert.Equal("build complete", buildEntries[0].GetProperty("text").GetString());
            var buildStep = Assert.Single(runtime.Describe("alias")!.Steps!, static step => step.Id == "folder:build");
            var buildElapsed = Assert.IsType<DateTimeOffset>(buildStep.FinishedAt) -
                               Assert.IsType<DateTimeOffset>(buildStep.StartedAt);
            Assert.Equal(
                $"Elapsed time: {buildElapsed.Minutes}:{buildElapsed.Seconds:00}",
                buildEntries[1].GetProperty("text").GetString()
            );
            using var tools = await CallMcpAsync("""{"jsonrpc":"2.0","id":12,"method":"tools/list"}""", listTools: true);
            var published = tools.RootElement.GetProperty("tools")
                .EnumerateArray()
                .ToDictionary(static tool => tool.GetProperty("name").GetString()!);
            foreach (var (name, parameter) in new[]
                     {
                         ("get_step_output", "lineRegex"), ("get_log_output", "lineRegex"), ("search_output", "pattern")
                     })
            {
                var schema = published[name].GetProperty("inputSchema").GetProperty("properties").GetProperty(parameter);
                Assert.Equal("string", schema.GetProperty("type").GetString());
                Assert.Equal(
                    "Uses standard .NET regex syntax with RegexOptions.NonBacktracking. Lookaround and backreferences are unsupported. Invalid or unsupported patterns return a tool error.",
                    schema.GetProperty("description").GetString()
                );
            }

            using var filtered = await CallMcpAsync(
                """
                {"jsonrpc":"2.0","id":13,"method":"tools/call","params":{"name":"get_step_output","arguments":{"id":"alias","stepId":"folder:build","lineRegex":"[ae]","limit":1}}}
                """
            );
            var filteredPage = filtered.RootElement;
            var filteredEntry = Assert.Single(filteredPage.GetProperty("entries").EnumerateArray());
            Assert.Equal(buildEntries[0].GetProperty("sequence").GetInt64(), filteredEntry.GetProperty("sequence").GetInt64());
            var cursor = filteredPage.GetProperty("nextAfterSequence").GetInt64();
            Assert.Equal(filteredEntry.GetProperty("sequence").GetInt64(), cursor);
            var endpoint = filteredPage.GetProperty("newestSequence").GetInt64();
            using var continued = await CallMcpAsync(
                FormattableString.Invariant(
                    $$"""{"jsonrpc":"2.0","id":14,"method":"tools/call","params":{"name":"get_step_output","arguments":{"id":"alias","stepId":"folder:build","lineRegex":"[ae]","afterSequence":{{cursor}},"throughSequence":{{endpoint}} } } }"""
                )
            );
            Assert.Equal(
                endpoint,
                Assert.Single(continued.RootElement.GetProperty("entries").EnumerateArray()).GetProperty("sequence").GetInt64()
            );
            Assert.Equal(JsonValueKind.Null, continued.RootElement.GetProperty("nextAfterSequence").ValueKind);

            using var search = await CallMcpAsync(
                """
                {"jsonrpc":"2.0","id":15,"method":"tools/call","params":{"name":"search_output","arguments":{"id":"alias","stepId":"folder:build","pattern":"complete\nElapsed"}}}
                """
            );
            Assert.True(search.RootElement.GetProperty("found").GetBoolean());
            Assert.True(search.RootElement.GetProperty("complete").GetBoolean());
            var match = Assert.Single(search.RootElement.GetProperty("matches").EnumerateArray());
            Assert.Equal(6, match.GetProperty("index").GetInt32());
            Assert.Equal("complete\nElapsed", match.GetProperty("excerpt").GetString());

            using var exists = await CallMcpAsync(
                """
                {"jsonrpc":"2.0","id":16,"method":"tools/call","params":{"name":"search_output","arguments":{"id":"alias","stepId":"folder:build","pattern":"complete","existsOnly":true}}}
                """
            );
            Assert.True(exists.RootElement.GetProperty("found").GetBoolean());
            Assert.True(exists.RootElement.GetProperty("complete").GetBoolean());
            Assert.Empty(exists.RootElement.GetProperty("matches").EnumerateArray());

            using var limited = await CallMcpAsync(
                """
                {"jsonrpc":"2.0","id":18,"method":"tools/call","params":{"name":"search_output","arguments":{"id":"alias","stepId":"folder:build","pattern":"[ae]","maxMatches":1}}}
                """
            );
            Assert.True(limited.RootElement.GetProperty("found").GetBoolean());
            Assert.False(limited.RootElement.GetProperty("complete").GetBoolean());
            Assert.Single(limited.RootElement.GetProperty("matches").EnumerateArray());

            using var unsupported = await CallMcpAsync(
                """
                {"jsonrpc":"2.0","id":17,"method":"tools/call","params":{"name":"get_step_output","arguments":{"id":"alias","stepId":"folder:build","lineRegex":"(?=build)"}}}
                """,
                expectedError: true
            );
            Assert.Equal("The regex pattern is unsupported in .NET non-backtracking mode.", unsupported.RootElement.GetString());

            using var cleared = await CallMcpAsync(
                """
                {"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"clear_step_output","arguments":{"id":"alias","stepId":"folder:build"}}}
                """
            );
            Assert.True(cleared.RootElement.GetProperty("cleared").GetBoolean());
            Assert.Empty(runtime.ReadOutput("alias", "folder:build")!.Entries);
            Assert.Equal(ready, Assert.Single(runtime.ReadOutput("app", "launch")!.Entries).Text);
            Assert.False(process.HasExited);

            using var stopped = await client.PostAsync($"{targetPath}/stop", null);
            Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);
            Assert.True(process.HasExited);
            Assert.Equal(ProcessState.Stopped, runtime.Get("alias")?.State);

            using var pending = await client.PostAsync($"{aliasPath}/start?wait=0", null);
            Assert.Equal(HttpStatusCode.Accepted, pending.StatusCode);
            Assert.Equal(aliasPath, pending.Headers.Location?.OriginalString);
            using var matched = await CallMcpAsync(
                """
                {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"wait_for_managed_app_status","arguments":{"id":"alias","statuses":["Running"],"afterTransition":0,"timeoutSeconds":0}}}
                """
            );
            Assert.Equal("Matched", matched.RootElement.GetProperty("outcome").GetString());
            Assert.Equal("alias", matched.RootElement.GetProperty("snapshot").GetProperty("id").GetString());

            using var mcpStop = await CallMcpAsync(
                """
                {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"stop_managed_app","arguments":{"id":"alias","wait":2147483647}}}
                """
            );
            Assert.False(mcpStop.RootElement.GetProperty("pending").GetBoolean());
            Assert.Equal("Stopped", mcpStop.RootElement.GetProperty("snapshot").GetProperty("state").GetString());

            using var children = await CallMcpAsync(
                """
                {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"get_managed_app_group_children","arguments":{"groupId":"folder"}}}
                """
            );
            Assert.Equal(
                "child",
                Assert.Single(children.RootElement.GetProperty("groups").EnumerateArray()).GetProperty("id").GetString()
            );
            Assert.Equal(
                "alias",
                Assert.Single(children.RootElement.GetProperty("applications").EnumerateArray()).GetProperty("id").GetString()
            );

            using var parent = await CallMcpAsync(
                """
                {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"get_managed_app_item_parent","arguments":{"itemKind":"link","itemId":"alias"}}}
                """
            );
            Assert.Equal("folder", parent.RootElement.GetProperty("parent").GetProperty("id").GetString());

            var buildPath = Path.Combine(directory.FullName, "build.txt");
            var previousBuildCount = (await File.ReadAllLinesAsync(buildPath)).Length;
            using var groupStart = await CallMcpAsync(
                """
                {"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"start_managed_app_group","arguments":{"groupId":"folder","wait":15}}}
                """
            );
            Assert.False(groupStart.RootElement.GetProperty("pending").GetBoolean());
            Assert.Equal(
                new[] { "app", "alias" },
                groupStart.RootElement.GetProperty("members")
                    .EnumerateArray()
                    .Select(static member => member.GetProperty("id").GetString())
            );
            Assert.Equal(previousBuildCount + 1, (await File.ReadAllLinesAsync(buildPath)).Length);
            Assert.Equal(ProcessState.Running, runtime.Get("alias")?.State);

            using var groupList = await CallMcpAsync(
                """
                {"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"list_managed_app_groups","arguments":{}}}
                """
            );
            var listedGroups = groupList.RootElement.EnumerateArray().ToArray();
            Assert.Equal(new[] { "folder", "child" }, listedGroups.Select(static group => group.GetProperty("id").GetString()));
            Assert.Equal(2, listedGroups[0].GetProperty("lifecycleTotals").GetProperty("Running").GetInt32());
            Assert.Equal(2, listedGroups[0].GetProperty("counters").GetProperty("running").GetInt32());
            Assert.Equal(1, listedGroups[1].GetProperty("counters").GetProperty("rows").GetInt32());

            using var groupStop = await CallMcpAsync(
                """
                {"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"stop_managed_app_group","arguments":{"groupId":"folder","wait":2147483647}}}
                """
            );
            Assert.False(groupStop.RootElement.GetProperty("pending").GetBoolean());
            Assert.Equal(ProcessState.Stopped, runtime.Get("alias")?.State);

            var applications = new ManagedApplications(session.Catalog, runtime);
            var revisions = new List<string[]>();
            applications.CatalogChanged += () => revisions.Add(applications.List().Select(static row => row.Name).ToArray());
            await session.Catalog.CommitAsync(catalog => CatalogEdits.SaveEntry(
                    catalog,
                    applications.Get("app")!.Target with { Name = "Renamed application" },
                    "app"
                )
            );
            Assert.Equal(new[] { "Renamed application", "Renamed application" }, Assert.Single(revisions));
            using var listing = await CallMcpAsync(
                """
                {"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"list_managed_apps","arguments":{}}}
                """
            );
            var rows = listing.RootElement.EnumerateArray().ToArray();
            Assert.Equal(new[] { "app", "alias" }, rows.Select(static row => row.GetProperty("id").GetString()));
            Assert.Equal(Assert.Single(revisions), rows.Select(static row => row.GetProperty("name").GetString()));

            var renamed = applications.Get("app")!.Target;
            var missingExecutable = Path.Combine(directory.FullName, "missing.exe");
            await session.Catalog.CommitAsync(catalog => CatalogEdits.SaveEntry(
                    catalog,
                    renamed with { LaunchStep = launch with { Executable = missingExecutable } },
                    renamed.Id
                )
            );
            using var failedRestart = await client.PostAsync($"{aliasPath}/restart", null);
            Assert.Equal(HttpStatusCode.Conflict, failedRestart.StatusCode);
            using var failureBody = JsonDocument.Parse(await failedRestart.Content.ReadAsStringAsync());
            var failedSnapshot = failureBody.RootElement.GetProperty("snapshot");
            Assert.Equal("alias", failedSnapshot.GetProperty("id").GetString());
            Assert.Equal("Failed", failedSnapshot.GetProperty("state").GetString());
            var failureDetail = failureBody.RootElement.GetProperty("failure").GetString();
            Assert.False(string.IsNullOrWhiteSpace(failureDetail));
            Assert.Equal(failureDetail, failedSnapshot.GetProperty("failure").GetString());
            await session.Catalog.CommitAsync(catalog => CatalogEdits.SaveEntry(catalog, renamed, renamed.Id));

            using var observationDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var runtimeChanged = applications.WaitForRuntimeChangeAsync(observationDeadline.Token);
            Assert.False(runtimeChanged.IsCompleted);
            using var finalStart = await client.PostAsync($"{aliasPath}/start", null);
            finalStart.EnsureSuccessStatusCode();
            await runtimeChanged;
            Assert.Equal(ProcessState.Running, applications.ReadRuntime("app")?.State);
            Assert.Equal(ProcessState.Running, applications.ReadRuntime("alias")?.State);
            var finalLine = Assert.Single(runtime.ReadOutput("alias", "launch")!.Entries).Text;
            var finalPid = int.Parse(finalLine.AsSpan("ready:".Length), System.Globalization.CultureInfo.InvariantCulture);
            using var finalProcess = System.Diagnostics.Process.GetProcessById(finalPid);

            using var acknowledgment = await CallMcpAsync(
                """
                {"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"shutdown","arguments":{}}}
                """
            );
            Assert.True(acknowledgment.RootElement.GetProperty("accepted").GetBoolean());
            await shutdownRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(finalProcess.HasExited);
            const string unknownTool = "synthetic-secret-tool-name";
            using var rejected = await CallMcpAsync(
                """
                {"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"synthetic-secret-tool-name","arguments":{}}}
                """,
                expectedError: true
            );
            Assert.Equal(JsonValueKind.String, rejected.RootElement.ValueKind);

            using var unexpected = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = new StringContent(
                    """
                    {"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"start_managed_app","arguments":{"id":"app"}}}
                    """,
                    System.Text.Encoding.UTF8,
                    "application/json"
                )
            };
            unexpected.Headers.Accept.ParseAdd("application/json, text/event-stream");
            using var unexpectedResponse = await client.SendAsync(unexpected);
            Assert.Equal(HttpStatusCode.OK, unexpectedResponse.StatusCode);
            logging.Apply(null);
            var logFile = Assert.Single(Directory.GetFiles(logging.DirectoryPath));
            var logLines = await File.ReadAllLinesAsync(logFile);
            Assert.Contains(
                logLines,
                static line => System.Text.RegularExpressions.Regex.IsMatch(
                    line,
                    @"\[INF\] ProcessYard\.Core\.Runtime\.RuntimeManager Managed process launched for app with state AwaitingStartupKeyword, PID [0-9]+, after [0-9.,]+ ms$"
                )
            );
            Assert.Contains(
                logLines,
                static line => System.Text.RegularExpressions.Regex.IsMatch(
                    line,
                    @"\[INF\] ProcessYard\.Core\.Runtime\.RuntimeManager Process readiness confirmed for app, PID [0-9]+, after [0-9.,]+ ms$"
                )
            );
            Assert.Contains(
                logLines,
                static line => System.Text.RegularExpressions.Regex.IsMatch(
                    line,
                    @"\[WRN\] ProcessYard\.Automation\.AutomationHost Automation request completed with status 401 in [0-9.,]+ ms$"
                )
            );
            Assert.Contains(
                logLines,
                static line => System.Text.RegularExpressions.Regex.IsMatch(
                    line,
                    @"\[INF\] ProcessYard\.Core\.Runtime\.RuntimeManager Execution stopped for app, PID [0-9]+, after [0-9.,]+ ms$"
                )
            );
            Assert.Single(
                logLines,
                static line => System.Text.RegularExpressions.Regex.IsMatch(
                    line,
                    @"\[WRN\] ProcessYard\.Automation\.AutomationHost MCP tool unknown completed with success false in [0-9.,]+ ms$"
                )
            );
            Assert.Single(
                logLines,
                static line => System.Text.RegularExpressions.Regex.IsMatch(
                    line,
                    @"\[INF\] ProcessYard\.Automation\.AutomationHost MCP tool shutdown completed with success true in [0-9.,]+ ms$"
                )
            );
            Assert.Single(
                logLines,
                static line => System.Text.RegularExpressions.Regex.IsMatch(
                    line,
                    @"\[ERR\] ProcessYard\.Automation\.AutomationHost MCP tool start_managed_app failed unexpectedly \(ObjectDisposedException, -?[0-9]+\)$"
                )
            );
            Assert.DoesNotContain(logLines, static line => line.Contains("Automation request failed", StringComparison.Ordinal));
            Assert.Single(
                logLines,
                line => line.EndsWith(
                    $"Managed target app, PID {finalPid}, changed from \"AwaitingStartupKeyword\" to \"Running\"",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(
                logLines,
                line => line.Contains(settings.Token!, StringComparison.Ordinal) ||
                        line.Contains(syntheticHeader, StringComparison.Ordinal) ||
                        line.Contains(unknownTool, StringComparison.Ordinal) ||
                        line.Contains(preparation.Script, StringComparison.Ordinal) ||
                        line.Contains(finalLine, StringComparison.Ordinal)
            );

            void RequestShutdown()
            {
                try
                {
                    runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    shutdownRequested.TrySetResult();
                }
                catch (Exception exception)
                {
                    shutdownRequested.TrySetException(exception);
                }
            }

            async Task<JsonDocument> CallMcpAsync(string body, bool expectedError = false, bool listTools = false)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
                {
                    Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
                };
                request.Headers.Accept.ParseAdd("application/json, text/event-stream");
                using var response = await client.SendAsync(request);
                response.EnsureSuccessStatusCode();
                var text = await response.Content.ReadAsStringAsync();
                if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                {
                    text = text.Split('\n').Single(static line => line.StartsWith("data:", StringComparison.Ordinal))[5..];
                }

                using var envelope = JsonDocument.Parse(text);
                var result = envelope.RootElement.GetProperty("result");
                if (listTools)
                {
                    return JsonDocument.Parse(result.GetRawText());
                }

                var content = result.GetProperty("content")[0].GetProperty("text").GetString()!;
                if (expectedError)
                {
                    Assert.True(result.GetProperty("isError").GetBoolean());
                    return JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetRawText());
                }

                return JsonDocument.Parse(content);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}