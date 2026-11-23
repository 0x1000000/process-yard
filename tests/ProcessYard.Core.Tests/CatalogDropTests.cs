using ProcessYard.Core.Validation;
using Xunit;

namespace ProcessYard.Core.Tests;

public sealed class CatalogDropTests
{
    [Fact]
    public void ApplicationCanMoveIntoGroupWithTheSameId()
    {
        var group = new Group("shared", "Group", null, []);
        var app = new Entry(
            "shared",
            "Script",
            null,
            null,
            [new("prep", "Prep", "exit 0")],
            RunApplication: false
        );
        var moved = CatalogEdits.MoveRelative(new([group], [app]), false, app.Id, group.Id, CatalogDropPosition.Into);

        CatalogValidation.Validate(moved);
        Assert.Equal(group.Id, Assert.Single(moved.Applications).GroupBehavior?.GroupId);
        Assert.Equal(group, Assert.Single(moved.Groups));
    }

    [Fact]
    public async Task RelativeDropReordersInBothDirectionsAndRejectsDescendantCycle()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardCatalogDrop");
        var path = Path.Combine(directory.FullName, "catalog.json");
        try
        {
            var store = await CatalogStore.OpenAsync(path);
            var parent = new Group("parent", "Parent", null, []);
            var child = new Group("child", "Child", new("parent"), []);
            var first = new Entry(
                "first",
                "First",
                null,
                new("parent"),
                [new("prep", "Prep", "exit 0")],
                RunApplication: false
            );
            var second = first with { Id = "second", Name = "Second" };
            await store.CommitAsync(_ => new([parent, child], [first, second]));
            await store.CommitAsync(doc => CatalogEdits.MoveRelative(doc, false, "first", "second", CatalogDropPosition.After));
            Assert.Equal(new[] { "second", "first" }, store.Current.Applications.Select(static item => item.Id));
            await store.CommitAsync(doc => CatalogEdits.MoveRelative(doc, false, "first", "second", CatalogDropPosition.Before));
            Assert.Equal(new[] { "first", "second" }, store.Current.Applications.Select(static item => item.Id));
            await store.CommitAsync(doc => CatalogEdits.MoveRelative(doc, false, "second", "child", CatalogDropPosition.Into));
            Assert.Equal("child", store.Current.Applications[1].GroupBehavior?.GroupId);

            var bytes = await File.ReadAllBytesAsync(path);
            await Assert.ThrowsAsync<CatalogValidationException>(()
                => store.CommitAsync(doc => CatalogEdits.MoveRelative(doc, true, "parent", "child", CatalogDropPosition.Into))
            );
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            Assert.Null(store.Current.Groups[0].GroupBehavior?.GroupId);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}