using ProcessYard.Core.Preferences;
using Xunit;

namespace ProcessYard.Core.Tests;

public sealed class ManagerSettingsTests
{
    [Fact]
    public async Task InvalidSaveLeavesPreviousFileAndMalformedSettingsArePreserved()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardSettings");
        try
        {
            var path = Path.Combine(directory.FullName, "settings.json");
            var first = await ManagerSettingsStore.OpenAsync(path);
            Assert.Matches("^[0-9A-F]{64}$", first.Token);
            var changed = first with { RetainedLines = 25, DefinitionPath = Path.Combine(directory.FullName, "other.json") };
            await ManagerSettingsStore.SaveAsync(path, changed);
            Assert.Equal(changed, await ManagerSettingsStore.OpenAsync(path));

            var bytes = await File.ReadAllBytesAsync(path);
            await Assert.ThrowsAsync<ArgumentException>(() => ManagerSettingsStore.SaveAsync(
                    path,
                    changed with { Binding = "http://0.0.0.0:5189" }
                )
            );
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));

            const string malformed = "{ invalid";
            await File.WriteAllTextAsync(path, malformed);
            var recovered = await ManagerSettingsStore.OpenAsync(path);
            Assert.Matches("^[0-9A-F]{64}$", recovered.Token);
            Assert.NotEqual(first.Token, recovered.Token);
            var backup = Assert.Single(Directory.GetFiles(directory.FullName, "settings.*.invalid.json"));
            Assert.Equal(malformed, await File.ReadAllTextAsync(backup));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("http://localhost:5189")]
    [InlineData("https://127.0.0.1:5189")]
    [InlineData("http://127.0.0.1:5189/settings")]
    public void BindingRejectsHostnamesHttpsAndPaths(string binding)
        => Assert.False(ManagerSettingsValidation.TryGetBinding(binding, out _, out _));
}