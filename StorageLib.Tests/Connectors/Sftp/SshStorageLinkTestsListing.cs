using Microsoft.VisualStudio.TestTools.UnitTesting;
using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors.Sftp;

/// <summary>
/// The tests of <see cref="SshStorageLinkTests"/>, with exact-path requests sent through directory listings, as SshStorage does
/// when the reflection binding to SSH.NET's session is unavailable.
/// </summary>
[TestClass]
public class SshStorageLinkTestsListing : SshStorageLinkTests
{
    protected override SshStorage CreateStorage(FakeSftpServer server, string baseFolder) =>
        SshNetInternals.CreateListingStorage(server, baseFolder);
}
