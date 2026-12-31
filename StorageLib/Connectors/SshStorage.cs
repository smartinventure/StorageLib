using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Renci.SshNet;
using Renci.SshNet.Sftp;
using StorageLib.Abstractions;

namespace StorageLib.Connectors;

/// <summary>
/// SFTP storage backed by SSH.NET.
/// </summary>
public sealed class SshStorage : IStorage
{
    private readonly ConcurrentDictionary<IntPtr, SshFileHandle> _handles = new();
    // Opening a file by name goes together with others, taking a name away does not: a rename in between would pass
    // the new handle by, and a read would reopen a file by a name that has just changed.
    private readonly SharedLock _nameChanges = new();
    private readonly ILogger<SshStorage>? _logger;
    private readonly Func<SftpClient, ISftpExactPathRequests> _requestsFor;
    private int _hasWarnedOfListingRequests;
    private SftpConnectionPool? _connections;
    private long _nextHandle;
    private bool _isDisposed;
    private string _baseFolder = "/";
    public SshStorage(ILogger<SshStorage>? logger = null)
        : this(SftpExactPathRequests.For, logger)
    {
    }

    /// <summary>Lets tests choose how exact-path requests are sent.</summary>
    internal SshStorage(Func<SftpClient, ISftpExactPathRequests> requestsFor, ILogger<SshStorage>? logger = null)
    {
        _requestsFor = requestsFor;
        _logger = logger;
    }

    public EnumStorageType Type { get => EnumStorageType.SSH; set { } }
    public string BaseFolderOrContainer { get => _baseFolder; set => _baseFolder = SshPath.NormalizeBase(value); }
    public string ConnectionString { get; set; } = string.Empty;
    public long MaxReadBytesPerSecond { get; set; }
    public long MaxWriteBytesPerSecond { get; set; }

    /// <summary>How much of a file is asked for before a program reads it.</summary>
    internal SftpReadAhead ReadAhead { get; init; } = SftpReadAhead.Growing;

    public async Task InitializeAsync(
        string connectionString,
        string baseFolderOrContainer,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await ShutdownAsync(cancellationToken).ConfigureAwait(false);

        SftpClient client = SshConnectionFactory.Create(connectionString);
        try
        {
            await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            if (!client.IsConnected)
            {
                throw new IOException("The SFTP connection could not be established.");
            }

            _connections = new SftpConnectionPool(client, token => ConnectAsync(connectionString, token));
            ConnectionString = connectionString;
            _baseFolder = SshPath.NormalizeBase(baseFolderOrContainer);
            if (!await DirectoryExistsAsync("/", cancellationToken).ConfigureAwait(false))
            {
                throw new DirectoryNotFoundException("The configured SFTP base folder does not exist.");
            }
        }
        catch
        {
            client.Dispose();
            _connections = null;
            throw;
        }
    }

    /// <summary>Lets tests put the storage on clients of their own; without <paramref name="connect"/> one does everything.</summary>
    internal void UseClient(SftpClient first, Func<CancellationToken, Task<SftpClient>>? connect = null) =>
        _connections = new SftpConnectionPool(first, connect);

