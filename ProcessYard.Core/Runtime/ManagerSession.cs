using ProcessYard.Core.Preferences;

namespace ProcessYard.Core.Runtime;

public sealed class ManagerSession : IAsyncDisposable
{
    public static Task<ManagerSession> OpenAsync(string dataDirectory, IProcessRunner runner) =>
        OpenAsync(dataDirectory, runner, DefaultCatalogPath(dataDirectory), []);

    public static async Task<ManagerSession> OpenAsync(
        string dataDirectory,
        IProcessRunner runner,
        string defaultCatalogPath,
        IReadOnlyList<string> legacyCatalogPaths)
    {
        Directory.CreateDirectory(dataDirectory);
        var settings = await ManagerSettingsStore.OpenAsync(SettingsPath(dataDirectory));
        var path = settings.DefinitionPath ?? defaultCatalogPath;
        if (settings.DefinitionPath is null && !File.Exists(path))
        {
            foreach (var legacyPath in legacyCatalogPaths)
            {
                if (File.Exists(legacyPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                    File.Move(legacyPath, path);
                    break;
                }
            }
        }
        var catalog = await CatalogStore.OpenAsync(path);
        return new ManagerSession(settings, catalog, new RuntimeManager(catalog, runner, settings));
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
