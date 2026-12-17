using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace StorageLib.Connectors;

/// <summary>
/// Deletes and moves on SFTP that act on links themselves: a link is removed, replaced or renamed, never what it
/// points to, and a recursive delete does not descend through a link. Paths are absolute server paths.
/// </summary>
internal static class SftpEntryOperations
{
    private const string CurrentFolder = ".";
    private const string ParentFolder = "..";

    /// <summary>Removes the file or link at <paramref name="path"/>; nothing there is no error.</summary>
    /// <returns>Whether something was removed.</returns>
    public static bool DeleteFile(ISftpExactPathRequests requests, string path)
    {
        if (requests.TryLStat(path) is null)
        {
            return false;
        }

        requests.Remove(path);
        return true;
    }

    /// <summary>
    /// Removes the directory at <paramref name="path"/> with everything in it. A link at <paramref name="path"/> is
    /// removed itself, as Directory.Delete does with a link; links inside are removed, not followed.
    /// </summary>
    public static void DeleteDirectory(
        SftpClient client,
        ISftpExactPathRequests requests,
        string path,
        CancellationToken cancellationToken)
    {
        SftpFileAttributes attributes = requests.LStat(path);
        if (attributes.IsSymbolicLink)
        {
            requests.Remove(path);
            return;
        }

        if (!attributes.IsDirectory)
        {
            throw new IOException("The SFTP path is not a directory.");
        }

        DeleteTree(client, requests, path, cancellationToken);
    }

    /// <summary>
    /// Moves the entry at <paramref name="source"/> (a link itself, not its target) to <paramref name="destination"/>.
    /// With <paramref name="overwrite"/>, an existing file or link at the destination is replaced in one step when the
    /// server offers posix-rename@openssh.com; otherwise, and for directories, the destination is removed first.
    /// </summary>
    /// <returns>Whether an existing destination was replaced.</returns>
    public static bool Move(
        SftpClient client,
        ISftpExactPathRequests requests,
        string source,
        string destination,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        SftpFileAttributes sourceAttributes = requests.TryLStat(source)
            ?? throw new FileNotFoundException("The SFTP source does not exist.", source);
        if (string.Equals(source, destination, StringComparison.Ordinal))
        {
            // Without posix-rename, the fallback below would remove the source as the destination.
            return false;
        }

        SftpFileAttributes? destinationAttributes = requests.TryLStat(destination);
        if (destinationAttributes is null)
        {
            requests.Rename(source, destination);
            return false;
        }

        if (!overwrite)
        {
            throw new IOException("The SFTP destination already exists.");
        }

        bool isEitherDirectory = sourceAttributes.IsDirectory || destinationAttributes.IsDirectory;
        if (!isEitherDirectory && requests.TryPosixRename(source, destination))
        {
            return true;
        }

        if (destinationAttributes.IsDirectory)
        {
            DeleteTree(client, requests, destination, cancellationToken);
        }
        else
        {
            requests.Remove(destination);
        }

        requests.Rename(source, destination);
        return true;
    }

    /// <summary>Removes a directory that is not a link, with everything in it.</summary>
    private static void DeleteTree(
        SftpClient client,
        ISftpExactPathRequests requests,
        string path,
        CancellationToken cancellationToken)
    {
        foreach (ISftpFile entry in client.ListDirectory(path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Name is CurrentFolder or ParentFolder)
            {
                continue;
            }

            string child = $"{path.TrimEnd('/')}/{entry.Name}";
            // READDIR reports entries as lstat does on OpenSSH, so a link is not a directory here. A server that
            // follows links in READDIR is caught by LStat before descending: through the session it is LSTAT, through
            // the listing fallback it refuses an entry whose REALPATH is not its own path.
            if (entry.IsDirectory && requests.LStat(child).IsDirectory)
            {
                DeleteTree(client, requests, child, cancellationToken);
            }
            else
            {
                requests.Remove(child);
            }
        }

        requests.RemoveDirectory(path);
    }
}
