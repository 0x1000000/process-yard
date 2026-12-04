using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using ProcessYard.Automation;
using ProcessYard.Core;
using ProcessYard.Core.Runtime;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class OutputPagingTests
{
    [Fact]
    public async Task HttpPagesRealPowerShellOutputAndReportsOnlyActualEviction()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardOutputPaging");
        try
        {
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "catalog.json"));
            var script = new Entry(
                "script",
                "Script",
                null,
                null,
                [
                    new("long", "Long output", "1..50 | ForEach-Object { Write-Output ('line-{0}' -f $_) }"),
                    new("short", "Short output", "1..6 | ForEach-Object { Write-Output ('line-{0}' -f $_) }")
                ],
                RunApplication: false,
                WatchLog: true,
                LogWatch: new("watch", directory.FullName, "*.log")
            );
            var path = Path.Combine(directory.FullName, "fixture.log");
            await File.WriteAllLinesAsync(path, ["first", "second", "third"]);
            await store.CommitAsync(_ => new([], [script]));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var settings = new ManagerSettings(
                Binding: $"http://127.0.0.1:{port}",
                RetainedLines: 10,
                Token: Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            );
            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), settings);
            await using var host = await AutomationHost.StartAsync(store, settings, runtime);
            using var client = new HttpClient { BaseAddress = new(settings.Binding), Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);

            using var start = await client.PostAsync("/api/v1/managed-apps/script/start", null);
            Assert.Equal(HttpStatusCode.OK, start.StatusCode);
            var steps = runtime.Describe("script")!.Steps!.ToDictionary(static step => step.Id);
            var longOffset = runtime.ReadRetainedOutput("script", "long")!.Entries
                .Last(static line => line.Stream == OutputStream.Stdout)
                .Sequence - 50;
            var shortOffset = runtime.ReadRetainedOutput("script", "short")!.Entries
                .First(static line => line.Stream == OutputStream.Stdout)
                .Sequence - 1;
            await CheckPageAsync(
                "long/output?limit=3",
                [(49 + longOffset, "line-49"), (50 + longOffset, "line-50"), (51 + longOffset, Elapsed("long"))],
                oldest: 42 + longOffset,
                newest: 51 + longOffset,
                truncated: true
            );
            await CheckPageAsync(
                $"long/output?limit=3&after={42 + longOffset}",
                [(43 + longOffset, "line-43"), (44 + longOffset, "line-44"), (45 + longOffset, "line-45")],
                oldest: 42 + longOffset,
                newest: 51 + longOffset,
                truncated: true
            );
            await CheckPageAsync(
                "short/output?limit=3",
                [(5 + shortOffset, "line-5"), (6 + shortOffset, "line-6"), (7 + shortOffset, Elapsed("short"))],
                oldest: 1,
                newest: 7 + shortOffset,
                truncated: false
            );

            string Elapsed(string id)
            {
                var step = steps[id];
                var duration = RunElapsedTime.Between(
                    Assert.IsType<DateTimeOffset>(step.StartedAt),
                    Assert.IsType<DateTimeOffset>(step.FinishedAt)
                );
                return $"Elapsed time: {RunElapsedTime.Format(duration)}";
            }

            const string appPath = "/api/v1/managed-apps/script";
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (runtime.ReadLog("script")?.Status != "watching")
            {
                await Task.Delay(25, deadline.Token);
            }

            using var log = await ReadAsync($"{appPath}/log-output?maxLines=2");
            Assert.Equal("watching", log.RootElement.GetProperty("status").GetString());
            Assert.Equal(path, log.RootElement.GetProperty("path").GetString());
            Assert.Equal(
                new[] { "second", "third" },
                log.RootElement.GetProperty("lines").EnumerateArray().Select(static item => item.GetString())
            );
            Assert.Equal(3, log.RootElement.GetProperty("retainedCount").GetInt32());
            Assert.False(log.RootElement.GetProperty("truncated").GetBoolean());

            using var location = await ReadAsync($"{appPath}/log-file-path");
            Assert.Equal(path, location.RootElement.GetProperty("path").GetString());
            Assert.Equal(
                log.RootElement.GetProperty("revision").GetInt64(),
                location.RootElement.GetProperty("revision").GetInt64()
            );
            Assert.False(location.RootElement.TryGetProperty("lines", out _));
            using var invalid = await client.GetAsync($"{appPath}/log-output?maxLines=0", deadline.Token);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using var missing = await client.GetAsync("/api/v1/managed-apps/missing/log-file-path", deadline.Token);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

            await store.CommitAsync(
                catalog => CatalogEdits.SaveEntry(catalog, script with { WatchLog = false }, "script"),
                deadline.Token
            );
            using var disabled = await ReadAsync($"{appPath}/log-file-path");
            Assert.Equal("disabled", disabled.RootElement.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, disabled.RootElement.GetProperty("path").ValueKind);

            async Task<JsonDocument> ReadAsync(string route)
            {
                using var response = await client.GetAsync(route, deadline.Token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                return JsonDocument.Parse(await response.Content.ReadAsStringAsync(deadline.Token));
            }

            async Task CheckPageAsync(
                string route,
                (long Sequence, string Text)[] expected,
                long oldest,
                long newest,
                bool truncated)
            {
                using var response = await client.GetAsync($"/api/v1/managed-apps/script/steps/{route}");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var page = json.RootElement;
                Assert.Equal(truncated, page.GetProperty("truncated").GetBoolean());
                Assert.Equal(oldest, page.GetProperty("oldestSequence").GetInt64());
                Assert.Equal(newest, page.GetProperty("newestSequence").GetInt64());
                Assert.Equal(
                    expected,
                    page.GetProperty("entries")
                        .EnumerateArray()
                        .Select(static entry => (entry.GetProperty("sequence").GetInt64(), entry.GetProperty("text").GetString()!)
                        )
                );
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}