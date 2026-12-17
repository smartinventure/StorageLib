namespace StorageLib.Tests.Connectors.Sftp;

/// <summary>
/// A file, directory or symbolic link of <see cref="FakeSftpServer"/>. An open file refers to the node, not to its
/// name, as a file descriptor refers to an inode: it keeps working when the name is renamed or removed.
/// </summary>
public sealed class FakeSftpNode
{
    private FakeSftpNode(FakeSftpNodeKind kind, string linkTarget)
    {
        Kind = kind;
        LinkTarget = linkTarget;
    }

    public FakeSftpNodeKind Kind { get; }

    public string LinkTarget { get; }

    public MemoryStream Content { get; } = new();

    public static FakeSftpNode File(byte[] content)
    {
        var node = new FakeSftpNode(FakeSftpNodeKind.File, string.Empty);
        node.Content.Write(content);
        return node;
    }

    public static FakeSftpNode Directory() => new(FakeSftpNodeKind.Directory, string.Empty);

    public static FakeSftpNode Link(string target) => new(FakeSftpNodeKind.Link, target);
}
