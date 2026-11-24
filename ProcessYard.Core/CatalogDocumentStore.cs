using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace ProcessYard.Core;

internal sealed class CatalogDocumentStore(string path, ILogger<CatalogStore>? logger = null)
{
    private const string TemporaryFilePrefix = ".process-yard-";
    private const string TemporaryFileExtension = ".tmp";
    private const int FileBufferSizeBytes = 4096;

    internal string Path { get; } = path;

    internal async Task<CatalogDocument> ReadAsync(CancellationToken cancellationToken)
    {
        await using var input = new FileStream(
            this.Path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete,
            FileBufferSizeBytes,
            FileOptions.Asynchronous
        );
        return await JsonSerializer.DeserializeAsync(input, CatalogDocumentJson.Default.CatalogDocument, cancellationToken) ??
               throw new JsonException("Catalog cannot be null.");
    }

    internal (long Length, DateTime WriteTime)? ReadStamp()
    {
        var file = new FileInfo(this.Path);
        return file.Exists ? (file.Length, file.LastWriteTimeUtc) : null;
    }

    internal async Task SaveAsync(
        CatalogDocument document,
        CancellationToken cancellationToken,
        bool overwrite = true,
        Action? beforeReplace = null)
    {
        var directory = System.IO.Path.GetDirectoryName(this.Path)!;
        Directory.CreateDirectory(directory);
        var temporary = System.IO.Path.Combine(directory, $"{TemporaryFilePrefix}{Guid.NewGuid():N}{TemporaryFileExtension}");
        try
        {
            await using (var output = new FileStream(
                             temporary,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             FileBufferSizeBytes,
                             FileOptions.Asynchronous
                         ))
            {
                await JsonSerializer.SerializeAsync(
                    output,
                    document,
                    CatalogDocumentJson.Default.CatalogDocument,
                    cancellationToken
                );
                output.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            beforeReplace?.Invoke();
            File.Move(temporary, this.Path, overwrite);
            logger?.LogInformation("Catalog document saved");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger?.LogError("Catalog document save failed ({ErrorCode})", exception.HResult);
            throw;
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}