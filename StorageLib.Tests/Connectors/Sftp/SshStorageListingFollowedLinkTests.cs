using Microsoft.VisualStudio.TestTools.UnitTesting;
using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors.Sftp;

/// <summary>
/// The listing fallback learns what an entry is from READDIR. A server whose READDIR follows links lists a link to a
/// directory as a directory, and a recursive delete through it would empty what it points to. Such deletes and
/// replacements must refuse instead.
/// </summary>
[TestClass]
public class SshStorageListingFollowedLinkTests
{
    private const string Base = "/base";
    private const string OutsideFolder = "/outside";
    private const string OutsideFile = "/outside/secret.txt";
    private static readonly byte[] Secret = [7, 7, 7];

    private FakeSftpServer _server = null!;

    [TestInitialize]
    public void CreateServer()
    {
        _server = new FakeSftpServer { IsListingFollowingLinks = true };
        _server.AddDirectory(Base);
        _server.AddDirectory(OutsideFolder);
        _server.AddFile(OutsideFile, Secret);
    }

    [TestMethod]
    public async Task DeleteDirectoryAsync_PathIsLinkToDirectory_ThrowsIOExceptionAndKeepsTheTarget()
    {
        _server.AddLink("/base/dirlink", OutsideFolder);
        using SshStorage storage = SshNetInternals.CreateListingStorage(_server, Base);

        await Assert.ThrowsExactlyAsync<IOException>(() => storage.DeleteDirectoryAsync("/dirlink"));

        AssertOutsideUntouched();
    }

    [TestMethod]
    public async Task DeleteDirectoryAsync_DirectoryHoldsLinkToDirectory_ThrowsIOExceptionAndKeepsTheTarget()
    {
        _server.AddDirectory("/base/dir");
        _server.AddLink("/base/dir/inner", OutsideFolder);
        using SshStorage storage = SshNetInternals.CreateListingStorage(_server, Base);

        await Assert.ThrowsExactlyAsync<IOException>(() => storage.DeleteDirectoryAsync("/dir"));

        AssertOutsideUntouched();
    }

    [TestMethod]
    public async Task MoveAsync_OverwriteDestinationIsLinkToDirectory_ThrowsIOExceptionAndKeepsTheTarget()
    {
        _server.AddDirectory("/base/from");
        _server.AddLink("/base/dirlink", OutsideFolder);
        using SshStorage storage = SshNetInternals.CreateListingStorage(_server, Base);

        await Assert.ThrowsExactlyAsync<IOException>(
            () => storage.MoveAsync("/from", "/dirlink", overwrite: true));

        AssertOutsideUntouched();
        Assert.AreEqual(FakeSftpNodeKind.Directory, _server.KindOf("/base/from"));
    }

    [TestMethod]
    public async Task DeleteDirectoryAsync_RealDirectory_DeletesIt()
    {
        _server.AddDirectory("/base/dir");
        _server.AddDirectory("/base/dir/sub");
        _server.AddFile("/base/dir/sub/a.txt", [1]);
        using SshStorage storage = SshNetInternals.CreateListingStorage(_server, Base);

        await storage.DeleteDirectoryAsync("/dir");

        Assert.IsNull(_server.KindOf("/base/dir"));
        AssertOutsideUntouched();
    }

    private void AssertOutsideUntouched()
    {
        Assert.AreEqual(FakeSftpNodeKind.Directory, _server.KindOf(OutsideFolder));
        CollectionAssert.AreEqual(Secret, _server.ReadFile(OutsideFile));
    }
}
