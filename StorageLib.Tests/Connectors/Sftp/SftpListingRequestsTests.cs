using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;
using Renci.SshNet.Common;
using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors.Sftp;

/// <summary>
/// The requests SshStorage falls back to when the reflection binding is unavailable (Native AOT before 2.3.0 made
/// every delete and move throw). They must still act on links themselves, through the parent folder's listing.
/// </summary>
[TestClass]
public class SftpListingRequestsTests
{
    private const string OutsideFile = "/outside/secret.txt";
    private static readonly byte[] Secret = [7, 7, 7];

    private FakeSftpServer _server = null!;
    private SftpClient _client = null!;
    private SftpListingRequests _requests = null!;

    [TestInitialize]
    public void CreateServer()
    {
        _server = new FakeSftpServer();
        _server.AddDirectory("/base");
        _server.AddDirectory("/outside");
        _server.AddFile(OutsideFile, Secret);
        _server.AddLink("/base/link", OutsideFile);
        _client = SshNetInternals.CreateClient(_server);
        _requests = new SftpListingRequests(_client);
    }

    [TestCleanup]
    public void DisposeClient() => _client.Dispose();

    [TestMethod]
    public void LStat_Link_ReportsTheLinkItself()
    {
        Assert.IsTrue(_requests.LStat("/base/link").IsSymbolicLink);
    }

    [TestMethod]
    public void TryLStat_Missing_ReturnsNull()
    {
        Assert.IsNull(_requests.TryLStat("/base/missing"));
    }

    [TestMethod]
    public void LStat_MissingParent_ThrowsSftpPathNotFoundException()
    {
        Assert.ThrowsExactly<SftpPathNotFoundException>(() => _requests.LStat("/nowhere/file"));
    }

    [TestMethod]
    public void LStat_Root_ReportsADirectory()
    {
        Assert.IsTrue(_requests.LStat("/").IsDirectory);
    }

    [TestMethod]
    public void Remove_Link_RemovesTheLinkAndKeepsTheTarget()
    {
        _server.Requests.Clear();

        _requests.Remove("/base/link");

        CollectionAssert.AreEqual(new[] { "REMOVE /base/link" }, _server.Requests);
        CollectionAssert.AreEqual(Secret, _server.ReadFile(OutsideFile));
    }

    [TestMethod]
    public void Remove_Directory_ThrowsIOExceptionAndSendsNothing()
    {
        _server.Requests.Clear();

        Assert.ThrowsExactly<IOException>(() => _requests.Remove("/outside"));

        Assert.AreEqual(0, _server.Requests.Count);
    }

    [TestMethod]
    public void Rename_Link_RenamesTheLinkItself()
    {
        _server.Requests.Clear();

        _requests.Rename("/base/link", "/base/moved");

        CollectionAssert.AreEqual(new[] { "RENAME /base/link /base/moved" }, _server.Requests);
        Assert.AreEqual(FakeSftpNodeKind.Link, _server.KindOf("/base/moved"));
        CollectionAssert.AreEqual(Secret, _server.ReadFile(OutsideFile));
    }

    [TestMethod]
    public void TryPosixRename_Always_ReturnsFalseAndSendsNothing()
    {
        _server.Requests.Clear();

        Assert.IsFalse(_requests.TryPosixRename("/base/link", "/base/moved"));

        Assert.AreEqual(0, _server.Requests.Count);
    }
}
