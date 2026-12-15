using Avalonia.Controls;
using Microsoft.Extensions.Logging;
using ProcessYard.App.Hosting;
using ProcessYard.App.Settings;
using ProcessYard.Core;
using ProcessYard.Core.Preferences;

namespace ProcessYard.App.Workspace;

internal sealed class SettingsPageFactory(
    string settingsPath,
    string defaultCatalogPath,
    DesktopLogging? logging,
    McpServer? mcp,
    DesktopAppearance appearance)
{
    internal async Task<(ManagerSettings? Settings, string? Error)> LoadAsync()
    {
        ManagerSettings? current = null;
        string? loadError = null;

        try
        {
            current = await ManagerSettingsStore.OpenAsync(settingsPath, logging?.Factory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            logging?.Factory.CreateLogger<DesktopApp>()
                .LogError(
                    "Settings page could not load profile settings ({ErrorType}, {ErrorCode})",
                    exception.GetType().Name,
                    exception.HResult
                );
            loadError = exception.Message;
        }

        return (current, loadError);
    }

    internal SettingsPage Create(ManagerSettings? current, string? loadError, WorkspaceNavigation navigation)
    {
        var appearanceFields = appearance.CreateFields();
        AddUtilityCommands(appearanceFields, navigation);

        return new SettingsPage(
            appearance: appearanceFields,
            settings: current,
            loadError: loadError,
            defaultCatalogPath: defaultCatalogPath,
            saveSettings: async updated =>
            {
                await ManagerSettingsStore.SaveAsync(settingsPath, updated, logging?.Factory);
                return null;
            },
            logDirectory: logging?.DirectoryPath,
            logger: logging?.Factory.CreateLogger<SettingsPage>(),
            mcp: mcp
        );
    }

    private void AddUtilityCommands(StackPanel appearanceFields, WorkspaceNavigation navigation)
    {
        if (mcp?.Interactions is { } interactions)
        {
            appearanceFields.Children.Add(
                DesktopApp.Command(
                    "MCP interactions",
                    () => navigation.OpenUtilityAsync<McpInteractionPage>(() => new McpInteractionPage(interactions)),
                    hint: () => "Open the MCP interaction log to inspect calls, results, errors, and durations."
                )
            );
        }

        if (Environment.ProcessPath is { } startupExecutable)
        {
            appearanceFields.Children.Add(
                DesktopApp.Command(
                    "Windows sign-in",
                    () => navigation.OpenUtilityAsync<SignInStartupPage>(() => new SignInStartupPage(
                            startupExecutable,
                            logging?.Factory.CreateLogger<SignInStartupPage>()
                        )
                    ),
                    hint: () => "Manage automatic startup and administrator privileges at Windows sign-in."
                )
            );
        }
    }
}