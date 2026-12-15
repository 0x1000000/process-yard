using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ProcessYard.Automation;
using ProcessYard.Core;
using ProcessYard.Core.Preferences;
using ProcessYard.Core.Runtime;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class InteractiveMcpTests
{
    private static readonly JsonSerializerOptions RequestJson = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    [Fact]
    public async Task SendsLinesAndWaitsForExactOutputOnTheSelectedLaunch()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardInteractiveMcp");
        try
        {
            var store = await CatalogStore.OpenAsync(ManagerSession.DefaultCatalogPath(directory.FullName));
            var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
            var launch = new Launch("launch", "Launch", fixture, ["relay"], Shutdown: ShutdownMode.CloseWindow);
            await store.CommitAsync(_ => new(
                    [],
                    [
                        new(
                            "relay",
                            "Relay",
                            null,
                            null,
                            [],
                            LaunchStep: launch with { EnableStandardInput = true }
                        ),
                        new(
                            "disabled",
                            "Disabled",
                            null,
                            null,
                            [],
                            LaunchStep: launch with { Arguments = ["hold", "ignore"] }
                        ),
                        new(
                            "blocked",
                            "Blocked",
                            null,
                            null,
                            [],
                            LaunchStep: launch with { Arguments = ["hold", "ignore"], EnableStandardInput = true }
                        )
                    ]
                )
            );
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var settings = new ManagerSettings(
                Binding: $"http://127.0.0.1:{port}",
                Token: Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
            );
            await ManagerSettingsStore.SaveAsync(ManagerSession.SettingsPath(directory.FullName), settings);
            await using var session = await ManagerSession.OpenAsync(directory.FullName, new WindowsProcessRunner());
            var log = new McpInteractionLog();
            await using var host = await AutomationHost.StartAsync(
                session.Catalog,
                session.Settings,
                session.Runtime,
                static () => { },
                interactionLog: log
            );
            using var client = new HttpClient { BaseAddress = new(settings.Binding), Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
            var requestId = 0;

            Assert.False((await CallAsync("send_app_input", new { id = "relay", text = "" })).GetBoolean());
            Assert.Equal("Unavailable", Outcome(await WaitAsync("ready", timeoutSeconds: 0)));
            await CallAsync("start_managed_app", new { id = "disabled", wait = 10 });
            Assert.False((await CallAsync("send_app_input", new { id = "disabled", text = "ignored" })).GetBoolean());

            await CallAsync("start_managed_app", new { id = "relay", wait = 10 });
            var ready = await WaitAsync("ready");
            Assert.Equal("Matched", Outcome(ready));
            var cursor = ready.GetProperty("match").GetProperty("sequence").GetInt64();
            Assert.Equal("TimedOut", Outcome(await WaitAsync("ready", timeoutSeconds: 0, afterSequence: cursor)));

            var pending = WaitAsync("secret-marker", afterSequence: cursor);
            Assert.True((await CallAsync("send_app_input", new { id = "relay", text = "echo secret-marker" })).GetBoolean());
            Assert.Equal("Matched", Outcome(await WaitAsync("echo secret-marker")));
            Assert.False(pending.IsCompleted);
            Assert.True((await CallAsync("send_app_input", new { id = "relay", text = "stderr:secret-marker" })).GetBoolean());
            var stderr = await pending;
            Assert.Equal("Stderr", stderr.GetProperty("match").GetProperty("stream").GetString());
            Assert.Equal(stderr.GetRawText(), (await WaitAsync("secret-marker", timeoutSeconds: 0)).GetRawText());
            Assert.Equal("TimedOut", Outcome(await WaitAsync("SECRET-MARKER", timeoutSeconds: 0)));
            Assert.True((await CallAsync("send_app_input", new { id = "relay", text = "" })).GetBoolean());
            Assert.Equal("Stdout", (await WaitAsync("")).GetProperty("match").GetProperty("stream").GetString());

            using var cancel = new CancellationTokenSource();
            var cancelled = session.Runtime.WaitForOutputAsync("relay", "missing", 0, TimeSpan.FromSeconds(10), cancel.Token);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

            var oldWait = session.Runtime.WaitForOutputAsync("relay", "ready", cursor, TimeSpan.FromSeconds(10), default);
            await CallAsync("restart_managed_app", new { id = "relay", wait = 10 });
            Assert.Equal(OutputWaitOutcome.ProcessExited, (await oldWait).Outcome);
            var final = WaitAsync("final-line");
            Assert.True((await CallAsync("send_app_input", new { id = "relay", text = "exit:final-line" })).GetBoolean());
            Assert.Equal("Matched", Outcome(await final));
            Assert.Equal("ProcessExited", Outcome(await WaitAsync("missing")));
            Assert.False((await CallAsync("send_app_input", new { id = "relay", text = "" })).GetBoolean());

            await CallAsync("start_managed_app", new { id = "blocked", wait = 10 });
            var blockedWrite = session.Runtime.SendAppInputAsync("blocked", new string('x', 256 * 1024), default);
            Assert.False(blockedWrite.IsCompleted);
            await CallAsync("restart_managed_app", new { id = "blocked", wait = 10 });
            Assert.False(await blockedWrite);

            Assert.All(
                log.Read().Where(static entry => entry.Tool == "send_app_input"),
                static entry => Assert.Null(entry.Arguments)
            );

            async Task<JsonElement> CallAsync(string name, object arguments)
            {
                using var response = await client.PostAsJsonAsync(
                    "/mcp",
                    new
                    {
                        jsonrpc = "2.0",
                        id = Interlocked.Increment(ref requestId),
                        method = "tools/call",
                        @params = new { name, arguments }
                    },
                    RequestJson
                );
                response.EnsureSuccessStatusCode();
                var body = await response.Content.ReadAsStringAsync();
                if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                {
                    body = body.Split('\n').Single(static line => line.StartsWith("data:", StringComparison.Ordinal))[5..];
                }

                using var envelope = JsonDocument.Parse(body);
                var result = envelope.RootElement.GetProperty("result");
                var content = result.GetProperty("content")[0].GetProperty("text").GetString()!;
                Assert.False(result.GetProperty("isError").GetBoolean(), content);
                using var payload = JsonDocument.Parse(content);
                return payload.RootElement.Clone();
            }

            Task<JsonElement> WaitAsync(string text, int timeoutSeconds = 10, long afterSequence = 0)
                => CallAsync("wait_for_output", new { id = "relay", text, timeoutSeconds, afterSequence });

            static string? Outcome(JsonElement result) => result.GetProperty("outcome").GetString();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}