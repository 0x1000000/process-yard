using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class ExecutableIconTests
{
    [Fact]
    public void ReadsVisiblePixelsFromInstalledWindowsPowerShell()
    {
        var executable = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var pixels = Assert.IsType<byte[]>(Processes.ExecutableIcon.ReadPixels(executable));
        Assert.Equal(Processes.ExecutableIcon.SizePixels * Processes.ExecutableIcon.SizePixels * 4, pixels.Length);
        Assert.Contains(Enumerable.Range(0, pixels.Length / 4), index => pixels[index * 4 + 3] > 0);
        Assert.Null(Processes.ExecutableIcon.ReadPixels(executable + ".missing"));
    }
}