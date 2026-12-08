using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using ProcessYard.Core;
using ProcessYard.Core.Runtime;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class LinkedGroupFileTests
{
    [Fact]
    public async Task SavingLinkedRootCommitsNamespaceAndGroupChangesTogether()
    {
        using var temporary = new TestFiles();
        var source = temporary.Repository("project");
        await using var session = await ManagerSession.OpenAsync(temporary.Profile, new WindowsProcessRunner());
        await session.Catalog.AddGroupFileAsync(source, permanent: true);
        var link = Assert.Single(session.Catalog.GroupFiles);
        var document = session.Catalog.GetDocumentCatalog(link.RootId);
        var root = Assert.Single(document.Groups);
        await session.Runtime.SaveLinkedRootAsync(
            link.RegistrationId,
            root with { Id = "project:renamed", Name = "Updated" },
            "",
            document
        );

        var reloaded = await CatalogStore.OpenAsync(temporary.Primary);
        var savedRoot = Assert.Single(reloaded.Current.Groups);
        Assert.Equal(("renamed", "Updated"), (savedRoot.Id, savedRoot.Name));
        Assert.Null(Assert.Single(reloaded.GroupFiles).Namespace);
        var persisted = await File.ReadAllBytesAsync(source);
        await session.Catalog.CommitAsync(catalog => CatalogEdits.SaveGroup(catalog, new("collision", "Primary", null, [])));
        var current = session.Catalog.GetDocumentCatalog(savedRoot.Id);
        await Assert.ThrowsAsync<InvalidDataException>(() => session.Runtime.SaveLinkedRootAsync(
                link.RegistrationId,
                savedRoot with { Id = "collision", Name = "Unsaved" },
                "",
                current
            )
        );
        Assert.Equal(persisted, await File.ReadAllBytesAsync(source));
        Assert.Equal("Updated", session.Catalog.GetDocumentCatalog("renamed").Groups[0].Name);
    }

    [Fact]
    public async Task FilesWithoutNamespacesKeepLocalIdsAndRejectCrossFileCollisions()
    {
        using var temporary = new TestFiles();
        var store = await CatalogStore.OpenAsync(temporary.Primary);
        var source = temporary.Repository("first");
        await File.WriteAllTextAsync(source, """{"groups":[{"id":"first","name":"First"}],"applications":[]}""");
        var other = temporary.Repository("second");
        await File.WriteAllTextAsync(other, """{"groups":[{"id":"second","name":"Second"}],"applications":[]}""");
        await store.AddGroupFileAsync(source, permanent: true);
        await store.AddGroupFileAsync(other, permanent: true);

        var reopened = await CatalogStore.OpenAsync(temporary.Primary);
        Assert.Equal(["first", "second"], reopened.Current.Groups.Select(static group => group.Id));
        Assert.Equal(source, reopened.GetGroupFile("first")?.Path);
        await reopened.CommitAsync("first", catalog => RenameRoot(catalog, "Updated"));
        await Assert.ThrowsAsync<InvalidDataException>(()
            => reopened.CommitAsync(catalog => CatalogEdits.SaveGroup(catalog, new("first", "Collision", null, [])))
        );
        await Assert.ThrowsAsync<InvalidDataException>(() => reopened.CommitAsync(
                "first",
                catalog => CatalogEdits.SaveGroup(catalog, new("second", "Collision", new("first"), []))
            )
        );

        var saved = await CatalogStore.OpenAsync(temporary.Primary);
        Assert.Equal(["Updated", "Second"], saved.Current.Groups.Select(static group => group.Name));
        Assert.Empty(saved.GetDocumentCatalog(null).Groups);
    }

    private const string GroupFileName = "definitions.json";
    private const string PrimaryFileName = "managed-apps.json";

    [Fact]
    public async Task RelativeReferencesAndScopedEditsSurviveReopening()
    {
        using var temporary = new TestFiles();
        var source = temporary.Repository("billing");
        var store = await CatalogStore.OpenAsync(temporary.Primary);
        await store.AddGroupFileAsync(Path.GetRelativePath(temporary.Profile, source), permanent: true);
        var primary = await File.ReadAllBytesAsync(temporary.Primary);

        await store.CommitAsync("billing:root", catalog => RenameRoot(catalog, "Renamed"));
        Assert.Equal(primary, await File.ReadAllBytesAsync(temporary.Primary));
        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(source));
        Assert.Equal("root", saved.RootElement.GetProperty("groups")[0].GetProperty("id").GetString());
        Assert.Equal("Renamed", saved.RootElement.GetProperty("groups")[0].GetProperty("name").GetString());

        await using var reopened = await ManagerSession.OpenAsync(temporary.Profile, new WindowsProcessRunner());
        var group = Assert.Single(reopened.Catalog.Current.Groups);
        Assert.Equal(("billing:root", "Renamed"), (group.Id, group.Name));
        var link = Assert.Single(reopened.Catalog.GroupFiles);
        Assert.Equal(source, link.Path);
        Assert.True(link.Permanent);

        await File.WriteAllTextAsync(source, temporary.Definition("billing", "Externally modified"));
        Assert.Throws<GroupFileChangedException>(() => reopened.Catalog.CheckSource(group.Id));
        await Assert.ThrowsAsync<GroupFileChangedException>(() => reopened.Catalog.CommitAsync(
                group.Id,
                catalog => RenameRoot(catalog, "Stale draft")
            )
        );
        Assert.Equal("Renamed", Assert.Single(reopened.Catalog.Current.Groups).Name);
        await reopened.Runtime.ReloadGroupFileAsync(link.RegistrationId);
        Assert.Equal("Externally modified", Assert.Single(reopened.Catalog.Current.Groups).Name);
        await reopened.Runtime.UnlinkGroupFileAsync(link.RegistrationId);
        Assert.Empty((await CatalogStore.OpenAsync(temporary.Primary)).Current.Groups);
        Assert.True(File.Exists(source));
    }

    [Fact]
    public async Task DeletingNestedGroupSavesSubtreeRemovalAndDeletingRootKeepsTheFile()
    {
        using var temporary = new TestFiles();
        var source = temporary.Repository("billing");
        await using var session = await ManagerSession.OpenAsync(temporary.Profile, new WindowsProcessRunner());
        await session.Catalog.AddGroupFileAsync(source, permanent: true);
        await session.Catalog.CommitAsync(
            "billing:root",
            catalog =>
            {
                var edited = CatalogEdits.SaveGroup(catalog, new("billing:nested", "Nested", new("billing:root"), []));
                return CatalogEdits.SaveEntry(
                    edited,
                    new(
                        "billing:app",
                        "App",
                        null,
                        new("billing:nested"),
                        [],
                        LaunchStep: new("launch", "Launch", "fixture.exe", [])
                    )
                );
            }
        );

        await session.Runtime.DeleteGroupAsync("billing:nested");
        var reopened = await CatalogStore.OpenAsync(temporary.Primary);
        Assert.Equal("billing:root", Assert.Single(reopened.Current.Groups).Id);
        Assert.Empty(reopened.Current.Applications);
        var saved = await File.ReadAllBytesAsync(source);

        await session.Runtime.DeleteGroupAsync("billing:root");
        Assert.Empty(session.Catalog.Current.Groups);
        Assert.Empty((await CatalogStore.OpenAsync(temporary.Primary)).GroupFiles);
        Assert.Equal(saved, await File.ReadAllBytesAsync(source));
    }

    [Fact]
    public async Task LockedDestinationDoesNotInterruptLaterSave()
    {
        using var temporary = new TestFiles();
        var first = temporary.Repository("first");
        var second = temporary.Repository("second");
        var store = await CatalogStore.OpenAsync(temporary.Primary);
        await store.AddGroupFileAsync(first, permanent: true);
        await store.AddGroupFileAsync(second, permanent: true);
        await using (new FileStream(first, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var outcomes = await store.CommitBatchAsync(
                [
                    new("first:root", catalog => RenameRoot(catalog, "Failed")),
                    new("second:root", catalog => RenameRoot(catalog, "Saved"))
                ]
            );
            Assert.Equal([first, second], outcomes.Select(static result => result.Path));
            Assert.NotNull(outcomes[0].Error);
            Assert.Null(outcomes[1].Error);
        }

        var reopened = await CatalogStore.OpenAsync(temporary.Primary);
        Assert.Equal(["Original", "Saved"], reopened.Current.Groups.Select(static group => group.Name));
        Assert.Equal(["Original", "Saved"], store.Current.Groups.Select(static group => group.Name));
    }

    [Fact]
    public async Task InvalidRegistrationsStayVisibleWithoutContributingDefinitions()
    {
        using var temporary = new TestFiles();
        var valid = temporary.Repository("valid");
        var duplicate = temporary.Repository("duplicate");
        await File.WriteAllTextAsync(duplicate, temporary.Definition("valid", "Duplicate namespace"));
        var invalid = temporary.Repository("invalid");
        await File.WriteAllTextAsync(
            invalid,
            """
            {"namespace":"invalid","groups":[{"id":"root","name":"Invalid"}],"applications":[],"groupReferences":[]}
            """
        );
        Directory.CreateDirectory(temporary.Profile);
        var references = string.Join(
            ",",
            new[] { valid, duplicate, invalid }.Select(static path => $$"""{"path":"{{JsonEncodedText.Encode(path)}}"}""")
        );
        await File.WriteAllTextAsync(
            temporary.Primary,
            $$"""{"groups":[],"applications":[],"groupReferences":[{{references}}]}"""
        );

        var store = await CatalogStore.OpenAsync(temporary.Primary);
        Assert.Equal("valid:root", Assert.Single(store.Current.Groups).Id);
        Assert.Collection(
            store.GroupFiles,
            link => Assert.Equal(valid, link.Path),
            link =>
            {
                Assert.Equal(duplicate, link.Path);
                Assert.Null(link.RootId);
                Assert.NotNull(link.Error);
            },
            link =>
            {
                Assert.Equal(invalid, link.Path);
                Assert.Null(link.RootId);
                Assert.NotNull(link.Error);
            }
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReloadAndDeleteKeepOldDefinitionsIfTheRunnerFailsToStop(bool delete)
    {
        using var temporary = new TestFiles();
        var source = temporary.Repository("controlled");
        var root = new Group("root", "Root", null, []);
        var app = new Entry(
            "app",
            "Original",
            null,
            new("root"),
            [],
            LaunchStep: new("launch", "Launch", "fixture.exe", [])
        );
        await File.WriteAllTextAsync(source, temporary.Definition("controlled", root, app));

        var runner = new FailingStopRunner();
        await using var session = await ManagerSession.OpenAsync(temporary.Profile, runner);
        await session.Catalog.AddGroupFileAsync(source, permanent: false);
        const string id = "controlled:app";
        var deadline = TimeSpan.FromSeconds(10);
        Assert.True((await session.Runtime.StartAsync(id).WaitAsync(deadline)).Succeeded);
        await File.WriteAllTextAsync(source, temporary.Definition("controlled", root, app with { Name = "Replacement" }));

        var change = delete
            ? session.Runtime.DeleteGroupAsync("controlled:root")
            : session.Runtime.ReloadGroupFileAsync(Assert.Single(session.Catalog.GroupFiles).RegistrationId);
        try
        {
            await runner.Stopping.Task.WaitAsync(deadline);
            Assert.Equal("Original", Assert.Single(session.Catalog.Current.Applications).Name);
            Assert.False((await session.Runtime.StartAsync(id).WaitAsync(deadline)).Succeeded);
            Assert.False((await session.Runtime.RestartAsync(id).WaitAsync(deadline)).Succeeded);
        }
        finally
        {
            runner.FinishStopping.TrySetResult();
        }

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => change.WaitAsync(deadline));
        Assert.Equal("A process could not be stopped: Controlled stop failed.", failure.Message);
        Assert.Equal("Original", Assert.Single(session.Catalog.Current.Applications).Name);
    }

    [Fact]
    public async Task ReloadStopsLiveProcessAndResolvesSourcePaths()
    {
        using var temporary = new TestFiles();
        const string ns = "runtime";
        const string applicationId = ns + ":app";
        var path = temporary.Repository(ns);
        var directory = Path.GetDirectoryName(path)!;
        var executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Console", "ProcessYard.TestConsole.exe");
        var root = new Group(
            "root",
            "Root",
            null,
            [
                new(
                    "prepare",
                    "Prepare",
                    "Set-Content -LiteralPath preparation.txt -Value $env:PROCESS_YARD_CONFIG_DIR",
                    WorkingDirectory: CatalogStore.ConfigDirectoryToken
                )
            ]
        );
        var app = new Entry(
            "app",
            "Old app",
            null,
            new("root", IncludeInFolderActions: false),
            [],
            LaunchStep: new(
                "launch",
                "Launch",
                executable,
                ["hold-config"],
                WorkingDirectory: CatalogStore.ConfigDirectoryToken,
                Monitoring: MonitoringMode.StartupReadiness,
                StartupKeyword: new("ready:"),
                StartupTimeoutSeconds: 10
            )
        );
        root = root with
        {
            Environment = ImmutableDictionary<string, string>.Empty.Add(
                CatalogStore.ConfigDirectoryVariable.ToLowerInvariant(),
                "inherited"
            )
        };
        await File.WriteAllTextAsync(path, temporary.Definition(ns, root, app));

        await using var session = await ManagerSession.OpenAsync(temporary.Profile, new WindowsProcessRunner());
        await session.Catalog.AddGroupFileAsync(path, permanent: false);
        var deadline = TimeSpan.FromSeconds(20);
        var options = new RunOptions(
            ImmutableDictionary.Create<string, string>(StringComparer.OrdinalIgnoreCase)
                .Add(CatalogStore.ConfigDirectoryVariable.ToLowerInvariant(), "requested"),
            []
        );
        Assert.True((await session.Runtime.StartAsync(applicationId, options).WaitAsync(deadline)).Succeeded);
        Assert.Equal(directory, (await File.ReadAllTextAsync(Path.Combine(directory, "preparation.txt"))).Trim());
        var lines = session.Runtime.ReadOutput(applicationId, "launch")!.Entries.Select(static line => line.Text).ToArray();
        Assert.Equal($"directory:{directory}", lines[0]);
        Assert.Equal($"config:{directory}", lines[1]);
        var pid = int.Parse(lines[2]["ready:".Length..], System.Globalization.CultureInfo.InvariantCulture);
        using var process = Process.GetProcessById(pid);

        await File.WriteAllTextAsync(path, temporary.Definition(ns, root, app with { Name = "Updated application" }));
        Assert.Equal("Old app", Assert.Single(session.Catalog.Current.Applications).Name);
        await session.Runtime.ReloadGroupFileAsync(Assert.Single(session.Catalog.GroupFiles).RegistrationId).WaitAsync(deadline);
        Assert.True(process.HasExited);
        Assert.Equal("Updated application", Assert.Single(session.Catalog.Current.Applications).Name);
        Assert.True((await session.Runtime.StartAsync(applicationId).WaitAsync(deadline)).Succeeded);
        var restartedOutput = session.Runtime.ReadOutput(applicationId, "launch")!.Entries;
        var restartedPid = int.Parse(
            restartedOutput[2].Text["ready:".Length..],
            System.Globalization.CultureInfo.InvariantCulture
        );
        using var restarted = Process.GetProcessById(restartedPid);
        var link = Assert.Single(session.Catalog.GroupFiles);
        var source = session.Catalog.GetDocumentCatalog(link.RootId);
        var linkedRoot = Assert.Single(source.Groups);
        await session.Runtime.SaveLinkedRootAsync(
                link.RegistrationId,
                linkedRoot with { Name = "Renamed root" },
                "renamed",
                source
            )
            .WaitAsync(deadline);
        Assert.True(restarted.HasExited);
        Assert.Equal(
            ("renamed:root", "Renamed root"),
            (Assert.Single(session.Catalog.Current.Groups).Id, Assert.Single(session.Catalog.Current.Groups).Name)
        );
        Assert.Equal("renamed:app", Assert.Single(session.Catalog.Current.Applications).Id);
        var savedRoot = Assert.Single(
            JsonSerializer.Deserialize(await File.ReadAllTextAsync(path), CatalogDocumentJson.Default.CatalogDocument)!.Groups
        );
        Assert.NotNull(savedRoot.Environment);
        Assert.Equal("inherited", savedRoot.Environment[CatalogStore.ConfigDirectoryVariable]);
        Assert.Empty((await CatalogStore.OpenAsync(temporary.Primary)).GroupFiles);
    }

    private static Catalog RenameRoot(Catalog catalog, string name)
    {
        var root = Assert.Single(catalog.Groups);
        return CatalogEdits.SaveGroup(catalog, root with { Name = name }, root.Id);
    }

    private sealed class TestFiles : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ProcessYardLinkedGroups");

        internal string Profile => Path.Combine(this._directory.FullName, "profile");

        internal string Primary => Path.Combine(this.Profile, PrimaryFileName);

        internal string Repository(string name)
        {
            var repository = Directory.CreateDirectory(Path.Combine(this._directory.FullName, name));
            var source = Path.Combine(repository.FullName, GroupFileName);
            File.WriteAllText(source, this.Definition(name, "Original"));
            return source;
        }

        internal string Definition(string ns, string name) => this.Definition(ns, new Group("root", name, null, []));

        internal string Definition(string ns, Group root, Entry? app = null)
        {
            var catalog = new Catalog([root], app is null ? [] : [app]);
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(catalog, ProcessYardJson.Default.Catalog));
            return
                $$"""{"namespace":"{{ns}}","groups":{{json.RootElement.GetProperty("groups").GetRawText()}},"applications":{{json.RootElement.GetProperty("applications").GetRawText()}}}""";
        }

        public void Dispose() => this._directory.Delete(recursive: true);
    }

    private sealed class FailingStopRunner : IProcessRunner
    {
        internal TaskCompletionSource Stopping { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource FinishStopping { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<int?> PrepareAsync(Preparation step, Action<OutputStream, string> output, CancellationToken cancellationToken)
            => Task.FromResult<int?>(0);

        public async Task<int> LaunchAsync(
            Launch launch,
            Action started,
            Action<OutputStream, string> output,
            CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(() => this.Stopping.TrySetResult());
            started();
            await this.FinishStopping.Task;
            throw new InvalidOperationException("Controlled stop failed.");
        }
    }
}
