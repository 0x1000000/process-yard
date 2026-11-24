using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ProcessYard.Core;
using ProcessYard.Automation;
using ProcessYard.Core.Runtime;
using Xunit;

namespace ProcessYard.Automation.Tests;

public sealed class AutomationTests
{
    [Fact]
    public async Task AddGroupFileToolCanPromoteTemporaryRegistration()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardAutomationGroupFile");
        try
        {
            var primary = Path.Combine(directory.FullName, "managed-apps.json");
            var source = Path.Combine(directory.FullName, "project.json");
            await File.WriteAllTextAsync(
                source,
                """
                {"namespace":"project","groups":[{"id":"root","name":"Project"}],"applications":[
                  {"id":"app","name":"App","groupBehavior":{"groupId":"root"},"runApplication":false,
                   "preparationSteps":[{"id":"prep","name":"Prep","script":"exit 0"}]}]}
                """
            );
            var store = await CatalogStore.OpenAsync(primary);
            var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            var port = ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
            var secret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            var binding = $"http://127.0.0.1:{port}";
            await using var runtime = new RuntimeManager(store, new CompletedRunner(), new());
            await using var host = await AutomationHost.StartAsync(store, new(Binding: binding, Token: secret), runtime);
            using var client = new HttpClient { BaseAddress = new Uri(binding) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");

            await AddAsync("temporary");
            var temporary = Assert.Single(store.GroupFiles);
            Assert.False(temporary.Permanent);
            Assert.Empty((await CatalogStore.OpenAsync(primary)).GroupFiles);
            await AddAsync("permanent");
            Assert.Equal(temporary.RegistrationId, Assert.Single(store.GroupFiles).RegistrationId);
            var reopened = await CatalogStore.OpenAsync(primary);
            Assert.True(Assert.Single(reopened.GroupFiles).Permanent);
            Assert.Equal("project:root", Assert.Single(reopened.Current.Groups).Id);

            var bare = await CallAsync("get_definition", """{"kind":"group","id":"root"}""");
            using (var result = JsonDocument.Parse(bare.Text))
            {
                Assert.False(bare.Error);
                Assert.Equal("project:root", result.RootElement.GetProperty("definition").GetProperty("id").GetString());
            }

            var other = Path.Combine(directory.FullName, "other.json");
            await File.WriteAllTextAsync(
                other,
                """
                {"namespace":"other","groups":[{"id":"root","name":"Other"}],"applications":[
                  {"id":"app","name":"App","groupBehavior":{"groupId":"root"},"runApplication":false,
                   "preparationSteps":[{"id":"prep","name":"Prep","script":"exit 0"}]}]}
                """
            );
            await store.AddGroupFileAsync(other, permanent: false);
            var ambiguous = await CallAsync("update_definition", """{"kind":"group","id":"root","patch":{"name":"Changed"}}""");
            Assert.True(ambiguous.Error);
            Assert.Equal("ID 'root' is ambiguous. Use one of these IDs: project:root, other:root.", ambiguous.Text);
            Assert.Equal(["Project", "Other"], store.Current.Groups.Select(static group => group.Name));
            Assert.False((await CallAsync("get_definition", """{"kind":"group","id":"project:root"}""")).Error);
            var ambiguousStart = await CallAsync("start_managed_app", """{"id":"app"}""");
            Assert.True(ambiguousStart.Error);
            Assert.Equal("ID 'app' is ambiguous. Use one of these IDs: project:app, other:app.", ambiguousStart.Text);
            Assert.Equal(0, runtime.Get("project:app")?.TransitionSequence);
            Assert.Equal(0, runtime.Get("other:app")?.TransitionSequence);

            async Task AddAsync(string mode)
            {
                var result = await CallAsync(
                    "add_group_file",
                    $$"""{"path":"{{JsonEncodedText.Encode(source)}}","mode":"{{JsonEncodedText.Encode(mode)}}"}"""
                );
                Assert.False(result.Error);
                Assert.Equal("""{"accepted":true}""", result.Text);
            }

            async Task<(bool Error, string Text)> CallAsync(string toolName, string arguments)
            {
                var body = $$$"""
                              {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"{{{toolName}}}","arguments":{{{arguments}}} } }
                              """;
                using var request = new StringContent(body, Encoding.UTF8, "application/json");
                using var response = await client.PostAsync("/mcp", request);
                response.EnsureSuccessStatusCode();
                var payload = await response.Content.ReadAsStringAsync();
                if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                {
                    payload = payload.Split('\n').Single(line => line.StartsWith("data:", StringComparison.Ordinal))[5..].Trim();
                }

                using var result = JsonDocument.Parse(payload);
                var tool = result.RootElement.GetProperty("result");
                return (tool.TryGetProperty("isError", out var isError) && isError.GetBoolean(),
                    tool.GetProperty("content")[0].GetProperty("text").GetString()!);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class CompletedRunner : IProcessRunner
    {
        public Task<int?> PrepareAsync(Preparation step, Action<OutputStream, string> output, CancellationToken cancellationToken)
            => Task.FromResult<int?>(0);

        public Task<int> LaunchAsync(
            Launch launch,
            Action started,
            Action<OutputStream, string> output,
            CancellationToken cancellationToken)
        {
            started();
            return Task.FromResult(0);
        }
    }

    [Fact]
    public async Task HttpAndMcpRequireBearerAndExposeCatalogReads()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardAutomation");
        try
        {
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "managed-apps.json"));
            await store.CommitAsync(_ => new(
                    [],
                    [
                        new(
                            "script",
                            "Script",
                            null,
                            null,
                            [new("build", "Build", "exit 0")],
                            RunApplication: false
                        )
                    ]
                )
            );
            var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            var port = ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();

            var secret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            var binding = $"http://127.0.0.1:{port}";
            var interactions = new McpInteractionLog(maximumEntries: 2);
            await using var host = await AutomationHost.StartAsync(
                store,
                new(Binding: binding, Token: secret),
                interactionLog: interactions
            );
            using var client = new HttpClient { BaseAddress = new Uri(binding) };
            using var deniedHttp = await client.GetAsync("/api/v1/managed-apps");
            Assert.Equal(HttpStatusCode.Unauthorized, deniedHttp.StatusCode);
            using var authenticationError = JsonDocument.Parse(await deniedHttp.Content.ReadAsStringAsync());
            Assert.Equal("A valid bearer token is required.", authenticationError.RootElement.GetProperty("error").GetString());

            using var deniedMcp = await McpAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            Assert.Equal(HttpStatusCode.Unauthorized, deniedMcp.StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);

            using var allowedHttp = await client.GetAsync("/api/v1/managed-apps/script");
            allowedHttp.EnsureSuccessStatusCode();
            using var entry = JsonDocument.Parse(await allowedHttp.Content.ReadAsStringAsync());
            Assert.Equal("script", entry.RootElement.GetProperty("id").GetString());
            Assert.False(entry.RootElement.TryGetProperty("preparationSteps", out _));
            using var unknown = await client.GetAsync("/api/v1/managed-apps/missing");
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            using var missingError = JsonDocument.Parse(await unknown.Content.ReadAsStringAsync());
            Assert.Equal("Application or link was not found.", missingError.RootElement.GetProperty("error").GetString());

            using var list = await McpAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            list.EnsureSuccessStatusCode();
            var tools = await list.Content.ReadAsStringAsync();
            Assert.Contains("list_managed_apps", tools);
            Assert.Contains("get_managed_app", tools);

            using var call = await McpAsync(
                """
                {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"get_managed_app","arguments":{"id":"script"}}}
                """
            );
            call.EnsureSuccessStatusCode();
            var response = await call.Content.ReadAsStringAsync();
            if (call.Content.Headers.ContentType?.MediaType == "text/event-stream")
            {
                response = response.Split('\n').Single(line => line.StartsWith("data:", StringComparison.Ordinal))[5..].Trim();
            }

            using var result = JsonDocument.Parse(response);
            var toolResult = result.RootElement.GetProperty("result");
            using var content = JsonDocument.Parse(toolResult.GetProperty("content")[0].GetProperty("text").GetString()!);
            Assert.Equal("script", content.RootElement.GetProperty("id").GetString());

            var recorded = interactions.Read();
            Assert.Collection(
                recorded,
                static discovery =>
                {
                    Assert.Equal("1", discovery.RequestId);
                    Assert.Equal("tools/list", discovery.Operation);
                    Assert.True(discovery.Succeeded);
                },
                static invocation =>
                {
                    Assert.Equal("2", invocation.RequestId);
                    Assert.Equal("get_managed_app", invocation.Tool);
                    Assert.Equal("""{"id":"script"}""", invocation.Arguments);
                    Assert.True(invocation.Succeeded);
                }
            );
            using var rejected = await McpAsync(
                $$$$"""
                    {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"get_managed_app","arguments":{"id":"{{{{secret}}}}"}}}
                    """
            );
            rejected.EnsureSuccessStatusCode();
            var retained = interactions.Read();
            Assert.Equal(new[] { "2", "3" }, retained.Select(static entry => entry.RequestId));
            var failed = retained[^1];
            Assert.False(failed.Succeeded);
            Assert.Equal("""{"id":"[redacted]"}""", failed.Arguments);
            interactions.Clear();
            Assert.Empty(interactions.Read());

            async Task<HttpResponseMessage> McpAsync(string body)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                request.Headers.Accept.ParseAdd("application/json, text/event-stream");
                return await client.SendAsync(request);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}