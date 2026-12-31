using Renci.SshNet;

namespace StorageLib.Connectors;

/// <summary>
/// The SFTP connections of one storage. A server answers the requests of one connection in order, so while a large
/// file is read over it, listing a folder waits for megabytes. File contents therefore travel over other connections
/// than names (listings, lookups, deletes, renames), and each kind gets a few, opened only when all of it are busy.
/// A server that allows fewer connections is used with the ones it allows, down to the first one for everything.
/// </summary>
internal sealed class SftpConnectionPool : IDisposable
{
    /// <summary>Connections for listings, lookups, deletes and renames, the first one included.</summary>
    internal const int NameConnectionLimit = 2;

    /// <summary>Connections for the contents of files.</summary>
    internal const int FileConnectionLimit = 4;

    private static readonly TimeSpan RetryRefusedAfter = TimeSpan.FromMinutes(5);

    private readonly object _sync = new();
    private readonly SftpConnection _first;
    private readonly Func<CancellationToken, Task<SftpClient>>? _connect;
    private readonly List<SftpConnection> _names;
    private readonly List<SftpConnection> _files = [];
    private int _openingNames;
    private int _openingFiles;
    private DateTime _refusedUntil = DateTime.MinValue;
    private bool _isDisposed;

    /// <param name="first">A connected client; the pool owns it from now on.</param>
    /// <param name="connect">Opens another connection, or null to do everything over the first.</param>
    public SftpConnectionPool(SftpClient first, Func<CancellationToken, Task<SftpClient>>? connect)
    {
        ArgumentNullException.ThrowIfNull(first);
        _first = new SftpConnection(first);
        _names = [_first];
        _connect = connect;
    }

    /// <summary>A connection for a listing, a lookup, a delete or a rename.</summary>
    public async Task<SftpLease> LeaseForNamesAsync(CancellationToken cancellationToken)
    {
        SftpConnection? connection = ChooseFor(_names, NameConnectionLimit, ref _openingNames);
        connection ??= await OpenAsync(_names, isForFiles: false, cancellationToken).ConfigureAwait(false);
        return await EnterAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A connection to open a file on; the open file stays on it.</summary>
    public async Task<SftpLease> LeaseForFileAsync(CancellationToken cancellationToken)
    {
        SftpConnection? connection = ChooseFor(_files, FileConnectionLimit, ref _openingFiles);
        connection ??= await OpenAsync(_files, isForFiles: true, cancellationToken).ConfigureAwait(false);
        return await EnterAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The connection a file was opened on.</summary>
    public static Task<SftpLease> LeaseAsync(SftpConnection connection, CancellationToken cancellationToken)
    {
        connection.AddLoad();
        return EnterAsync(connection, cancellationToken);
    }

    public void Dispose()
    {
        SftpConnection[] connections;
        lock (_sync)
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;
            connections = [.. _names, .. _files];
        }

        foreach (SftpConnection connection in connections)
        {
            Close(connection.Client);
        }
    }

    /// <summary>The least busy connection with its load already counted, or null when another one is to be opened.</summary>
    private SftpConnection? ChooseFor(List<SftpConnection> connections, int limit, ref int opening)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            RemoveBroken(connections);
            SftpConnection? leastBusy = connections.MinBy(connection => connection.Load);
            bool canOpen = _connect is not null &&
                           connections.Count + opening < limit &&
                           DateTime.UtcNow >= _refusedUntil;
            if (canOpen && leastBusy is not { Load: 0 })
            {
                opening++;
                return null;
            }

            leastBusy ??= _first;
            leastBusy.AddLoad();
            return leastBusy;
        }
    }

    private async Task<SftpConnection> OpenAsync(List<SftpConnection> connections, bool isForFiles, CancellationToken cancellationToken)
    {
        SftpClient? client = null;
        try
        {
            client = await _connect!(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Many servers limit the connections of one user; the ones already open do.
        }
        finally
        {
            lock (_sync)
            {
                if (isForFiles)
                {
                    _openingFiles--;
                }
                else
                {
                    _openingNames--;
                }
            }
        }

        lock (_sync)
        {
            if (client is not null && !_isDisposed)
            {
                var opened = new SftpConnection(client);
                opened.AddLoad();
                connections.Add(opened);
                return opened;
            }

            if (!_isDisposed)
            {
                _refusedUntil = DateTime.UtcNow + RetryRefusedAfter;
                SftpConnection shared = connections.MinBy(connection => connection.Load) ?? _first;
                shared.AddLoad();
                return shared;
            }
        }

        if (client is not null)
        {
            Close(client);
        }

        throw new ObjectDisposedException(nameof(SftpConnectionPool));
    }

    // The first connection stays: without it the storage is not connected.
    private void RemoveBroken(List<SftpConnection> connections)
    {
        foreach (SftpConnection broken in connections.Where(candidate => candidate != _first && candidate.IsBroken).ToArray())
        {
            connections.Remove(broken);
            broken.Client.Dispose();
        }
    }

    private static async Task<SftpLease> EnterAsync(SftpConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            await connection.Lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new SftpLease(connection);
        }
        catch
        {
            connection.RemoveLoad();
            throw;
        }
    }

    private static void Close(SftpClient client)
    {
        try
        {
            if (client.IsConnected)
            {
                client.Disconnect();
            }
        }
        catch (Exception exception) when (exception is Renci.SshNet.Common.SshException or IOException or System.Net.Sockets.SocketException or ObjectDisposedException)
        {
            // It is being given up either way.
        }

        client.Dispose();
    }
}
