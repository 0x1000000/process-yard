using ProcessYard.App.Output;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class OutputAnchorTests
{
    [Fact]
    public void ConsoleAnchorTracksSequenceAcrossEvictionAndFiltering()
    {
        var line = new OutputAnchorLine("duplicate", 20);
        Assert.Equal(1, OutputAnchor.Find(line, 3, [new("duplicate", 19), line, new("duplicate", 21)]));
        Assert.Equal(0, OutputAnchor.Find(line, 3, [new("duplicate", 21), new("duplicate", 22)]));
        Assert.Equal(1, OutputAnchor.Find(line, 3, [new("duplicate", 17), new("duplicate", 18)]));
    }

    [Fact]
    public void LogAnchorUsesNearestRepeatedTextAfterRotation()
    {
        var repeated = new OutputAnchorLine("duplicate");
        Assert.Equal(3, OutputAnchor.Find(repeated, 4, [repeated, new("new"), new("new"), repeated, new("new")]));
        Assert.Equal(1, OutputAnchor.Find(repeated, 4, [new("new"), new("new")]));
        Assert.Equal(0, OutputAnchor.Find(repeated, 4, []));
    }
}