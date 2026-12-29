using System.Text;

namespace SharpProof.Host;

internal static class PublicationFile
{
    internal static async Task CopyAsync(string source, string destination, CancellationToken cancellationToken)
    {
        System.ArgumentNullException.ThrowIfNull(destination);
        System.ArgumentNullException.ThrowIfNull(source);
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await WriteAsync(destination, output => input.CopyToAsync(output, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    internal static Task WriteUtf8Async(string destination, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(text);
        var bytes = Encoding.UTF8.GetBytes(text);
        return WriteAsync(destination, output => output.WriteAsync(bytes, 0, bytes.Length, cancellationToken), cancellationToken);
    }

    private static async Task WriteAsync(string destination, Func<FileStream, Task> write, CancellationToken cancellationToken)
    {
        var full = Path.GetFullPath(destination);
        var directory = Path.GetDirectoryName(full) ?? throw new ArgumentException("Destination must have a parent directory.", nameof(destination));
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, ".sharpproof-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await write(output).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, full, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
