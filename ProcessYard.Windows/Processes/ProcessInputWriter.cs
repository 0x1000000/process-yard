using System.Text;

namespace ProcessYard.Windows.Processes;

internal sealed class ProcessInputWriter(Stream input)
{
    private const int WriteTimeoutSeconds = 5;

    private readonly SemaphoreSlim _writes = new(1);
    private volatile bool _closed;
    private volatile bool _stopping;

    internal Task<bool> WriteLineAsync(string text, CancellationToken cancellationToken)
        => this.WriteLineAsync(text, false, cancellationToken);

    internal Task<bool> WriteExitCommandAsync(string text, CancellationToken cancellationToken)
    {
        this._stopping = true;
        return this.WriteLineAsync(text, true, cancellationToken);
    }

    internal void Close() => this._closed = true;

    private async Task<bool> WriteLineAsync(string text, bool exitCommand, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(WriteTimeoutSeconds));
        var token = deadline.Token;
        try
        {
            await this._writes.WaitAsync(token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out waiting to send input. No input was written.");
        }

        // Anonymous Windows pipes use synchronous I/O. Keep the gate until the actual
        // write ends, even when the MCP caller has already stopped waiting for it.
        var write = Task.Run(() =>
            {
                try
                {
                    if (this._closed || (this._stopping && !exitCommand) || token.IsCancellationRequested)
                    {
                        return false;
                    }

                    input.Write(Encoding.UTF8.GetBytes(text + Environment.NewLine));
                    return true;
                }
                catch (IOException)
                {
                    return false;
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }
                finally
                {
                    this._writes.Release();
                }
            }
        );

        try
        {
            var written = await write.WaitAsync(token);
            cancellationToken.ThrowIfCancellationRequested();
            return written;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Input delivery is uncertain. The write timed out and may still complete.");
        }
    }
}