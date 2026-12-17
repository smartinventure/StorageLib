using System.Reflection;
using Microsoft.Extensions.Logging;
using Renci.SshNet;
using Renci.SshNet.Sftp;
using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors.Sftp;

/// <summary>
/// Builds what SSH.NET keeps internal, so that a real <see cref="SftpClient"/> can talk to a <see cref="FakeSftpServer"/>
/// instead of a network connection: the client's own code (paths made canonical with REALPATH, streams, listings)
/// runs unchanged, only the SFTP session below it is the fake.
/// </summary>
public static class SshNetInternals
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private const uint RegularFileType = 0x8000;
    private const uint DirectoryType = 0x4000;
    private const uint LinkType = 0xA000;
    private const uint FileMode = 0x1A4;
    private const uint DirectoryMode = 0x1ED;
    private const int OpenCreate = 8;
    private const int OpenTruncate = 16;
    private const int OpenExclusive = 32;

    private static readonly Assembly SshNet = typeof(SftpClient).Assembly;

    public static Type SessionInterface { get; } = SshNet.GetType("Renci.SshNet.Sftp.ISftpSession", throwOnError: true)!;

    /// <summary>An <see cref="SshStorage"/> whose SFTP connection is <paramref name="server"/>.</summary>
    public static SshStorage CreateStorage(
        FakeSftpServer server,
        string baseFolder = "/",
        ILogger<SshStorage>? logger = null) =>
        CreateStorage(server, baseFolder, SftpExactPathRequests.For, logger);

    /// <summary>
    /// An <see cref="SshStorage"/> on <paramref name="server"/> that sends exact-path requests through directory
    /// listings, as it does when the reflection binding is unavailable (a trimmed build, another SSH.NET version).
    /// </summary>
    public static SshStorage CreateListingStorage(
        FakeSftpServer server,
        string baseFolder = "/",
        ILogger<SshStorage>? logger = null) =>
        CreateStorage(server, baseFolder, client => new SftpListingRequests(client), logger);

    private static SshStorage CreateStorage(
        FakeSftpServer server,
        string baseFolder,
        Func<SftpClient, ISftpExactPathRequests> requestsFor,
        ILogger<SshStorage>? logger)
    {
        var storage = new SshStorage(requestsFor, logger) { BaseFolderOrContainer = baseFolder };
        typeof(SshStorage).GetField("_client", Instance)!.SetValue(storage, CreateClient(server));
        return storage;
    }

    /// <summary>A real <see cref="SftpClient"/> whose SFTP session is <paramref name="server"/>.</summary>
    public static SftpClient CreateClient(FakeSftpServer server)
    {
        var client = new SftpClient("127.0.0.1", "user", "password");
        object session = FakeSftpSession.Create(server);
        typeof(SftpClient).GetField("_sftpSession", Instance)!.SetValue(client, session);
        return client;
    }

    public static SftpFileAttributes Attributes(FakeSftpNode node)
    {
        uint permissions = node.Kind switch
        {
            FakeSftpNodeKind.Directory => DirectoryType | DirectoryMode,
            FakeSftpNodeKind.Link => LinkType | DirectoryMode,
            _ => RegularFileType | FileMode
        };
        long size = node.Kind == FakeSftpNodeKind.File ? node.Content.Length : 0;
        DateTime now = DateTime.UtcNow;
        return (SftpFileAttributes)typeof(SftpFileAttributes)
            .GetConstructors(Instance)
            .Single(constructor => constructor.GetParameters().Length == 7)
            .Invoke([now, now, size, 0, 0, permissions, new Dictionary<string, string>()]);
    }

    /// <summary>SSH.NET's ReadOnlyMemoryOwner holding <paramref name="data"/>.</summary>
    public static object MemoryOwner(byte[] data)
    {
        Type bufferType = SshNet.GetType("System.Net.ArrayBuffer", throwOnError: true)!;
        object buffer = bufferType.GetConstructor(Instance, [typeof(byte[])])!.Invoke([data]);
        // ArrayBuffer(byte[]) starts empty; Commit marks the bytes as filled. The call changes the boxed copy.
        if (bufferType.GetProperty("ActiveLength", Instance)!.GetValue(buffer) is 0 && data.Length > 0)
        {
            bufferType.GetMethod("Commit", Instance)!.Invoke(buffer, [data.Length]);
        }

        Type ownerType = SshNet.GetType("Renci.SshNet.Common.ReadOnlyMemoryOwner", throwOnError: true)!;
        return ownerType.GetConstructor(Instance, [bufferType])!.Invoke([buffer]);
    }

    public static (bool Create, bool Exclusive, bool Truncate) OpenMode(object flags)
    {
        int value = Convert.ToInt32(flags);
        return ((value & OpenCreate) != 0, (value & OpenExclusive) != 0, (value & OpenTruncate) != 0);
    }
}
