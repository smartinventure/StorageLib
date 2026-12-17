using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet;
using Renci.SshNet.Common;
using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors.Sftp;

/// <summary>
/// The requests on exact paths reach into SSH.NET's internal SFTP session. These tests fail when an SSH.NET update
/// renames what they use, before a release could fall back to acting on links' targets.
/// </summary>
[TestClass]
public class SftpExactPathRequestsTests
{
    [TestMethod]
    public void IsSupported_SshNetVersionOfThePackage_FindsEveryMember()
    {
        Assert.IsTrue(SftpExactPathRequests.IsSupported);
    }

    [TestMethod]
    public void For_ClientNotConnected_ThrowsSshConnectionException()
    {
        using var client = new SftpClient("127.0.0.1", "user", "password");

        Assert.ThrowsExactly<SshConnectionException>(() => SftpExactPathRequests.For(client));
    }
}
