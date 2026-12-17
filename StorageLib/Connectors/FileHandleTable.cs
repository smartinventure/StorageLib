using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using StorageLib.Abstractions;

namespace StorageLib.Connectors;

/// <summary>
/// The open handles of a storage, safe to use from any number of threads. Reads and writes look a handle up
/// without a lock while other threads open and close files.
/// <para>
/// A handle's number is its <see cref="FileHandle.CreateContext"/> pointer, which callers may turn back into the
/// <see cref="FileHandle"/> with <see cref="FileHandle.FromContext"/> while it is open. The pointer is freed only
/// after the entry has left the table (see <see cref="Release"/>), so the number cannot be given to a new file
/// while the old entry can still be found under it.
/// </para>
/// </summary>
internal sealed class FileHandleTable
{
    private readonly ConcurrentDictionary<IntPtr, FileHandle> _handles = new();

    /// <summary>Adds an opened file and returns the number its caller uses for it.</summary>
    public IntPtr Add(FileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        IntPtr number = handle.CreateContext();
        // Cannot fail: the runtime does not hand out a pointer that is still allocated, and a number is freed
        // only after its entry was removed (Release).
        if (!_handles.TryAdd(number, handle))
        {
            handle.Dispose();
            throw new InvalidOperationException("A file handle number was handed out twice.");
        }

        return number;
    }

    public bool TryGet(IntPtr number, [MaybeNullWhen(false)] out FileHandle handle) =>
        _handles.TryGetValue(number, out handle);

    /// <summary>The open file behind <paramref name="number"/>, or an exception when there is none.</summary>
    public FileHandle Get(IntPtr number) => _handles.TryGetValue(number, out FileHandle? handle)
        ? handle
        : throw new InvalidOperationException($"Invalid file handle: {number}");

    /// <summary>
    /// Takes the handle out of the table. Only one of several concurrent callers gets it; the caller that does
    /// must <see cref="Release"/> it.
    /// </summary>
    public bool TryRemove(IntPtr number, [MaybeNullWhen(false)] out FileHandle handle) =>
        _handles.TryRemove(number, out handle);

    /// <summary>The handles open at the moment of the call.</summary>
    public IReadOnlyList<KeyValuePair<IntPtr, FileHandle>> Snapshot() => _handles.ToArray();

    /// <summary>Takes every handle out of the table and releases it.</summary>
    public void ReleaseAll()
    {
        foreach (IntPtr number in _handles.Keys)
        {
            if (_handles.TryRemove(number, out FileHandle? handle))
            {
                Release(handle);
            }
        }
    }

    /// <summary>
    /// Closes the stream of a handle taken out with <see cref="TryRemove"/> and frees its number.
    /// </summary>
    public static void Release(FileHandle handle) => handle.Dispose();
}
