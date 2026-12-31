using Renci.SshNet;

namespace StorageLib.Connectors;

/// <summary>One of the SFTP connections of a <see cref="SftpConnectionPool"/>.</summary>
internal sealed class SftpConnection(SftpClient client)
{
    private readonly bool _wasConnected = client.IsConnected;
    private int _load;

    public SftpClient Client { get; } = client;

    /// <summary>The server or the network ended it.</summary>
    public bool IsBroken => _wasConnected && !Client.IsConnected;

    /// <summary>Held during a request: a server answers one connection's requests one after the other anyway.</summary>
    public SemaphoreSlim Lock { get; } = new(1, 1);

    /// <summary>How many requests are running on it, waiting for it or still being cleaned up.</summary>
    public int Load => Volatile.Read(ref _load);

    public void AddLoad() => Interlocked.Increment(ref _load);

    public void RemoveLoad() => Interlocked.Decrement(ref _load);
}
