using StorageLib.Abstractions;

namespace StorageLib.Connectors;

/// <summary>
/// An open <see cref="MemoryStorage"/> file. It holds the <see cref="FileObject"/> it opened, not just the path it
/// was opened with, so what it writes goes to that file wherever it has been moved to. Once the file is deleted or
/// replaced by a move onto its path, the file object is no longer in the storage's table: the handle goes on
/// working on that detached object and can no longer change whatever file has the path now (as on POSIX).
/// </summary>
internal sealed class MemoryFileHandle : FileHandle
{
    public MemoryFileHandle(string path, Stream stream, bool isReadOnly, MemoryStorage storage, bool isAppendMode, FileObject file)
        : base(path, stream, isReadOnly, storage, isAppendMode)
    {
        File = file;
    }

    /// <summary>The file this handle opened.</summary>
    public FileObject File { get; }

    /// <summary>True when the handle changed its content since it was opened or last committed.</summary>
    public bool HasUncommittedChanges { get; private set; }

    /// <summary>Records that the handle changed its content (a write, truncate or allocation).</summary>
    public void MarkChanged() => HasUncommittedChanges = true;

    /// <summary>Copies the handle's private content into the file it opened.</summary>
    public void CommitToFile()
    {
        if (Stream is not MemoryStream memoryStream)
            return;

        HasUncommittedChanges = false;
        File.Bytes = memoryStream.ToArray();
        File.Size = File.Bytes.Length;
        File.LastModified = DateTime.Now;
        File.LastAccessTime = DateTime.Now;
    }
}
