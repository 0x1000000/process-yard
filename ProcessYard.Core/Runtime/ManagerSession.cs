using Microsoft.Extensions.Logging;
using ProcessYard.Core.Preferences;

namespace ProcessYard.Core.Runtime;

public sealed class ManagerSession : IAsyncDisposable
{
    public static Task<ManagerSession> OpenAsync(string dataDirectory, IProcessRunner runner) => OpenAsync(
        dataDirectory,
        runner,
        DefaultCatalogPath(dataDirectory),
        []
    );

    public static async Task<ManagerSession> OpenAsync(
        string dataDirectory,
        IProcessRunner runner,
        string defaultCatalogPath,
        IReadOnlyList<string> legacyCatalogPaths,
        ILoggerFactory? logging = null,
        Action<ManagerSettings>? settingsLoaded = null)
    {
        var logger = logging?.CreateLogger<ManagerSession>();
        var settingsStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        Directory.CreateDirectory(dataDirectory);
        var settings = await ManagerSettingsStore.OpenAsync(SettingsPath(dataDirectory), logging);
        settingsLoaded?.Invoke(settings);
        logger?.LogDebug(
            "Profile settings phase completed in {ElapsedMilliseconds:F1} ms",
            System.Diagnostics.Stopwatch.GetElapsedTime(settingsStarted).TotalMilliseconds
        );
        logger?.LogInformation("Profile settings loaded");
        var path = settings.DefinitionPath ?? defaultCatalogPath;
        if (settings.DefinitionPath is null && !File.Exists(path))
        {
            foreach (var legacyPath in legacyCatalogPaths)
            {
                if (File.Exists(legacyPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                    logger?.LogDebug("Migrating the legacy catalog");
                    File.Move(legacyPath, path);
                    logger?.LogInformation("Legacy catalog migrated");
                    break;
                }
            }
        }

        logger?.LogDebug("Opening the application catalog");
        var catalog = await CatalogStore.OpenAsync(path, logging: logging);
        logger?.LogDebug("Initializing the managed process runtime");
        return new ManagerSession(
            settings,
            catalog,
            new RuntimeManager(catalog, runner, settings, logging?.CreateLogger<RuntimeManager>())
        );
    }

    public static string SettingsPath(string dataDirectory) => Path.Combine(dataDirectory, ProfileFileNames.ManagerSettings);

    public static string DefaultCatalogPath(string directory) => Path.Combine(directory, ProfileFileNames.Catalog);

    private ManagerSession(ManagerSettings settings, CatalogStore catalog, RuntimeManager runtime)
    {
        this.Settings = settings;
        this.Catalog = catalog;
        this.Runtime = runtime;
    }

    public ManagerSettings Settings { get; }

    public CatalogStore Catalog { get; }

    public RuntimeManager Runtime { get; }

    public ValueTask DisposeAsync() => this.Runtime.DisposeAsync();
}