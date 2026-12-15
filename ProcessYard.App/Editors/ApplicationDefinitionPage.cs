using ProcessYard.App.Actions;
using System.Collections.Immutable;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Threading;
using ProcessYard.App.Actions.Services;
using ProcessYard.App.Workspace;
using ProcessYard.Core;
using ProcessYard.Core.Validation;

namespace ProcessYard.App.Editors;

internal sealed class ApplicationDefinitionPage : WorkspacePage
{
    internal ApplicationDefinitionPage(
        Catalog catalog,
        Entry entry,
        string? originalId,
        Func<Entry, Task<string?>> saveDraft,
        string? defaultDirectory = null,
        string? groupNamespace = null)
    {
        var general = Section();
        var nameFields = new StackPanel { Spacing = EditFormSpacing.LabelSpacing };
        var idFields = new StackPanel { Spacing = EditFormSpacing.LabelSpacing };
        var name = Field(nameFields, "Name", entry.Name, "The name shown in the application list.", required: true);
        var id = Field(
            idFields,
            "ID",
            CatalogIds.Local(entry.Id),
            "Use a unique ID for links and automation. Allowed characters are letters, digits, dots, underscores, and hyphens.",
            required: true
        );
        idFields.Children.Remove(id);
        idFields.Children.Add(DefinitionIdField.WithPrefix(id, groupNamespace));
        var identity = new Grid
        {
            ColumnDefinitions = new("*,*"),
            ColumnSpacing = EditFormSpacing.SectionSpacing,
            Children = { nameFields, idFields }
        };
        Grid.SetColumn(idFields, 1);
        general.Children.Add(identity);
        var description = Field(
            general,
            "Description",
            entry.Description,
            "Notes shown in the application's details.",
            required: false,
            multiline: true
        );
        var placement = new PlacementFields(catalog, entry.GroupBehavior, entry.AutoStart);
        general.Children.Add(placement);
        var preparation = new PreparationFields(entry.PreparationSteps, defaultDirectory) { Margin = new Thickness(12) };

        var application = Section();
        var cleanup = new PreparationFields(entry.CleanupSteps, defaultDirectory, cleanup: true) { Margin = new Thickness(12) };
        var run = new CheckBox { Content = "Run application", IsChecked = entry.RunApplication };
        application.Children.Add(
            FieldLabel.WithHelp(
                run,
                "Enable to launch the configured executable after preparation. Turn off to use the entry for scripts without launching a program."
            )
        );
        var launch = entry.LaunchStep ?? new("launch", "Launch", null, [], WorkingDirectory: defaultDirectory);
        var launchName = Field(
            application,
            "Launch step name",
            launch.Name,
            "Label shown next to Main run in the output picker.",
            requiredWhenEnabled: true
        );
        var launchId = Field(
            application,
            "Launch step ID",
            launch.Id,
            "An ID unique among this application's steps.",
            requiredWhenEnabled: true
        );
        var url = Field(
            application,
            "Application URL",
            entry.Url,
            "Enter a full HTTP or HTTPS URL. ProcessYard offers a browser shortcut when the app reaches Running.",
            required: false
        );
        var launchFields = new StackPanel { Spacing = application.Spacing, Margin = EditFormSpacing.BeforeField };
        application.Children.Add(launchFields);
        var executable = Field(
            launchFields,
            "Executable",
            launch.Executable,
            "Enter the program path. Put its command-line options in Arguments.",
            requiredWhenEnabled: true
        );
        var browseExecutable = PathPicker.Browse(
            executable,
            "Browse for executable",
            folder: false,
            "Select an existing file for Executable."
        );
        launchFields.Children.Add(browseExecutable);
        var inheritElevation = new CheckBox { Content = ElevationFieldText.Label, IsChecked = launch.InheritElevation };
        launchFields.Children.Add(FieldLabel.WithHelp(inheritElevation, ElevationFieldText.Hint));
        var launchDirectory = Field(
            launchFields,
            "Working directory",
            launch.WorkingDirectory,
            "Relative paths used by the program resolve from this folder.",
            required: false
        );
        var browseLaunchDirectory = PathPicker.Browse(
            launchDirectory,
            "Browse for working directory",
            folder: true,
            "Select the working directory where relative paths resolve."
        );
        launchFields.Children.Add(browseLaunchDirectory);
        var initialArguments = launch.Arguments.IsDefaultOrEmpty ? "" : string.Join("\n", launch.Arguments);
        var arguments = Field(
            launchFields,
            "Arguments",
            initialArguments,
            "Enter one command-line argument per line.",
            required: false,
            multiline: true
        );
        var environment = Field(
            launchFields,
            "Environment overrides",
            EnvironmentFields.Format(launch.Environment),
            "Set variables for the launched program, one NAME=value per line. A value here overrides the inherited value. Use NAME= to pass an empty value.",
            required: false,
            multiline: true
        );
        var shutdown = Choice(
            launchFields,
            "Shutdown mode",
            launch.Shutdown,
            "CtrlBreak sends a console break signal. CloseWindow asks the app's main window to close. Exit command sends a line to the process. ProcessYard can force the process to stop if it stays open."
        );
        shutdown.ItemTemplate = new FuncDataTemplate<Core.ShutdownMode>(static (mode, _) => new TextBlock
            {
                Text = mode == Core.ShutdownMode.SendStdinLine ? "Exit command" : mode.ToString()
            }
        );
        var exitCommandFields = new StackPanel { Spacing = launchFields.Spacing };
        var exitCommand = Field(
            exitCommandFields,
            "Exit command",
            launch.ExitCommand,
            "Send this line to the process when you click Stop.",
            requiredWhenEnabled: true
        );
        launchFields.Children.Add(exitCommandFields);
        var monitoring = Choice(
            launchFields,
            "Output monitoring",
            launch.EffectiveMonitoring,
            "None skips keyword checks. Startup readiness waits for the startup keyword. Continuous processing watches for processing, success, and failure markers while the app runs."
        );
        var enableStandardInput = new CheckBox { Content = "Enable stdin input", IsChecked = launch.EnableStandardInput };
        launchFields.Children.Add(
            FieldLabel.WithHelp(enableStandardInput, "Allow MCP clients to send lines of text to this process.")
        );
        var readinessFields = new StackPanel { Spacing = application.Spacing, Margin = EditFormSpacing.BeforeField };
        readinessFields.Children.Add(new TextBlock { Text = "Startup readiness", Classes = { "section-title" } });
        var timeout = Field(
            readinessFields,
            "Readiness timeout (seconds)",
            launch.StartupTimeoutSeconds?.ToString(CultureInfo.InvariantCulture),
            "How long to wait for the startup keyword before reporting a timeout.",
            requiredWhenEnabled: true
        );
        var startup = MarkerFields(
            readinessFields,
            "Startup keyword",
            launch.StartupKeyword,
            "Case-sensitive console text that tells ProcessYard the program is ready, such as Now listening on:.",
            required: true
        );
        launchFields.Children.Add(readinessFields);
        var continuousFields = new StackPanel { Spacing = application.Spacing, Margin = EditFormSpacing.BeforeField };
        continuousFields.Children.Add(new TextBlock { Text = "Processing markers", Classes = { "section-title" } });
        var success = MarkerFields(
            continuousFields,
            "Success keyword",
            launch.Success,
            "Case-sensitive console text that marks work as successful and changes the app's status to Waiting after success.",
            required: true
        );
        var failure = MarkerFields(
            continuousFields,
            "Error keyword",
            launch.Error,
            "Case-sensitive console text that marks work as failed and changes the app's status to Waiting after failure.",
            required: false
        );
        var processing = MarkerFields(
            continuousFields,
            "Processing keyword",
            launch.Processing,
            "Case-sensitive console text that marks the start of work and changes the app's status to Processing.",
            required: false
        );
        launchFields.Children.Add(continuousFields);
        run.IsCheckedChanged += (_, _) => RefreshLaunch();
        monitoring.SelectionChanged += (_, _) => RefreshLaunchSections();
        shutdown.SelectionChanged += (_, _) => RefreshLaunchSections();
        RefreshLaunch();

        var watcher = Section();
        var watch = new CheckBox { Content = "Watch log file", IsChecked = entry.WatchLog };
        watcher.Children.Add(
            FieldLabel.WithHelp(
                watch,
                "Add a Log tab that follows the most recently modified file matching the folder and filename mask below."
            )
        );
        var watchFields = Section();
        watcher.Children.Add(watchFields);
        var log = entry.LogWatch ?? new LogWatch("log", "", "*.log");
        watchFields.Children.Add(new TextBlock { Text = "File matching", Classes = { "section-title" } });
        var folder = Field(
            watchFields,
            "Absolute folder",
            log.Folder,
            "Enter the full path to the folder to watch.",
            requiredWhenEnabled: true
        );
        var browseLogFolder = PathPicker.Browse(
            folder,
            "Browse for log folder",
            folder: true,
            "Select the folder that contains the logs to watch."
        );
        watchFields.Children.Add(browseLogFolder);
        var mask = Field(
            watchFields,
            "Filename mask",
            log.Mask,
            "The filename pattern used to find log files, such as *.log.",
            requiredWhenEnabled: true
        );
        var polling = Field(
            watchFields,
            "Fallback polling interval (seconds)",
            log.PollingSeconds.ToString(CultureInfo.InvariantCulture),
            "Check for log changes at this interval if file notifications miss them. Enter 0 to disable fallback polling.",
            requiredWhenEnabled: true
        );
        watchFields.Children.Add(
            new TextBlock { Text = "Retention and display", Classes = { "section-title" }, Margin = EditFormSpacing.BeforeField }
        );
        var retention = Field(
            watchFields,
            "Retained log lines",
            log.RetainedLines.ToString(CultureInfo.InvariantCulture),
            "Keep this many recent lines in the Log tab.",
            requiredWhenEnabled: true
        );
        var primary = new CheckBox { Content = "Use log as primary output", IsChecked = log.Primary };
        var primaryLabel = FieldLabel.WithHelp(
            primary,
            "Automatically switch to the watched Log tab when the app starts running. Console output is still available."
        );
        primaryLabel.Margin = EditFormSpacing.BeforeField;
        watchFields.Children.Add(primaryLabel);
        watch.IsCheckedChanged += (_, _) => RefreshWatcher();
        RefreshWatcher();

        string[] labels = ["General", "Preparation", "Launch", "Log Watcher", "Cleanup"];
        string[] icons = ["Element4", "Code", "Play", "DocumentText", "Code"];
        Panel[] panels = [general, preparation, application, watcher, cleanup];
        var sections = labels.Select((label, index) => Tab(label, panels[index])).ToArray();
        var cleanupIndex = sections.Length - 1;
        var withoutCleanup = sections[..cleanupIndex];
        var initial = panels.Select(panel => Inputs(panel).Select(InputValue).ToArray()).ToArray();
        var errors = new HashSet<int>();
        var pendingHeaders = new bool[sections.Length];
        var fieldFeedback = new List<(int Section, FieldFeedback Feedback)>();
        WatchField(
            0,
            idFields,
            id,
            () => CatalogValidation.IsValidId(id.Text?.Trim() ?? "")
                ? null
                : "Enter an ID using letters, digits, dots, underscores, or hyphens."
        );
        WatchField(0, nameFields, name, () => string.IsNullOrWhiteSpace(name.Text) ? "Enter a name." : null);
        WatchField(
            2,
            application,
            url,
            () => Optional(url) is { } value && (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
                                                 (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                                                 uri.Host.Length == 0)
                ? "Enter an absolute HTTP or HTTPS URL."
                : null
        );
        WatchField(
            2,
            launchFields,
            executable,
            () => run.IsChecked == true && string.IsNullOrWhiteSpace(executable.Text) ? "Enter an executable path." : null
        );
        WatchField(
            2,
            launchFields,
            environment,
            () => run.IsChecked == true && !EnvironmentFields.TryRead(environment.Text, launch.Environment, out _)
                ? EnvironmentFields.InvalidOverride
                : null
        );
        WatchField(
            2,
            exitCommandFields,
            exitCommand,
            () => run.IsChecked == true && shutdown.SelectedItem is Core.ShutdownMode.SendStdinLine &&
                  !CatalogValidation.IsValidExitCommand(exitCommand.Text)
                ? "Enter a non-blank exit command on one line."
                : null
        );
        WatchField(
            2,
            readinessFields,
            timeout,
            () => run.IsChecked == true && monitoring.SelectedItem is MonitoringMode.StartupReadiness &&
                  (!int.TryParse(timeout.Text, out var seconds) || seconds <= 0)
                ? "Enter a positive timeout."
                : null
        );
        WatchField(
            3,
            watchFields,
            folder,
            () => watch.IsChecked == true && !Path.IsPathFullyQualified(folder.Text?.Trim() ?? "") &&
                  !(defaultDirectory is not null &&
                    folder.Text?.Trim().StartsWith(defaultDirectory, StringComparison.OrdinalIgnoreCase) == true)
                ? "Enter an absolute folder path."
                : null
        );
        WatchField(
            3,
            watchFields,
            mask,
            () => watch.IsChecked == true && string.IsNullOrWhiteSpace(mask.Text) ? "Enter a filename mask." : null
        );
        WatchField(
            3,
            watchFields,
            polling,
            () => watch.IsChecked == true && (!int.TryParse(polling.Text, out var seconds) || seconds < 0)
                ? "Enter zero or a positive interval."
                : null
        );
        WatchField(
            3,
            watchFields,
            retention,
            () => watch.IsChecked == true && (!int.TryParse(retention.Text, out var count) || count <= 0)
                ? "Enter a positive line count."
                : null
        );
        for (var index = 0; index < panels.Length; index++)
        {
            if (index == 1 || index == cleanupIndex)
            {
                continue;
            }

            var sectionIndex = index;
            foreach (var control in Inputs(panels[index]))
            {
                switch (control)
                {
                    case TextBox text:
                        text.TextChanged += (_, _) => SectionChanged(sectionIndex);
                        break;
                    case CheckBox check:
                        check.IsCheckedChanged += (_, _) => SectionChanged(sectionIndex);
                        break;
                    case ComboBox combo:
                        combo.SelectionChanged += (_, _) => SectionChanged(sectionIndex);
                        break;
                }
            }
        }

        preparation.Changed += () => SectionChanged(1);
        UpdateHeaders();

        var tabs = new TabControl { ItemsSource = run.IsChecked == true ? sections : withoutCleanup, SelectedIndex = 0 };
        cleanup.Changed += () => SectionChanged(cleanupIndex);
        run.IsCheckedChanged += (_, _) =>
        {
            var selected = tabs.SelectedIndex;
            tabs.ItemsSource = run.IsChecked == true ? sections : withoutCleanup;
            tabs.SelectedIndex = selected == cleanupIndex && run.IsChecked != true ? 2 : Math.Max(0, selected);
        };
        var message = new SelectableTextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var save = new Button { Content = "Save", IsDefault = true };
        this.BuildPage(originalId is null ? "Create application" : "Edit application", tabs, save, message);
        this.TrackChanges(panels);
        save.Click += async (_, _) => await DefinitionEditorActions.SaveAsync(
            SaveAsync,
            saving =>
            {
                this.IsSaving = saving;
                save.IsEnabled = !saving;
            }
        );

        async Task SaveAsync()
        {
            var section = 0;
            try
            {
                section = 1;
                var steps = preparation.Read();
                section = 2;
                var running = run.IsChecked == true;
                if (!EnvironmentFields.TryRead(environment.Text, launch.Environment, out var overrides))
                {
                    throw new ArgumentException(EnvironmentFields.InvalidOverride);
                }

                var mode = (MonitoringMode)monitoring.SelectedItem!;
                var shutdownMode = (Core.ShutdownMode)shutdown.SelectedItem!;
                var argumentText = (arguments.Text ?? "").Replace("\r\n", "\n", StringComparison.Ordinal);
                var launchDraft = launch with
                {
                    Name = launchName.Text?.Trim() ?? "",
                    Id = launchId.Text?.Trim() ?? "",
                    Executable = Optional(executable),
                    WorkingDirectory = Optional(launchDirectory),
                    Arguments
                    = argumentText == initialArguments ? launch.Arguments :
                    argumentText.Length == 0 ? [] : argumentText.Split('\n').ToImmutableArray(),
                    Environment = overrides,
                    InheritElevation = inheritElevation.IsChecked == true,
                    EnableStandardInput = enableStandardInput.IsChecked == true,
                    Shutdown = shutdownMode,
                    ExitCommand = shutdownMode == Core.ShutdownMode.SendStdinLine ? exitCommand.Text : null,
                    Monitoring = mode,
                    StartupKeyword = mode == MonitoringMode.StartupReadiness ? startup() : null,
                    StartupTimeoutSeconds
                    = mode == MonitoringMode.StartupReadiness
                        ? running ? ReadNumber(timeout, "Readiness timeout", optional: true) :
                        int.TryParse(timeout.Text, out var dormantTimeout) ? dormantTimeout : launch.StartupTimeoutSeconds
                        : null,
                    Success = mode == MonitoringMode.ContinuousProcessing ? success() : null,
                    Error = mode == MonitoringMode.ContinuousProcessing ? failure() : null,
                    Processing = mode == MonitoringMode.ContinuousProcessing ? processing() : null
                };
                section = 3;
                var watching = watch.IsChecked == true;
                var logDraft = log with
                {
                    Folder = folder.Text?.Trim() ?? "",
                    Mask = mask.Text?.Trim() ?? "",
                    PollingSeconds
                    = watching ? ReadNumber(polling, "Polling interval")!.Value :
                    int.TryParse(polling.Text, out var dormantPolling) ? dormantPolling : log.PollingSeconds,
                    RetainedLines = watching ? ReadNumber(retention, "Retained log lines")!.Value :
                    int.TryParse(retention.Text, out var dormantRetention) ? dormantRetention : log.RetainedLines,
                    Primary = primary.IsChecked == true
                };
                section = cleanupIndex;
                var cleanupSteps = cleanup.Read();
                var candidate = entry with
                {
                    Id = CatalogIds.Qualify(groupNamespace, id.Text?.Trim() ?? ""),
                    Name = name.Text?.Trim() ?? "",
                    Description = Optional(description),
                    Url = Optional(url),
                    GroupBehavior = placement.Value,
                    AutoStart = placement.AutoStart,
                    PreparationSteps = steps,
                    CleanupSteps = cleanupSteps,
                    RunApplication = running,
                    LaunchStep = launchDraft,
                    WatchLog = watching,
                    LogWatch = !watching && entry.LogWatch is null && logDraft == log ? null : logDraft
                };
                CatalogValidation.Validate(
                    CatalogEdits.SaveEntry(catalog, candidate, originalId),
                    allowQualifiedIds: true,
                    allowSourcePaths: true
                );
                var error = await saveDraft(candidate);
                if (error is null)
                {
                    this.IsSaving = false;
                    this.Finish(true);
                }
                else
                {
                    message.Text = error;
                }
            }
            catch (CatalogValidationException exception)
            {
                int SectionFor(string field) => field.Contains("logWatch", StringComparison.OrdinalIgnoreCase)
                    ? 3
                    :
                    field.Contains("preparation", StringComparison.OrdinalIgnoreCase)
                        ? 1
                        :
                        field.Contains("cleanupSteps", StringComparison.OrdinalIgnoreCase)
                            ?
                            (run.IsChecked == true ? cleanupIndex : 2)
                            : field.Contains("launch", StringComparison.OrdinalIgnoreCase) || field.EndsWith(
                                ".url",
                                StringComparison.OrdinalIgnoreCase
                            )
                                ? 2
                                : 0;

                var affected = exception.Errors.Select(error => SectionFor(error.Field)).Distinct().Order().ToArray();
                errors.Clear();
                errors.UnionWith(affected);
                UpdateHeaders();
                tabs.SelectedIndex = affected.FirstOrDefault();
                message.Text = exception.Message;
            }
            catch (ArgumentException exception)
            {
                errors.Add(section);
                UpdateHeaders();
                tabs.SelectedIndex = section == cleanupIndex && run.IsChecked != true ? 2 : section;
                message.Text = exception.Message;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException
                                                  or InvalidDataException)
            {
                message.Text = exception.Message;
            }
            finally
            {
                this.IsSaving = false;
                save.IsEnabled = true;
            }
        }

        ;

        void WatchField(int section, Panel parent, TextBox field, Func<string?> validate)
            => fieldFeedback.Add((section, new(parent, field, validate, () => SectionChanged(section))));

        void SectionChanged(int section)
        {
            errors.Remove(section);
            foreach (var feedback in fieldFeedback.Where(item => item.Section == section))
            {
                feedback.Feedback.Refresh();
            }

            if (!pendingHeaders[section])
            {
                pendingHeaders[section] = true;
                // Let the control redraw before updating the tab's change marker.
                Dispatcher.UIThread.Post(
                    () =>
                    {
                        pendingHeaders[section] = false;
                        UpdateHeader(section);
                    },
                    DispatcherPriority.Background
                );
            }
        }

        void UpdateHeaders()
        {
            for (var index = 0; index < sections.Length; index++)
            {
                UpdateHeader(index);
            }
        }

        void UpdateHeader(int index)
        {
            var modified = !initial[index].SequenceEqual(Inputs(panels[index]).Select(InputValue));
            var invalid = errors.Contains(index) || (index == 1 && preparation.HasVisitedErrors) ||
                          (index == cleanupIndex && cleanup.HasVisitedErrors) ||
                          fieldFeedback.Any(item => item.Section == index && item.Feedback.HasError);
            int? count = index == 1 ? preparation.StepCount : index == cleanupIndex ? cleanup.StepCount : null;
            var markers = (modified ? " *" : "") + (invalid ? " (error)" : "");
            var countedLabel = count is { } stepCount ? new CountedLabel(labels[index], stepCount, markers) : null;
            var caption = countedLabel?.Caption ?? labels[index] + markers;
            if (Avalonia.Automation.AutomationProperties.GetName(sections[index]) == caption)
            {
                return;
            }

            sections[index].Header = countedLabel is null
                ? InterfaceIcon.Label(icons[index], caption)
                : InterfaceIcon.Label(icons[index], countedLabel);
            Avalonia.Automation.AutomationProperties.SetName(sections[index], caption);
        }

        void RefreshLaunch()
        {
            var running = run.IsChecked == true;
            launchName.IsEnabled = launchId.IsEnabled = browseExecutable.IsEnabled = browseLaunchDirectory.IsEnabled = running;
            foreach (var input in Inputs(launchFields))
            {
                input.IsEnabled = running;
            }

            RefreshLaunchSections();
        }

        void RefreshLaunchSections()
        {
            exitCommandFields.IsVisible = shutdown.SelectedItem is Core.ShutdownMode.SendStdinLine;
            readinessFields.IsVisible = monitoring.SelectedItem is MonitoringMode.StartupReadiness;
            continuousFields.IsVisible = monitoring.SelectedItem is MonitoringMode.ContinuousProcessing;
        }

        void RefreshWatcher()
        {
            var watching = watch.IsChecked == true;
            browseLogFolder.IsEnabled = watching;
            foreach (var input in Inputs(watchFields))
            {
                input.IsEnabled = watching;
            }
        }
    }

    private static IEnumerable<Control> Inputs(Panel panel) => panel.Children.SelectMany(static control => control switch
        {
            Panel nested => Inputs(nested),
            Expander { Content: Panel body } => Inputs(body),
            TextBox or CheckBox or ComboBox => [control],
            _ => []
        }
    );

    private static object? InputValue(Control control) => control switch
    {
        TextBox text => text.Text ?? "",
        CheckBox check => check.IsChecked,
        ComboBox combo => combo.SelectedItem,
        _ => null
    };

    private static StackPanel Section() => new() { Margin = new Thickness(12), Spacing = EditFormSpacing.LabelSpacing };

    private static TabItem Tab(string name, Control content)
        => new()
        {
            Header = name, Content = new ScrollViewer { Content = FormCard(content), Padding = new Thickness(0, 10, 0, 0) }
        };

    private static string? Optional(TextBox field) => string.IsNullOrWhiteSpace(field.Text) ? null : field.Text.Trim();

    private static TextBox Field(
        Panel panel,
        string label,
        string? text,
        string hint,
        bool? required = null,
        bool multiline = false,
        bool requiredWhenEnabled = false)
    {
        var field = new TextBox { Text = text, AcceptsReturn = multiline, MinHeight = multiline ? 65 : 0 };
        panel.Children.Add(
            new FieldLabel(field, label, hint, required, requiredWhenEnabled)
            {
                Margin = panel.Children.Count == 0 ? default : EditFormSpacing.BeforeField
            }
        );
        panel.Children.Add(field);
        return field;
    }

    private static ComboBox Choice<T>(Panel panel, string label, T selected, string hint) where T : struct, Enum
    {
        var field = new ComboBox
        {
            ItemsSource = Enum.GetValues<T>(), SelectedItem = selected, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        panel.Children.Add(new FieldLabel(field, label, hint) { Margin = EditFormSpacing.BeforeField });
        panel.Children.Add(field);
        return field;
    }

    private static Func<Marker?> MarkerFields(Panel panel, string label, Marker? initial, string hint, bool required)
    {
        var text = Field(
            panel,
            label,
            initial?.Text,
            hint,
            required ? null : false,
            requiredWhenEnabled: required
        );
        var stream = Choice(
            panel,
            $"{label} stream",
            initial?.Stream ?? MarkerStream.Both,
            "Choose where ProcessYard looks for this keyword: standard output, standard error, or both."
        );
        return () => text.Text is { Length: > 0 } value ? new(value, (MarkerStream)stream.SelectedItem!) : null;
    }

    private static int? ReadNumber(TextBox field, string label, bool optional = false)
    {
        if (optional && string.IsNullOrWhiteSpace(field.Text))
        {
            return null;
        }

        return int.TryParse(field.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new ArgumentException($"{label} must be a whole number.");
    }
}