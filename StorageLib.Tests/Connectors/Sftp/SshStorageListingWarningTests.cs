using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using StorageLib.Connectors;
using StorageLib.Tests.TestSupport;

namespace StorageLib.Tests.Connectors.Sftp;

/// <summary>
/// Falling back to directory listings changes what an overwriting move guarantees, so it must not happen silently.
/// </summary>
[TestClass]
public class SshStorageListingWarningTests
{
    [TestMethod]
    public async Task MoveAsync_ListingFallbackUsedTwice_LogsOneWarning()
    {
        var server = new FakeSftpServer();
        server.AddDirectory("/base");
        server.AddFile("/base/a.bin", [1]);
        var logger = new ListLogger<SshStorage>();
        using SshStorage storage = SshNetInternals.CreateListingStorage(server, "/base", logger);

        await storage.MoveAsync("/a.bin", "/b.bin", overwrite: true);
        await storage.MoveAsync("/b.bin", "/c.bin", overwrite: true);

        Assert.AreEqual(1, logger.Entries.Count(entry => entry.Level == LogLevel.Warning));
    }

    [TestMethod]
    public async Task MoveAsync_SessionBinding_LogsNoWarning()
    {
        var server = new FakeSftpServer();
        server.AddDirectory("/base");
        server.AddFile("/base/a.bin", [1]);
        var logger = new ListLogger<SshStorage>();
        using SshStorage storage = SshNetInternals.CreateStorage(server, "/base", logger);

        await storage.MoveAsync("/a.bin", "/b.bin", overwrite: true);

        Assert.AreEqual(0, logger.Entries.Count(entry => entry.Level == LogLevel.Warning));
    }
}
