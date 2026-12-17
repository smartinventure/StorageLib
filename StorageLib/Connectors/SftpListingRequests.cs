using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace StorageLib.Connectors;

/// <summary>
/// Exact-path SFTP requests without reflection, for when <see cref="SftpSessionRequests"/> cannot bind. Each request
/// lists the parent folder and acts on the entry by name: READDIR reports entries as lstat does on OpenSSH, and
/// <see cref="ISftpFile.Delete"/> and <see cref="ISftpFile.MoveTo"/> send REMOVE, RMDIR and RENAME for the entry's
/// own name without making it canonical, so a link is acted on itself. A server whose READDIR follows links shows a
/// link to a directory as a directory; every entry listed as a directory is therefore checked with REALPATH, and
/// <see cref="LStat"/> throws <see cref="IOException"/> for a link. This costs one listing per request (and a
/// REALPATH per directory), and an existing destination cannot be replaced in one step.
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

    public SftpFileAttributes LStat(string path)
    {
        // The root has no parent to list, and it is never a link.
        if (IsRoot(path))
        {
            return _client.GetAttributes(Root);
        }

        ISftpFile entry = Find(path);
        if (entry.IsDirectory)
        {
            EnsureNotLink(entry);
        }

        return entry.Attributes;
    }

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

    /// <summary>
    /// A server whose READDIR follows links lists a link to a directory as a directory, and deleting or replacing it
    /// as one would empty what it points to. REALPATH resolves the last name as well: a real directory comes back
    /// under the name it was listed with, a link under its target's. Refuses rather than act through a link.
    /// </summary>
    private void EnsureNotLink(ISftpFile entry)
    {
        string canonical = _client.Get(entry.FullName).FullName;
        if (!string.Equals(Normalize(canonical), Normalize(entry.FullName), StringComparison.Ordinal))
        {
            throw new IOException(
                "The SFTP server lists a symbolic link as a directory; refusing to delete or replace through it.");
        }
    }

    private static string Normalize(string path)
    {
        string collapsed = string.Join(Separator, path.Split(Separator, StringSplitOptions.RemoveEmptyEntries));
        return Separator + collapsed;
    }

    private static string ParentOf(string path) => SshPath.GetParent(path) ?? Root;

    private static bool IsRoot(string path) => path.TrimEnd(Separator).Length == 0;
}
