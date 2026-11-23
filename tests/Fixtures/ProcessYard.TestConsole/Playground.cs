using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ProcessYard.TestConsole;

internal static class Playground
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(25);

    public static async Task BackendAsync(string directory)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = $"http://{listener.LocalEndpoint}";
        using var client = new HttpClient();
        var serving = ServeAsync(listener, directory);
        using var health = await client.GetAsync($"{endpoint}/health");
        health.EnsureSuccessStatusCode();
        var addressFile = Path.Combine(directory, "backend-address");
        var pendingAddress = addressFile + ".tmp";
        await File.WriteAllTextAsync(pendingAddress, endpoint);
        File.Move(pendingAddress, addressFile, overwrite: true);
        while (!File.Exists(Path.Combine(directory, "release-readiness")))
        {
            await Task.Delay(PollInterval);
        }

        Console.WriteLine("READY");
        await serving;
    }

    public static async Task WatchAsync(string inputPath)
    {
        string? previous = null;
        Console.WriteLine($"pid:{Environment.ProcessId}");
        while (true)
        {
            if (File.Exists(inputPath))
            {
                await using var stream = new FileStream(
                    inputPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete
                );
                using var reader = new StreamReader(stream);
                var input = await reader.ReadToEndAsync();
                if (input != previous)
                {
                    previous = input;
                    Console.WriteLine("BUILD START");
                    Console.WriteLine(input.StartsWith("valid:", StringComparison.Ordinal) ? "BUILD SUCCESS" : "BUILD FAILURE");
                }
            }

            await Task.Delay(PollInterval);
        }
    }

    private static async Task ServeAsync(TcpListener listener, string directory)
    {
        var logNumber = 0;
        var recordNumber = 0;
        while (true)
        {
            using var connection = await listener.AcceptTcpClientAsync();
            await using var stream = connection.GetStream();
            using var reader = new StreamReader(stream);
            var request = await reader.ReadLineAsync();
            while (await reader.ReadLineAsync() is { Length: > 0 })
            {
            }

            if (request is "GET /rotate HTTP/1.1")
            {
                logNumber++;
            }

            var status = request switch
            {
                "GET /health HTTP/1.1" or "GET /record HTTP/1.1" or "GET /rotate HTTP/1.1" => "200 OK",
                _ => "404 Not Found"
            };
            if (request is "GET /record HTTP/1.1" or "GET /rotate HTTP/1.1")
            {
                await File.AppendAllTextAsync(
                    Path.Combine(directory, $"requests-{logNumber:D4}.log"),
                    $"synthetic request {++recordNumber}{Environment.NewLine}"
                );
            }

            await stream.WriteAsync(
                Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")
            );
        }
    }
}