using ProcessYard.Core.Automation;
using Xunit;

namespace ProcessYard.Core.Tests;

public sealed class McpInteractionLogTests
{
    [Fact]
    public void CharacterBudgetEvictsOldRecordsAndBoundsASingleLargeRecord()
    {
        var log = new McpInteractionLog(maximumEntries: 10, maximumCharacters: 12);
        log.Record(
            "1",
            "call",
            null,
            null,
            TimeSpan.Zero,
            true,
            "1234",
            ""
        );
        log.Record(
            "2",
            "call",
            null,
            null,
            TimeSpan.Zero,
            true,
            "1234",
            ""
        );
        var latest = Assert.Single(log.Read());
        Assert.Equal("2", latest.RequestId);
        Assert.False(latest.Truncated);

        log.Record(
            "3",
            "call",
            null,
            null,
            TimeSpan.Zero,
            true,
            "123456789",
            ""
        );
        latest = Assert.Single(log.Read());
        Assert.Equal("3", latest.RequestId);
        Assert.Equal("1234567", latest.Result);
        Assert.True(latest.Truncated);
    }

    [Fact]
    public void RetainsLatestRecordsAndMarksOversizedFields()
    {
        var log = new McpInteractionLog();
        for (var id = 0; id < 105; id++)
        {
            log.Record(
                id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "tools/call",
                "echo",
                null,
                TimeSpan.Zero,
                true,
                new string('x', 3000),
                ""
            );
        }

        var entries = log.Read();
        Assert.Equal(100, entries.Length);
        Assert.Equal("5", entries[0].RequestId);
        Assert.Equal("104", entries[^1].RequestId);
        Assert.All(
            entries,
            static entry =>
            {
                Assert.True(entry.Truncated);
                Assert.Equal(2000, entry.Result.Length);
            }
        );
    }
}