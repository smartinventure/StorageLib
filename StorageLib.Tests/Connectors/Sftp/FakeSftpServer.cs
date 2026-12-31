using System.Collections.Concurrent;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace StorageLib.Tests.Connectors.Sftp;

/// <summary>
/// The file system of an SFTP server as OpenSSH's sftp-server serves it: REALPATH resolves symbolic links, LSTAT,
/// REMOVE, RMDIR and the renames act on the last name itself, OPEN and OPENDIR follow links, READDIR reports each
/// entry as lstat does, RENAME refuses an existing target and posix-rename@openssh.com replaces it as rename(2).
/// Requests that change something are recorded in <see cref="Requests"/>.
/// </summary>
public sealed class FakeSftpServer
{
    private const int MaxLinkHops = 40;
    private const string Root = "/";

    private readonly object _gate = new();
    private readonly Dictionary<string, FakeSftpNode> _entries = new(StringComparer.Ordinal)
    {
        [Root] = FakeSftpNode.Directory()
    };

    public FakePosixRename PosixRenameSupport { get; set; } = FakePosixRename.Supported;

    /// <summary>
    /// Makes READDIR report a link as what it points to (stat rather than lstat), as some servers do. OpenSSH does not.
    /// </summary>
    public bool IsListingFollowingLinks { get; set; }

    public List<string> Requests { get; } = [];

    /// <summary>The paths asked about with STAT or LSTAT, each one a round trip on a real server.</summary>
    public List<string> Lookups { get; } = [];

    /// <summary>The blocks asked for with READ, in the order the requests were sent.</summary>
    public ConcurrentQueue<(long Offset, int Length)> Reads { get; } = new();

    public void AddDirectory(string path) => Add(path, FakeSftpNode.Directory());

    public void AddFile(string path, byte[] content) => Add(path, FakeSftpNode.File(content));

    public void AddLink(string path, string target) => Add(path, FakeSftpNode.Link(target));

    /// <summary>What is at <paramref name="path"/> itself (a link is not followed), or null.</summary>
    public FakeSftpNodeKind? KindOf(string path)
    {
        lock (_gate)
        {
            return TryResolve(path, followLast: false, out string key) && _entries.TryGetValue(key, out FakeSftpNode? node)
                ? node.Kind
                : null;
        }
    }

    /// <summary>The content of the file at <paramref name="path"/>, following links.</summary>
    public byte[] ReadFile(string path)
    {
        lock (_gate)
        {
            return Node(path, followLast: true).Content.ToArray();
        }
    }

    public string RealPath(string path)
    {
        lock (_gate)
        {
            string key = Resolve(path, followLast: true);
            return _entries.ContainsKey(key) ? key : throw NotFound(path);
        }
    }

    public FakeSftpNode LStat(string path)
    {
        lock (_gate)
        {
            Lookups.Add(path);
            return Node(path, followLast: false);
        }
    }

    public FakeSftpNode Stat(string path)
    {
        lock (_gate)
        {
            Lookups.Add(path);
            return Node(path, followLast: true);
        }
    }

    /// <summary>Makes a folder in a folder that is there, as MKDIR does.</summary>
    public void MakeDirectory(string path)
    {
        lock (_gate)
        {
            Requests.Add($"MKDIR {path}");
            string key = Resolve(path, followLast: false);
            if (_entries.ContainsKey(key))
            {
                throw Failure($"{path} exists");
            }

            if (_entries.GetValueOrDefault(ParentOf(key))?.Kind != FakeSftpNodeKind.Directory)
            {
                throw NotFound(path);
            }

            _entries[key] = FakeSftpNode.Directory();
        }
    }

    public void Remove(string path)
    {
        lock (_gate)
        {
            Requests.Add($"REMOVE {path}");
            string key = Resolve(path, followLast: false);
            FakeSftpNode node = _entries.GetValueOrDefault(key) ?? throw NotFound(path);
            if (node.Kind == FakeSftpNodeKind.Directory)
            {
                throw Failure($"{path} is a directory");
            }

            _entries.Remove(key);
        }
    }

    public void RemoveDirectory(string path)
    {
        lock (_gate)
        {
            Requests.Add($"RMDIR {path}");
            string key = Resolve(path, followLast: false);
            FakeSftpNode node = _entries.GetValueOrDefault(key) ?? throw NotFound(path);
            if (node.Kind != FakeSftpNodeKind.Directory)
            {
                throw Failure($"{path} is not a directory");
            }

            if (ChildKeys(key).Any())
            {
                throw Failure($"{path} is not empty");
            }

            _entries.Remove(key);
        }
    }

    public void Rename(string source, string destination)
    {
        lock (_gate)
        {
            Requests.Add($"RENAME {source} {destination}");
            string sourceKey = ExistingKey(source);
            string destinationKey = Resolve(destination, followLast: false);
            if (_entries.ContainsKey(destinationKey))
            {
                throw Failure($"{destination} exists");
            }

            MoveEntries(sourceKey, destinationKey);
        }
    }

