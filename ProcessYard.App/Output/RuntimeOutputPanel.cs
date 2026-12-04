using ProcessYard.App.Actions;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ProcessYard.App.Actions.Enums;
using ProcessYard.App.Actions.Services;
using ProcessYard.App.Workspace;
using ProcessYard.Core;
using ProcessYard.Core.Logs;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;

namespace ProcessYard.App.Output;

internal sealed class RuntimeOutputPanel : UserControl
{
    private const double OutputTabMinHeight = 32;
    private const string StoppedStatusClass = "stopped";
    private const string RunningStatusClass = "running";
    private const int RefreshIntervalMilliseconds = 250;
    private const double OutputLineHeight = 18;
    private const int LinesPerChunk = 32;
    private const double OutputHorizontalPadding = 12;
    private const double OutputVerticalPadding = 9;
    private const string StdoutLabel = "[Stdout] ";
    private const string ManagerLabel = "[Manager] ";
    private static readonly IBrush OutputBackground = new SolidColorBrush(Color.Parse("#101824"));
    private static readonly IBrush OutputForeground = new SolidColorBrush(Color.Parse("#E4EDF9"));
    private static readonly IBrush ManagerForeground = new SolidColorBrush(Color.Parse("#9FC5FF"));
    private static readonly IBrush ErrorForeground = new SolidColorBrush(Color.Parse("#FFB3BC"));
    private static readonly IBrush OutputSelection = new SolidColorBrush(Color.Parse("#365A86"));
    private const string ErrorLabel = "[Stderr] ";
    private readonly Func<string?, Task<OutputView>> _read;
    private readonly Func<StepObservation[]> _readSteps;
    private readonly Func<string, Task<string?>> _clearOutput;
    private readonly Entry _target;
    private readonly SelectableTextBlock _status = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly HyperlinkButton _openUrl = DesktopApp.CreateAppUrlButton();
    private readonly StackPanel _processIdentity;
    private readonly TextBlock _processIdLabel = new() { VerticalAlignment = VerticalAlignment.Center };
    private string? _processIdText;

    private readonly SelectableTextBlock _metadata = new()
    {
        TextWrapping = TextWrapping.Wrap, Foreground = ManagerForeground, Margin = new Thickness(12, 8, 12, 0)
    };

    private readonly ItemsControl _chunks = new()
    {
        ItemsPanel = new FuncTemplate<Panel?>(static () => new VirtualizingStackPanel()),
        Margin = new Thickness(OutputHorizontalPadding, OutputVerticalPadding)
    };

    private readonly Button _copySelected = new() { Content = "Copy selected", IsEnabled = false };
    private SelectableTextBlock? _selection;
    private readonly Grid _outputContent;
    private readonly ScrollViewer _scroll;
    private readonly ComboBox _source = new();

    private readonly StackPanel _filters = new()
    {
        Orientation = Avalonia.Layout.Orientation.Horizontal,
        Spacing = 7,
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        Margin = new Thickness(12, 0, 0, 0)
    };

