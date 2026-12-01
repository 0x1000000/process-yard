using Microsoft.Extensions.Logging;
using ProcessYard.Core.Preferences;
using Xunit;

namespace ProcessYard.Core.Tests;

public sealed class ManagerSettingsTests
{
    [Theory]
    [InlineData("00:00:00.100", 1)]
    [InlineData("01:00:00.000", 36000)]
    [InlineData("25:00:30.500", 900305)]
    [InlineData("99:00:00.000", 3564000)]
    public void PreparationTimeoutRoundTripsAsFixedPoint(string text, int tenths)
    {
        Assert.True(PreparationLockTimeout.TryParse(text, out var value));
        Assert.Equal(tenths, value);
        Assert.Equal(text, PreparationLockTimeout.Format(value));
    }

    [Theory]
    [InlineData("00:00:00.000")]
    [InlineData("00:00:00.050")]
    [InlineData("00:60:00.000")]
    [InlineData("99:00:00.100")]
    [InlineData("100:00:00.000")]
    public void PreparationTimeoutRejectsInvalidTimes(string text)
        => Assert.False(PreparationLockTimeout.TryParse(text, out _));

    [Fact]
    public void LegacySettingsDefaultToOneHour()
    {
        var settings = System.Text.Json.JsonSerializer.Deserialize("{}", ProcessYardJson.Default.ManagerSettings);
        Assert.NotNull(settings);
        Assert.Equal("01:00:00.000", PreparationLockTimeout.Format(settings.PreparationLockTimeoutTenths));
    }

    [Fact]
    public async Task InvalidSaveLeavesPreviousFileAndMalformedSettingsArePreserved()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardSettings");
        try
        {
            var path = Path.Combine(directory.FullName, "settings.json");
            var first = await ManagerSettingsStore.OpenAsync(path);
            Assert.Null(first.Token);
            Assert.False(File.Exists(path));
            Assert.Null(first.InternalLogging);
            await File.WriteAllTextAsync(path, """{"token":"a-valid-synthetic-legacy-token"}""");
            Assert.Null((await ManagerSettingsStore.OpenAsync(path)).InternalLogging);
            var changed = first with
            {
                Token = "a-valid-synthetic-edited-token",
                RetainedLines = 25,
                DefinitionPath = Path.Combine(directory.FullName, "other.json"),
                InternalLogging = new(true, LogLevel.Debug, 2, 3)
            };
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
            Assert.Null(recovered.Token);
            Assert.False(File.Exists(path));
            var backup = Assert.Single(Directory.GetFiles(directory.FullName, "settings.*.invalid.json"));
            Assert.Equal(malformed, await File.ReadAllTextAsync(backup));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(LogLevel.None, 10, 5, "Choose a valid minimum log level.")]
    [InlineData((LogLevel)42, 10, 5, "Choose a valid minimum log level.")]
    [InlineData(LogLevel.Information, 0, 5, "Log file size and retention must both be positive.")]
    [InlineData(LogLevel.Information, 10, -1, "Log file size and retention must both be positive.")]
    public void ValidatesInternalLogging(LogLevel level, int size, int count, string expected)
    {
        var settings = new ManagerSettings(
            Token: ManagerSettingsStore.GenerateToken(),
            InternalLogging: new(true, level, size, count)
        );
        Assert.Equal(expected, ManagerSettingsValidation.Validate(settings));
    }

    [Theory]
    [InlineData("http://localhost:5189")]
    [InlineData("https://127.0.0.1:5189")]
    [InlineData("http://127.0.0.1:5189/settings")]
    public void BindingRejectsHostnamesHttpsAndPaths(string binding)
        => Assert.False(ManagerSettingsValidation.TryGetBinding(binding, out _, out _));
}
