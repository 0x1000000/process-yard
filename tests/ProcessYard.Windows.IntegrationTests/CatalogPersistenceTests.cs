using ProcessYard.Core;
using ProcessYard.Core.Runtime;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class CatalogPersistenceTests
{
    [Fact]
    public async Task DefaultCatalogMigratesOnceAndPreservesItsContents()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardCatalogMigration");
        try
        {
            var legacyPath = ManagerSession.DefaultCatalogPath(directory.FullName);
            var destination = ManagerSession.DefaultCatalogPath(Path.Combine(directory.FullName, "process-yard"));
            var store = await CatalogStore.OpenAsync(legacyPath);
            await store.CommitAsync(_ => new([new("folder", "Original", null, [])], []));
            var original = await File.ReadAllBytesAsync(legacyPath);

            await using var session = await ManagerSession.OpenAsync(
                directory.FullName,
                new WindowsProcessRunner(),
                destination,
                [legacyPath]
            );
            Assert.Equal("Original", Assert.Single(session.Catalog.Current.Groups).Name);
            Assert.Equal(original, await File.ReadAllBytesAsync(destination));
            Assert.False(File.Exists(legacyPath));

            await store.CommitAsync(_ => new([new("folder", "Legacy", null, [])], []));
            await using var restarted = await ManagerSession.OpenAsync(
                directory.FullName,
                new WindowsProcessRunner(),
                destination,
                [legacyPath]
            );
            Assert.Equal("Original", Assert.Single(restarted.Catalog.Current.Groups).Name);
            Assert.True(File.Exists(legacyPath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LockedCatalogRejectsReplacementAndRemainsRetryable()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardLockedCatalog");
        try
        {
            var path = Path.Combine(directory.FullName, "managed-apps.json");
            var store = await CatalogStore.OpenAsync(path);
            var committed = await store.CommitAsync(_ => new([new("folder", "Original", null, [])], []));
            var original = await File.ReadAllBytesAsync(path);
            var changes = 0;
            var applications = new ManagedApplications(store, runtime: null);
            applications.CatalogChanged += () => changes++;

            using var cancellation = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.CommitAsync(
                    catalog =>
                    {
                        var candidate = Rename(catalog);
                        cancellation.Cancel();
                        return candidate;
                    },
                    cancellation.Token
                )
            );
            Assert.Same(committed, store.Current);
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
            Assert.Equal(0, changes);
            Assert.Equal(path, Assert.Single(Directory.GetFiles(directory.FullName)));

            using (var catalogReader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var error = await Record.ExceptionAsync(() => store.CommitAsync(Rename));
                Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
                Assert.Same(committed, store.Current);
                Assert.Equal(original, await File.ReadAllBytesAsync(path));
                Assert.Equal(0, changes);
                Assert.Equal(path, Assert.Single(Directory.GetFiles(directory.FullName)));
            }

            await store.CommitAsync(Rename);
            Assert.Equal(1, changes);
            Assert.Equal("Renamed", Assert.Single((await CatalogStore.OpenAsync(path)).Current.Groups).Name);
            Assert.Equal(path, Assert.Single(Directory.GetFiles(directory.FullName)));
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        static Catalog Rename(Catalog catalog) => CatalogEdits.SaveGroup(
            catalog,
            catalog.Groups[0] with { Name = "Renamed" },
            "folder"
        );
    }
}