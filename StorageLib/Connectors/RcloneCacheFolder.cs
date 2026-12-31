using System.Text.Json;

namespace StorageLib.Connectors;

/// <summary>
/// Looks into a cache folder (<see cref="RcloneConnectionOptions.CacheFolder"/>) that no rclone is using right now.
/// Next to what was only read, it can hold files that were saved and never uploaded, and for those it has the only
/// copy there is.
/// </summary>
/// <remarks>
/// rclone keeps the contents in <c>vfs</c> and, under the same path in <c>vfsMeta</c>, a small JSON file about each,
/// where <c>Dirty</c> says that it still has to be uploaded.
/// </remarks>
public static class RcloneCacheFolder
{
    private const string ContentFolder = "vfs";
    private const string DescriptionFolder = "vfsMeta";
    private const string NotUploadedProperty = "Dirty";

    /// <summary>How many files in this folder were saved and not uploaded yet.</summary>
    public static int CountPendingUploads(string cacheFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheFolder);
        return FilesIn(Path.Combine(cacheFolder, DescriptionFolder)).Count(IsNotUploaded);
    }

    /// <summary>
    /// Deletes the copies whose file is safely on the remote. One that cannot be deleted, or whose state is not clear,
    /// stays.
    /// </summary>
    /// <returns>How many copies were deleted, and how many stay.</returns>
    public static (int Removed, int Kept) Clear(string cacheFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheFolder);
        string contents = Path.Combine(cacheFolder, ContentFolder);
        string descriptions = Path.Combine(cacheFolder, DescriptionFolder);
        int removed = 0;
        int kept = 0;
        foreach (string content in FilesIn(contents))
        {
            string description = Path.Combine(descriptions, Path.GetRelativePath(contents, content));
            if (!File.Exists(description) || IsNotUploaded(description) || !TryDelete(content))
            {
                kept++;
                continue;
            }

            TryDelete(description);
            removed++;
        }

        return (removed, kept);
    }

    private static string[] FilesIn(string folder) =>
        Directory.Exists(folder) ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories) : [];

    /// <summary>A description that cannot be read counts as not uploaded: that is the mistake that loses nothing.</summary>
    private static bool IsNotUploaded(string description)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(description));
            return !document.RootElement.TryGetProperty(NotUploadedProperty, out var value) ||
                value.ValueKind != JsonValueKind.False;
        }
        catch (Exception exception) when (
            exception is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return true;
        }
    }

    private static bool TryDelete(string file)
    {
        try
        {
            File.Delete(file);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
