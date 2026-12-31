using StorageLib.Abstractions;

namespace StorageLib.Connectors;

/// <summary>What the remote itself says about a file. <see cref="None"/> when there is no such file.</summary>
/// <param name="Size">The size in bytes; negative when the remote cannot tell, as for documents of Google.</param>
/// <param name="Modified">The date of the last change, or null when the remote has none.</param>
internal sealed record RcloneFileState(long Size, DateTimeOffset? Modified)
{
    public static readonly RcloneFileState None = new(0, null);

    /// <summary>Whether rclone's folder cache says the same about the file.</summary>
    /// <param name="remembered">The answer from the folder cache, or null when it does not know the file.</param>
    public bool Matches(FileObject? remembered)
    {
        bool isRemembered = remembered is { IsDirectory: false };
        if (ReferenceEquals(this, None) || !isRemembered)
        {
            return ReferenceEquals(this, None) && !isRemembered;
        }

        // SFTP carries whole seconds only.
        return Math.Max(0, Size) == remembered!.Size
            && (Modified is null || Modified.Value.ToUnixTimeSeconds() == SecondsOf(remembered.LastModified));
    }

    private static long SecondsOf(DateTime date) => new DateTimeOffset(date.ToUniversalTime()).ToUnixTimeSeconds();
}
