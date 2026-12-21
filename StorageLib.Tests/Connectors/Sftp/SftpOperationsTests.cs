using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;
using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors.Sftp;

/// <summary>
/// Creating the folders above a new file. Over a cloud each request may cost a round trip, so a folder that is
/// there already has to be found with one question, not one per level.
/// </summary>
[TestClass]
public class SftpOperationsTests
{
    private FakeSftpServer _server = null!;
    private SftpClient _client = null!;

    [TestInitialize]
    public void CreateServer()
    {
        _server = new FakeSftpServer();
        _server.AddDirectory("/a");
        _server.AddDirectory("/a/b");
        _server.AddDirectory("/a/b/c");
        _client = SshNetInternals.CreateClient(_server);
    }

    [TestCleanup]
    public void DisposeClient() => _client.Dispose();

    [TestMethod]
    public void CreateDirectoryPath_FolderExists_AsksOnce()
    {
        _server.Lookups.Clear();

        SftpOperations.CreateDirectoryPath(_client, "/a/b/c");

        CollectionAssert.AreEqual(new[] { "/a/b/c" }, _server.Lookups, string.Join(", ", _server.Lookups));
        Assert.AreEqual(0, _server.Requests.Count);
    }

    [TestMethod]
    public void CreateDirectoryPath_FoldersMissing_CreatesThem()
    {
        SftpOperations.CreateDirectoryPath(_client, "/a/b/c/d/e");

        Assert.IsTrue(_client.Exists("/a/b/c/d"));
        Assert.IsTrue(_client.Exists("/a/b/c/d/e"));
    }
}