    private readonly TabControl _outputTabs = new() { IsVisible = false, Padding = new Thickness(0) };
    private readonly Source _logSource = new(null, "Log");
    private readonly CheckBox _stdout = new() { Content = "stdout", IsChecked = true };
    private readonly CheckBox _stderr = new() { Content = "stderr", IsChecked = true };
    private readonly CheckBox _manager = new() { Content = "Manager", IsChecked = true };
    private readonly Button _follow = new() { Content = "Pause follow" };
    private readonly Button _clear = new() { Content = "Clear" };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(RefreshIntervalMilliseconds) };
    private bool _following = true;
    private bool _layoutPending;
    private bool _explicitSource;
    private bool _explicitConsoleSource;
    private bool _selectingDefault;
    private bool _primarySelected;
    private DateTimeOffset? _observedRunStart;
    private (string Id, DateTimeOffset StartedAt)? _observedStepStart;
    private bool _displayedConsole;
    private Source? _displayedSource;
    private OutputPage? _displayedPage;
    private LogObservation? _displayedLog;
    private (bool Stdout, bool Stderr, bool Manager) _displayedFilters;
    private OutputAnchorLine[] _displayedLines = [];
    private int _renderVersion;

    private bool _refreshing;
    private bool _scrollToTail;

    internal RuntimeOutputPanel(RuntimeManager runtime, string id, Entry target) : this(
        runtime,
        target,
        () => runtime.Describe(id)?.Steps ?? [],
        step => Task.FromResult(
            new OutputView(
                runtime.Get(id),
                step is null ? null : runtime.ReadOutput(id, step, limit: OutputReadLimits.MaxStepLines),
                step is null ? runtime.ReadLog(id, OutputReadLimits.MaxLogLines) : null,
                Runtime: runtime
            )
        ),
        step => Task.FromResult(runtime.ClearOutput(id, step) ? null : "Output is unavailable.")
    )
    {
    }

    private RuntimeOutputPanel(
        RuntimeManager runtime,
        Entry target,
        Func<StepObservation[]> readSteps,
        Func<string?, Task<OutputView>> read,
        Func<string, Task<string?>> clearOutput)
    {
        this._read = read;
        this._readSteps = readSteps;
        this._clearOutput = clearOutput;
        this._target = target;
        this._processIdentity = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 4,
            IsVisible = false,
            Children =
            {
                this._processIdLabel,
                ClipboardButton.Create(
                    "Copy process ID",
                    "Copy the process ID for attaching a debugger.",
                    () => this._processIdText
                )
            }
        };
        this._outputContent = new Grid { Children = { this._chunks } };
        this._scroll = new()
        {
            Content = this._outputContent,
            Background = OutputBackground,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        this._chunks.ItemTemplate = new FuncDataTemplate<OutputChunk>(
            (chunk, _) => chunk is null ? null : this.CreateText(chunk),
            supportsRecycling: false
        );

        Avalonia.Automation.AutomationProperties.SetName(this._scroll, "Runtime output");
        Avalonia.Automation.AutomationProperties.SetName(this._source, "Console output source");
        DesktopApp.SetCommandHint(
            this._source,
            "Choose which console output to display. Prep and Cleanup entries are numbered. Main run is the application or script."
        );
        this.UpdateConsoleSources(allowSourceChanges: true, initializing: true);
        if (target.WatchLog)
        {
            var consoleTab = new TabItem { Header = "Console", MinHeight = OutputTabMinHeight };
            var logTab = new TabItem { Header = "Log", MinHeight = OutputTabMinHeight };
            DesktopApp.SetCommandHint(consoleTab, "Show captured console output for the selected step.");
            DesktopApp.SetCommandHint(logTab, "Show output from the application's watched log file.");
            this._outputTabs.Items.Add(consoleTab);
            this._outputTabs.Items.Add(logTab);
            this._outputTabs.SelectedIndex = 0;
            this._outputTabs.IsVisible = true;
        }

        if (this._source.SelectedIndex < 0)
        {
            this._source.SelectedIndex = 0;
        }

        var url = CatalogActionService.ResolveOpenUrl(target);
        this._openUrl.IsVisible = false;
        if (url is not null)
        {
            DesktopApp.SetCommandHint(this._openUrl, $"Open {url.AbsoluteUri} in your browser.");
            this._openUrl.Click += async (_, _) => await ExecuteOutputActionAsync(OutputActionId.OpenUrl);
            this.OpenUrlButton = this._openUrl;
        }

        this._source.SelectionChanged += async (_, _) =>
        {
            if (!this._selectingDefault)
            {
                this._explicitConsoleSource = true;
                await SelectOutputAsync();
            }
        };
        this._outputTabs.SelectionChanged += async (_, args) =>
        {
            if (ReferenceEquals(args.Source, this._outputTabs))
            {
                this._source.IsVisible = this._outputTabs.SelectedIndex != 1;
                await SelectOutputAsync();
            }
        };

        async Task SelectOutputAsync()
        {
            this._explicitSource |= !this._selectingDefault;
            this.SetFollowing(true);
            await this.RefreshAsync(scrollToTail: true);
        }

        DesktopApp.SetCommandHint(this._stdout, "Show or hide standard output written by the selected step.");
        DesktopApp.SetCommandHint(this._stderr, "Show or hide the selected step's standard error, including its error messages.");
        DesktopApp.SetCommandHint(
            this._manager,
            "Show or hide ProcessYard's messages about starting, stopping, and monitoring the selected step."
        );
        this._stdout.IsCheckedChanged += async (_, _) => await this.RefreshAsync();
        this._stderr.IsCheckedChanged += async (_, _) => await this.RefreshAsync();
        this._manager.IsCheckedChanged += async (_, _) => await this.RefreshAsync();
        DesktopApp.SetCommandHint(this._follow, "Hold the current scroll position while new output keeps arriving.");
        DesktopApp.SetCommandHint(this._clear, "Clear the stored console output for the selected step.");
        this._follow.Click += async (_, _) => await ExecuteOutputActionAsync(OutputActionId.ToggleFollow);
        this._clear.Click += async (_, _) => await ExecuteOutputActionAsync(OutputActionId.Clear);
        var copyAll = new Button { Content = "Copy all" };
        DesktopApp.SetCommandHint(this._copySelected, "Select output text before copying.");
        DesktopApp.SetCommandHint(
            copyAll,
            "Copy all output in the current view, with any active filters applied, to the clipboard."
        );
        this._copySelected.Click += async (_, _) => await ExecuteOutputActionAsync(OutputActionId.CopySelection);
        copyAll.Click += async (_, _) => await ExecuteOutputActionAsync(OutputActionId.CopyAll);

        Task ExecuteOutputActionAsync(OutputActionId action)
        {
            if (!Enum.IsDefined(action))
            {
                throw new ArgumentOutOfRangeException(nameof(action));
            }

            return action switch
            {
                OutputActionId.ToggleFollow => ToggleFollowAsync(),
                OutputActionId.Clear => ClearAsync(),
                OutputActionId.CopySelection => CopyAsync(this._selection?.SelectedText),
                OutputActionId.CopyAll => CopyAsync(
                    this._displayedConsole
                        ? AnsiOutputStyle.Strip(OutputText(this._displayedLines))
                        : OutputText(this._displayedLines)
                ),
                OutputActionId.OpenUrl => url is null ? Task.CompletedTask : OpenUrlAsync(url)
            };
        }

        async Task OpenUrlAsync(Uri url)
        {
            var step = this.SelectedSource?.StepId;
            var current = await this._read(step);
            if (current.Snapshot?.CanOpenUrl != true)
            {
                this._openUrl.IsVisible = false;
                await this.RefreshAsync();
                return;
            }

            try
            {
                using var browser = System.Diagnostics.Process.Start(
                    new System.Diagnostics.ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true }
                );
            }
            catch (System.ComponentModel.Win32Exception exception)
            {
                this._status.Text = exception.Message;
            }
        }

        Task ToggleFollowAsync()
        {
            this.SetFollowing(!this._following);
            return Task.CompletedTask;
        }

        async Task ClearAsync()
        {
            if (this.SelectedSource is { StepId: { } step })
            {
                var error = await this._clearOutput(step);
                await this.RefreshAsync();
                if (error is not null)
                {
                    this._status.Text = error;
                }
            }
        }

        async Task CopyAsync(string? text)
        {
            if (text is not null && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(text);
            }
        }

        this._scroll.ScrollChanged += (_, args) =>
        {
            // A layout change can clamp the offset when the scrollable range shrinks.
            var clampDelta = Math.Min(0, args.ExtentDelta.Y - args.ViewportDelta.Y);
            if (!this._layoutPending && args.OffsetDelta.Y < clampDelta)
            {
                this.SetFollowing(false);
            }
        };
        this._source.MaxWidth = 260;
        var toolbar = new WrapPanel
        {
            ItemSpacing = 7,
            LineSpacing = 4,
            Children =
            {
                this._source,
                this._follow,
                this._copySelected,
                copyAll,
                this._clear
            }
        };
        this._filters.Children.Add(this._stdout);
        this._filters.Children.Add(this._stderr);
        this._filters.Children.Add(this._manager);
        foreach (var button in new[] { this._follow, this._copySelected, copyAll, this._clear })
        {
            button.Classes.Add("command");
        }

        this.StatusBadge = new Border
        {
            Classes = { "status" },
            MaxWidth = 200,
            Child = this._status,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        this._outputTabs.VerticalAlignment = toolbar.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
        var outputActions = new WrapPanel
        {
            ItemSpacing = 14, LineSpacing = 4, Children = { this._outputTabs, toolbar, this._processIdentity }
        };
        DockPanel.SetDock(this._filters, Dock.Right);
        var header = new DockPanel { Children = { this._filters, outputActions } };
        var viewport = new DockPanel { Children = { this._metadata, this._scroll } };
        DockPanel.SetDock(this._metadata, Dock.Top);
        var terminal = new Border
        {
            Background = OutputBackground, CornerRadius = new CornerRadius(9), ClipToBounds = true, Child = viewport
        };
        var layout = new Grid { RowDefinitions = new("Auto,*"), RowSpacing = 5 };
        Grid.SetRow(terminal, 1);
        layout.Children.Add(header);
        layout.Children.Add(terminal);
        this.Content = layout;

        this._timer.Tick += async (_, _) => await this.RefreshAsync();
        CancellationTokenSource? observation = null;
        this.AttachedToVisualTree += async (_, _) =>
        {
            this._timer.Start();
            using var subscription = new CancellationTokenSource();
            observation = subscription;
            var token = subscription.Token;
            try
            {
                var scrollToTail = true;
                while (!token.IsCancellationRequested)
                {
                    var change = runtime.WaitForRuntimeChangeAsync(token);
                    await this.RefreshAsync(scrollToTail);
                    scrollToTail = false;
                    await change;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            finally
            {
                if (ReferenceEquals(observation, subscription))
                {
                    observation = null;
                }
            }
        };
        this.DetachedFromVisualTree += (_, _) =>
        {
            this._timer.Stop();
            observation?.Cancel();
        };
    }

    internal Control StatusBadge { get; }

    internal Control? OpenUrlButton { get; }

    private Source? SelectedSource => this._outputTabs.SelectedIndex == 1 ? this._logSource : this._source.SelectedItem as Source;

    private void UpdateConsoleSources(bool allowSourceChanges, ProcessState? state = null, bool initializing = false)
    {
        var steps = this._readSteps();
        var sources = new Source[Math.Max(1, steps.Length)];
        if (steps.Length == 0)
        {
            sources[0] = new Source(null, "Application", IsRuntime: true);
        }

        var preparationNumber = 0;
        var cleanupNumber = 0;
        var latestStartedIndex = -1;
        for (var index = 0; index < steps.Length; index++)
        {
            var step = steps[index];
            var prefix = step.IsLaunch ? "Main run" :
                step.IsCleanup ? $"Cleanup {++cleanupNumber}" : $"Prep {++preparationNumber}";
            var label = step.State is ProcessState.WaitingForLock or ProcessState.PreparationTimedOut
                ? $"{prefix} · {step.Name} · {RuntimeStatusLabels.GetLabel(step.State)}"
                : $"{prefix} · {step.Name}";
            sources[index] = new Source(step.Id, label);
            if (step.StartedAt is { } startedAt && (latestStartedIndex < 0 || startedAt >= steps[latestStartedIndex].StartedAt))
            {
                latestStartedIndex = index;
            }
        }

        var previousSources = this._source.Items.OfType<Source>();
        var sourcesChanged = !previousSources.SequenceEqual(sources);
        if (sourcesChanged && !allowSourceChanges)
        {
            if (!previousSources.Select(static source => source.StepId)
                    .SequenceEqual(sources.Select(static source => source.StepId), StringComparer.OrdinalIgnoreCase))
            {
                return;
            }

            sourcesChanged = false;
        }

        var preparationActive = latestStartedIndex >= 0 && steps[latestStartedIndex] is
            { IsLaunch: false, IsCleanup: false, State: ProcessState.Preparing };
        var showPreparationConsole = false;
        if (latestStartedIndex >= 0 && steps[latestStartedIndex] is { StartedAt: { } started } latest)
        {
            var previousStart = this._observedStepStart;
            var newStep = previousStart is null || started > previousStart.Value.StartedAt ||
                          (started == previousStart.Value.StartedAt &&
                           !StringComparer.OrdinalIgnoreCase.Equals(latest.Id, previousStart.Value.Id));
            if (newStep)
            {
                this._observedStepStart = (latest.Id, started);
                showPreparationConsole = preparationActive;
                if (!initializing)
                {
                    this._explicitConsoleSource = false;
                }
            }
        }

        var selected = -1;
        if (this._explicitConsoleSource && this._source.SelectedItem is Source previous)
        {
            selected = Array.FindIndex(
                sources,
                source => StringComparer.OrdinalIgnoreCase.Equals(source.StepId, previous.StepId)
            );
            this._explicitConsoleSource = selected >= 0;
        }

        if (selected < 0 && sources.Length > 0)
        {
            selected = !preparationActive &&
                       (state is null or ProcessState.Stopped or ProcessState.Completed or ProcessState.Failed)
                ? Math.Max(0, Array.FindLastIndex(steps, static step => step.HasOutput))
                : Math.Max(0, latestStartedIndex);
        }

        if (!sourcesChanged && selected == this._source.SelectedIndex && !showPreparationConsole)
        {
            return;
        }

        this._selectingDefault = true;
        try
        {
            if (sourcesChanged)
            {
                this._source.ItemsSource = sources;
            }

            this._source.SelectedIndex = selected;
            if (showPreparationConsole && this._outputTabs.SelectedIndex == 1)
            {
                this._primarySelected = false;
                this._outputTabs.SelectedIndex = 0;
            }
        }
        finally
        {
            this._selectingDefault = false;
        }
    }

    private async Task RefreshAsync(bool scrollToTail = false)
    {
        this._scrollToTail |= scrollToTail;
        if (this._refreshing || this.SelectedSource is not { } source)
        {
            return;
        }

        this._refreshing = true;
        OutputView view;
        try
        {
            view = await this._read(source.StepId);
            if (!ReferenceEquals(source, this.SelectedSource))
            {
                return;
            }

            var started = view.Snapshot?.StartedAt;
            var newRun = started is not null && started != this._observedRunStart;
            if (newRun)
            {
                this._observedRunStart = started;
            }

            // Keep the previous run's sources after a definition edit until another run starts.
            this.UpdateConsoleSources(allowSourceChanges: newRun, state: view.Snapshot?.State);
            if (this.SelectedSource is not { } selected)
            {
                return;
            }

            if (!StringComparer.OrdinalIgnoreCase.Equals(source.StepId, selected.StepId))
            {
                this.SetFollowing(true);
                this._scrollToTail = true;
                view = await this._read(selected.StepId);
            }

            source = selected;
        }
        finally
        {
            this._refreshing = false;
        }

        if (!ReferenceEquals(source, this.SelectedSource))
        {
            return;
        }

        var tail = this._scrollToTail;
        this._scrollToTail = false;
        this.Render(source, view, tail);
    }

    private void Render(Source source, OutputView view, bool scrollToTail)
    {
        var snapshot = view.Snapshot;
        this.StatusBadge.Classes.Set(StoppedStatusClass, snapshot?.State == ProcessState.Stopped && view.Error is null);
        this.StatusBadge.Classes.Set(RunningStatusClass, snapshot?.State == ProcessState.Running && view.Error is null);
        this._openUrl.IsVisible = this.OpenUrlButton is not null && snapshot?.CanOpenUrl == true;
        this._processIdText = snapshot?.ProcessId?.ToString(CultureInfo.InvariantCulture);
        this._processIdLabel.Text = this._processIdText is { } pid ? $"PID: {pid}" : null;
        this._processIdentity.IsVisible = this._processIdText is not null;
        var stateLabel = snapshot is null ? "Application unavailable" : RuntimeStatusLabels.GetLabel(snapshot.State);
        this._status.Text = view.Error ??
                            (snapshot?.Failure is { } failure ? $"{stateLabel} · {failure}" : snapshot?.Activity ?? stateLabel);
        var waitingStep = this._readSteps().FirstOrDefault(static step => step.State == ProcessState.WaitingForLock);
        if (view.Error is null && waitingStep is not null)
        {
            var label = RuntimeStatusLabels.GetLabel(waitingStep.State);
            this._status.Text = string.IsNullOrEmpty(waitingStep.BlockingLockKeys)
                ? $"{waitingStep.Name} · {label}"
                : $"{waitingStep.Name} · {label} ({waitingStep.BlockingLockKeys})";
        }

        if (!this._target.RunApplication && snapshot is { ScriptResult: not ScriptRunResult.NotRun })
        {
            this._status.Text += $" · Last script run: {RuntimeStatusLabels.GetLabel(snapshot.ScriptResult)}";
        }

        if (view.Error is null && waitingStep is null &&
            RuntimeStatusLabels.ElapsedText(view.Runtime, snapshot, this._target.RunApplication) is { } elapsed)
        {
            this._status.Text += $" · {elapsed}";
        }

        DesktopApp.SetCommandHint(this.StatusBadge, $"Runtime status: {snapshot?.StatusHint ?? this._status.Text}");
        if (!this._explicitSource && !this._primarySelected && this._target is { WatchLog: true, LogWatch.Primary: true } &&
            snapshot?.State is ProcessState.Running or ProcessState.Processing or ProcessState.WaitingAfterSuccess
                or ProcessState.WaitingAfterFailure or ProcessState.StartupTimedOut)
        {
            this._primarySelected = true;
            this._selectingDefault = true;
            this._outputTabs.SelectedIndex = 1;
            this._selectingDefault = false;
            return;
        }

        var console = source.IsRuntime || source.StepId is not null;
        this._filters.IsVisible = console;
        this._clear.IsVisible = source.StepId is not null;
        var filters = (this._stdout.IsChecked == true, this._stderr.IsChecked == true, this._manager.IsChecked == true);
        if (!scrollToTail && ReferenceEquals(source, this._displayedSource))
        {
            if (source.StepId is not null && filters == this._displayedFilters && SamePage(view.Output, this._displayedPage))
            {
                return;
            }

            if (!console && SameLog(view.Log, this._displayedLog))
            {
                return;
            }
        }

        this._displayedSource = source;
        this._displayedFilters = filters;
        this._displayedPage = view.Output;
        this._displayedLog = view.Log;
        OutputAnchorLine[] lines;
        if (source.StepId is not null)
        {
            var page = view.Output;
            this._metadata.Text = page is { Truncated: true } ? "Earlier output was evicted." : "";
            lines = page is null
                ? []
                : page.Entries.Where(static line => Enum.IsDefined(line.Stream))
                    .Select(line => (line, display: line.Stream switch
                        {
                            OutputStream.Stdout => (Visible: this._stdout.IsChecked == true, Prefix: StdoutLabel),
                            OutputStream.Stderr => (Visible: this._stderr.IsChecked == true, Prefix: ErrorLabel),
                            OutputStream.Manager => (Visible: this._manager.IsChecked == true, Prefix: ManagerLabel)
                        })
                    )
                    .Where(static entry => entry.display.Visible)
                    .Select(static entry => new OutputAnchorLine(entry.display.Prefix + entry.line.Text, entry.line.Sequence))
                    .ToArray();
        }
        else if (source.IsRuntime)
        {
            this._metadata.Text = "";
            lines = this._manager.IsChecked == true && snapshot is { State: ProcessState.Failed, Failure: { } runtimeFailure }
                ? [new OutputAnchorLine($"[Manager] {runtimeFailure}")]
                : [];
        }
        else
        {
            var log = view.Log;
            this._metadata.Text = log is null
                ? "Log unavailable"
                : string.Join(
                    " · ",
                    new[] { log.Status, log.Path, log.Truncated ? "Earlier lines were omitted." : null }.Where(static value
                        => value is not null
                    )
                );
            lines = log is null ? [] : log.Lines.Select(static line => new OutputAnchorLine(line)).ToArray();
        }

        if (this._displayedConsole == console && lines.SequenceEqual(this._displayedLines) && !scrollToTail)
        {
            return;
        }

        var offset = this._scroll.Offset;
        if (!this._following && this._displayedLines.Length > 0)
        {
            var lineOffset = Math.Max(0, offset.Y - OutputVerticalPadding);
            var previousIndex = Math.Clamp((int)(lineOffset / OutputLineHeight), 0, this._displayedLines.Length - 1);
            var index = OutputAnchor.Find(this._displayedLines[previousIndex], previousIndex, lines);
            if (index != previousIndex)
            {
                offset = new(offset.X, OutputVerticalPadding + index * OutputLineHeight + lineOffset % OutputLineHeight);
            }
        }

        this._displayedConsole = console;
        this._displayedLines = lines;
        this.UpdateText(offset);
    }

    private void UpdateText(Vector offset)
    {
        this._layoutPending = true;
        var version = ++this._renderVersion;
        this.SetSelection(null);
        if (this._outputContent.Children.Count > 1)
        {
            this._outputContent.Children.RemoveAt(1);
        }

        var lines = this._displayedLines;
        var stdout = this._displayedConsole ? new AnsiOutputStyle(OutputForeground) : null;
        var stderr = this._displayedConsole ? new AnsiOutputStyle(ErrorForeground) : null;
        if (lines.Length == 0)
        {
            var text = this.CreateText(new(lines, 0, lines.Length, stdout, stderr));
            text.Margin = this._chunks.Margin;
            this._chunks.ItemsSource = null;
            this._chunks.IsVisible = false;
            this._outputContent.Children.Add(text);
        }
        else
        {
            var chunks = new List<OutputChunk>();
            for (var start = 0; start < lines.Length; start += LinesPerChunk)
            {
                var count = Math.Min(LinesPerChunk, lines.Length - start);
                chunks.Add(new(lines, start, count, stdout?.Copy(), stderr?.Copy()));
                if (stdout is null || stderr is null || start + count == lines.Length)
                {
                    continue;
                }

                // Carry terminal styles across chunks without creating inlines for hidden text.
                for (var index = start; index < start + count; index++)
                {
                    var line = lines[index].Text;
                    if (!line.StartsWith(ManagerLabel, StringComparison.Ordinal) && AnsiOutputStyle.HasTerminalSequence(line))
                    {
                        (line.StartsWith(ErrorLabel, StringComparison.Ordinal) ? stderr : stdout).Append(null, line);
                    }
                }
            }

            this._chunks.ItemsSource = chunks;
            this._chunks.IsVisible = true;
        }

        Dispatcher.UIThread.Post(
            () =>
            {
                if (version != this._renderVersion)
                {
                    return;
                }

                if (this._following)
                {
                    this._scroll.ScrollToEnd();
                }
                else
                {
                    this._scroll.Offset = offset;
                }

                this._layoutPending = false;
            },
            DispatcherPriority.Loaded
        );
    }

    private SelectableTextBlock CreateText(OutputChunk chunk)
    {
        var text = new SelectableTextBlock
        {
            FontFamily = FontFamily.Parse("Consolas"),
            LineHeight = OutputLineHeight,
            TextWrapping = TextWrapping.NoWrap,
            Foreground = OutputForeground,
            SelectionBrush = OutputSelection,
            SelectionForegroundBrush = Brushes.White
        };
        if (chunk.Count == 0)
        {
            text.Text = "No output.";
        }
        else if (chunk.Stdout is null || chunk.Stderr is null || chunk.Stdout.IsDefault && chunk.Lines.Skip(chunk.Start)
                     .Take(chunk.Count)
                     .All(static line => line.Text.StartsWith(StdoutLabel, StringComparison.Ordinal) &&
                                         !AnsiOutputStyle.HasTerminalSequence(line.Text)
                     ))
        {
            text.Text = string.Join(
                Environment.NewLine,
                chunk.Lines.Skip(chunk.Start).Take(chunk.Count).Select(static line => line.Text)
            );
        }
        else
        {
            var stdout = chunk.Stdout.Copy();
            var stderr = chunk.Stderr.Copy();
            var inlines = text.Inlines!;
            for (var index = chunk.Start; index < chunk.Start + chunk.Count; index++)
            {
                if (index != chunk.Start)
                {
                    inlines.Add(new LineBreak());
                }

                var line = chunk.Lines[index].Text;
                if (line.StartsWith(ManagerLabel, StringComparison.Ordinal))
                {
                    inlines.Add(
                        new Run(AnsiOutputStyle.Strip(line)) { Foreground = ManagerForeground, FontWeight = FontWeight.Bold }
                    );
                    continue;
                }

                var isError = line.StartsWith(ErrorLabel, StringComparison.Ordinal);
                var prefixLength = (isError ? ErrorLabel : StdoutLabel).Length;
                inlines.Add(new Run(line[..prefixLength]) { Foreground = isError ? ErrorForeground : OutputForeground });
                (isError ? stderr : stdout).Append(inlines, line[prefixLength..]);
            }
        }

        text.PropertyChanged += (_, args) =>
        {
            if (args.Property == SelectableTextBlock.SelectionStartProperty ||
                args.Property == SelectableTextBlock.SelectionEndProperty)
            {
                if (text.SelectionStart != text.SelectionEnd)
                {
                    this.SetSelection(text);
                }
                else if (ReferenceEquals(this._selection, text))
                {
                    this.SetSelection(null);
                }
            }
        };
        text.DetachedFromVisualTree += (_, _) =>
        {
            if (ReferenceEquals(this._selection, text))
            {
                this.SetSelection(null);
            }
        };
        return text;
    }

    private void SetSelection(SelectableTextBlock? selection)
    {
        var previous = this._selection;
        this._selection = selection;
        if (previous is not null && !ReferenceEquals(previous, selection))
        {
            previous.ClearSelection();
        }

        this._copySelected.IsEnabled = selection is not null;
        DesktopApp.SetCommandHint(
            this._copySelected,
            selection is null ? "Select output text before copying." : "Copy the selected output to the clipboard."
        );
    }

    private static bool SamePage(OutputPage? page, OutputPage? previous)
        => ReferenceEquals(page, previous) || page is not null && previous is not null &&
            page.NewestSequence == previous.NewestSequence && page.OldestSequence == previous.OldestSequence &&
            page.Truncated == previous.Truncated && page.Entries.AsSpan().SequenceEqual(previous.Entries.AsSpan());

    private static bool SameLog(LogObservation? log, LogObservation? previous)
        => ReferenceEquals(log, previous) || log is not null && previous is not null && log.Revision == previous.Revision &&
            log.Status == previous.Status && log.Path == previous.Path && log.Truncated == previous.Truncated &&
            log.Lines.AsSpan().SequenceEqual(previous.Lines.AsSpan());

    private static string OutputText(OutputAnchorLine[] lines) => lines.Length == 0
        ? "No output."
        : string.Join(Environment.NewLine, lines.Select(static line => line.Text));

    private void SetFollowing(bool following)
    {
        this._following = following;
        this._follow.Content = following ? "Pause follow" : "Resume follow";
        DesktopApp.SetCommandHint(
            this._follow,
            following
                ? "Hold the current scroll position while new output keeps arriving."
                : "Jump to the latest output and scroll automatically as new lines arrive."
        );
        if (following)
        {
            this._scroll.ScrollToEnd();
        }
    }

    internal sealed record OutputView(
        RunSnapshot? Snapshot,
        OutputPage? Output,
        LogObservation? Log,
        string? Error = null,
        RuntimeManager? Runtime = null);

    private sealed record Source(string? StepId, string Label, bool IsRuntime = false)
    {
        public override string ToString() => this.Label;
    }

    private sealed record OutputChunk(
        OutputAnchorLine[] Lines,
        int Start,
        int Count,
        AnsiOutputStyle? Stdout,
        AnsiOutputStyle? Stderr);
}