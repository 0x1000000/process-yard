using ProcessYard.App.Actions;
using Avalonia.Controls;
using ProcessYard.App.Actions.Enums;
using ProcessYard.App.Actions.Models;
using ProcessYard.App.Actions.Services;
using ProcessYard.App.Workspace;
using ProcessYard.Core;
using ProcessYard.Core.Runtime;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class CatalogActionServiceTests
{
    [Fact]
    public async Task EditorRestoresSavingStateWhenSaveThrows()
    {
        var savingStates = new List<bool>();
        var failure = new IOException("Synthetic write failure.");

        var actual = await Assert.ThrowsAsync<IOException>(() => DefinitionEditorActions.SaveAsync(
                () =>
                {
                    Assert.True(Assert.Single(savingStates));
                    return Task.FromException(failure);
                },
                savingStates.Add
            )
        );

        Assert.Same(failure, actual);
        Assert.Equal(new[] { true, false }, savingStates);
    }

    [Fact]
    public async Task RootAndNestedFolderCountEachIncludedTargetOnce()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardFolderCounts");
        try
        {
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "catalog.json"));
            var outer = new Group("outer", "Outer", null, []);
            var inner = new Group("inner", "Inner", new(outer.Id), []);
            var app = new Entry(
                "app",
                "App",
                null,
                new(inner.Id),
                [new("step", "Complete", "exit 0")],
                RunApplication: false
            );
            var link = new Entry("alias", null, app.Id, new(inner.Id), []);
            var excluded = app with
            {
                Id = "excluded", Name = "Excluded", GroupBehavior = new(inner.Id, IncludeInFolderActions: false)
            };
            await store.CommitAsync(_ => new([outer, inner], [app, link, excluded]));
            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), new());
            var service = new CatalogActionService(runtime);

            foreach (var folderId in new[] { null, outer.Id, inner.Id })
            {
                Assert.Equal(
                    new LifecycleAvailability(1, 0, 0),
                    service.DescribeLifecycle(CatalogActionSubject.Folder(folderId))
                );
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task OpenUrlUsesCurrentLinkTargetOnlyWhileRunning()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardUrlAction");
        try
        {
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "catalog.json"));
            var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
            var launch = new Launch(
                "launch",
                "Launch",
                executable,
                ["hold", "exit"],
                Monitoring: MonitoringMode.StartupReadiness,
                StartupKeyword: new("ready:"),
                StartupTimeoutSeconds: 10
            );
            var app = new Entry(
                "app",
                "App",
                null,
                null,
                [],
                LaunchStep: launch
            ) { Url = "https://example.invalid/current" };
            var link = new Entry("alias", null, "app", null, []);
            await store.CommitAsync(_ => new([], [app, link]));
            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), new());
            var service = new CatalogActionService(runtime);
            var launched = new List<Uri>();

            await service.OpenUrlAsync(store, link.Id, Launch, CancellationToken.None);
            Assert.Empty(launched);

            var timeout = TimeSpan.FromSeconds(20);
            Assert.True((await runtime.StartAsync(link.Id).WaitAsync(timeout)).Succeeded);
            await service.OpenUrlAsync(store, link.Id, Launch, CancellationToken.None);
            await runtime.StopAsync(link.Id).WaitAsync(timeout);

            await service.OpenUrlAsync(store, link.Id, Launch, CancellationToken.None);
            await store.CommitAsync(_ => new([], [app]));
            await service.OpenUrlAsync(store, link.Id, Launch, CancellationToken.None);

            Assert.Equal(new Uri("https://example.invalid/current"), Assert.Single(launched));

            Task<bool> Launch(Uri uri)
            {
                launched.Add(uri);
                return Task.FromResult(true);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StartRechecksGroupAndLinkAfterTheirDefinitionsDisappear()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardStaleAction");
        try
        {
            var store = await CatalogStore.OpenAsync(Path.Combine(directory.FullName, "catalog.json"));
            var group = new Group("folder", "Folder", null, []);
            var app = new Entry(
                "app",
                "App",
                null,
                new("folder"),
                [new("step", "Complete", "exit 0")],
                RunApplication: false
            );
            var link = new Entry("alias", null, "app", null, []);
            await store.CommitAsync(_ => new([group], [app, link]));
            await using var runtime = new RuntimeManager(store, new WindowsProcessRunner(), new());
            var service = new CatalogActionService(runtime);
            var folder = CatalogActionSubject.Folder(group.Id);
            var occurrence = CatalogActionSubject.Entry(link.Id);
            Assert.Equal(
                "Start Restart Stop CreateApplication CreateGroup AddLink CreateGroupFile LinkGroupFile",
                Ids(CatalogActionService.GroupMenuActions(null, store, runtime, Dispatch))
            );
            Assert.Equal(
                "Start Restart Stop CreateApplication CreateGroup AddLink Edit Delete",
                Ids(CatalogActionService.GroupMenuActions(group, store, runtime, Dispatch))
            );
            Assert.Equal(
                "Start Restart Stop Edit CreateLink Copy MoveToGroup CopyToGroup Delete",
                Ids(
                    CatalogActionService.EntryMenuActions(
                        app,
                        app,
                        store,
                        runtime,
                        Dispatch,
                        "All applications"
                    )
                )
            );
            var linkActions = CatalogActionService.EntryMenuActions(
                link,
                app,
                store,
                runtime,
                Dispatch,
                "All applications"
            );
            Assert.Equal("Start Restart Stop Edit Copy MoveToGroup CopyToGroup Delete", Ids(linkActions));
            Assert.Equal("Edit link", linkActions.Single(action => action.Id == CatalogActionId.Edit).Label);
            Assert.All(linkActions, action => Assert.Equal(occurrence, action.Subject));
            Assert.Equal(1, service.ReadCount(folder, CatalogActionId.Start));
            Assert.Equal(1, service.ReadCount(occurrence, CatalogActionId.Start));

            await store.CommitAsync(_ => new([], [app with { GroupBehavior = null }]));
            await service.ExecuteLifecycleAsync(folder, CatalogActionId.Start, CancellationToken.None);
            await service.ExecuteLifecycleAsync(occurrence, CatalogActionId.Start, CancellationToken.None);

            Assert.Equal(0, service.ReadCount(folder, CatalogActionId.Start));
            Assert.Equal(0, service.ReadCount(occurrence, CatalogActionId.Start));
            Assert.Equal(1, service.ReadCount(CatalogActionSubject.Entry(app.Id), CatalogActionId.Start));

            static string Ids(IReadOnlyList<CatalogAction> actions) => string.Join(" ", actions.Select(action => action.Id));

            static Task Dispatch(CatalogActionSubject subject, CatalogActionId id)
                => throw new InvalidOperationException($"Description unexpectedly invoked {id} on {subject}.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MoveDoesNotCommitAfterCancelOrDestinationRemoval(bool removeDestination)
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardAction");
        try
        {
            var path = Path.Combine(directory.FullName, "managed-apps.json");
            await File.WriteAllTextAsync(
                path,
                """
                {"groups":[{"id":"destination","name":"Destination"}],
                 "applications":[{"id":"app","name":"App","runApplication":false,"preparationSteps":[{"id":"step","name":"Complete","script":"exit 0"}]}]}
                """
            );
            var store = await CatalogStore.OpenAsync(path);

            await CatalogActionService.ExecuteDestinationAsync(
                store,
                "app",
                CatalogActionId.MoveToGroup,
                "All applications",
                ChooseAsync,
                CancellationToken.None
            );

            Assert.Null(Assert.Single(store.Current.Applications).GroupBehavior?.GroupId);

            async Task<int?> ChooseAsync(IReadOnlyList<(string? Id, string Label)> destinations)
            {
                Assert.Equal(("destination", "Destination (destination)"), Assert.Single(destinations));
                if (!removeDestination)
                {
                    return null;
                }

                await store.CommitAsync(static catalog => catalog with { Groups = [] });
                return 0;
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void TrayRefreshShowsCurrentCountsAndHidesEmptyLifecycleGroup()
    {
        var menu = new NativeMenu();
        var separator = new NativeMenuItemSeparator();
        var counts = new LifecycleAvailability(4, 2, 3);
        var dispatched = new List<CatalogActionId>();
        var refresh = TrayLifecycleMenu.Add(menu, () => CatalogActionService.Describe(counts, "Start"), ExecuteAsync, separator);

        var items = menu.Items.OfType<NativeMenuItem>().Where(static item => item is not NativeMenuItemSeparator).ToArray();
        Assert.Equal(new[] { "Start (4)", "Restart (2)", "Stop (3)" }, items.Select(static item => item.Header));
        Assert.All(items, static item => Assert.True(item.IsVisible));
        Assert.True(separator.IsVisible);
        ((INativeMenuItemExporterEventsImplBridge)items[1]).RaiseClicked();
        Assert.Equal(CatalogActionId.Restart, Assert.Single(dispatched));

        counts = default;
        refresh();

        Assert.All(items, static item => Assert.False(item.IsVisible));
        Assert.False(separator.IsVisible);

        Task ExecuteAsync(CatalogActionId id)
        {
            dispatched.Add(id);
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData("Start", "Lifecycle", "Inline")]
    [InlineData("CreateApplication", "Creation", "Inline")]
    [InlineData("CreateGroup", "Creation", "Overflow")]
    [InlineData("AddLink", "Creation", "Overflow")]
    [InlineData("CreateGroupFile", "GroupFiles", "Inline")]
    [InlineData("ReloadGroupFile", "Management", "Overflow")]
    [InlineData("Copy", "Management", "Overflow")]
    [InlineData("MoveToGroup", "Management", "Overflow")]
    [InlineData("CopyToGroup", "Management", "Hidden")]
    [InlineData("OpenUrl", "Management", "AfterName")]
    public void CatalogActionKeepsItsGroupAndGridPlacement(string action, string group, string placement)
    {
        var id = Enum.Parse<CatalogActionId>(action);

        Assert.Equal(Enum.Parse<CatalogActionGroup>(group), CatalogActionService.GroupFor(id));
        Assert.Equal(Enum.Parse<GridActionPlacement>(placement), CatalogActionService.GridPlacementFor(id));
    }

    [Theory]
    [InlineData("CreateApplication", false, false)]
    [InlineData("CreateGroup", true, true)]
    [InlineData("Edit", true, false)]
    [InlineData("MoveToGroup", false, true)]
    [InlineData("CopyToGroup", true, false)]
    public void CatalogActionClassifiesMenuVisibility(string action, bool itemMenu, bool gridOverflow)
    {
        var id = Enum.Parse<CatalogActionId>(action);

        Assert.Equal(itemMenu, CatalogActionService.IsVisibleInMenu(id, isGridOverflow: false));
        Assert.Equal(gridOverflow, CatalogActionService.IsVisibleInMenu(id, isGridOverflow: true));
    }

    [Fact]
    public void LifecycleDescriptionPreservesOrderAndCounts()
    {
        var actions = CatalogActionService.Describe(new LifecycleAvailability(2, 1, 3), "Run");

        Assert.Equal(
            new LifecycleAction[]
            {
                new(CatalogActionId.Start, "Run", 2, LifecycleAppearance.Start),
                new(CatalogActionId.Restart, "Restart", 1, LifecycleAppearance.Restart),
                new(CatalogActionId.Stop, "Stop", 3, LifecycleAppearance.Stop)
            },
            actions
        );
    }
}