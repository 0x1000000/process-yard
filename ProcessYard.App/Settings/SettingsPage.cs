using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using ProcessYard.App.Editors;
using ProcessYard.App.Hosting;
using ProcessYard.App.Workspace;
using ProcessYard.Automation;
using ProcessYard.Core;
using ProcessYard.Core.Preferences;

namespace ProcessYard.App.Settings;

internal sealed class SettingsPage : WorkspacePage
{
    private const string AuthorizationHeader = "Authorization";
    private const string BearerScheme = "Bearer";
    private const int MinimumMcpPort = 1;
    private const int MaxMcpPortDigits = 5;
    private const double McpPortInputWidth = 76;
    private const string InvalidMcpPort = "Enter a whole TCP port number from 1 through 65535.";

    internal SettingsPage(
        Control appearance,
        ManagerSettings? settings,
        string? loadError,
        string defaultCatalogPath,
        Func<ManagerSettings, Task<string?>> saveSettings,
        string? logDirectory = null,
        ILogger<SettingsPage>? logger = null,
        McpServer? mcp = null)
    {
        var page = new StackPanel { Spacing = 18 };
        var scroller = new ScrollViewer { Content = page };
        if (settings is null)
        {
            page.Children.Add(FormCard(appearance));
            if (loadError is not null)
            {
                page.Children.Add(FormCard(new TextBlock { Text = loadError, TextWrapping = Avalonia.Media.TextWrapping.Wrap }));
            }

            this.BuildPage("Settings", scroller, isRootPage: true);
            return;
        }

        var catalog = Section("Application Storage");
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
            hint: "Select the JSON file to use as the application catalog.",
            newFileName: ProfileFileNames.Catalog,
            label: "Browse..."
        );
        catalog.Children.Remove(definition);
        var fileRow = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8, Children = { definition, browse } };
        Grid.SetColumn(browse, 1);
        catalog.Children.Add(fileRow);
        var automationFields = Section("Local automation (MCP)");
        var automation = new CheckBox { Content = "Start MCP when ProcessYard launches", IsChecked = settings.AutomationEnabled };
        automationFields.Children.Add(
            FieldLabel.WithHelp(
                automation,
                "Controls whether the MCP listener starts automatically with ProcessYard. Save and restart ProcessYard to apply the preference."
            )
        );
        var savedSettings = settings;
        Action? refreshMcpControls = null;
        if (mcp is not null)
        {
            var start = new Button { Content = "Start MCP" };
            var stop = new Button { Content = "Stop MCP" };
            var listenerStatus = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
            var listenerHint = new TextBlock { Classes = { "secondary" }, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
            automationFields.Children.Add(
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { start, stop, listenerStatus } }
            );
            automationFields.Children.Add(listenerHint);
            start.Click += async (_, _) =>
            {
                if (!this.HasChanges && !this.IsSaving && !mcp.IsChanging)
                {
                    await mcp.StartAsync(savedSettings);
                }
            };
            stop.Click += async (_, _) =>
            {
                if (!this.HasChanges && !this.IsSaving && !mcp.IsChanging)
                {
                    await mcp.StopAsync();
                }
            };
            refreshMcpControls = RefreshListener;
            this.AttachedToVisualTree += (_, _) =>
            {
                mcp.Changed += ServerChanged;
                RefreshListener();
            };
            this.DetachedFromVisualTree += (_, _) => mcp.Changed -= ServerChanged;
            RefreshListener();

            void ServerChanged() => Dispatcher.UIThread.Post(RefreshListener);

            void RefreshListener()
            {
                var state = mcp.Status.State;
                var canControlListener = !this.HasChanges && !this.IsSaving;
                var hasValidToken = ManagerSettingsValidation.IsValidToken(savedSettings.Token);
                start.IsVisible = stop.IsVisible = canControlListener;
                listenerHint.Text = this.IsSaving
                    ? "Saving settings…"
                    :
                    this.HasChanges
                        ? "Save or revert your edits to use the MCP controls."
                        :
                        !hasValidToken
                            ? "Enter and save a valid bearer token, then start MCP."
                            :
                            mcp.HasPendingListenerSettings(savedSettings)
                                ?
                                "Restart the MCP listener to apply saved connection settings."
                                : null;
                listenerHint.IsVisible = listenerHint.Text is not null;
                start.IsEnabled = !mcp.IsChanging && state != McpListenerState.Listening && hasValidToken;
                stop.IsEnabled = !mcp.IsChanging && state == McpListenerState.Listening;
                listenerStatus.Text = mcp.IsChanging ? "Updating…" : McpServerStatus.Label(state);
            }
        }

        var mcpStatus = mcp?.Status;
        var hasBinding = ManagerSettingsValidation.TryGetBinding(settings.Binding, out var address, out var savedPort);
        var loopback = address ?? IPAddress.Loopback;
        var port = new TextBox
        {
            Text = hasBinding ? savedPort.ToString(CultureInfo.InvariantCulture) : "",
            Width = McpPortInputWidth,
            MaxLength = MaxMcpPortDigits
        };
        automationFields.Children.Add(
            new FieldLabel(
                port,
                "MCP TCP port",
                "The TCP port for the local MCP endpoint. The listener uses the saved port the next time it starts.",
                required: true
            )
        );
        var host = loopback.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{loopback}]" : loopback.ToString();
        var prefix = $"{Uri.UriSchemeHttp}://{host}:";
        var endpointPrefix = new TextBlock { Text = prefix, VerticalAlignment = VerticalAlignment.Center };
        var endpointSuffix = new TextBlock { Text = AutomationPaths.Mcp, VerticalAlignment = VerticalAlignment.Center };
        var copyUrl = ClipboardButton.Create(
            "Copy MCP URL",
            "Copy the local MCP endpoint URL to paste into your client configuration.",
            () => TryGetPort(out var number) ? BindingFor(number) + AutomationPaths.Mcp : null
        );
        var testPort = new Button { Content = "Test port", VerticalAlignment = VerticalAlignment.Center };
        var portStatus = new TextBlock
        {
            Classes = { "secondary" },
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis
        };
        var portRow = new Grid
        {
            ColumnDefinitions = new("Auto,Auto,Auto,Auto,Auto,*"),
            ColumnSpacing = 8,
            Children =
            {
                endpointPrefix,
                port,
                endpointSuffix,
                copyUrl,
                testPort,
                portStatus
            }
        };
        Grid.SetColumn(port, 1);
        Grid.SetColumn(endpointSuffix, 2);
        Grid.SetColumn(copyUrl, 3);
        Grid.SetColumn(testPort, 4);
        Grid.SetColumn(portStatus, 5);
        automationFields.Children.Add(portRow);
        port.TextChanging += (_, _) =>
        {
            if (port.Text is { } input &&
                (input.Length > MaxMcpPortDigits || input.Any(static digit => !char.IsAsciiDigit(digit))))
            {
                port.Text = new string(input.Where(char.IsAsciiDigit).Take(MaxMcpPortDigits).ToArray());
            }
        };
        port.TextChanged += (_, _) => RefreshPortControls();
        RefreshPortControls();
        testPort.Click += (_, _) =>
        {
            if (TryGetPort(out var number))
            {
                var endpoint = new IPEndPoint(loopback, number);
                portStatus.Text = mcpStatus is { State: McpListenerState.Listening } && endpoint.Equals(mcpStatus.Endpoint)
                    ? "In use by ProcessYard"
                    : TestPort(endpoint);
            }
        };

        bool TryGetPort(out int number)
            => int.TryParse(port.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
               number is >= MinimumMcpPort and <= IPEndPoint.MaxPort;

        string BindingFor(int number) => prefix + number.ToString(CultureInfo.InvariantCulture);

        void RefreshPortControls()
        {
            copyUrl.IsEnabled = testPort.IsEnabled = TryGetPort(out _);
            portStatus.Text = testPort.IsEnabled ? null : InvalidMcpPort;
        }

        var header = new TextBlock { Text = AuthorizationHeader, VerticalAlignment = VerticalAlignment.Center };
        var copyHeader = ClipboardButton.Create(
            "Copy Authorization header name",
            "Copy Authorization for the client's header-name field.",
            static () => AuthorizationHeader
        );
        var separator = new TextBlock { Text = ":", VerticalAlignment = VerticalAlignment.Center };
        var token = new TextBox { Text = settings.Token ?? "", PasswordChar = '*' };
        automationFields.Children.Add(
            new FieldLabel(
                token,
                "Bearer token",
                "The saved credential for all MCP sessions. Clients send it in the Authorization header.",
                required: true
            )
        );
        var copyToken = ClipboardButton.Create(
            "Copy bearer token",
            "Copy the full Bearer value for the client's Authorization header.",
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

        var retention = Section("Output retention");
        var lines = Field(
            retention,
            "Retained lines per step",
            settings.RetainedLines.ToString(CultureInfo.InvariantCulture),
            "Set the maximum number of lines retained per step. Older output is dropped when either retention limit is reached.",
            required: true
        );
        var characters = Field(
            retention,
            "Retained characters per step",
            settings.RetainedCharacters.ToString(CultureInfo.InvariantCulture),
            "Set the maximum number of characters retained per step. Older output is dropped when either retention limit is reached.",
            required: true
        );
        retention.Children.Add(new TextBlock { Text = "Manager settings apply after restart.", Classes = { "secondary" } });

        page.Children.Add(FormCard(appearance));

        var logging = settings.InternalLogging ?? new InternalLoggingSettings();
        var loggingFields = Section("Internal Logging");
        var loggingEnabled = new CheckBox { Content = "Enable internal logging", IsChecked = logging.Enabled };
        loggingFields.Children.Add(FieldLabel.WithHelp(loggingEnabled, "Save ProcessYard diagnostics to rotating files."));
        var minimumLevel = new ComboBox
        {
            ItemsSource = Enum.GetValues<LogLevel>().Where(static level => level != LogLevel.None).ToArray(),
            SelectedItem = logging.MinimumLevel
        };
        loggingFields.Children.Add(
            new FieldLabel(minimumLevel, "Minimum level", "Record this severity and anything more severe.", required: true)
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
            "Keep this many diagnostic files, including the one being written.",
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

        var preparation = Section("Preparation");
        var lockTimeout = Field(
            preparation,
            "Preparation lock timeout",
            PreparationLockTimeout.Format(settings.PreparationLockTimeoutTenths),
            "Set the total time a step with lock keys can spend waiting for the keys and running after it acquires them. Enter the duration as HH:mm:ss.fff.",
            required: true
        );

        var status = new SelectableTextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var save = new Button { Content = "Save", IsDefault = true };
        this.BuildPage("Settings", scroller, save, status, isRootPage: true);
        var captureSaveBaseline = this.TrackChanges(
            refreshMcpControls,
            definition,
            automation,
            port,
            token,
            lines,
            characters,
            lockTimeout,
            loggingFields
        );
        save.Click += async (_, _) =>
        {
            if (this.IsSaving)
            {
                return;
            }

            if (!TryGetPort(out var mcpPort))
            {
                status.Text = InvalidMcpPort;
                return;
            }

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
                BindingFor(mcpPort),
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
            ) { PreparationLockTimeoutTenths = lockTimeoutTenths };
            if (ManagerSettingsValidation.Validate(candidate) is { } error)
            {
                logger?.LogWarning("Settings save rejected by profile validation");
                status.Text = error;
                return;
            }

            var acceptSavedBaseline = captureSaveBaseline();
            this.IsSaving = true;
            refreshMcpControls?.Invoke();
            save.IsEnabled = false;
            regenerate.IsEnabled = false;
            try
            {
                var saveError = await saveSettings(candidate);
                reveal.IsChecked = false;
                status.Text = saveError ?? "Settings saved. Restart ProcessYard to apply settings outside the MCP connection.";
                if (saveError is null)
                {
                    savedSettings = candidate;
                    acceptSavedBaseline();
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                status.Text = exception.Message;
            }
            finally
            {
                this.IsSaving = false;
                refreshMcpControls?.Invoke();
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

    private static string TestPort(IPEndPoint endpoint)
    {
        try
        {
            using var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            socket.ExclusiveAddressUse = true;
            socket.Bind(endpoint);
            socket.Listen();
            return "Available";
        }
        catch (SocketException exception) when (McpServerStatus.IsPortError(exception))
        {
            return exception.SocketErrorCode == SocketError.AddressAlreadyInUse ? "Port in use" : "Cannot bind to port";
        }
    }
}