    public void PosixRename(string source, string destination)
    {
        lock (_gate)
        {
            if (PosixRenameSupport == FakePosixRename.NotOffered)
            {
                // SSH.NET refuses before sending when the server did not offer the extension.
                throw new NotSupportedException("Extension method posix-rename@openssh.com currently not supported by the server.");
            }

            Requests.Add($"POSIX-RENAME {source} {destination}");
            if (PosixRenameSupport == FakePosixRename.Refused)
            {
                throw new SftpException(StatusCode.OperationUnsupported, "Operation unsupported");
            }

            string sourceKey = ExistingKey(source);
            string destinationKey = Resolve(destination, followLast: false);
            if (_entries.TryGetValue(destinationKey, out FakeSftpNode? replaced))
            {
                bool isSourceDirectory = _entries[sourceKey].Kind == FakeSftpNodeKind.Directory;
                bool isReplacedDirectory = replaced.Kind == FakeSftpNodeKind.Directory;
                if (isSourceDirectory != isReplacedDirectory || ChildKeys(destinationKey).Any())
                {
                    throw Failure($"{source} cannot replace {destination}");
                }

                _entries.Remove(destinationKey);
            }

            MoveEntries(sourceKey, destinationKey);
        }
    }

    /// <summary>The entries of a directory (links followed to get there) with what each one is itself.</summary>
    public IReadOnlyList<KeyValuePair<string, FakeSftpNode>> ReadDirectory(string path)
    {
        lock (_gate)
        {
            string key = Resolve(path, followLast: true);
            FakeSftpNode node = _entries.GetValueOrDefault(key) ?? throw NotFound(path);
            if (node.Kind != FakeSftpNodeKind.Directory)
            {
                throw Failure($"{path} is not a directory");
            }

            return ChildKeys(key)
                .Select(child => new KeyValuePair<string, FakeSftpNode>(NameOf(child), ListedNode(child)))
                .Prepend(new KeyValuePair<string, FakeSftpNode>("..", node))
                .Prepend(new KeyValuePair<string, FakeSftpNode>(".", node))
                .ToArray();
        }
    }

    private FakeSftpNode ListedNode(string key) =>
        IsListingFollowingLinks && TryResolve(key, followLast: true, out string target) &&
        _entries.TryGetValue(target, out FakeSftpNode? node)
            ? node
            : _entries[key];

    /// <summary>Opens a file, following links, creating or truncating it as asked.</summary>
    public FakeSftpNode Open(string path, bool create, bool exclusive, bool truncate)
    {
        lock (_gate)
        {
            Requests.Add($"OPEN {path}");
            string key = Resolve(path, followLast: true);
            if (_entries.TryGetValue(key, out FakeSftpNode? node))
            {
                if (exclusive)
                {
                    throw Failure($"{path} exists");
                }

                if (node.Kind != FakeSftpNodeKind.File)
                {
                    throw Failure($"{path} is not a file");
                }

                if (truncate)
                {
                    node.Content.SetLength(0);
                }

                return node;
            }

            if (!create)
            {
                throw NotFound(path);
            }

            node = FakeSftpNode.File([]);
            _entries[key] = node;
            return node;
        }
    }

    private void Add(string path, FakeSftpNode node)
    {
        lock (_gate)
        {
            string key = Resolve(path, followLast: false);
            if (!_entries.ContainsKey(ParentOf(key)))
            {
                throw new InvalidOperationException($"The parent of {path} does not exist.");
            }

            _entries[key] = node;
        }
    }

    private FakeSftpNode Node(string path, bool followLast) =>
        _entries.GetValueOrDefault(Resolve(path, followLast)) ?? throw NotFound(path);

    private string ExistingKey(string path)
    {
        string key = Resolve(path, followLast: false);
        return _entries.ContainsKey(key) ? key : throw NotFound(path);
    }

    private void MoveEntries(string sourceKey, string destinationKey)
    {
        string prefix = sourceKey + "/";
        foreach (string key in _entries.Keys.Where(key => key == sourceKey || key.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
        {
            FakeSftpNode node = _entries[key];
            _entries.Remove(key);
            _entries[destinationKey + key[sourceKey.Length..]] = node;
        }
    }

    private IEnumerable<string> ChildKeys(string directoryKey) =>
        _entries.Keys.Where(key => key != Root && ParentOf(key) == directoryKey).OrderBy(key => key, StringComparer.Ordinal);

    private bool TryResolve(string path, bool followLast, out string key)
    {
        try
        {
            key = Resolve(path, followLast);
            return true;
        }
        catch (SftpPathNotFoundException)
        {
            key = string.Empty;
            return false;
        }
    }

    /// <summary>
    /// The key of the entry <paramref name="path"/> names: every link on the way is followed, the last name only
    /// when <paramref name="followLast"/> is set. The entry itself need not exist; the directories above it must.
    /// </summary>
    private string Resolve(string path, bool followLast, int hops = 0)
    {
        if (hops > MaxLinkHops)
        {
            throw Failure($"Too many links in {path}");
        }

        string[] names = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string current = Root;
        for (int index = 0; index < names.Length; index++)
        {
            string candidate = current == Root ? Root + names[index] : $"{current}/{names[index]}";
            bool isLast = index == names.Length - 1;
            if (!_entries.TryGetValue(candidate, out FakeSftpNode? node))
            {
                return isLast ? candidate : throw NotFound(path);
            }

            if (node.Kind == FakeSftpNodeKind.Link && (!isLast || followLast))
            {
                string target = node.LinkTarget.StartsWith('/') ? node.LinkTarget : $"{current}/{node.LinkTarget}";
                current = Resolve(target, followLast: true, hops + 1);
                continue;
            }

            current = candidate;
        }

        return current;
    }

    private static string ParentOf(string key)
    {
        int slash = key.LastIndexOf('/');
        return slash <= 0 ? Root : key[..slash];
    }

    private static string NameOf(string key) => key[(key.LastIndexOf('/') + 1)..];

    private static SftpPathNotFoundException NotFound(string path) => new($"No such file: {path}");

    private static SshException Failure(string message) => new(message);
}
