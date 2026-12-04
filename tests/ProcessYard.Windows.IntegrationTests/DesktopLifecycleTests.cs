using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ProcessYard.App.Editors;
using ProcessYard.App.Hosting;
using ProcessYard.App.Output;
using ProcessYard.App.Settings;
using ProcessYard.Core;
using ProcessYard.Core.Preferences;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;
using Xunit;
using DesktopApp = ProcessYard.App.Workspace.DesktopApp;
using DesktopShell = ProcessYard.App.Workspace.DesktopShell;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class DesktopLifecycleTests
{
    [Fact]
    public async Task ClosingDashboardKeepsFixtureRunningAndExplicitExitStopsIt()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
            {
                try
                {
                    ExerciseDesktop();
                    completed.TrySetResult();
                }
                catch (Exception exception)
                {
                    completed.TrySetException(exception);
                }
            }
        ) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(55));
    }

    private static void ExerciseDesktop()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardDesktopTest");
        ManagerOwner? owner = null;
        Process? fixture = null;
        try
        {
            var settings = ManagerSession.SettingsPath(directory.FullName);
            ManagerSettingsStore.SaveAsync(settings, new(Token: "desktop-fixture-configured-token")).GetAwaiter().GetResult();
            var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
            var session = ManagerSession.OpenAsync(directory.FullName, new WindowsProcessRunner(executable))
                .GetAwaiter()
                .GetResult();
            owner = new ManagerOwner(
                session,
                new McpServer(session, static () => { }, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance)
            );
            var launch = new Launch(
                "launch",
                "Launch",
                executable,
                ["hold", "ignore"],
                Monitoring: MonitoringMode.StartupReadiness,
                StartupKeyword: new("ready:"),
                StartupTimeoutSeconds: 10
            );
            var originalLog = Path.Combine(directory.FullName, "original.log");
            File.WriteAllLines(originalLog, LogLines("original"));
            File.SetLastWriteTimeUtc(originalLog, DateTime.UtcNow.AddMinutes(-1));
            session.Catalog.CommitAsync(_ => new(
                        [],
                        [
                            new(
                                "fixture",
                                "Desktop fixture",
                                null,
                                null,
                                [new("prepare", "Prepare", "Write-Output 'fixture prepared'")],
                                LaunchStep: launch,
                                WatchLog: true,
                                LogWatch: new(
                                    "watch",
                                    directory.FullName,
                                    "*.log",
                                    PollingSeconds: 0,
                                    RetainedLines: 500,
                                    Primary: true
                                )
                            )
                        ]
                    )
                )
                .GetAwaiter()
                .GetResult();
            new DesktopPreferences(Width: 900, Height: 600, Maximized: true).Save(
                Path.Combine(directory.FullName, "desktop.json")
            );
            var app = new DesktopApp(owner, settings, startupError: null, ManagerSession.DefaultCatalogPath(directory.FullName));
            Exception? failure = null;
            Dispatcher.UIThread.Post(
                async () =>
                {
                    try
                    {
                        // Avalonia's shared text decorations must be created on the desktop dispatcher.
                        AnsiOutputStyleTests.KeepsUnicodeAndHidesTerminalControlsInDisplayAndCopy();
                        AnsiOutputStyleTests.RendersColorsAcrossLinesAndResetsToStreamDefaults();

                        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                        var lifetime = Assert.IsAssignableFrom<IClassicDesktopStyleApplicationLifetime>(app.ApplicationLifetime);
                        Assert.DoesNotContain(lifetime.Windows, static window => window.IsVisible);
                        var tray = Assert.Single(Assert.IsType<TrayIcons>(app.GetValue(TrayIcon.IconsProperty)));
                        Assert.True(tray.IsVisible);
                        ClickTray(tray, "Open");
                        var window = Assert.IsType<Window>(lifetime.MainWindow);
                        Assert.True(window.IsVisible);
                        Assert.Equal(WindowState.Normal, window.WindowState);
                        Assert.True(window.Width > 900);
                        var workspace = Assert.Single(
                            window.GetVisualDescendants().OfType<ScrollViewer>(),
                            viewer => viewer.Name == "DashboardWorkspace"
                        );
                        var initialWidth = window.Width;
                        var workspaceFits = workspace.Bounds.Width >= 944;
                        var catalogPane = Assert.Single(
                            window.GetVisualDescendants().OfType<Border>(),
                            border => border.Name == "ApplicationCatalog"
                        );
                        var catalogWidth = catalogPane.Bounds.Width;
                        window.Width = window.MinWidth;
                        await WaitUntilAsync(() => workspace.ScrollBarMaximum.X > 0, deadline.Token);
                        Assert.Equal(catalogWidth, catalogPane.Bounds.Width, precision: 2);
                        var content = Assert.IsType<Border>(workspace.Content);
                        var beforeScroll = content.TranslatePoint(default, workspace)?.X;
                        Assert.NotNull(beforeScroll);
                        workspace.Offset = new Vector(100, 0);
                        await WaitUntilAsync(() => content.TranslatePoint(default, workspace)?.X < beforeScroll, deadline.Token);
                        window.Width = initialWidth;
                        if (workspaceFits)
                        {
                            await WaitUntilAsync(() => workspace.ScrollBarMaximum.X == 0, deadline.Token);
                            Assert.Equal(0, workspace.Offset.X, precision: 2);
                        }

                        Assert.NotEqual(nint.Zero, window.TryGetPlatformHandle()?.Handle ?? nint.Zero);
                        Assert.Equal(
                            [
                                "Open", "|", "Desktop fixture", "|", "Appearance", "Lifecycle notifications", "|",
                                "Settings", "|", "Exit"
                            ],
                            TrayLabels(tray)
                        );
                        Assert.True(TrayItem(tray.Menu!, "Desktop fixture", "Start (1)").IsVisible);
                        Assert.False(TrayItem(tray.Menu!, "Desktop fixture", "Stop (0)").IsVisible);
                        foreach (var (label, color) in new[]
                                 {
                                     ("Start (1)", 0xff168052u), ("Restart (0)", 0xffb95800u), ("Stop (0)", 0xffb93450u)
                                 })
                        {
                            var icon = Assert.IsAssignableFrom<Avalonia.Media.Imaging.Bitmap>(
                                TrayItem(tray.Menu!, "Desktop fixture", label).Icon
                            );
                            using var pixels = new Avalonia.Media.Imaging.WriteableBitmap(
                                icon.PixelSize,
                                icon.Dpi,
                                Avalonia.Platform.PixelFormat.Bgra8888,
                                Avalonia.Platform.AlphaFormat.Premul
                            );
                            using var frame = pixels.Lock();
                            icon.CopyPixels(frame);
                            Assert.True(
                                Enumerable.Range(0, frame.Size.Height)
                                    .Any(y => Enumerable.Range(0, frame.Size.Width)
                                        .Any(x => unchecked((uint)System.Runtime.InteropServices.Marshal.ReadInt32(
                                                frame.Address,
                                                y * frame.RowBytes + x * sizeof(int)
                                            )) == color
                                        )
                                    ),
                                $"Expected a {color:x8} pixel in {label}."
                            );
                        }

                        await VerifyManagerSettingsAsync(window, session.Settings, settings, deadline.Token);
                        ClickTray(tray, "Settings");

                        Button? McpButton() => window.GetVisualDescendants()
                            .OfType<Button>()
                            .SingleOrDefault(static button => Equals(button.Content, "MCP interactions"));

                        await WaitUntilAsync(() => McpButton() is not null, deadline.Token);
                        McpButton()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Assert.IsType<McpInteractionPage>(Assert.IsType<DesktopShell>(window.Content).Page);
                        await WaitUntilAsync(
                            () => window.GetVisualDescendants()
                                .OfType<Button>()
                                .Any(button => Avalonia.Automation.AutomationProperties.GetName(button) == "Back"),
                            deadline.Token
                        );
                        Assert.Same(window, Assert.Single(lifetime.Windows));
                        Click(window, "Back");
                        await WaitUntilAsync(
                            () => Assert.IsType<DesktopShell>(window.Content).Page is SettingsPage,
                            deadline.Token
                        );
                        Click(window, "Apps");
                        await WaitUntilAsync(
                            () => window.GetVisualDescendants()
                                .OfType<Button>()
                                .Any(button => Avalonia.Automation.AutomationProperties.GetName(button) ==
                                               "Desktop fixture, Stopped"
                                ),
                            deadline.Token
                        );
                        Click(window, "Desktop fixture, Stopped");
                        await VerifyCatalogEditingAsync(window, lifetime, session, directory.FullName, deadline.Token);
                        await VerifyGroupEnvironmentEditingAsync(window, directory.FullName, deadline.Token);
                        var beforeStart = session.Runtime.Get("fixture")!.TransitionSequence;
                        Click(window, "Start (1)");

                        var result = await session.Runtime.WaitForStatusAsync(
                            "fixture",
                            [ProcessState.Running],
                            beforeStart,
                            TimeSpan.FromSeconds(10),
                            deadline.Token
                        );
                        Assert.Equal(WaitOutcome.Matched, result?.Outcome);
                        while (!window.GetVisualDescendants()
                                   .OfType<Button>()
                                   .Any(static button
                                       => Avalonia.Automation.AutomationProperties.GetName(button) == "Desktop fixture, Running"
                                   ))
                        {
                            await Task.Delay(25, deadline.Token);
                        }

                        var output = Assert.Single(window.GetVisualDescendants().OfType<RuntimeOutputPanel>());
                        var tabs = Assert.Single(output.GetVisualDescendants().OfType<TabControl>());
                        var scroll = OutputScroll();
                        Assert.Equal(Color.Parse("#101824"), Assert.IsAssignableFrom<ISolidColorBrush>(scroll.Background).Color);
                        var appearance = Assert.Single(
                            tray.Menu!.Items.OfType<NativeMenuItem>(),
                            item => item.Header == "Appearance"
                        );
                        foreach (var theme in new[] { "Warm Light", "Dark", "Light", "System" })
                        {
                            var item = Assert.Single(
                                appearance.Menu!.Items.OfType<NativeMenuItem>(),
                                option => option.Header == theme
                            );
                            ((INativeMenuItemExporterEventsImplBridge)item).RaiseClicked();
                            Assert.True(item.IsChecked);
                            Assert.Equal(theme, DesktopPreferences.Load(Path.Combine(directory.FullName, "desktop.json")).Theme);
                            Assert.Equal(
                                Color.Parse("#101824"),
                                Assert.IsAssignableFrom<ISolidColorBrush>(scroll.Background).Color
                            );
                        }

                        await WaitUntilAsync(
                            () => tabs.SelectedIndex == 1 && RealizesLogLine("original last") && AtTail(),
                            deadline.Token
                        );
                        Assert.False(RealizesLogLine("original first"));
                        scroll.Offset = default;
                        await WaitUntilAsync(
                            () => RealizesLogLine("original first") && output.GetVisualDescendants()
                                .OfType<Button>()
                                .Any(static button => Equals(button.Content, "Resume follow")),
                            deadline.Token
                        );
                        Assert.False(RealizesLogLine("original last"));
                        Click(window, "Resume follow");
                        await WaitUntilAsync(() => AtTail() && RealizesLogLine("original last"), deadline.Token);
                        var metadata = Assert.Single(
                            output.GetVisualDescendants().OfType<SelectableTextBlock>(),
                            note => string.Equals(note.Text, $"watching · {originalLog}", StringComparison.OrdinalIgnoreCase)
                        );
                        metadata.SelectAll();
                        Assert.Equal(metadata.Text, metadata.SelectedText);
                        metadata.ClearSelection();
                        Click(window, "Pause follow");
                        scroll.Offset = new Vector(0, scroll.ScrollBarMaximum.Y / 2);
                        var pausedOffset = scroll.Offset.Y;
                        Assert.True(pausedOffset > 0);
                        Assert.False(AtTail());

                        var rotatedLog = Path.Combine(directory.FullName, "rotated.log");
                        await File.WriteAllLinesAsync(rotatedLog, LogLines("rotated"), deadline.Token);
                        await WaitUntilAsync(
                            () => output.GetVisualDescendants()
                                .OfType<SelectableTextBlock>()
                                .Any(note => string.Equals(
                                        note.Text,
                                        $"watching · {rotatedLog}",
                                        StringComparison.OrdinalIgnoreCase
                                    )
                                ),
                            deadline.Token
                        );
                        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
                        Assert.Equal(pausedOffset, scroll.Offset.Y, precision: 2);
                        Click(window, "Resume follow");
                        await WaitUntilAsync(() => AtTail() && RealizesLogLine("rotated last"), deadline.Token);
                        Assert.False(RealizesLogLine("rotated first"));

                        Assert.DoesNotContain(
                            output.GetVisualDescendants().OfType<ToggleButton>(),
                            static button => Equals(button.Content, "Select across lines")
                        );
                        var selection = Assert.Single(
                            RealizedOutput(),
                            static block => block.Text?.Split(Environment.NewLine).Contains("rotated last") == true
                        );
                        selection.SelectAll();
                        Assert.Equal(selection.Text, selection.SelectedText);
                        Assert.True(FindButton(output, "Copy selected").IsEnabled);
                        selection.ClearSelection();
                        Assert.False(FindButton(output, "Copy selected").IsEnabled);
                        Assert.True(FindButton(output, "Copy all").IsEnabled);

                        bool RealizesLogLine(string line) => RealizedOutput()
                            .Any(block => block.Text?.Split(Environment.NewLine).Contains(line) == true);

                        IEnumerable<SelectableTextBlock> RealizedOutput()
                            => scroll.GetVisualDescendants().OfType<SelectableTextBlock>();

                        ScrollViewer OutputScroll() => Assert.Single(
                            output.GetVisualDescendants().OfType<ScrollViewer>(),
                            static viewer => Avalonia.Automation.AutomationProperties.GetName(viewer) == "Runtime output"
                        );

                        await session.Catalog.CommitAsync(
                            catalog =>
                            {
                                var entry = Assert.Single(catalog.Applications);
                                return CatalogEdits.SaveEntry(
                                    catalog,
                                    entry with { LaunchStep = launch with { Id = "next-launch", Name = "Next launch" } },
                                    entry.Id
                                );
                            },
                            deadline.Token
                        );
                        await WaitUntilAsync(
                            () => window.GetVisualDescendants()
                                .OfType<RuntimeOutputPanel>()
                                .Any(panel => !ReferenceEquals(panel, output)),
                            deadline.Token
                        );
                        output = Assert.Single(window.GetVisualDescendants().OfType<RuntimeOutputPanel>());
                        tabs = Assert.Single(output.GetVisualDescendants().OfType<TabControl>());
                        scroll = OutputScroll();
                        var consoleSource = Assert.Single(output.GetVisualDescendants().OfType<ComboBox>());
                        Assert.Equal(
                            ["Prep 1 · Prepare", "Main run · Launch"],
                            consoleSource.Items.Select(static item => item?.ToString())
                        );
                        Assert.Equal("Main run · Launch", consoleSource.SelectedItem?.ToString());
                        Assert.Equal("Console output source", Avalonia.Automation.AutomationProperties.GetName(consoleSource));
                        fixture = ReadFixture("launch");
                        window.Close();
                        Assert.False(window.IsVisible);
                        Assert.False(fixture.HasExited);
                        Assert.Equal(ProcessState.Running, session.Runtime.Get("fixture")?.State);
                        Assert.True(File.Exists(Path.Combine(directory.FullName, "desktop.json")));

                        var previous = session.Runtime.Get("fixture")!.TransitionSequence;
                        await WaitUntilAsync(() => TrayItem(tray.Menu!, "Desktop fixture", "Stop (1)").IsVisible, deadline.Token);
                        Assert.False(TrayItem(tray.Menu, "Desktop fixture", "Start (0)").IsVisible);
                        ClickTray(tray, "Desktop fixture", "Stop (1)");
                        var stopped = await session.Runtime.WaitForStatusAsync(
                            "fixture",
                            [ProcessState.Stopped],
                            previous,
                            TimeSpan.FromSeconds(10),
                            deadline.Token
                        );
                        Assert.Equal(WaitOutcome.Matched, stopped?.Outcome);
                        await fixture.WaitForExitAsync(deadline.Token);
                        Assert.False(window.IsVisible);
                        fixture.Dispose();
                        fixture = null;

                        ClickTray(tray, "Open");
                        Assert.True(window.IsVisible);
                        tabs.SelectedIndex = 0;
                        const string managerMessage
                            = "[Manager] Graceful console shutdown failed; terminating the owned process tree.";
                        await WaitUntilAsync(() => ManagerRuns().Any(line => line.Text == managerMessage), deadline.Token);
                        var managerLine = Assert.Single(ManagerRuns(), line => line.Text == managerMessage);
                        Assert.Equal(FontWeight.Bold, managerLine.FontWeight);
                        previous = session.Runtime.Get("fixture")!.TransitionSequence;
                        await WaitUntilAsync(
                            () => TrayItem(tray.Menu!, "Desktop fixture", "Start (1)").IsVisible,
                            deadline.Token
                        );
                        Assert.False(TrayItem(tray.Menu, "Desktop fixture", "Stop (0)").IsVisible);
                        ClickTray(tray, "Desktop fixture", "Start (1)");
                        var restarted = await session.Runtime.WaitForStatusAsync(
                            "fixture",
                            [ProcessState.Running],
                            previous,
                            TimeSpan.FromSeconds(10),
                            deadline.Token
                        );
                        Assert.Equal(WaitOutcome.Matched, restarted?.Outcome);
                        await WaitUntilAsync(
                            () => consoleSource.SelectedItem?.ToString() == "Main run · Next launch" && RealizedOutput()
                                .Any(static text => text.Text?.StartsWith("[Stdout] ready:", StringComparison.Ordinal) == true),
                            deadline.Token
                        );
                        fixture = ReadFixture("next-launch");
                        await VerifyDeleteNavigationAsync(window, lifetime, session, tray, deadline.Token);
                        Assert.False(fixture.HasExited);
                        await session.Catalog.CommitAsync(static _ => new([], []), deadline.Token);
                        string[] emptyTray = ["Open", "|", "Appearance", "Lifecycle notifications", "|", "Settings", "|", "Exit"];
                        await WaitUntilAsync(() => TrayLabels(tray).SequenceEqual(emptyTray), deadline.Token);
                        ClickTray(tray, "Exit");

                        Process ReadFixture(string step)
                        {
                            var ready = Assert.Single(session.Runtime.ReadOutput("fixture", step)!.Entries).Text;
                            Assert.StartsWith("ready:", ready);
                            return Process.GetProcessById(int.Parse(ready.AsSpan("ready:".Length), CultureInfo.InvariantCulture));
                        }

                        bool AtTail() => scroll.Extent.Height > scroll.Viewport.Height &&
                                         Math.Abs(scroll.Offset.Y - (scroll.Extent.Height - scroll.Viewport.Height)) < 1;

                        IEnumerable<Avalonia.Controls.Documents.Run> ManagerRuns()
                            => RealizedOutput()
                                .SelectMany(static text => text.Inlines?.OfType<Avalonia.Controls.Documents.Run>() ?? []);
                    }
                    catch (Exception exception)
                    {
                        failure = exception;
                        if (app.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                        {
                            Dispatcher.UIThread.Post(() => desktop.Shutdown());
                        }
                    }
                },
                DispatcherPriority.Background
            );

            AppBuilder.Configure(() => app).UsePlatformDetect().StartWithClassicDesktopLifetime([]);
            if (failure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            }

            Assert.True(fixture?.HasExited == true);
        }
        finally
        {
            fixture?.Dispose();
            owner?.DisposeAfterDesktopExit();
            directory.Delete(recursive: true);
        }
    }

    private static string[] LogLines(string generation) =>
    [
        $"{generation} first", .. Enumerable.Repeat("repeated log line", 498), $"{generation} last"
    ];

    private static async Task VerifyDeleteNavigationAsync(
        Window window,
        IClassicDesktopStyleApplicationLifetime lifetime,
        ManagerSession session,
        TrayIcon tray,
        CancellationToken token)
    {
        var scratch = new Entry(
            "scratch",
            "Scratch script",
            null,
            new("scratch-group"),
            [
                new("prepare", "Prepare", "Write-Output 'scratch prepared'; Start-Sleep -Seconds 3"),
                new("silent", "Silent failure", "Start-Sleep -Seconds 3; exit 1")
            ],
            LaunchStep: Assert.Single(session.Catalog.Current.Applications).LaunchStep
        );
        var group = new Group("scratch-group", "Scratch group", null, []);
        var nested = new Group("nested-group", "Nested group", new(group.Id), []);
        await session.Catalog.CommitAsync(
            catalog => CatalogEdits.SaveEntry(
                CatalogEdits.SaveGroup(CatalogEdits.SaveGroup(catalog, group), nested),
                scratch with { GroupBehavior = new(nested.Id) }
            ),
            token
        );
        await WaitUntilAsync(() => tray.Menu!.Items.OfType<NativeMenuItem>().Any(item => item.Header == "Scratch group"), token);
        Assert.True(TrayItem(tray.Menu!, "Scratch group", "Nested group", "Start (1)").IsVisible);
        Assert.True(TrayItem(tray.Menu!, "Scratch group", "Nested group", "Scratch script", "Start (1)").IsVisible);
        await session.Catalog.CommitAsync(catalog => CatalogEdits.SaveEntry(catalog, scratch, scratch.Id), token);
        await WaitUntilAsync(() => VisibleButton("Expand Scratch group") is not null, token);
        var groupChoice = Assert.Single(
            window.GetVisualDescendants().OfType<Button>(),
            static button => button.Classes.Contains("tree-choice") &&
                             Avalonia.Automation.AutomationProperties.GetName(button) == "Scratch group (1)"
        );
        groupChoice.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.NotNull(VisibleButton("Expand Scratch group"));
        groupChoice.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.NotNull(VisibleButton("Collapse Scratch group"));
        await WaitUntilAsync(
            () => window.GetVisualDescendants()
                .OfType<Button>()
                .Any(static button => Avalonia.Automation.AutomationProperties.GetName(button) == "Scratch script, Stopped"),
            token
        );
        Click(window, "Scratch script, Stopped");
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<RuntimeOutputPanel>().Any(), token);
        var output = Assert.Single(window.GetVisualDescendants().OfType<RuntimeOutputPanel>());
        await WaitUntilAsync(() => output.GetVisualDescendants().OfType<ComboBox>().Any(), token);
        var sources = Assert.Single(output.GetVisualDescendants().OfType<ComboBox>());
        Assert.Equal("Prep 1 · Prepare", sources.SelectedItem?.ToString());
        sources.SelectedIndex = 2;
        Assert.Equal("Main run · Next launch", sources.SelectedItem?.ToString());
        await WaitUntilAsync(
            () => output.GetVisualDescendants().OfType<SelectableTextBlock>().Any(static text => text.Text == "No output."),
            token
        );

        var startTask = session.Runtime.StartAsync(scratch.Id);
        var followedSilentStep = false;
        await WaitUntilAsync(
            () =>
            {
                var silentStep = session.Runtime.Describe(scratch.Id)!.Steps!.Single(static step => step.Id == "silent");
                followedSilentStep = silentStep is { StartedAt: not null, FinishedAt: null } &&
                                     CurrentSources()?.SelectedItem?.ToString() == "Prep 2 · Silent failure";
                return followedSilentStep || startTask.IsCompleted;
            },
            token
        );
        var start = await startTask.WaitAsync(token);
        Assert.False(start.Succeeded);
        Assert.True(followedSilentStep, "Expected the console to follow the silent step before it finished.");
        sources = Assert.IsType<ComboBox>(CurrentSources());
        sources.SelectedIndex = 1;
        Assert.Equal("Prep 2 · Silent failure", sources.SelectedItem?.ToString());
        Assert.Equal(1, session.Runtime.Describe(scratch.Id)!.Steps!.Single(static step => step.Id == "silent").ExitCode);
        Assert.Equal(
            "scratch prepared",
            Assert.Single(
                    session.Runtime.ReadOutput(scratch.Id, "prepare")!.Entries,
                    static line => line.Stream == OutputStream.Stdout
                )
                .Text
        );
        sources.SelectedIndex = 2;
        Assert.Equal("Main run · Next launch", sources.SelectedItem?.ToString());

        ComboBox? CurrentSources() => window.GetVisualDescendants()
            .OfType<RuntimeOutputPanel>()
            .SingleOrDefault()
            ?.GetVisualDescendants()
            .OfType<ComboBox>()
            .SingleOrDefault();

        await session.Catalog.CommitAsync(
            catalog => CatalogEdits.SaveEntry(
                CatalogEdits.SaveGroup(catalog, group with { Id = "renamed-group", Name = "Renamed group" }, group.Id),
                scratch with { Id = "renamed-scratch", GroupBehavior = new("renamed-group") },
                scratch.Id
            ),
            token
        );
        await WaitUntilAsync(() => VisibleButton("Collapse Renamed group") is not null && DetailActions() is not null, token);
        var actions = DetailActions()!.ContextMenu!;
        var delete = Assert.Single(actions.Items.OfType<MenuItem>(), item => Equals(item.Header, "Delete application"));
        delete.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var confirmation = Assert.Single(lifetime.Windows);
        Assert.Same(window, confirmation);
        await WaitUntilAsync(
            () => confirmation.GetVisualDescendants()
                      .OfType<SelectableTextBlock>()
                      .Any(static text => text.Text == "Delete Scratch script? Links to this application will also be removed."
                      ) &&
                  confirmation.GetVisualDescendants().OfType<Button>().Any(static button => Equals(button.Content, "Delete")),
            token
        );
        Click(confirmation, "Delete");
        await WaitUntilAsync(
            () => window.GetVisualDescendants().OfType<TextBlock>().Any(static text => text.Text == "All applications") &&
                  !window.GetVisualDescendants().OfType<RuntimeOutputPanel>().Any(),
            token
        );
        Assert.Equal("fixture", Assert.Single(session.Catalog.Current.Applications).Id);
        Assert.Contains(
            window.GetVisualDescendants().OfType<Button>(),
            static button => Avalonia.Automation.AutomationProperties.GetName(button) == "Desktop fixture, Running"
        );

        Button? VisibleButton(string name) => window.GetVisualDescendants()
            .OfType<Button>()
            .SingleOrDefault(button
                => button.IsEffectivelyVisible && Avalonia.Automation.AutomationProperties.GetName(button) == name
            );

        Button? DetailActions() => window.GetVisualDescendants()
            .OfType<Button>()
            .SingleOrDefault(static button => button.IsEffectivelyVisible && !button.Classes.Contains("tree-action") &&
                                              !button.Classes.Contains("compact-menu") &&
                                              Avalonia.Automation.AutomationProperties.GetName(button) ==
                                              "More actions for Scratch script"
            );
    }

    private static async Task VerifyManagerSettingsAsync(
        Window window,
        ManagerSettings initial,
        string settingsPath,
        CancellationToken token)
    {
        var original = await File.ReadAllBytesAsync(settingsPath, token);
        var shell = Assert.IsType<DesktopShell>(window.Content);
        var dashboard = shell.Page;
        Click(window, "Settings");
        await WaitUntilAsync(
            () => window.GetVisualDescendants()
                .OfType<ComboBox>()
                .Any(field => Avalonia.Automation.AutomationProperties.GetName(field) == "Theme"),
            token
        );
        var theme = Assert.Single(
            window.GetVisualDescendants().OfType<ComboBox>(),
            field => Avalonia.Automation.AutomationProperties.GetName(field) == "Theme"
        );
        theme.SelectedItem = "Warm Light";
        Assert.Equal(DesktopApp.WarmLight, Application.Current!.RequestedThemeVariant);
        theme.SelectedItem = "System";
        Click(window, "Apps");
        Assert.Same(dashboard, shell.Page);

        var defaultCatalogPath = ManagerSession.DefaultCatalogPath(Path.GetDirectoryName(settingsPath)!);
        var settings = new SettingsPage(
            new StackPanel(),
            initial,
            null,
            defaultCatalogPath,
            async updated =>
            {
                await ManagerSettingsStore.SaveAsync(settingsPath, updated);
                return null;
            }
        );
        shell.Page = settings;
        await WaitUntilAsync(() => settings.GetVisualDescendants().OfType<TextBox>().Any(), token);
        Assert.DoesNotContain(
            settings.GetVisualDescendants().OfType<Button>(),
            button => Avalonia.Automation.AutomationProperties.GetName(button) is "Back" or "Cancel"
        );
        Assert.IsType<DockPanel>(FindButton(settings, "Save").Content);
        Assert.Equal(defaultCatalogPath, Field("Catalog file").Text);
        var bearer = Field("Bearer token");
        Assert.Equal('*', bearer.PasswordChar);
        Assert.False(bearer.RevealPassword);
        var reveal = Assert.Single(
            settings.GetVisualDescendants().OfType<CheckBox>(),
            static choice => Equals(choice.Content, "Reveal bearer token")
        );
        reveal.IsChecked = true;
        Assert.True(bearer.RevealPassword);

        var port = Field("MCP TCP port");
        port.Text = "";
        Click(settings, "Save");
        await WaitUntilAsync(() => HasStatus("Enter a whole TCP port number from 1 through 65535."), token);
        Assert.Equal(original, await File.ReadAllBytesAsync(settingsPath, token));

        const string updatedBinding = "http://127.0.0.1:5190";
        port.Text = "5190";
        Click(settings, "Save");
        await WaitUntilAsync(
            () => HasStatus("Settings saved. Restart ProcessYard to apply settings outside the MCP connection."),
            token
        );
        Assert.False(bearer.RevealPassword);
        Assert.Equal(updatedBinding, (await ManagerSettingsStore.OpenAsync(settingsPath)).Binding);
        Assert.Equal(ManagerSettings.DefaultBinding, initial.Binding);
        shell.Page = dashboard;

        TextBox Field(string name) => Assert.Single(
            settings.GetVisualDescendants().OfType<TextBox>(),
            field => Avalonia.Automation.AutomationProperties.GetName(field) == name
        );

        bool HasStatus(string message)
            => settings.GetVisualDescendants().OfType<SelectableTextBlock>().Any(text => text.Text == message);
    }

    private static async Task VerifyCatalogEditingAsync(
        Window window,
        IClassicDesktopStyleApplicationLifetime lifetime,
        ManagerSession session,
        string dataDirectory,
        CancellationToken token)
    {
        var catalogPath = Path.Combine(dataDirectory, "managed-apps.json");
        var saved = await File.ReadAllBytesAsync(catalogPath, token);
        var catalog = session.Catalog.Current;
        Click(window, "Edit application");
        var shell = Assert.IsType<DesktopShell>(window.Content);
        var editor = Assert.IsType<ApplicationDefinitionPage>(shell.Page);
        await WaitUntilAsync(() => editor.GetVisualDescendants().OfType<TextBox>().Any(), token);
        var back = FindButton(editor, "Back");
        Assert.Null(Assert.IsType<ContentControl>(back.Content).Content);
        const string backHint
            = "Return to the previous page from Edit application (Esc). If you have unsaved edits, you'll be asked before they're discarded.";
        Assert.Equal(backHint, ToolTip.GetTip(back));
        Assert.Equal(backHint, Avalonia.Automation.AutomationProperties.GetHelpText(back));
        var name = Assert.Single(
            editor.GetVisualDescendants().OfType<TextBox>(),
            static field => Avalonia.Automation.AutomationProperties.GetName(field) == "Name"
        );
        name.Text = "";
        Click(editor, "Save");
        await WaitUntilAsync(
            () => editor.GetVisualDescendants()
                .OfType<SelectableTextBlock>()
                .Any(static text => text.Text == "applications[fixture].name: Name is required."),
            token
        );
        Assert.True(editor.IsAttachedToVisualTree());
        Assert.Same(catalog, session.Catalog.Current);
        Assert.Equal(saved, await File.ReadAllBytesAsync(catalogPath, token));
        name.Text = "Unsaved replacement";
        Click(editor, "Cancel");
        await WaitUntilAsync(
            () => window.GetVisualDescendants().OfType<TextBlock>().Any(static text => text.Text == "Discard changes") &&
                  window.GetVisualDescendants().OfType<Button>().Any(static button => Equals(button.Content, "Discard")),
            token
        );
        var discard = Assert.Single(lifetime.Windows);
        Assert.Same(window, discard);
        Click(discard, "Discard");
        await WaitUntilAsync(() => !editor.IsAttachedToVisualTree(), token);
        Assert.Same(catalog, session.Catalog.Current);
        Assert.Equal(saved, await File.ReadAllBytesAsync(catalogPath, token));

        Click(window, "Edit application");
        editor = Assert.IsType<ApplicationDefinitionPage>(shell.Page);
        await WaitUntilAsync(() => editor.GetVisualDescendants().OfType<TextBox>().Any(), token);
        var description = Assert.Single(
            editor.GetVisualDescendants().OfType<TextBox>(),
            static field => Avalonia.Automation.AutomationProperties.GetName(field) == "Description"
        );
        const string newDescription = "Saved by the desktop editor";
        description.Text = newDescription;
        Click(editor, "Save");
        await WaitUntilAsync(
            () => !editor.IsAttachedToVisualTree() && window.GetVisualDescendants()
                .OfType<SelectableTextBlock>()
                .Any(static text => text.Text == newDescription),
            token
        );
        Assert.Equal(newDescription, Assert.Single(session.Catalog.Current.Applications).Description);
        var reloaded = await CatalogStore.OpenAsync(catalogPath, token);
        Assert.Equal(newDescription, Assert.Single(reloaded.Current.Applications).Description);

        var launch = Assert.Single(session.Catalog.Current.Applications).LaunchStep;
        await SetLaunchEnabledAsync(false);
        var script = Assert.Single(session.Catalog.Current.Applications);
        Assert.False(script.RunApplication);
        Assert.Equal(launch, script.LaunchStep);
        Assert.True((await session.Runtime.StartAsync(script.Id).WaitAsync(token)).Succeeded);
        Assert.Equal(ScriptRunResult.Succeeded, session.Runtime.Get(script.Id)?.ScriptResult);
        var preparationOutput = session.Runtime.ReadOutput(script.Id, "prepare")!.Entries;
        Assert.Equal(
            "fixture prepared",
            Assert.Single(preparationOutput, static line => line.Stream == OutputStream.Stdout).Text
        );
        Assert.Null(session.Runtime.Describe(script.Id)?.StartupTimeoutSeconds);
        await SetLaunchEnabledAsync(true);
        var restored = Assert.Single(session.Catalog.Current.Applications);
        Assert.True(restored.RunApplication);
        Assert.Equal(launch, restored.LaunchStep);

        async Task SetLaunchEnabledAsync(bool enabled)
        {
            var previous = session.Catalog.Current;
            Click(window, "Edit application");
            var dialog = Assert.IsType<ApplicationDefinitionPage>(shell.Page);
            await WaitUntilAsync(() => dialog.GetVisualDescendants().OfType<TabControl>().Any(), token);
            Assert.Single(dialog.GetVisualDescendants().OfType<TabControl>()).SelectedIndex = 2;
            await WaitUntilAsync(
                () => dialog.GetVisualDescendants()
                    .OfType<CheckBox>()
                    .Any(static field => Equals(field.Content, "Run application")),
                token
            );
            var run = Assert.Single(
                dialog.GetVisualDescendants().OfType<CheckBox>(),
                static field => Equals(field.Content, "Run application")
            );
            run.IsChecked = enabled;
            Click(dialog, "Save");
            await WaitUntilAsync(
                () => !dialog.IsAttachedToVisualTree() && !ReferenceEquals(previous, session.Catalog.Current) && window
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Any(button => Avalonia.Automation.AutomationProperties.GetName(button) == (enabled ? "Start (1)" : "Run (1)")
                    ),
                token
            );
        }
    }

    private static async Task VerifyGroupEnvironmentEditingAsync(Window window, string directory, CancellationToken token)
    {
        var path = Path.Combine(directory, "group-editor-catalog.json");
        var store = await CatalogStore.OpenAsync(path, token);
        var shell = Assert.IsType<DesktopShell>(window.Content);
        var previous = shell.Page;
        try
        {
            var (editor, environment) = await OpenEditorAsync(new("group", "Group", null, []), null);
            environment.Text = "MISSING_SEPARATOR";
            await CheckInvalidAsync(editor);
            environment.Text = "NAME=one\nname=two";
            await CheckInvalidAsync(editor);
            environment.Text = "NAME=";
            Click(editor, "Save");
            await WaitUntilAsync(() => !editor.IsSaving && store.Current.Groups.Length == 1, token);

            store = await CatalogStore.OpenAsync(path, token);
            var saved = Assert.Single(store.Current.Groups);
            (editor, environment) = await OpenEditorAsync(saved, saved.Id);
            Assert.Equal("NAME=", environment.Text);
            environment.Text = "";
            Click(editor, "Save");
            await WaitUntilAsync(() => !editor.IsSaving && store.Current.Groups[0].Environment is null, token);
            Assert.Null(Assert.Single((await CatalogStore.OpenAsync(path, token)).Current.Groups).Environment);
        }
        finally
        {
            shell.Page = previous;
        }

        async Task<(PlacementDefinitionPage Editor, TextBox Environment)> OpenEditorAsync(Group group, string? originalId)
        {
            var editor = new PlacementDefinitionPage(
                store.Current,
                group,
                async (updated, _) =>
                {
                    await store.CommitAsync(catalog => CatalogEdits.SaveGroup(catalog, updated, originalId));
                    return null;
                },
                source: null
            );
            shell.Page = editor;
            await WaitUntilAsync(() => editor.GetVisualDescendants().OfType<TextBox>().Any(IsEnvironmentField), token);
            return (editor, Assert.Single(editor.GetVisualDescendants().OfType<TextBox>(), IsEnvironmentField));
        }

        async Task CheckInvalidAsync(PlacementDefinitionPage editor)
        {
            await WaitUntilAsync(
                () => editor.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Any(static text => text.IsVisible && text.Text == EnvironmentFields.InvalidOverride),
                token
            );
            Click(editor, "Save");
            Assert.Empty(store.Current.Groups);
        }

        static bool IsEnvironmentField(TextBox field)
            => Avalonia.Automation.AutomationProperties.GetName(field) == "Environment variables";
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            await Task.Delay(25, cancellationToken);
        }
    }

    private static void Click(Control host, string label)
    {
        var button = FindButton(host, label);
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static Button FindButton(Control host, string label)
        => Assert.Single(
            host.GetVisualDescendants().OfType<Button>(),
            button => Equals(button.Content, label) || Avalonia.Automation.AutomationProperties.GetName(button) == label
        );

    private static IEnumerable<string?> TrayLabels(TrayIcon tray)
        => tray.Menu!.Items.Select(static item
            => item is NativeMenuItemSeparator ? "|" : Assert.IsType<NativeMenuItem>(item).Header
        );

    private static void ClickTray(TrayIcon tray, string label, params string[] children)
    {
        var item = TrayItem(tray.Menu!, label, children);
        Assert.True(item.IsEnabled);
        ((INativeMenuItemExporterEventsImplBridge)item).RaiseClicked();
    }

    private static NativeMenuItem TrayItem(NativeMenu menu, string label, params string[] children)
    {
        var item = Assert.Single(menu.Items.OfType<NativeMenuItem>(), candidate => candidate.Header == label);
        foreach (var child in children)
        {
            item = Assert.Single(
                Assert.IsType<NativeMenu>(item.Menu).Items.OfType<NativeMenuItem>(),
                candidate => candidate.Header == child
            );
        }

        return item;
    }
}