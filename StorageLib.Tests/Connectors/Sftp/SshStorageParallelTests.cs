using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;
using StorageLib.Abstractions;
using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors.Sftp;

/// <summary>A slow read must not keep the rest of the storage waiting, and a server may allow only one connection.</summary>
[TestClass]
public class SshStorageParallelTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Moment = TimeSpan.FromMilliseconds(300);

    private FakeSftpServer _server = null!;
    private int _connectionsOpened;

    [TestInitialize]
    public void CreateServer()
    {
        _server = new FakeSftpServer();
        _server.AddDirectory("/base");
        _server.AddFile("/base/slow.bin", new byte[1000]);
        _server.AddFile("/base/other.bin", [1, 2, 3]);
    }

    [TestMethod]
    public void ReadDirAsync_WhileAFileIsRead_DoesNotWaitForIt()
    {
        using SshStorage storage = CreateStorage();

        WhileSlowFileIsRead(storage, () =>
            Assert.IsTrue(Task.Run(() => storage.ReadDirAsync("/")).Wait(Patience), "The listing waited for the read."));
    }

    [TestMethod]
    public void ReadAsync_WhileAnotherFileIsRead_DoesNotWaitForIt()
    {
        using SshStorage storage = CreateStorage();

        WhileSlowFileIsRead(storage, () =>
        {
            Task<byte[]> other = Task.Run(async () =>
            {
                IntPtr handle = await storage.OpenAsync("/other.bin", OpenFlags.ReadOnly);
                return await SftpTestFiles.ReadAsync(storage, "/other.bin", handle, 0, 3);
            });
            Assert.IsTrue(other.Wait(Patience), "The second file waited for the first.");
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, other.Result);
        });
    }

    [TestMethod]
    public void MoveAsync_WhileAnotherFileIsRead_DoesNotWaitForIt()
    {
        using SshStorage storage = CreateStorage();

        WhileSlowFileIsRead(storage, () =>
            Assert.IsTrue(Task.Run(() => storage.MoveAsync("/other.bin", "/new.bin", overwrite: false)).Wait(Patience)));

        Assert.AreEqual(FakeSftpNodeKind.File, _server.KindOf("/base/new.bin"));
    }

    [TestMethod]
    public async Task OpenAsync_ServerRefusesMoreConnections_UsesTheFirstForEverything()
    {
        using var storage = new SshStorage { BaseFolderOrContainer = "/base" };
        storage.UseClient(SshNetInternals.CreateClient(_server), _ =>
        {
            _connectionsOpened++;
            throw new IOException("Too many connections.");
        });

        IntPtr handle = await storage.OpenAsync("/other.bin", OpenFlags.ReadOnly);
        byte[] read = await SftpTestFiles.ReadAsync(storage, "/other.bin", handle, 0, 3);
        IntPtr second = await storage.OpenAsync("/slow.bin", OpenFlags.ReadOnly);

        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, read);
        Assert.AreNotEqual(handle, second);
        Assert.AreEqual(1, _connectionsOpened, "It must not keep knocking.");
    }

    // A file open for reading and writing is opened once more to be read, by its name, while a rename changes names.
    [TestMethod]
    public void MoveAsync_OnTheOnlyConnectionWhileAFileIsReopenedToRead_BothFinish()
    {
        using var storage = new SshStorage { BaseFolderOrContainer = "/base" };
        storage.UseClient(SshNetInternals.CreateClient(_server));
        IntPtr handle = storage.OpenAsync("/other.bin", OpenFlags.ReadWrite).GetAwaiter().GetResult();
        Task<byte[]>? read = null;
        Task? move = null;

        WhileSlowFileIsRead(storage, () =>
        {
            read = Task.Run(() => SftpTestFiles.ReadAsync(storage, "/other.bin", handle, 0, 3));
            Assert.IsFalse(read.Wait(Moment), "The read was meant to wait for the connection.");
            move = Task.Run(() => storage.MoveAsync("/other.bin", "/new.bin", overwrite: false));
            Assert.IsFalse(move.Wait(Moment), "The rename was meant to wait for the connection.");
        });

        Assert.IsTrue(Task.WaitAll([read!, move!], Patience), "They wait for each other.");
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, read!.Result);
    }

    [TestMethod]
    public async Task OpenAsync_FilesOneAfterTheOther_NeedsOnlyOneMoreConnection()
    {
        using SshStorage storage = CreateStorage();

        for (int i = 0; i < 5; i++)
        {
            IntPtr handle = await storage.OpenAsync("/other.bin", OpenFlags.ReadWrite);
            await storage.CloseAsync("/other.bin", handle);
            await storage.ReadDirAsync("/");
        }

        Assert.AreEqual(1, _connectionsOpened);
    }

    [TestMethod]
    public async Task OpenAsync_ManyAtOnce_StaysWithinTheLimits()
    {
        using SshStorage storage = CreateStorage();

        await Task.WhenAll(Enumerable.Range(0, 50).Select(index => Task.Run(async () =>
        {
            IntPtr handle = await storage.OpenAsync("/other.bin", OpenFlags.ReadOnly);
            await storage.ReadDirAsync("/");
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await SftpTestFiles.ReadAsync(storage, "/other.bin", handle, 0, 3));
            await storage.CloseAsync("/other.bin", handle);
        })));

        int limit = SftpConnectionPool.FileConnectionLimit + SftpConnectionPool.NameConnectionLimit - 1;
        Assert.IsTrue(_connectionsOpened <= limit, $"{_connectionsOpened} connections were opened.");
    }

    private SshStorage CreateStorage()
    {
        var storage = new SshStorage { BaseFolderOrContainer = "/base" };
        storage.UseClient(SshNetInternals.CreateClient(_server), async token =>
        {
            Interlocked.Increment(ref _connectionsOpened);
            await Task.Yield();
            return SshNetInternals.CreateClient(_server);
        });
        return storage;
    }

    /// <summary>The fake server locks a file's node to read it, so holding that lock makes the read hang.</summary>
    private void WhileSlowFileIsRead(SshStorage storage, Action action)
    {
        IntPtr handle = storage.OpenAsync("/slow.bin", OpenFlags.ReadOnly).GetAwaiter().GetResult();
        FakeSftpNode node = _server.Open("/base/slow.bin", create: false, exclusive: false, truncate: false);
        Task<byte[]> read;
        lock (node)
        {
            read = Task.Run(() => SftpTestFiles.ReadAsync(storage, "/slow.bin", handle, 0, 1000));
            Assert.IsFalse(read.Wait(Moment), "The read was meant to hang.");
            action();
        }

        Assert.IsTrue(read.Wait(Patience));
        Assert.AreEqual(1000, read.Result.Length);
    }
}
