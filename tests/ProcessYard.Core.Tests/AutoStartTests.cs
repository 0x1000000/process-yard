using System.Text.Json;
using ProcessYard.Core.Validation;
using Xunit;

namespace ProcessYard.Core.Tests;

public sealed class AutoStartTests
{
    [Fact]
    public void VisitsVisibleTreeOrderAndResumesInsideDetachedSubtrees()
    {
        var parent = new Group(Id: "parent", Name: "Parent", GroupBehavior: null, PreparationSteps: []) { AutoStart = true };
        var covered = parent with { Id = "covered", GroupBehavior = new("PARENT") };
        var detached = parent with
        {
            Id = "detached", GroupBehavior = new("covered", IncludeInFolderActions: false), AutoStart = false
        };
        var next = parent with { Id = "next" };
        var root = new Entry(Id: "root", Name: "Root", TargetId: null, GroupBehavior: null, PreparationSteps: [])
        {
            AutoStart = true
        };
        var child = root with { Id = "child", GroupBehavior = new("covered") };
        var independent = root with { Id = "independent", GroupBehavior = new("covered", IncludeInFolderActions: false) };
        var nested = root with { Id = "nested", GroupBehavior = new("detached") };
        var topology = new CatalogTopology(new([parent, next, covered, detached], [nested, child, independent, root]));

        Assert.Equal(
            [("root", false), ("parent", true), ("independent", false), ("nested", false), ("next", true)],
            topology.AutoStartItems()
        );
        Assert.Equal(covered, topology.AutoStartAncestor(child.GroupBehavior));
        Assert.Null(topology.AutoStartAncestor(nested.GroupBehavior));
    }

    [Fact]
    public void SavedChildSettingTakesEffectWhenParentIsDisabled()
    {
        var parent = new Group(Id: "parent", Name: "Parent", GroupBehavior: null, PreparationSteps: []) { AutoStart = true };
        var child = new Entry(Id: "app", Name: "App", TargetId: null, GroupBehavior: new("parent"), PreparationSteps: [])
        {
            AutoStart = true
        };
        var json = JsonSerializer.Serialize(new Catalog([parent], [child]), ProcessYardJson.Default.Catalog);
        var saved = Assert.IsType<Catalog>(JsonSerializer.Deserialize(json, ProcessYardJson.Default.Catalog));

        Assert.Equal([("parent", true)], new CatalogTopology(saved).AutoStartItems());

        var updated = saved with { Groups = [parent with { AutoStart = false }] };
        Assert.Equal([("app", false)], new CatalogTopology(updated).AutoStartItems());
    }

    [Fact]
    public void LinksParticipateOnlyThroughGroupStart()
    {
        var group = new Group(Id: "group", Name: "Group", GroupBehavior: null, PreparationSteps: []) { AutoStart = true };
        var app = new Entry(
            Id: "app",
            Name: "App",
            TargetId: null,
            GroupBehavior: null,
            PreparationSteps: [new("step", "Step", "exit 0")],
            RunApplication: false
        );
        var link = new Entry(Id: "link", Name: null, TargetId: app.Id, GroupBehavior: new(group.Id), PreparationSteps: []);
        var topology = new CatalogTopology(new([group], [app, link]));

        Assert.Equal([("group", true)], topology.AutoStartItems());
        Assert.Equal(app, Assert.Single(topology.FolderStart(group.Id).Children).Work?.Target);

        var error = Assert.Throws<CatalogValidationException>(()
            => CatalogValidation.Validate(new([group], [app, link with { AutoStart = true }]))
        );
        Assert.Equal("applications[link].autoStart", Assert.Single(error.Errors).Field);
    }
}