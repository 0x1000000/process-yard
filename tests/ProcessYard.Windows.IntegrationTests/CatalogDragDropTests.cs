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
            var other = Path.Combine(directory.FullName, "other.json");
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
            const string otherContents = """{"groups":[{"id":"other","name":"Other"}],"applications":[]}""";
            await File.WriteAllTextAsync(other, otherContents);
            await store.AddGroupFileAsync(source, permanent: true);
            await store.AddGroupFileAsync(other, permanent: true);
            Assert.False(CatalogDragDrop.CanDrop(store, false, "project:script", "local", CatalogDropPosition.Into));
            Assert.False(CatalogDragDrop.CanDrop(store, true, "local", "project:root", CatalogDropPosition.Into));
            Assert.False(CatalogDragDrop.CanDrop(store, true, "project:root", null, CatalogDropPosition.Into));
            Assert.True(CatalogDragDrop.CanDrop(store, false, "project:script", "project:child", CatalogDropPosition.Into));
            Assert.False(CatalogDragDrop.CanDrop(store, true, "project:root", "other", CatalogDropPosition.Into));
            Assert.False(CatalogDragDrop.CanDrop(store, true, "project:child", "other", CatalogDropPosition.After));
            Assert.True(CatalogDragDrop.CanDrop(store, true, "project:root", "other", CatalogDropPosition.After));

            var sourceContents = await File.ReadAllTextAsync(source);
            await store.ReorderGroupFileAsync("project:root", "other", CatalogDropPosition.After);
            var reopened = await CatalogStore.OpenAsync(primary);
            string[] expectedOrder = ["local", "other", "project:root"];
            Assert.Equal(expectedOrder, RootIds(store));
            Assert.Equal(expectedOrder, RootIds(reopened));
            Assert.Equal(sourceContents, await File.ReadAllTextAsync(source));
            Assert.Equal(otherContents, await File.ReadAllTextAsync(other));
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        static IEnumerable<string> RootIds(CatalogStore store)
            => store.Current.Groups.Where(static group => group.GroupBehavior?.GroupId is null).Select(static group => group.Id);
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
