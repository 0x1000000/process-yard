using System.Collections.Immutable;
using System.Text.Json;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Validation;
using Xunit;

namespace ProcessYard.Core.Tests;

public sealed class GroupEnvironmentTests
{
    [Fact]
    public async Task FolderStartAndLinkRestartUseBothHierarchiesAndProcessOverrides()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "catalog.json");
            var store = await CatalogStore.OpenAsync(path);
            var parent = new Group("parent", "Parent", null, [])
            {
                Environment = Variables(("LEVEL", "parent"), ("PHYSICAL", "yes"), ("EMPTY", ""))
            };
            var child = new Group("child", "Child", new(parent.Id), []) { Environment = Variables(("level", "child")) };
            var visual = new Group("visual", "Visual", null, [])
            {
                Environment = Variables(("LEVEL", "visual"), ("VISUAL", "yes"))
            };
            var nested = new Group("nested", "Nested", new(visual.Id), []);
            var app = new Entry(
                "app",
                "App",
                null,
                new(child.Id, DisregardGroupSteps: true),
                [new("prep", "Prep", "exit 0", Environment: Variables(("physical", "prep")))],
                LaunchStep: new("launch", "Launch", "fixture.exe", [], Environment: Variables(("empty", "launch")))
            );
            var link = new Entry("link", null, app.Id, new(nested.Id), []);
            await store.CommitAsync(_ => new([parent, child, visual, nested], [app, link]));

            store = await CatalogStore.OpenAsync(path);
            Assert.Null(store.Current.Groups.Single(group => group.Id == nested.Id).Environment);
            var runner = new RecordingRunner();
            await using var runtime = new RuntimeManager(store, runner, new());
            var timeout = TimeSpan.FromSeconds(10);

            Assert.True((await runtime.StartAsync(app.Id).WaitAsync(timeout)).Succeeded);
            AssertEnvironment(runner.LaunchEnvironment, ("LEVEL", "child"), ("PHYSICAL", "yes"), ("EMPTY", "launch"));
            Assert.True((await runtime.StartAsync(link.Id).WaitAsync(timeout)).Succeeded);
            AssertEnvironment(runner.LaunchEnvironment, ("LEVEL", "child"), ("PHYSICAL", "yes"), ("EMPTY", "launch"));
            await runtime.StopAsync(app.Id).WaitAsync(timeout);

            Assert.True(Assert.Single(await runtime.StartFolderAsync(visual.Id).WaitAsync(timeout)).Result.Succeeded);
            AssertEnvironment(
                runner.PreparationEnvironment,
                ("LEVEL", "visual"),
                ("PHYSICAL", "prep"),
                ("EMPTY", ""),
                ("VISUAL", "yes")
            );
            AssertEnvironment(
                runner.LaunchEnvironment,
                ("LEVEL", "visual"),
                ("PHYSICAL", "yes"),
                ("EMPTY", "launch"),
                ("VISUAL", "yes")
            );

            await store.CommitAsync(catalog => CatalogEdits.SaveGroup(
                    catalog,
                    visual with { Environment = Variables(("VISUAL", "yes")) },
                    visual.Id
                )
            );
            Assert.True((await runtime.RestartAsync(link.Id).WaitAsync(timeout)).Succeeded);
            AssertEnvironment(
                runner.LaunchEnvironment,
                ("LEVEL", "child"),
                ("PHYSICAL", "yes"),
                ("EMPTY", "launch"),
                ("VISUAL", "yes")
            );
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("", "OTHER")]
    [InlineData("A=B", "OTHER")]
    [InlineData("NAME", "name")]
    public void RejectsInvalidGroupEnvironmentNames(string first, string second)
    {
        var group = new Group("group", "Group", null, []) { Environment = Variables((first, ""), (second, "value")) };
        var exception = Assert.Throws<CatalogValidationException>(() => CatalogValidation.Validate(new([group], [])));
        Assert.Equal("groups[group].environment", Assert.Single(exception.Errors).Field);
    }

    [Theory]
    [InlineData("NAME")]
    [InlineData("name")]
    public void RejectsDuplicateKeysInCatalogJson(string duplicate)
    {
        var json = $$$"""
                      {"groups":[{"id":"group","name":"Group","environment":{"NAME":"first","{{{duplicate}}}":"second"}}],"applications":[]}
                      """;
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, CatalogDocumentJson.Default.CatalogDocument));
    }

    private static ImmutableDictionary<string, string> Variables(params (string Name, string Value)[] variables)
        => variables.ToImmutableDictionary(static pair => pair.Name, static pair => pair.Value);

    private static void AssertEnvironment(
        ImmutableDictionary<string, string>? actual,
        params (string Name, string Value)[] expected)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.Length, actual.Count);
        foreach (var (name, value) in expected)
        {
            Assert.Equal(value, actual[name]);
        }
    }

    private sealed class RecordingRunner : IProcessRunner
    {
        internal ImmutableDictionary<string, string>? PreparationEnvironment { get; private set; }

        internal ImmutableDictionary<string, string>? LaunchEnvironment { get; private set; }

        public Task<int?> PrepareAsync(Preparation step, Action<OutputStream, string> output, CancellationToken cancellationToken)
        {
            this.PreparationEnvironment = step.Environment;
            return Task.FromResult<int?>(0);
        }

        public async Task<int> LaunchAsync(
            Launch launch,
            Action started,
            Action<OutputStream, string> output,
            CancellationToken cancellationToken)
        {
            this.LaunchEnvironment = launch.Environment;
            started();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}