    private static async Task<SftpClient> ConnectAsync(string connectionString, CancellationToken cancellationToken)
    {
        SftpClient client = SshConnectionFactory.Create(connectionString);
        try
        {
            await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async Task<IntPtr> OpenAsync(
        string realPath,
        OpenFlags flags,
        CancellationToken cancellationToken = default)
    {
        string path = ResolvePath(realPath);
        FileMode mode = SshPath.GetFileMode(flags);
        FileAccess access = CanWrite(flags) ? FileAccess.ReadWrite : FileAccess.Read;

        if (flags.HasFlag(OpenFlags.CreateParentDirectories))
        {
            string? parent = SshPath.GetParent(path);
            if (parent is not null)
            {
                await CreateDirectoryPathAsync(parent, cancellationToken).ConfigureAwait(false);
            }
        }

        using IDisposable names = await _nameChanges.EnterSharedAsync(cancellationToken).ConfigureAwait(false);
        using SftpLease lease = await Connections.LeaseForFileAsync(cancellationToken).ConfigureAwait(false);
        return await Task.Run(
            () =>
            {
                SftpFileStream file = lease.Client.Open(path, mode, access);
                bool isReadOnly = !CanWrite(flags);
                Stream stream = isReadOnly ? SftpBlockStream.Over(file, lease.Client, ReadAhead) : file;
                return AddHandle(new SshFileHandle(path, stream, isReadOnly, lease.Connection), flags);
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task CloseAsync(string path, IntPtr fileHandle, CancellationToken cancellationToken = default)
    {
        if (!_handles.TryGetValue(fileHandle, out SshFileHandle? handle))
        {
            return;
        }

        await handle.Lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_handles.TryRemove(fileHandle, out SshFileHandle? removedHandle))
            {
                return;
            }

            if (!ReferenceEquals(handle, removedHandle))
            {
                throw new InvalidOperationException("The SFTP file handle changed unexpectedly.");
            }

            if (handle.IsReadOnly)
            {
                DisposeInBackground(handle);
            }
            else
            {
                handle.Dispose();
            }
        }
        finally
        {
            handle.Lock.Release();
        }
    }

    /// <summary>
    /// The server confirms a close only after everything that was read ahead, which can be megabytes nobody wants any
    /// more. Nothing depends on it for a file that was only read. The connection counts as busy until then.
    /// </summary>
    private void DisposeInBackground(SshFileHandle handle)
    {
        handle.Connection.AddLoad();
        _ = Task.Run(() =>
        {
            try
            {
                handle.Dispose();
            }
            catch (Exception exception)
            {
                _logger?.LogDebug(exception, "Could not close an SFTP file that was only read");
            }
            finally
            {
                handle.Connection.RemoveLoad();
            }
        });
    }

    public Task<int> ReadAsync(
        string path,
        IntPtr fileHandle,
        long offset,
        long size,
        IntPtr buffer,
        CancellationToken cancellationToken = default) =>
        AccessHandleAsync(
            fileHandle,
            async (handle, client) =>
            {
                Stream source = handle.ReadStream ??
                    await handle.OpenReadStreamAsync(client, ReadAhead, cancellationToken).ConfigureAwait(false);
                return await SshHandleOperations.ReadAsync(source, offset, size, buffer, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken,
            isOpeningByName: handle => handle.ReadStream is null);

    public Task<int> WriteAsync(
        string path,
        IntPtr fileHandle,
        long offset,
        long size,
        IntPtr buffer,
        CancellationToken cancellationToken = default) =>
        AccessHandleAsync(
            fileHandle,
            handle => SshHandleOperations.WriteAsync(handle, offset, size, buffer, cancellationToken),
            cancellationToken);

    public async Task<IEnumerable<FileObject>> ReadDirAsync(
        string realPath,
        bool readOnly = true,
        CancellationToken cancellationToken = default)
    {
        string path = ResolvePath(realPath);
        return await ExecuteAsync(client => client.ListDirectory(path)
            .Where(entry => entry.Name is not "." and not "..")
            .Select(entry => SftpOperations.CreateFileObject(
                this,
                SshPath.ToVirtual(_baseFolder, entry.FullName),
                entry.Name,
                entry.Attributes,
                readOnly))
            .ToArray(), cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> TestReadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await DirectoryExistsAsync("/", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger?.LogWarning(exception, "SFTP read test failed");
            return false;
        }
    }

    public async Task<bool> TestWriteAsync(CancellationToken cancellationToken = default)
    {
        string path = ResolvePath($".storagelib-{Guid.NewGuid():N}.tmp");
        try
        {
            await ExecuteAsync(client =>
            {
                using Stream stream = client.Create(path);
                stream.WriteByte(0);
            }, cancellationToken).ConfigureAwait(false);
            await DeleteAsync(path, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger?.LogWarning(exception, "SFTP write test failed");
            return false;
        }
    }

    public Task<bool> FileExistsAsync(string filePath, CancellationToken cancellationToken = default) =>
        ExistsAsync(filePath, false, cancellationToken);

    public Task<bool> DirectoryExistsAsync(string directoryPath, CancellationToken cancellationToken = default) =>
        ExistsAsync(directoryPath, true, cancellationToken);

    public async Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken = default)
    {
        string resolved = ResolvePath(path);
        await ChangeNamesAsync(client =>
        {
            SftpEntryOperations.DeleteDirectory(client, RequestsFor(client), resolved, cancellationToken);
            ForEachOpenHandle(handle => handle.ForgetName(resolved));
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<FileObject> GetFileInfoAsync(string filePath, CancellationToken cancellationToken = default)
    {
        return await TryGetFileInfoAsync(filePath, cancellationToken).ConfigureAwait(false)
            ?? throw new FileNotFoundException("The specified path does not exist.", filePath);
    }

    public async Task<FileObject?> TryGetFileInfoAsync(string filePath, CancellationToken cancellationToken = default)
    {
        string path = ResolvePath(filePath);
        return await ExecuteAsync(client =>
        {
            Renci.SshNet.Sftp.SftpFileAttributes attributes;
            try
            {
                attributes = client.GetAttributes(path);
            }
            catch (Renci.SshNet.Common.SftpPathNotFoundException)
            {
                return null;
            }

            string virtualPath = SshPath.ToVirtual(_baseFolder, path);
            return SftpOperations.CreateFileObject(
                this,
                virtualPath,
                SshPath.GetName(virtualPath),
                attributes,
                false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string filePath, CancellationToken cancellationToken = default)
    {
        string path = ResolvePath(filePath);
        await ChangeNamesAsync(client =>
        {
            if (SftpEntryOperations.DeleteFile(RequestsFor(client), path))
            {
                ForEachOpenHandle(handle => handle.ForgetName(path));
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task MoveAsync(
        string sourceFilePath,
        string destinationFilePath,
        bool overwrite,
        CancellationToken cancellationToken = default)
    {
        string source = ResolvePath(sourceFilePath);
        string destination = ResolvePath(destinationFilePath);
        await ChangeNamesAsync(client =>
        {
            bool isReplaced = SftpEntryOperations.Move(
                client, RequestsFor(client), source, destination, overwrite, cancellationToken);
            // Handles open on the replaced destination keep their file, but its name now belongs to the source.
            ForEachOpenHandle(handle =>
            {
                if (isReplaced)
                {
                    handle.ForgetName(destination);
                }

                handle.FollowRename(source, destination);
            });
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The exact-path requests for <paramref name="client"/>; warns once when they fall back to listings.</summary>
    private ISftpExactPathRequests RequestsFor(SftpClient client)
    {
        ISftpExactPathRequests requests = _requestsFor(client);
        if (requests is SftpListingRequests && Interlocked.Exchange(ref _hasWarnedOfListingRequests, 1) == 0)
        {
            _logger?.LogWarning(
                "SSH.NET's SFTP session cannot be reached; SFTP deletes and moves go through directory listings, " +
                "and overwriting moves are not atomic");
        }

        return requests;
    }

    public Task CreateDirectoryAsync(string directoryPath, CancellationToken cancellationToken = default) =>
        CreateDirectoryPathAsync(ResolvePath(directoryPath), cancellationToken);

    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        await CloseAllHandlesAsync(cancellationToken).ConfigureAwait(false);
        SftpConnectionPool? connections = Interlocked.Exchange(ref _connections, null);
        if (connections is null)
        {
            return;
        }

        await Task.Run(connections.Dispose, cancellationToken).ConfigureAwait(false);
    }

    public Task<long> GetTotalCapacityAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(long.MaxValue);
    }

    public Task<long> GetAvailableFreeSpaceAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(long.MaxValue);
    }

    public async Task CloseAllHandlesAsync(CancellationToken cancellationToken = default)
    {
        foreach (IntPtr handle in _handles.Keys)
        {
            await CloseAsync(string.Empty, handle, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task ChownAsync(string path, int uid, int gid, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        throw new NotSupportedException("SSH.NET does not expose an SFTP chown operation.");
    }

    public async Task SetTimesAsync(
        string path,
        DateTime accessTime,
        DateTime modifiedTime,
        CancellationToken cancellationToken = default)
    {
        string resolved = ResolvePath(path);
        await ExecuteAsync(client =>
        {
            var attributes = client.GetAttributes(resolved);
            attributes.LastAccessTime = accessTime;
            attributes.LastWriteTime = modifiedTime;
            client.SetAttributes(resolved, attributes);
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task FlushAsync(string path, IntPtr fileHandle, CancellationToken cancellationToken = default) =>
        AccessHandleAsync(
            fileHandle,
            handle => SshHandleOperations.FlushAsync(handle, cancellationToken),
            cancellationToken);

    public Task FAllocateAsync(
        string path,
        IntPtr fileHandle,
        int mode,
        long offset,
        long length,
        CancellationToken cancellationToken = default) =>
        AccessHandleAsync(
            fileHandle,
            handle => SshHandleOperations.AllocateAsync(handle, mode, offset, length),
            cancellationToken);

    public async Task TruncateAsync(
        string path,
        IntPtr fileHandle,
        long size,
        CancellationToken cancellationToken = default)
    {
        if (size < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size));
        }

        if (fileHandle != IntPtr.Zero)
        {
            await AccessHandleAsync(
                fileHandle,
                handle => SshHandleOperations.TruncateAsync(handle, size),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        string resolvedPath = ResolvePath(path);
        await ExecuteAsync(client =>
        {
            using Stream stream = client.Open(resolvedPath, FileMode.Open, FileAccess.Write);
            stream.SetLength(size);
        }, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        try
        {
            ShutdownAsync().GetAwaiter().GetResult();
        }
        finally
        {
            _isDisposed = true;
        }
    }

    private Task<TResult> AccessHandleAsync<TResult>(
        IntPtr fileHandle,
        Func<SshFileHandle, Task<TResult>> operation,
        CancellationToken cancellationToken) =>
        AccessHandleAsync(fileHandle, (handle, _) => operation(handle), cancellationToken);

    private async Task<TResult> AccessHandleAsync<TResult>(
        IntPtr fileHandle,
        Func<SshFileHandle, SftpClient, Task<TResult>> operation,
        CancellationToken cancellationToken,
        Func<SshFileHandle, bool>? isOpeningByName = null)
    {
        if (!_handles.TryGetValue(fileHandle, out SshFileHandle? handle))
        {
            throw new InvalidOperationException("The SFTP file handle is invalid.");
        }

        await handle.Lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (handle.IsClosed)
            {
                throw new InvalidOperationException("The SFTP file handle is closed.");
            }

            // Before the connection, as everywhere: a rename holds the names while it waits for a connection, and there
            // may be only one.
            using IDisposable? names = isOpeningByName?.Invoke(handle) == true
                ? await _nameChanges.EnterSharedAsync(cancellationToken).ConfigureAwait(false)
                : null;
            using SftpLease lease = await SftpConnectionPool.LeaseAsync(handle.Connection, cancellationToken).ConfigureAwait(false);
            return await operation(handle, lease.Client).ConfigureAwait(false);
        }
        finally
        {
            handle.Lock.Release();
        }
    }

    private async Task<TResult> ExecuteAsync<TResult>(
        Func<SftpClient, TResult> operation,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        using SftpLease lease = await Connections.LeaseForNamesAsync(cancellationToken).ConfigureAwait(false);
        return await Task.Run(() => operation(lease.Client), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs an operation that takes names away or gives them to other files.</summary>
    private async Task ChangeNamesAsync(Action<SftpClient> operation, CancellationToken cancellationToken)
    {
        using IDisposable names = await _nameChanges.EnterAloneAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(operation, cancellationToken).ConfigureAwait(false);
    }

    private SftpConnectionPool Connections =>
        _connections ?? throw new InvalidOperationException("SFTP storage is not initialized.");

    private Task ExecuteAsync(Action<SftpClient> operation, CancellationToken cancellationToken) =>
        ExecuteAsync(client =>
        {
            operation(client);
            return 0;
        }, cancellationToken);

    private async Task<bool> ExistsAsync(string path, bool isDirectory, CancellationToken cancellationToken)
    {
        string resolved = ResolvePath(path);
        return await ExecuteAsync(client =>
        {
            if (!client.Exists(resolved))
            {
                return false;
            }

            return client.GetAttributes(resolved).IsDirectory == isDirectory;
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task CreateDirectoryPathAsync(string path, CancellationToken cancellationToken)
    {
        await ExecuteAsync(
            client => SftpOperations.CreateDirectoryPath(client, path),
            cancellationToken).ConfigureAwait(false);
    }

    private static bool CanWrite(OpenFlags flags) => FuseFlags.IsWriteAccess(flags) || flags.HasFlag(OpenFlags.Create);

    private IntPtr AddHandle(SshFileHandle handle, OpenFlags flags)
    {
        try
        {
            if (flags.HasFlag(OpenFlags.Append))
            {
                handle.Stream.Seek(0, SeekOrigin.End);
            }

            IntPtr id = new(Interlocked.Increment(ref _nextHandle));
            if (!_handles.TryAdd(id, handle))
            {
                throw new InvalidOperationException("Could not allocate an SFTP file handle.");
            }

            return id;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Runs <paramref name="update"/> on every open handle. Called while names may only change here, as reads that
    /// open a file by a handle's name wait for that, so a read never sees a name halfway through a change.
    /// </summary>
    private void ForEachOpenHandle(Action<SshFileHandle> update)
    {
        foreach (SshFileHandle handle in _handles.Values)
        {
            update(handle);
        }
    }

    private string ResolvePath(string path)
    {
        return SshPath.Resolve(_baseFolder, path);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
    }
}