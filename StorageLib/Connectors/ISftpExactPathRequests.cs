using Renci.SshNet.Sftp;

namespace StorageLib.Connectors;

/// <summary>
/// SFTP requests for exactly the path given, which act on a symbolic link itself. SSH.NET's public path methods
/// first make every path canonical with REALPATH, and an OpenSSH server resolves links in REALPATH, so
/// SftpClient.DeleteFile, RenameFile, DeleteDirectory and GetAttributes on a link act on what it points to.
/// Paths are absolute server paths.
/// </summary>
internal interface ISftpExactPathRequests
{
    /// <summary>The attributes of <paramref name="path"/> itself (a link is not followed), or null when there is nothing.</summary>
    SftpFileAttributes? TryLStat(string path);

    /// <summary>The attributes of <paramref name="path"/> itself; a link is not followed.</summary>
    SftpFileAttributes LStat(string path);

    /// <summary>Removes the file or link at <paramref name="path"/>; a link's target is left alone.</summary>
    void Remove(string path);

    /// <summary>Removes the empty directory at <paramref name="path"/>.</summary>
    void RemoveDirectory(string path);

    /// <summary>SSH_FXP_RENAME: renames the entry itself; servers refuse when the destination exists.</summary>
    void Rename(string source, string destination);

    /// <summary>
    /// posix-rename@openssh.com: renames as rename(2) does, replacing an existing destination. Returns false, with
    /// nothing changed, when it cannot be used.
    /// </summary>
    bool TryPosixRename(string source, string destination);
}
