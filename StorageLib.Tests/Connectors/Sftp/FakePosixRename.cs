namespace StorageLib.Tests.Connectors.Sftp;

/// <summary>How a <see cref="FakeSftpServer"/> deals with posix-rename@openssh.com.</summary>
public enum FakePosixRename
{
    /// <summary>Offered and carried out, as by OpenSSH.</summary>
    Supported,

    /// <summary>Not among the server's extensions; SSH.NET refuses before sending.</summary>
    NotOffered,

    /// <summary>Offered, but answered with SSH_FX_OP_UNSUPPORTED, as a server whose backend cannot do it may.</summary>
    Refused
}
