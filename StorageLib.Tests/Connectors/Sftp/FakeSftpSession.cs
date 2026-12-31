using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Renci.SshNet.Sftp;

namespace StorageLib.Tests.Connectors.Sftp;

/// <summary>
/// SSH.NET's internal ISftpSession, answered by a <see cref="FakeSftpServer"/>. Members the tests do not need throw
/// <see cref="NotSupportedException"/>, so a test cannot pass by accident through a request that is not modelled.
/// </summary>
public class FakeSftpSession : DispatchProxy
{
    private const uint ProtocolVersion = 3;
    private const int NoTimeout = -1;

    private readonly ConcurrentDictionary<string, OpenItem> _open = new();
    private FakeSftpServer _server = null!;
    private long _nextHandle;

    public static object Create(FakeSftpServer server)
    {
        object proxy = Create(SshNetInternals.SessionInterface, typeof(FakeSftpSession));
        ((FakeSftpSession)proxy)._server = server;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        args ??= [];
        string name = targetMethod.Name;
        bool isAsync = name.EndsWith("Async", StringComparison.Ordinal);
        string request = isAsync ? name[..^"Async".Length] : name;
        Type returnType = targetMethod.ReturnType;
        if (!isAsync)
        {
            return request == "RequestRead" ? Read(args) : Answer(request, args);
        }

        try
        {
            object? result = request == "RequestRead" ? SshNetInternals.MemoryOwner(Read(args)) : Answer(request, args);
            return returnType == typeof(Task) ? Task.CompletedTask : FromResult(returnType, result);
        }
        catch (Exception exception)
        {
            return returnType == typeof(Task) ? Task.FromException(exception) : FromException(returnType, exception);
        }
    }

    private object? Answer(string request, object?[] args) => request switch
    {
        "get_ProtocolVersion" => ProtocolVersion,
        "get_WorkingDirectory" => "/",
        "get_IsOpen" => true,
        "get_OperationTimeout" => NoTimeout,
        "get_SessionLoggerFactory" => NullLoggerFactory.Instance,
        "set_OperationTimeout" or "Connect" or "Disconnect" or "Dispose" => null,
        "GetCanonicalPath" => CanonicalPath((string)args[0]!),
        "RequestLStat" => SshNetInternals.Attributes(_server.LStat((string)args[0]!)),
        "RequestStat" => SshNetInternals.Attributes(_server.Stat((string)args[0]!)),
        "RequestRemove" => Run(() => _server.Remove((string)args[0]!)),
        "RequestRmDir" => Run(() => _server.RemoveDirectory((string)args[0]!)),
        "RequestMkDir" => Run(() => _server.MakeDirectory((string)args[0]!)),
        "RequestRename" => Run(() => _server.Rename((string)args[0]!, (string)args[1]!)),
        "RequestPosixRename" => Run(() => _server.PosixRename((string)args[0]!, (string)args[1]!)),
        "RequestOpenDir" => Register(new OpenItem(null, _server.ReadDirectory((string)args[0]!))),
        "RequestReadDir" => ReadDirectory((byte[])args[0]!),
        "RequestOpen" => Open((string)args[0]!, args[1]!),
        "RequestFStat" => SshNetInternals.Attributes(File((byte[])args[0]!)),
        "RequestWrite" when args.Length == 6 => Write(args),
        "RequestFSetStat" => Run(() => File((byte[])args[0]!).Content.SetLength(((SftpFileAttributes)args[1]!).Size)),
        "RequestClose" => Run(() => _open.TryRemove(Key((byte[])args[0]!), out _)),
        "CalculateOptimalReadLength" or "CalculateOptimalWriteLength" => args[0],
        _ => throw new NotSupportedException($"The fake SFTP session does not model {request}.")
    };

    /// <summary>As SSH.NET does it: REALPATH of the path, else REALPATH of its parent and the last name.</summary>
    private string CanonicalPath(string path)
    {
        try
        {
            return _server.RealPath(path);
        }
        catch (Renci.SshNet.Common.SftpPathNotFoundException)
        {
            int slash = path.LastIndexOf('/');
            if (slash < 0 || path == "/")
            {
                return path;
            }

            try
            {
                string parent = _server.RealPath(slash == 0 ? "/" : path[..slash]);
                return parent.EndsWith('/') ? parent + path[(slash + 1)..] : $"{parent}/{path[(slash + 1)..]}";
            }
            catch (Renci.SshNet.Common.SftpPathNotFoundException)
            {
                return path;
            }
        }
    }

    private byte[] Open(string path, object flags)
    {
        var (create, exclusive, truncate) = SshNetInternals.OpenMode(flags);
        return Register(new OpenItem(_server.Open(path, create, exclusive, truncate), null));
    }

    private object? ReadDirectory(byte[] handle)
    {
        OpenItem item = _open[Key(handle)];
        if (item.IsListed)
        {
            return null;
        }

        item.IsListed = true;
        return item.Listing!
            .Select(entry => new KeyValuePair<string, SftpFileAttributes>(entry.Key, SshNetInternals.Attributes(entry.Value)))
            .ToArray();
    }

    private byte[] Read(object?[] args)
    {
        FakeSftpNode file = File((byte[])args[0]!);
        _server.Reads.Enqueue(((long)(ulong)args[1]!, (int)(uint)args[2]!));
        lock (file)
        {
            long start = Math.Min((long)(ulong)args[1]!, file.Content.Length);
            int count = (int)Math.Min((uint)args[2]!, file.Content.Length - start);
            return file.Content.GetBuffer().AsSpan((int)start, count).ToArray();
        }
    }

    private object? Write(object?[] args)
    {
        FakeSftpNode file = File((byte[])args[0]!);
        lock (file)
        {
            file.Content.Position = (long)(ulong)args[1]!;
            file.Content.Write((byte[])args[2]!, (int)args[3]!, (int)args[4]!);
        }

        (args[5] as EventWaitHandle)?.Set();
        return null;
    }

    private FakeSftpNode File(byte[] handle) => _open[Key(handle)].File ?? throw new InvalidOperationException("Not a file handle.");

    private byte[] Register(OpenItem item)
    {
        byte[] handle = BitConverter.GetBytes(Interlocked.Increment(ref _nextHandle));
        _open[Key(handle)] = item;
        return handle;
    }

    private static object? Run(Action action)
    {
        action();
        return null;
    }

    private static string Key(byte[] handle) => Convert.ToHexString(handle);

    private static object FromResult(Type taskType, object? result) =>
        typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(taskType.GetGenericArguments()[0]).Invoke(null, [result])!;

    private static object FromException(Type taskType, Exception exception) =>
        typeof(Task).GetMethods().Single(method => method.Name == nameof(Task.FromException) && method.IsGenericMethod)
            .MakeGenericMethod(taskType.GetGenericArguments()[0]).Invoke(null, [exception])!;

    private sealed class OpenItem(FakeSftpNode? file, IReadOnlyList<KeyValuePair<string, FakeSftpNode>>? listing)
    {
        public FakeSftpNode? File { get; } = file;

        public IReadOnlyList<KeyValuePair<string, FakeSftpNode>>? Listing { get; } = listing;

        public bool IsListed { get; set; }
    }
}
