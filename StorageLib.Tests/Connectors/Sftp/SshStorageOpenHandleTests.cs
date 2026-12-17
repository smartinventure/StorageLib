using Microsoft.VisualStudio.TestTools.UnitTesting;
using StorageLib.Abstractions;
using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors.Sftp;

/// <summary>
/// Reads on a writable SFTP handle go through a second, read-only SFTP handle that is opened by name. When the file
/// is renamed while it is open, that name must follow the file, or the read opens a missing name or another file.
/// </summary>
[TestClass]
public class SshStorageOpenHandleTests
{
    private const string Base = "/base";

    private FakeSftpServer _server = null!;

    /// <summary>The storage under test; <see cref="SshStorageOpenHandleTestsListing"/> runs the same tests through listings.</summary>
    protected virtual SshStorage CreateStorage(FakeSftpServer server, string baseFolder) =>
        SshNetInternals.CreateStorage(server, baseFolder);

    [TestInitialize]
    public void CreateServer()
    {
        _server = new FakeSftpServer();
        _server.AddDirectory(Base);
        _server.AddFile("/base/a.bin", [1, 2, 3]);
    }

    [TestMethod]
    public async Task ReadAsync_WritableHandleAfterRenameThroughStorage_ReadsTheRenamedFile()
    {
        using SshStorage storage = CreateStorage(_server, Base);
        IntPtr handle = await storage.OpenAsync("/a.bin", OpenFlags.ReadWrite);

        await storage.MoveAsync("/a.bin", "/b.bin", overwrite: false);
        byte[] read = await SftpTestFiles.ReadAsync(storage, "/b.bin", handle, 0, 3);

        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, read);
    }

    [TestMethod]
    public async Task ReadAsync_WritableHandleAfterReadWriteAndRename_ReadsTheWrittenBytes()
    {
        using SshStorage storage = CreateStorage(_server, Base);
        IntPtr handle = await storage.OpenAsync("/a.bin", OpenFlags.ReadWrite);
        await SftpTestFiles.ReadAsync(storage, "/a.bin", handle, 0, 3);

        await storage.MoveAsync("/a.bin", "/b.bin", overwrite: false);
        await SftpTestFiles.WriteAsync(storage, "/b.bin", handle, 0, [9]);
        byte[] read = await SftpTestFiles.ReadAsync(storage, "/b.bin", handle, 0, 3);

        CollectionAssert.AreEqual(new byte[] { 9, 2, 3 }, read);
    }

    [TestMethod]
    public async Task ReadAsync_WritableHandleInRenamedFolder_ReadsTheFile()
    {
        _server.AddDirectory("/base/dir");
        _server.AddFile("/base/dir/c.bin", [4, 5]);
        using SshStorage storage = CreateStorage(_server, Base);
        IntPtr handle = await storage.OpenAsync("/dir/c.bin", OpenFlags.ReadWrite);

        await storage.MoveAsync("/dir", "/moved", overwrite: false);
        byte[] read = await SftpTestFiles.ReadAsync(storage, "/moved/c.bin", handle, 0, 2);

        CollectionAssert.AreEqual(new byte[] { 4, 5 }, read);
    }

    [TestMethod]
    public async Task ReadAsync_WritableHandleWhoseNameWasTakenByAnotherFile_DoesNotReadTheOtherFile()
    {
        _server.AddFile("/base/other.bin", [8, 8, 8]);
        using SshStorage storage = CreateStorage(_server, Base);
        IntPtr handle = await storage.OpenAsync("/a.bin", OpenFlags.ReadWrite);

        await storage.MoveAsync("/other.bin", "/a.bin", overwrite: true);

        await Assert.ThrowsExactlyAsync<IOException>(() => SftpTestFiles.ReadAsync(storage, "/a.bin", handle, 0, 3));
    }
}
