using ProcessYard.App.Editors;
using ProcessYard.Core;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class CatalogDragDropTests
{
    [Fact]
    public async Task DropPreviewRestrictsMovesToTheOwningFile()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardDropScope");
        try
        {
            var primary = Path.Combine(directory.FullName, "managed-apps.json");
            var source = Path.Combine(directory.FullName, "linked.json");
            await File.WriteAllTextAsync(
                primary,
                """
                {"groups":[{"id":"local","name":"Local"}],"applications":[]}
                """
            );
            await File.WriteAllTextAsync(
                source,
                """
                {
                  "namespace":"project",
                  "groups":[{"id":"root","name":"Root"},{"id":"child","name":"Child","groupBehavior":{"groupId":"root"}}],
                  "applications":[{"id":"script","name":"Script","groupBehavior":{"groupId":"root"},"runApplication":false,
                    "preparationSteps":[{"id":"prep","name":"Prepare","script":"exit 0"}]}]
                }
                """
            );
            var store = await CatalogStore.OpenAsync(primary);
            await store.AddGroupFileAsync(source, permanent: false);
            Assert.False(CatalogDragDrop.CanDrop(store, false, "project:script", "local", CatalogDropPosition.Into));
            Assert.False(CatalogDragDrop.CanDrop(store, true, "local", "project:root", CatalogDropPosition.Into));
            Assert.False(CatalogDragDrop.CanDrop(store, true, "project:root", null, CatalogDropPosition.Into));
            Assert.True(CatalogDragDrop.CanDrop(store, false, "project:script", "project:child", CatalogDropPosition.Into));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void PreviewRejectsCyclesAndAcceptsValidCrossKindDrops()
    {
        var parent = new Group("parent", "Parent", null, []);
        var child = new Group("child", "Child", new("parent"), []);
        var grandchild = new Group("grandchild", "Grandchild", new("child"), []);
        var app = new Entry(
            "parent",
            "Script",
            null,
            null,
            [new("prep", "Prep", "exit 0")],
            RunApplication: false
        );
        var catalog = new Catalog([parent, child, grandchild], [app]);

        Assert.False(CatalogDragDrop.CanDrop(catalog, true, parent.Id, child.Id, CatalogDropPosition.Into));
        Assert.False(CatalogDragDrop.CanDrop(catalog, true, parent.Id, grandchild.Id, CatalogDropPosition.Before));
        Assert.True(CatalogDragDrop.CanDrop(catalog, true, child.Id, null, CatalogDropPosition.Into));
        Assert.True(CatalogDragDrop.CanDrop(catalog, false, app.Id, parent.Id, CatalogDropPosition.Into));
    }
}