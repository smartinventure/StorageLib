using Renci.SshNet;

namespace StorageLib.Connectors;

/// <summary>Picks how exact-path SFTP requests are sent for a client.</summary>
internal static class SftpExactPathRequests
{
    /// <summary>
    /// Requests through SSH.NET's internal session when this SSH.NET version and the trimmed application still have
    /// it (<see cref="SftpSessionRequests.IsSupported"/>): one request each, and posix-rename for overwriting moves.
    /// Otherwise requests through directory listings (<see cref="SftpListingRequests"/>), which need no reflection
    /// but list the parent folder for every request and cannot replace a destination in one step.
    /// </summary>
    public static ISftpExactPathRequests For(SftpClient client) => SftpSessionRequests.IsSupported
        ? SftpSessionRequests.For(client)
        : new SftpListingRequests(client);
}
