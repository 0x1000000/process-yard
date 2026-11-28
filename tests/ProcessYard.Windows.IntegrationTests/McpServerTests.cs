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
    public async Task ElevatedStartupUsesSessionCredentialAndCanRestart()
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
            await using var server = new McpServer(session, static () => { }, NullLoggerFactory.Instance, elevated: true);
            await server.StartAutomaticallyAsync();
            Assert.Equal(McpListenerState.Listening, server.Status.State);
            var sessionToken = Assert.IsType<string>(server.SessionToken);
            Assert.NotEqual(settings.Token, sessionToken);
            using var client = new HttpClient { BaseAddress = new(settings.Binding) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);
            using var denied = await client.GetAsync("/openapi/v1.json");
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken);
            using var allowed = await client.GetAsync("/openapi/v1.json");
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);

            using var nextListener = new TcpListener(IPAddress.Loopback, 0);
            nextListener.Start();
            var nextEndpoint = (IPEndPoint)nextListener.LocalEndpoint;
            var updated = settings with { Binding = $"http://127.0.0.1:{nextEndpoint.Port}" };
            nextListener.Stop();
            Assert.True(server.HasPendingListenerSettings(updated));
            Assert.Equal(port, server.Status.Endpoint?.Port);

            await server.StopAsync();
            Assert.Equal(McpListenerState.Disabled, server.Status.State);
            Assert.Null(server.SessionToken);
            listener.Start();
            listener.Stop();
            await server.StartAsync(updated);
            Assert.Equal(McpListenerState.Listening, server.Status.State);
            Assert.Equal(nextEndpoint, server.Status.Endpoint);
            Assert.False(server.HasPendingListenerSettings(updated));
            Assert.NotEqual(sessionToken, Assert.IsType<string>(server.SessionToken));
        }
        finally
        {
            directory.Delete(recursive: true);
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
            await using var server = new McpServer(session, static () => { }, logging.Factory, elevated: false);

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
