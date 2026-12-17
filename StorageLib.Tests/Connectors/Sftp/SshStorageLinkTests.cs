using Microsoft.VisualStudio.TestTools.UnitTesting;
using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors.Sftp;

/// <summary>
/// SSH.NET makes every path canonical with REALPATH before it acts, and an OpenSSH server resolves links in
/// REALPATH, so DeleteFile, RenameFile and DeleteDirectory acted on what a link points to. Deleting, overwriting and
/// renaming must act on the link itself, and a recursive delete must not descend through a link.
/// </summary>
[TestClass]
public class SshStorageLinkTests
{
    private const string Base = "/base";
    private const string OutsideFolder = "/outside";
    private const string OutsideFile = "/outside/secret.txt";
    private static readonly byte[] Secret = [7, 7, 7];

    private FakeSftpServer _server = null!;

    /// <summary>The storage under test; <see cref="SshStorageLinkTestsListing"/> runs the same tests through listings.</summary>
    protected virtual SshStorage CreateStorage(FakeSftpServer server, string baseFolder) =>
        SshNetInternals.CreateStorage(server, baseFolder);

    [TestInitialize]
    public void CreateServer()
    {
        _server = new FakeSftpServer();
        _server.AddDirectory(Base);
        _server.AddDirectory(OutsideFolder);
        _server.AddFile(OutsideFile, Secret);
    }

    [TestMethod]
    public async Task DeleteAsync_PathIsLinkToFile_RemovesTheLinkAndKeepsTheTarget()
    {
        _server.AddLink("/base/link", OutsideFile);
        using SshStorage storage = CreateStorage(_server, Base);

        await storage.DeleteAsync("/link");

        Assert.IsNull(_server.KindOf("/base/link"));
        AssertOutsideUntouched();
    }

    [TestMethod]
    public async Task DeleteDirectoryAsync_DirectoryHoldsLinks_RemovesTheLinksAndKeepsTheirTargets()
    {
        _server.AddDirectory("/base/dir");
        _server.AddFile("/base/dir/own.txt", [1]);
        _server.AddLink("/base/dir/to-folder", OutsideFolder);
        _server.AddLink("/base/dir/to-file", OutsideFile);
        using SshStorage storage = CreateStorage(_server, Base);

        await storage.DeleteDirectoryAsync("/dir");

        Assert.IsNull(_server.KindOf("/base/dir"));
        AssertOutsideUntouched();
    }

    [TestMethod]
    public async Task DeleteDirectoryAsync_PathIsLinkToDirectory_RemovesOnlyTheLink()
    {
        _server.AddLink("/base/dirlink", OutsideFolder);
        using SshStorage storage = CreateStorage(_server, Base);

        await storage.DeleteDirectoryAsync("/dirlink");

        Assert.IsNull(_server.KindOf("/base/dirlink"));
        AssertOutsideUntouched();
    }

    [TestMethod]
    public async Task MoveAsync_OverwriteDestinationIsLink_ReplacesTheLinkNotItsTarget()
    {
        _server.AddFile("/base/new.txt", [1, 2]);
        _server.AddLink("/base/current", OutsideFile);
        using SshStorage storage = CreateStorage(_server, Base);

        await storage.MoveAsync("/new.txt", "/current", overwrite: true);

        Assert.AreEqual(FakeSftpNodeKind.File, _server.KindOf("/base/current"));
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, _server.ReadFile("/base/current"));
        Assert.IsNull(_server.KindOf("/base/new.txt"));
        AssertOutsideUntouched();
    }

    [TestMethod]
    public async Task MoveAsync_OverwriteDestinationIsLinkWithoutPosixRename_ReplacesTheLinkNotItsTarget()
    {
        _server.PosixRenameSupport = FakePosixRename.NotOffered;
        _server.AddFile("/base/new.txt", [1, 2]);
        _server.AddLink("/base/current", OutsideFile);
        using SshStorage storage = CreateStorage(_server, Base);

        await storage.MoveAsync("/new.txt", "/current", overwrite: true);

        CollectionAssert.AreEqual(new byte[] { 1, 2 }, _server.ReadFile("/base/current"));
        Assert.AreEqual(FakeSftpNodeKind.File, _server.KindOf("/base/current"));
        AssertOutsideUntouched();
    }

    [TestMethod]
    public async Task MoveAsync_SourceIsLink_MovesTheLinkItself()
    {
        _server.AddLink("/base/link", OutsideFile);
        using SshStorage storage = CreateStorage(_server, Base);

        await storage.MoveAsync("/link", "/moved", overwrite: false);

        Assert.IsNull(_server.KindOf("/base/link"));
        Assert.AreEqual(FakeSftpNodeKind.Link, _server.KindOf("/base/moved"));
        AssertOutsideUntouched();
    }

    private void AssertOutsideUntouched()
    {
        Assert.AreEqual(FakeSftpNodeKind.File, _server.KindOf(OutsideFile), "The link's target was removed or moved.");
        CollectionAssert.AreEqual(Secret, _server.ReadFile(OutsideFile));
    }
}
