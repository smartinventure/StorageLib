using Renci.SshNet;

namespace StorageLib.Connectors;

/// <summary>
/// An open SFTP file. Reads on a writable handle go through a separate read-only SFTP handle, because some
/// servers (rclone's among them) open every handle with write access as write-only. That read handle is replaced
/// after each change through this handle, so it never serves bytes from before the change.
/// </summary>
internal sealed class SshFileHandle : IDisposable
{
    private Stream? _readStream;

    public SshFileHandle(string path, Stream stream, bool isReadOnly)
    {
        Path = path;
        Stream = stream;
        IsReadOnly = isReadOnly;
    }

    public string Path { get; }

    public Stream Stream { get; }

    public bool IsReadOnly { get; }

    public SemaphoreSlim Lock { get; } = new(1, 1);

    public bool IsClosed { get; private set; }

    public async Task<Stream> GetReadStreamAsync(SftpClient client, CancellationToken cancellationToken)
    {
        if (IsReadOnly)
        {
            return Stream;
        }

        if (_readStream is not null)
        {
            return _readStream;
        }

        await Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        _readStream = await client.OpenAsync(Path, FileMode.Open, FileAccess.Read, cancellationToken).ConfigureAwait(false);
        return _readStream;
    }

    public void MarkChanged()
    {
        _readStream?.Dispose();
        _readStream = null;
    }

    public void Dispose()
    {
        if (IsClosed)
        {
            return;
        }

        IsClosed = true;
        _readStream?.Dispose();
        Stream.Dispose();
    }
}
