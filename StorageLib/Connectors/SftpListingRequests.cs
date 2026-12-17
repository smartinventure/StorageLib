using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace StorageLib.Connectors;

/// <summary>
/// Exact-path SFTP requests without reflection, for when <see cref="SftpSessionRequests"/> cannot bind. Each request
/// lists the parent folder and acts on the entry by name: READDIR reports entries as lstat does on OpenSSH, and
/// <see cref="ISftpFile.Delete"/> and <see cref="ISftpFile.MoveTo"/> send REMOVE, RMDIR and RENAME for the entry's
/// own name without making it canonical, so a link is acted on itself. This costs one listing per request, and an
/// existing destination cannot be replaced in one step.
/// </summary>
internal sealed class SftpListingRequests : ISftpExactPathRequests
{
    private const char Separator = '/';
    private const string Root = "/";

    private readonly SftpClient _client;

    public SftpListingRequests(SftpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
    }

    public SftpFileAttributes? TryLStat(string path)
    {
        try
        {
            return LStat(path);
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
    }

    // The root has no parent to list, and it is never a link.
    public SftpFileAttributes LStat(string path) => IsRoot(path) ? _client.GetAttributes(Root) : Find(path).Attributes;

    public void Remove(string path)
    {
        ISftpFile entry = Find(path);
        if (entry.IsDirectory)
        {
            throw new IOException("The SFTP path is a directory.");
        }

        entry.Delete();
    }

    public void RemoveDirectory(string path)
    {
        ISftpFile entry = Find(path);
        if (!entry.IsDirectory)
        {
            throw new IOException("The SFTP path is not a directory.");
        }

        entry.Delete();
    }

    public void Rename(string source, string destination) => Find(source).MoveTo(destination);

    /// <summary>Always false: posix-rename is only reachable through the session.</summary>
    public bool TryPosixRename(string source, string destination) => false;

    private ISftpFile Find(string path)
    {
        if (IsRoot(path))
        {
            throw new IOException("The SFTP root cannot be removed or renamed.");
        }

        string name = SshPath.GetName(path);
        return _client.ListDirectory(ParentOf(path))
                   .FirstOrDefault(entry => string.Equals(entry.Name, name, StringComparison.Ordinal))
               ?? throw new SftpPathNotFoundException("No such file");
    }

    private static string ParentOf(string path) => SshPath.GetParent(path) ?? Root;

    private static bool IsRoot(string path) => path.TrimEnd(Separator).Length == 0;
}
