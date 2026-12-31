using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace StorageLib.Connectors;

/// <summary>
/// An open SFTP file. Reads on a writable handle go through a separate read-only SFTP handle, because some
/// servers (rclone's among them) open every handle with write access as write-only. That read handle is replaced
/// after each change through this handle, so it never serves bytes from before the change.
/// <para>
/// The read handle is opened by name, so the handle keeps its file's current name: <see cref="SshStorage"/> tells it
/// about renames (<see cref="FollowRename"/>) and about names it removed or gave to another file
/// (<see cref="ForgetName"/>). Renames by other SFTP clients are not seen.
/// </para>
/// </summary>
internal sealed class SshFileHandle : IDisposable
{
    private const char Separator = '/';

    private Stream? _readStream;

    public SshFileHandle(string path, Stream stream, bool isReadOnly, SftpConnection connection)
    {
        Path = path;
        Stream = stream;
        IsReadOnly = isReadOnly;
        Connection = connection;
    }

    /// <summary>The file's current name on the server, or null once the name was removed or taken by another file.</summary>
    public string? Path { get; private set; }

    public Stream Stream { get; }

    public bool IsReadOnly { get; }

    /// <summary>The connection the file is open on; its requests can only go there.</summary>
    public SftpConnection Connection { get; }

    public SemaphoreSlim Lock { get; } = new(1, 1);

    public bool IsClosed { get; private set; }

    /// <summary>What to read from, or null when <see cref="OpenReadStreamAsync"/> has to open it first.</summary>
    public Stream? ReadStream => IsReadOnly ? Stream : _readStream;

    public async Task<Stream> OpenReadStreamAsync(
        SftpClient client,
        SftpReadAhead readAhead,
        CancellationToken cancellationToken)
    {
        // By the old name it would open nothing, or the file that has the name now.
        string path = Path ?? throw new IOException(
            "The file of this SFTP handle was deleted or replaced, so it cannot be opened again to read.");
        await Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        SftpFileStream opened = await client.OpenAsync(path, FileMode.Open, FileAccess.Read, cancellationToken).ConfigureAwait(false);
        _readStream = SftpBlockStream.Over(opened, client, readAhead);
        return _readStream;
    }

    public void MarkChanged()
    {
        _readStream?.Dispose();
        _readStream = null;
    }

    /// <summary>Follows the rename of <paramref name="source"/> (this file or a folder above it) to <paramref name="destination"/>.</summary>
    public void FollowRename(string source, string destination)
    {
        if (Path is { } path && IsAtOrBelow(path, source))
        {
            Path = destination + path[source.Length..];
        }
    }

    /// <summary>The name <paramref name="removedPath"/> (this file or a folder above it) is gone or belongs to another file now.</summary>
    public void ForgetName(string removedPath)
    {
        if (Path is { } path && IsAtOrBelow(path, removedPath))
        {
            Path = null;
        }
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

    private static bool IsAtOrBelow(string path, string folder) =>
        path.Length == folder.Length
            ? string.Equals(path, folder, StringComparison.Ordinal)
            : path.Length > folder.Length && path[folder.Length] == Separator &&
              path.StartsWith(folder, StringComparison.Ordinal);
}
