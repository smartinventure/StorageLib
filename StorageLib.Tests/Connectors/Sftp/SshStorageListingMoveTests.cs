using Microsoft.VisualStudio.TestTools.UnitTesting;
using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors.Sftp;

/// <summary>
/// MoveAsync through directory listings, as SshStorage does when the reflection binding is unavailable: posix-rename
/// cannot be reached, so an existing destination is removed and then the source renamed.
/// </summary>
[TestClass]
public class SshStorageListingMoveTests
{
    private const string Base = "/base";

    private FakeSftpServer _server = null!;

    [TestInitialize]
    public void CreateServer()
    {
        _server = new FakeSftpServer();
        _server.AddDirectory(Base);
        _server.AddFile("/base/next.bin", [1, 2, 3]);
        _server.AddFile("/base/current.bin", [9]);
    }

    [TestMethod]
    public async Task MoveAsync_OverwriteExistingFile_RemovesThenRenames()
    {
        using SshStorage storage = SshNetInternals.CreateListingStorage(_server, Base);
        _server.Requests.Clear();

        await storage.MoveAsync("/next.bin", "/current.bin", overwrite: true);

        CollectionAssert.AreEqual(
            new[] { "REMOVE /base/current.bin", "RENAME /base/next.bin /base/current.bin" },
            _server.Requests);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, _server.ReadFile("/base/current.bin"));
    }

    [TestMethod]
    public async Task MoveAsync_ExistingDestinationWithoutOverwrite_ThrowsAndKeepsBoth()
    {
        using SshStorage storage = SshNetInternals.CreateListingStorage(_server, Base);

        await Assert.ThrowsExactlyAsync<IOException>(
            () => storage.MoveAsync("/next.bin", "/current.bin", overwrite: false));

        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, _server.ReadFile("/base/next.bin"));
        CollectionAssert.AreEqual(new byte[] { 9 }, _server.ReadFile("/base/current.bin"));
    }

    [TestMethod]
    public async Task MoveAsync_MissingSource_ThrowsAndKeepsTheDestination()
    {
        using SshStorage storage = SshNetInternals.CreateListingStorage(_server, Base);

        await Assert.ThrowsExactlyAsync<FileNotFoundException>(
            () => storage.MoveAsync("/missing.bin", "/current.bin", overwrite: true));

        CollectionAssert.AreEqual(new byte[] { 9 }, _server.ReadFile("/base/current.bin"));
    }

    [TestMethod]
    public async Task MoveAsync_OverwriteDirectoryWithDirectory_ReplacesIt()
    {
        _server.AddDirectory("/base/from");
        _server.AddFile("/base/from/a.txt", [1]);
        _server.AddDirectory("/base/to");
        _server.AddFile("/base/to/b.txt", [2]);
        using SshStorage storage = SshNetInternals.CreateListingStorage(_server, Base);

        await storage.MoveAsync("/from", "/to", overwrite: true);

        Assert.IsNull(_server.KindOf("/base/from"));
        Assert.IsNull(_server.KindOf("/base/to/b.txt"));
        CollectionAssert.AreEqual(new byte[] { 1 }, _server.ReadFile("/base/to/a.txt"));
    }
}
