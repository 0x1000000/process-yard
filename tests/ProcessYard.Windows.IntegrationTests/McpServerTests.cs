using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ProcessYard.App.Hosting;
using ProcessYard.Core;
using ProcessYard.Core.Preferences;
using ProcessYard.Core.Runtime;
using ProcessYard.Windows;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class McpServerTests
{
    [Fact]
    public async Task UsesConfiguredCredentialOnStartupAndRestart()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardMcp");
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var settings = new ManagerSettings(Binding: $"http://127.0.0.1:{port}", Token: ManagerSettingsStore.GenerateToken());
            await ManagerSettingsStore.SaveAsync(ManagerSession.SettingsPath(directory.FullName), settings);
            await using var session = await ManagerSession.OpenAsync(directory.FullName, new WindowsProcessRunner());
            await using var server = new McpServer(session, static () => { }, NullLoggerFactory.Instance);
            await server.StartAutomaticallyAsync();
            Assert.Equal(McpListenerState.Listening, server.Status.State);
            using var client = new HttpClient { BaseAddress = new(settings.Binding) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "unconfigured-synthetic-token");
            using var denied = await client.GetAsync("/openapi/v1.json");
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);
            using var allowed = await client.GetAsync("/openapi/v1.json");
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
            Assert.True(server.HasPendingListenerSettings(settings with { Token = "updated-synthetic-configured-token" }));

            using var nextListener = new TcpListener(IPAddress.Loopback, 0);
            nextListener.Start();
            var nextEndpoint = (IPEndPoint)nextListener.LocalEndpoint;
            var updated = settings with { Binding = $"http://127.0.0.1:{nextEndpoint.Port}" };
            nextListener.Stop();
            Assert.True(server.HasPendingListenerSettings(updated));
            Assert.Equal(port, server.Status.Endpoint?.Port);

            await server.StopAsync();
            Assert.Equal(McpListenerState.Disabled, server.Status.State);
            listener.Start();
            listener.Stop();
            await server.StartAsync(updated);
            Assert.Equal(McpListenerState.Listening, server.Status.State);
            Assert.Equal(nextEndpoint, server.Status.Endpoint);
            Assert.False(server.HasPendingListenerSettings(updated));
            using var restartedClient = new HttpClient { BaseAddress = new(updated.Binding) };
            restartedClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);
            using var restarted = await restartedClient.GetAsync("/openapi/v1.json");
            Assert.Equal(HttpStatusCode.OK, restarted.StatusCode);
            Assert.Equal(settings, await ManagerSettingsStore.OpenAsync(ManagerSession.SettingsPath(directory.FullName)));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("too-short")]
    public async Task MissingOrInvalidCredentialLeavesMcpStopped(string? token)
    {
        var profile = Directory.CreateTempSubdirectory("ProcessYardMcpToken");
        try
        {
            var path = ManagerSession.SettingsPath(profile.FullName);
            var contents = token is null ? "{}" : $$"""{"token":"{{token}}"}""";
            await File.WriteAllTextAsync(path, contents);
            using var logging = new DesktopLogging(profile.FullName);
            logging.Apply(new(Enabled: true, MinimumLevel: LogLevel.Error));
            await using var session = await ManagerSession.OpenAsync(profile.FullName, new WindowsProcessRunner());
            await using var server = new McpServer(session, static () => { }, logging.Factory);

            await server.StartAutomaticallyAsync();

            Assert.Equal(McpListenerState.InvalidToken, server.Status.State);
            Assert.Equal(contents, await File.ReadAllTextAsync(path));
            logging.Apply(null);
            var message = Assert.Single(File.ReadAllLines(Assert.Single(Directory.GetFiles(logging.DirectoryPath))));
            Assert.EndsWith("MCP could not start because the configured bearer token is missing or invalid", message);
        }
        finally
        {
            profile.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UnavailableMcpPortIsLoggedAsAnError()
    {
        var profile = Directory.CreateTempSubdirectory("ProcessYardMcpPort");
        try
        {
            using var occupied = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
            occupied.Start();
            var port = ((IPEndPoint)occupied.LocalEndpoint).Port;
            var settings = new ManagerSettings(Binding: $"http://127.0.0.1:{port}", Token: ManagerSettingsStore.GenerateToken());
            await ManagerSettingsStore.SaveAsync(ManagerSession.SettingsPath(profile.FullName), settings);
            using var logging = new DesktopLogging(profile.FullName);
            logging.Apply(new(Enabled: true, MinimumLevel: LogLevel.Error));
            await using var session = await ManagerSession.OpenAsync(profile.FullName, new WindowsProcessRunner());
            await using var server = new McpServer(session, static () => { }, logging.Factory);

            await server.StartAutomaticallyAsync();

            Assert.Equal(McpListenerState.PortError, server.Status.State);
            logging.Apply(null);
            var message = Assert.Single(File.ReadAllLines(Assert.Single(Directory.GetFiles(logging.DirectoryPath))));
            Assert.Matches(
                $@"\[ERR\] ProcessYard\.App\.Hosting\.McpServer MCP could not listen on TCP port {port} \(-?\d+\)$",
                message
            );
        }
        finally
        {
            profile.Delete(recursive: true);
        }
    }
}
