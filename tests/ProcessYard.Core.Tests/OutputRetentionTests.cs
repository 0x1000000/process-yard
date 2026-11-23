using Xunit;

namespace ProcessYard.Core.Tests;

public sealed class OutputRetentionTests
{
    [Fact]
    public void PagingDoesNotEvictAndSnapshotsAreStableAcrossClear()
    {
        var buffer = new OutputBuffer("app", "step", 5, 12);
        buffer.Append(OutputStream.Stdout, "abc", DateTimeOffset.UnixEpoch);
        buffer.Append(OutputStream.Stderr, "def", DateTimeOffset.UnixEpoch);
        var page = buffer.Read(limit: 1);
        Assert.Equal(1, page.OldestSequence);
        Assert.Equal(2, page.NewestSequence);
        Assert.False(page.Truncated);

        buffer.Clear();
        buffer.Append(OutputStream.Manager, "done", DateTimeOffset.UnixEpoch);
        Assert.Equal(
            new OutputLine(
                2,
                DateTimeOffset.UnixEpoch,
                OutputStream.Stderr,
                "app",
                "step",
                "def"
            ),
            Assert.Single(page.Entries)
        );
        Assert.Equal(3, Assert.Single(buffer.Read().Entries).Sequence);
    }

    [Fact]
    public void CharacterBudgetEvictsWholeLinesIncludingAnOversizedAppend()
    {
        var buffer = new OutputBuffer("app", "step", 5, 4);
        buffer.Append(OutputStream.Stdout, "abc", DateTimeOffset.UnixEpoch);
        buffer.Append(OutputStream.Stdout, "de", DateTimeOffset.UnixEpoch);
        var page = buffer.Read();

        Assert.Equal("de", Assert.Single(page.Entries).Text);
        Assert.True(page.Truncated);
        buffer.Append(OutputStream.Stdout, "oversized", DateTimeOffset.UnixEpoch);
        var empty = buffer.Read();
        Assert.Empty(empty.Entries);
        Assert.Null(empty.OldestSequence);
        Assert.Null(empty.NewestSequence);
        Assert.True(empty.Truncated);
    }
}