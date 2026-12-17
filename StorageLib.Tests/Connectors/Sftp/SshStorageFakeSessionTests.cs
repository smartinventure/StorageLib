using Microsoft.VisualStudio.TestTools.UnitTesting;
using StorageLib.Abstractions;
using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors.Sftp;

/// <summary>The fake SFTP server answers SshStorage's ordinary requests, so the other SFTP tests test something.</summary>
[TestClass]
public class SshStorageFakeSessionTests
{
    [TestMethod]
    public async Task ReadAsync_AfterWriteThroughReadWriteHandle_ReturnsTheWrittenBytes()
    {
        var server = new FakeSftpServer();
        server.AddDirectory("/base");
        using SshStorage storage = SshNetInternals.CreateStorage(server, "/base");

        IntPtr handle = await storage.OpenAsync("/file.bin", OpenFlags.Create | OpenFlags.ReadWrite);
        await SftpTestFiles.WriteAsync(storage, "/file.bin", handle, 0, [1, 2, 3, 4]);
        byte[] read = await SftpTestFiles.ReadAsync(storage, "/file.bin", handle, 1, 10);
        await storage.CloseAsync("/file.bin", handle);

        CollectionAssert.AreEqual(new byte[] { 2, 3, 4 }, read);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, server.ReadFile("/base/file.bin"));
    }

    [TestMethod]
    public async Task ReadDirAsync_FolderWithEntries_ListsThem()
    {
        var server = new FakeSftpServer();
        server.AddDirectory("/base");
        server.AddFile("/base/a.txt", [1]);
        server.AddDirectory("/base/sub");
        using SshStorage storage = SshNetInternals.CreateStorage(server, "/base");

        var entries = (await storage.ReadDirAsync("/")).ToDictionary(entry => entry.Filename, entry => entry.IsDirectory);

        Assert.AreEqual(2, entries.Count);
        Assert.IsFalse(entries["a.txt"]);
        Assert.IsTrue(entries["sub"]);
    }
}
