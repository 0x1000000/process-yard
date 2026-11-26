using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Microsoft.Extensions.Logging;
using ProcessYard.App.Editors;
using ProcessYard.App.Workspace;
using ProcessYard.Automation;
using ProcessYard.Core;
using ProcessYard.Core.Preferences;

namespace ProcessYard.App.Settings;

internal sealed class SettingsPage : WorkspacePage
{
    private const string AuthorizationHeader = "Authorization";
    private const string BearerScheme = "Bearer";

    internal SettingsPage(
        Control appearance,
        ManagerSettings? settings,
        string? loadError,
        string defaultCatalogPath,
        Func<ManagerSettings, Task<string?>> saveSettings,
        string? logDirectory = null,
        ILogger<SettingsPage>? logger = null)
    {
        var page = new StackPanel { Spacing = 18 };
        page.Children.Add(FormCard(appearance));
        var scroller = new ScrollViewer { Content = page };
        if (settings is null)
        {
            if (loadError is not null)
            {
                page.Children.Add(FormCard(new TextBlock { Text = loadError, TextWrapping = Avalonia.Media.TextWrapping.Wrap }));
            }

            this.BuildPage("Settings", scroller, isRootPage: true);
            return;
        }

        var catalog = Section("Application storage");
        var definition = Field(
            catalog,
            "Catalog file",
            settings.DefinitionPath ?? defaultCatalogPath,
            "The JSON file that stores the application catalog. Clear the field to use the default file.",
            required: false
        );
        definition.PlaceholderText = defaultCatalogPath;
        var browse = PathPicker.Browse(
            definition,
            "Select a catalog file",
            folder: false,
            newFileName: ProfileFileNames.Catalog,
            label: "Browse..."
        );
        catalog.Children.Remove(definition);
        var fileRow = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8, Children = { definition, browse } };
        Grid.SetColumn(browse, 1);
        catalog.Children.Add(fileRow);
        var automationFields = Section("Local automation");
        var automation = new CheckBox { Content = "Enable local automation", IsChecked = settings.AutomationEnabled };
        automationFields.Children.Add(FieldLabel.WithHelp(automation, "Allow local clients to connect to the MCP endpoint."));
        var binding = Field(
            automationFields,
            "Automation binding",
            settings.Binding,
            "The HTTP loopback address and port for the local MCP endpoint.",
            required: true
        );
        binding.InnerRightContent = new TextBlock
        {
            Text = AutomationPaths.Mcp, Margin = new Thickness(8, 0), VerticalAlignment = VerticalAlignment.Center
        };
        var copyUrl = ClipboardButton.Create(
            "Copy MCP URL",
            "Copy the MCP endpoint URL.",
            () => binding.Text?.Trim().TrimEnd('/') + AutomationPaths.Mcp
        );
        copyUrl.IsEnabled = ManagerSettingsValidation.TryGetBinding(settings.Binding, out _, out _);
        binding.TextChanged += (_, _)
            => copyUrl.IsEnabled = ManagerSettingsValidation.TryGetBinding(binding.Text?.Trim() ?? "", out _, out _);
        automationFields.Children.Remove(binding);
        var bindingRow = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8, Children = { binding, copyUrl } };
        Grid.SetColumn(copyUrl, 1);
        automationFields.Children.Add(bindingRow);

        var header = new TextBlock { Text = AuthorizationHeader, VerticalAlignment = VerticalAlignment.Center };
        var copyHeader = ClipboardButton.Create(
            "Copy Authorization header name",
            "Copy the Authorization header name.",
            static () => AuthorizationHeader
        );
        var separator = new TextBlock { Text = ":", VerticalAlignment = VerticalAlignment.Center };
        var token = new TextBox { Text = settings.Token ?? "", PasswordChar = '*' };
        automationFields.Children.Add(
            new FieldLabel(token, "Bearer token", "The secret local clients use to authenticate.", required: true)
        );
        var copyToken = ClipboardButton.Create(
            "Copy bearer token",
            "Copy the Authorization header value.",
            () => string.IsNullOrEmpty(token.Text) ? null : $"{BearerScheme} {token.Text}"
        );
        var reveal = new CheckBox { Content = "Reveal bearer token" };
        reveal.IsCheckedChanged += (_, _) => token.RevealPassword = reveal.IsChecked == true;
        var regenerate = new Button { Content = "Regenerate token" };
        regenerate.Click += (_, _) =>
        {
            reveal.IsChecked = false;
            token.Text = ManagerSettingsStore.GenerateToken();
        };
        var tokenRow = new Grid
        {
            ColumnDefinitions = new("Auto,Auto,Auto,*,Auto,Auto"),
            ColumnSpacing = 8,
            Children =
            {
                header,
                copyHeader,
                separator,
                token,
                copyToken,
                regenerate
            }
        };
        Grid.SetColumn(copyHeader, 1);
        Grid.SetColumn(separator, 2);
        Grid.SetColumn(token, 3);
        Grid.SetColumn(copyToken, 4);
        Grid.SetColumn(regenerate, 5);
        automationFields.Children.Add(tokenRow);
        automationFields.Children.Add(FieldLabel.WithHelp(reveal, "Show the token on screen while this box is checked."));

        var preparation = Section("Preparation");
        var lockTimeout = Field(
            preparation,
            "Preparation lock timeout",
            PreparationLockTimeout.Format(settings.PreparationLockTimeoutTenths),
            "Maximum time a locked preparation may spend waiting and running, in HH:mm:ss.fff.",
            required: true
        );

        var retention = Section("Output retention");
        var lines = Field(
            retention,
            "Retained lines per step",
            settings.RetainedLines.ToString(CultureInfo.InvariantCulture),
            "The maximum number of output lines kept for each step.",
            required: true
        );
        var characters = Field(
            retention,
            "Retained characters per step",
            settings.RetainedCharacters.ToString(CultureInfo.InvariantCulture),
            "The maximum number of output characters kept for each step.",
            required: true
        );
        retention.Children.Add(new TextBlock { Text = "Manager settings apply after restart.", Classes = { "secondary" } });
        var logging = settings.InternalLogging ?? new InternalLoggingSettings();
        var loggingFields = Section("Internal logging");
        var loggingEnabled = new CheckBox { Content = "Enable internal logging", IsChecked = logging.Enabled };
        loggingFields.Children.Add(FieldLabel.WithHelp(loggingEnabled, "Write application diagnostics to rolling files."));
        var minimumLevel = new ComboBox
        {
            ItemsSource = Enum.GetValues<LogLevel>().Where(static level => level != LogLevel.None).ToArray(),
            SelectedItem = logging.MinimumLevel
        };
        loggingFields.Children.Add(
            new FieldLabel(minimumLevel, "Minimum level", "The lowest severity written to disk.", required: true)
        );
        loggingFields.Children.Add(minimumLevel);
        var logSize = Field(
            loggingFields,
            "File size limit (MiB)",
            logging.MaxFileSizeMiB.ToString(CultureInfo.InvariantCulture),
            "Start a new log file at this size.",
            required: true
        );
        var logCount = Field(
            loggingFields,
            "Retained log files",
            logging.RetainedFileCount.ToString(CultureInfo.InvariantCulture),
            "The number of operational log files to keep, including the active file.",
            required: true
        );
        if (logDirectory is not null)
        {
            loggingFields.Children.Add(
                new SelectableTextBlock { Text = logDirectory, TextWrapping = Avalonia.Media.TextWrapping.Wrap }
            );
        }

        loggingFields.Children.Add(
            new TextBlock
            {
                Text = "Changes apply after restart. Errors before settings load are always logged.",
                Classes = { "secondary" }
            }
        );
        var status = new SelectableTextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var save = new Button { Content = "Save", IsDefault = true };
        this.BuildPage("Settings", scroller, save, status, isRootPage: true);
        this.TrackChanges(
            definition,
            automation,
            binding,
            token,
            lines,
            characters,
            lockTimeout,
            loggingFields
        );
        save.Click += async (_, _) =>
        {
            if (!int.TryParse(lines.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lineLimit) || !int.TryParse(
                    characters.Text,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var characterLimit
                ))
            {
                logger?.LogWarning("Settings save rejected because output retention limits are invalid");
                status.Text = "Enter whole numbers for the retention limits.";
                return;
            }

            if (minimumLevel.SelectedItem is not LogLevel level ||
                !int.TryParse(logSize.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) || !int.TryParse(
                    logCount.Text,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var count
                ))
            {
                logger?.LogWarning("Settings save rejected because internal logging fields are invalid");
                status.Text = "Choose a log level and enter whole numbers for log size and retention.";
                return;
            }

            if (!PreparationLockTimeout.TryParse(lockTimeout.Text, out var lockTimeoutTenths))
            {
                status.Text = PreparationLockTimeout.ValidationMessage;
                return;
            }

            var catalogPath = definition.Text?.Trim();
            var candidate = new ManagerSettings(
                automation.IsChecked == true,
                binding.Text?.Trim() ?? "",
                token.Text,
                lineLimit,
                characterLimit,
                string.IsNullOrEmpty(catalogPath) || string.Equals(
                    catalogPath,
                    defaultCatalogPath,
                    StringComparison.OrdinalIgnoreCase
                )
                    ? null
                    : catalogPath,
                new(loggingEnabled.IsChecked == true, level, size, count)
            )
            {
                PreparationLockTimeoutTenths = lockTimeoutTenths
            };
            if (ManagerSettingsValidation.Validate(candidate) is { } error)
            {
                logger?.LogWarning("Settings save rejected by profile validation");
                status.Text = error;
                return;
            }

            this.IsSaving = true;
            save.IsEnabled = false;
            regenerate.IsEnabled = false;
            try
            {
                var saveError = await saveSettings(candidate);
                reveal.IsChecked = false;
                status.Text = saveError ?? "Settings saved. Restart ProcessYard to apply them.";
                if (saveError is null)
                {
                    this.TrackChanges(
                        definition,
                        automation,
                        binding,
                        token,
                        lines,
                        characters,
                        lockTimeout,
                        loggingFields
                    );
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                status.Text = exception.Message;
            }
            finally
            {
                this.IsSaving = false;
                save.IsEnabled = true;
                regenerate.IsEnabled = true;
            }
        };

        StackPanel Section(string title)
        {
            var fields = new StackPanel
            {
                Spacing = 8, Children = { new TextBlock { Text = title, Classes = { "section-title" } } }
            };
            page.Children.Add(FormCard(fields));
            return fields;
        }

        static TextBox Field(Panel fields, string label, string value, string hint, bool required)
        {
            var input = new TextBox { Text = value };
            fields.Children.Add(new FieldLabel(input, label, hint, required));
            fields.Children.Add(input);
            return input;
        }
    }
}