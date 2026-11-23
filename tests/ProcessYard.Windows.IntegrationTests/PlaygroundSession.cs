using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using ProcessYard.Automation;
using ProcessYard.Core;
using ProcessYard.Core.Automation;
using ProcessYard.Core.Runtime;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

internal sealed class PlaygroundSession : IAsyncDisposable
{
    public static async Task<PlaygroundSession> OpenAsync()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardPlayground");
        var path = directory.FullName;
        RuntimeManager? runtime = null;
        try
        {
            var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
            var store = await CatalogStore.OpenAsync(Path.Combine(path, "managed-apps.json"));

            Preparation Prepare(string id, string output, string gate) => new(
                id,
                id,
                $"& '{executable.Replace("'", "''", StringComparison.Ordinal)}' playground-prepare '{output}' '{gate}'; exit $LASTEXITCODE",
                WorkingDirectory: path
            );

            var preparation = Prepare("prepare", "local-preparation", "fail-preparation");
            var shared = Prepare("shared", "shared-preparation", "fail-shared");
            await store.CommitAsync(_ => new Catalog(
                    [
                        new("parent", "Parent", null, [shared]), new("nested", "Nested", new("parent"), []),
                        new("links", "Links", null, [])
                    ],
                    [
                        new(
                            "backend",
                            "Backend",
                            null,
                            new("nested"),
                            [],
                            LaunchStep: new(
                                "launch",
                                "Serve",
                                executable,
                                ["playground-backend", path],
                                path,
                                Monitoring: MonitoringMode.StartupReadiness,
                                StartupKeyword: new("READY"),
                                StartupTimeoutSeconds: 1
                            ),
                            WatchLog: true,
                            LogWatch: new("requests", path, "requests-*.log", PollingSeconds: 0)
                        ),
                        new(
                            "watcher",
                            "Watcher",
                            null,
                            new("parent"),
                            [],
                            LaunchStep: new(
                                "launch",
                                "Build",
                                executable,
                                ["playground-watcher", Path.Combine(path, "build-input")],
                                path,
                                Monitoring: MonitoringMode.ContinuousProcessing,
                                Processing: new("BUILD START"),
                                Success: new("BUILD SUCCESS"),
                                Error: new("BUILD FAILURE")
                            )
                        ),
                        new(
                            "prepare",
                            "Preparation",
                            null,
                            null,
                            [preparation],
                            RunApplication: false
                        ),
                        new("backend-link", null, "backend", new("links"), [])
                    ]
                )
            );

            using var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            var port = ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
            var settings = new ManagerSettings(
                Binding: $"http://127.0.0.1:{port}",
                Token: Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            );
            runtime = new RuntimeManager(store, new WindowsProcessRunner(executable), settings);
            var shutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var diagnostics = new McpInteractionLog();
            var host = await AutomationHost.StartAsync(store, settings, runtime, RequestShutdown, diagnostics);
            var client = new HttpClient { BaseAddress = new Uri(settings.Binding), Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);
            var playground = new PlaygroundSession(
                directory,
                store,
                runtime,
                host,
                client,
                shutdown.Task,
                diagnostics
            );
            try
            {
                await playground.InitializeAsync();
                return playground;
            }
            catch
            {
                client.Dispose();
                await host.DisposeAsync();
                throw;
            }

            void RequestShutdown()
            {
                try
                {
                    runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    shutdown.TrySetResult();
                }
                catch (Exception exception)
                {
                    shutdown.TrySetException(exception);
                }
            }
        }
        catch
        {
            if (runtime is not null)
            {
                await runtime.DisposeAsync();
            }

            directory.Delete(recursive: true);
            throw;
        }
    }

    private readonly DirectoryInfo _directory;
    private readonly RuntimeManager _runtime;
    private readonly WebApplication _host;
    private readonly HttpClient _client;
    private int _requestId;

    private PlaygroundSession(
        DirectoryInfo directory,
        CatalogStore store,
        RuntimeManager runtime,
        WebApplication host,
        HttpClient client,
        Task shutdown,
        McpInteractionLog diagnostics)
    {
        (this._directory, this.Store, this._runtime, this._host, this._client, this.Shutdown, this.Diagnostics)
            = (directory, store, runtime, host, client, shutdown, diagnostics);
    }

    public CatalogStore Store { get; }

    public Task Shutdown { get; }

    public McpInteractionLog Diagnostics { get; }

    public string PathTo(string name) => Path.Combine(this._directory.FullName, name);

    public Task<JsonNode> DiscoverAsync() => this.RequestAsync("tools/list", null);

    private async Task InitializeAsync()
    {
        var result = await this.RequestAsync(
            "initialize",
            JsonNode.Parse(
                """
                {"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"ProcessYard integration tests","version":"1"}}
                """
            )
        );
        this._client.DefaultRequestHeaders.Add("MCP-Protocol-Version", result["protocolVersion"]!.GetValue<string>());
        using var notification = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
                Encoding.UTF8,
                "application/json"
            )
        };
        notification.Headers.Accept.ParseAdd("application/json, text/event-stream");
        using var response = await this._client.SendAsync(notification);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    public async Task<JsonNode> CallAsync(string name, string arguments = "{}", bool error = false)
    {
        var result = await this.RequestAsync(
            "tools/call",
            new JsonObject { ["name"] = name, ["arguments"] = JsonNode.Parse(arguments) }
        );
        Assert.Equal(error, result["isError"]?.GetValue<bool>() == true);
        var content = result["content"]![0]!["text"]!.GetValue<string>();
        return error ? JsonValue.Create(content) : JsonNode.Parse(content)!;
    }

    public async ValueTask DisposeAsync()
    {
        this._client.Dispose();
        try
        {
            await this._host.StopAsync();
            await this._host.DisposeAsync();
        }
        finally
        {
            await this._runtime.DisposeAsync();
            this._directory.Delete(recursive: true);
        }
    }

    private async Task<JsonNode> RequestAsync(string method, JsonNode? parameters)
    {
        var payload = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = ++this._requestId, ["method"] = method };
        if (parameters is not null)
        {
            payload["params"] = parameters;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        using var response = await this._client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        if (method == "initialize" && response.Headers.TryGetValues("Mcp-Session-Id", out var sessionIds))
        {
            this._client.DefaultRequestHeaders.Add("Mcp-Session-Id", sessionIds.Single());
        }

        var body = await response.Content.ReadAsStringAsync();
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            body = body.Split('\n').Single(static line => line.StartsWith("data:", StringComparison.Ordinal))[5..].Trim();
        }

        return JsonNode.Parse(body)!["result"]!;
    }
}