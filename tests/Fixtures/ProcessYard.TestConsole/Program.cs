using System.Diagnostics;
using ProcessYard.Core;
using ProcessYard.TestConsole;
using ProcessYard.Windows;
using ConsoleBreak = ProcessYard.Windows.Processes.ConsoleBreak;

switch (args)
{
    case ["-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", _]:
        switch (Path.GetFileNameWithoutExtension(Environment.ProcessPath))
        {
            case "preview":
                Console.WriteLine("7.99.0-preview.1");
                return 0;
            case "stable":
                Console.Error.WriteLine("#< CLIXML");
                Console.WriteLine("7.6.1");
                return 0;
            default:
                await Task.Delay(Timeout.InfiniteTimeSpan);
                return 0;
        }
    case ["playground-backend", var backendDirectory]:
        await Playground.BackendAsync(backendDirectory);
        return 0;
    case ["playground-watcher", var inputPath]:
        await Playground.WatchAsync(inputPath);
        return 0;
    case ["playground-prepare", var preparationPath, var failureGate]:
        await File.AppendAllTextAsync(preparationPath, $"prepared{Environment.NewLine}");
        return File.Exists(failureGate) ? 1 : 0;
    case [ConsoleBreak.HelperSwitch, var processId]:
        return ConsoleBreak.RunHelper(processId);
    case ["hold-options", .. var options]:
        foreach (var value in options)
        {
            Console.WriteLine($"argument:{value}");
        }

        Console.WriteLine($"environment:{Environment.GetEnvironmentVariable("PROCESS_YARD_FIXTURE_VALUE")}");
        Console.WriteLine("READY");
        return Console.ReadLine() == "exit" ? 0 : 1;
    case ["echo", var code, .. var values]:
        foreach (var value in values)
        {
            Console.WriteLine($"argument:{value}");
        }

        Console.WriteLine($"directory:{Environment.CurrentDirectory}");
        Console.WriteLine($"environment:{Environment.GetEnvironmentVariable("PROCESS_YARD_FIXTURE_VALUE")}");
        Console.WriteLine("final stdout");
        Console.Error.WriteLine("final stderr");
        return int.Parse(code, System.Globalization.CultureInfo.InvariantCulture);
    case ["relay"]:
        Console.WriteLine("ready");
        while (Console.ReadLine() is { } line)
        {
            if (line == "exit")
            {
                return 0;
            }

            if (line.StartsWith("exit:", StringComparison.Ordinal))
            {
                Console.WriteLine(line["exit:".Length..]);
                return 0;
            }

            if (line.StartsWith("stderr:", StringComparison.Ordinal))
            {
                Console.Error.WriteLine(line["stderr:".Length..]);
            }
            else
            {
                Console.WriteLine(line);
            }
        }

        return 0;
    case ["build-cycles"]:
        Console.WriteLine($"pid:{Environment.ProcessId}");
        Console.WriteLine("SUCCESS");
        Console.WriteLine("ordinary diagnostic");
        Console.WriteLine("ERROR");
        Console.WriteLine("ERROR");
        Console.WriteLine("final SUCCESS");
        await Task.Delay(Timeout.InfiniteTimeSpan);
        return 0;
    case ["history-cycles", var count]:
        var cycles = int.Parse(count, System.Globalization.CultureInfo.InvariantCulture);
        for (var cycle = 0; cycle < cycles; cycle++)
        {
            Console.WriteLine("ERROR");
        }

        Console.WriteLine("SUCCESS");
        await Task.Delay(Timeout.InfiniteTimeSpan);
        return 0;
    case ["delayed-ready", var readyGate]:
        Console.WriteLine($"pid:{Environment.ProcessId}");
        while (!File.Exists(readyGate))
        {
            await Task.Delay(25);
        }

        Console.WriteLine("READY");
        await Task.Delay(Timeout.InfiniteTimeSpan);
        return 0;
    case ["hold-config"]:
        Console.WriteLine($"directory:{Environment.CurrentDirectory}");
        Console.WriteLine($"config:{Environment.GetEnvironmentVariable(CatalogStore.ConfigDirectoryVariable)}");
        Console.WriteLine($"ready:{Environment.ProcessId}");
        await Task.Delay(Timeout.InfiniteTimeSpan);
        return 0;
    case ["hold", var breakMode]:
        using (var release = new ManualResetEventSlim())
        {
            Console.CancelKeyPress += (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                Console.WriteLine($"signal:{eventArgs.SpecialKey}");
                if (breakMode == "exit")
                {
                    release.Set();
                }
            };
            Console.WriteLine($"ready:{Environment.ProcessId}");
            release.Wait();
        }

        return 0;
    case ["host-tree", var hostRelease]:
        return await new WindowsProcessRunner().LaunchAsync(
            new Launch("tree", "Tree", Environment.ProcessPath!, ["tree", hostRelease]),
            static (stream, line) =>
            {
                if (stream == OutputStream.Stdout)
                {
                    Console.WriteLine(line);
                }
            },
            CancellationToken.None
        );
    case ["tree", var releasePath, .. var treeOptions]:
        var childStart = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        childStart.ArgumentList.Add("wait-file");
        childStart.ArgumentList.Add(releasePath);
        using (var child = Process.Start(childStart)!)
        {
            Console.WriteLine($"child:{child.Id}");
            if (treeOptions is ["exit-parent"])
            {
                return 0;
            }

            child.WaitForExit();
            return child.ExitCode;
        }
    case ["wait-file", var path]:
        while (!File.Exists(path))
        {
            await Task.Delay(25);
        }

        return 0;
    default:
        Console.Error.WriteLine("Expected echo, relay, hold, tree, or wait-file.");
        return 2;
}
