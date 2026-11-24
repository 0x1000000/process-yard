using System.Text.Json;
using Xunit;

namespace ProcessYard.Core.Tests;

public sealed class CatalogTransactionTests
{
    [Fact]
    public async Task SavingPrimaryDefinitionsPreservesGroupFileReferences()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardCatalog");
        var path = Path.Combine(directory.FullName, "managed-apps.json");
        try
        {
            const string referencePath = "../billing/process-yard.json";
            await File.WriteAllTextAsync(
                path,
                $$"""
                  {"groups":[],"applications":[],"groupReferences":[{"path":"{{referencePath}}"}]}
                  """
            );
            var store = await CatalogStore.OpenAsync(path);
            await store.CommitAsync(catalog => CatalogEdits.SaveGroup(catalog, new("local", "Local", null, [])));

            using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            var reference = Assert.Single(saved.RootElement.GetProperty("groupReferences").EnumerateArray());
            Assert.Equal(referencePath, reference.GetProperty("path").GetString());
            Assert.Equal("local", Assert.Single((await CatalogStore.OpenAsync(path)).Current.Groups).Id);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FailedFileReplacementDoesNotPublishCandidate()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardCatalog");
        var path = Path.Combine(directory.FullName, "managed-apps.json");
        try
        {
            await File.WriteAllTextAsync(path, """{"groups":[],"applications":[]}""");
            var store = await CatalogStore.OpenAsync(path);
            await using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var failure = await Record.ExceptionAsync(()
                    => store.CommitAsync(catalog => CatalogEdits.SaveGroup(catalog, new("local", "Local", null, [])))
                );
                Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());
            }

            Assert.Empty(store.Current.Groups);
            Assert.Empty((await CatalogStore.OpenAsync(path)).Current.Groups);
            Assert.Equal(path, Assert.Single(Directory.GetFiles(directory.FullName)));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ConcurrentEditsPreserveBothChangesOnDisk()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardCatalog");
        var path = Path.Combine(directory.FullName, "managed-apps.json");
        try
        {
            var store = await CatalogStore.OpenAsync(path);
            await Task.WhenAll(
                Enumerable.Range(0, 12)
                    .Select(index => store.CommitAsync(catalog => CatalogEdits.SaveGroup(
                                catalog,
                                new($"g{index}", $"Group {index}", null, [])
                            )
                        )
                    )
            );
            var persisted = (await CatalogStore.OpenAsync(path)).Current;

            Assert.Equal(
                Enumerable.Range(0, 12).Select(static index => $"g{index}").Order(),
                persisted.Groups.Select(static group => group.Id).Order()
            );
            Assert.Equal(
                store.Current.Groups.Select(static group => group.Id),
                persisted.Groups.Select(static group => group.Id)
            );
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void RenameRetargetsLinksAndDeletingAnActiveLinkKeepsTheTarget()
    {
        var preparation = new Preparation("prepare", "Prepare", "exit 0");
        var target = new Entry(
            "app",
            "Application",
            null,
            null,
            [preparation],
            RunApplication: false
        );
        var alias = new Entry("alias", null, "APP", null, []);
        var renamed = CatalogEdits.SaveEntry(new([], [target, alias]), target with { Id = "new-app" }, "app");

        Assert.Equal("new-app", renamed.Applications[1].TargetId);
        Assert.Throws<InvalidOperationException>(() => CatalogEdits.DeleteEntry(renamed, "new-app", static _ => true));
        var remaining = CatalogEdits.DeleteEntry(renamed, "alias", static _ => true);
        Assert.Equal("new-app", Assert.Single(remaining.Applications).Id);
    }

    [Fact]
    public void CopyRegeneratesIdentitiesAndRetainsDormantConfiguration()
    {
        var original = new Entry(
            "source",
            "Source",
            null,
            null,
            [new("prep", "Prepare", "exit 0")],
            RunApplication: false,
            LaunchStep: new("launch", "Launch", "test.exe", ["two words"]),
            LogWatch: new("watch", @"C:\Logs", "*.log")
        );
        var copy = CatalogEdits.CopyApplication(new([], [original]), "source").Applications[1];

        Assert.NotEqual(original.Id, copy.Id);
        Assert.False(copy.RunApplication);
        Assert.False(copy.WatchLog);
        Assert.Equal(original.PreparationSteps[0] with { Id = copy.PreparationSteps[0].Id }, copy.PreparationSteps[0]);
        Assert.NotEqual("prep", copy.PreparationSteps[0].Id);
        Assert.NotNull(copy.LaunchStep);
        Assert.NotNull(copy.LogWatch);
        Assert.Equal(original.LaunchStep! with { Id = copy.LaunchStep.Id }, copy.LaunchStep);
        Assert.Equal(original.LogWatch! with { Id = copy.LogWatch.Id }, copy.LogWatch);
        Assert.NotEqual("launch", copy.LaunchStep.Id);
        Assert.NotEqual("watch", copy.LogWatch.Id);
    }
}