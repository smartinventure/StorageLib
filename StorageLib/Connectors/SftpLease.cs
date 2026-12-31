using Renci.SshNet;

namespace StorageLib.Connectors;

/// <summary>The right to send requests over one <see cref="SftpConnection"/>, until disposed.</summary>
internal sealed class SftpLease(SftpConnection connection) : IDisposable
{
    private int _isDisposed;

    public SftpConnection Connection { get; } = connection;

    public SftpClient Client => Connection.Client;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return;
        }

        Connection.Lock.Release();
        Connection.RemoveLoad();
    }
}
