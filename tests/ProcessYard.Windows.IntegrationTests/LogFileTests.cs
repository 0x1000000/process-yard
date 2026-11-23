using System.Text;
using ProcessYard.Core;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class LogFileTests
{
    [Theory]
    [InlineData("utf8")]
    [InlineData("utf16-le")]
    [InlineData("utf16-be")]
    public async Task TailReadsTheNewFileGenerationAtTheSamePath(string format)
    {
        var encoding = format switch
        {
            "utf8" => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            "utf16-le" => Encoding.Unicode,
            "utf16-be" => Encoding.BigEndianUnicode,
            _ => throw new ArgumentException("Unsupported fixture encoding.", nameof(format))
        };
        var directory = Directory.CreateTempSubdirectory("ProcessYardLog");
        var path = Path.Combine(directory.FullName, "current.log");
        try
        {
            await File.WriteAllTextAsync(path, "old generation\nold tail\n", encoding);
            Assert.Equal(new[] { "old generation", "old tail" }, (await LogTailReader.ReadAsync(path, 2, 100)).Lines);

            var replacement = Path.Combine(directory.FullName, "replacement.log");
            await File.WriteAllTextAsync(replacement, "new generation\r\n\r\nfinal 漢字", encoding);
            File.Move(replacement, path, overwrite: true);
            var result = await LogTailReader.ReadAsync(path, 2, 100);
            Assert.Equal(new[] { "", "final 漢字" }, result.Lines);
            Assert.True(result.Truncated);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}