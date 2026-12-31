namespace StorageLib.Connectors;

/// <summary>
/// Runtime settings used to expose an rclone remote through loopback SFTP.
/// </summary>
public sealed class RcloneConnectionOptions
{
    public string RemoteName { get; set; } = string.Empty;

    public string ExecutablePath { get; set; } = string.Empty;

    public string ConfigPath { get; set; } = string.Empty;

    public bool IsReadOnly { get; set; }

    public bool DeleteConfigOnDispose { get; set; }

    public int StartupTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Whether rclone buffers writes on local disk before uploading them (<c>--vfs-cache-mode writes</c>).
    /// Without it rclone serves in mode <c>off</c>, where a file has to be written strictly from start to
    /// end and a handle opened for both reading and writing is refused — which is what a filesystem does all
    /// the time, so almost every application would fail to save. Turn it off only for a read-only mount or
    /// where whatever writes through this connection is known to write whole files in order, and closing a
    /// file has to mean the cloud has accepted it.
    /// </summary>
    public bool UseWriteCache { get; set; } = true;

    /// <summary>
    /// Folder rclone keeps its buffered copies in (<c>--cache-dir</c>). Give every connection a folder of
    /// its own and keep it between mounts: rclone finishes uploads left over from a mount that was cut
    /// short the next time it runs against the same folder, and two rclones pointed at one folder resume
    /// and evict each other's half-written uploads. Empty means rclone's own default location, which is
    /// shared by everything.
    /// </summary>
    public string CacheFolder { get; set; } = string.Empty;

    /// <summary>
    /// How long a shutdown waits for rclone to finish the uploads it still has queued, in seconds. Zero
    /// stops immediately and leaves them for the next mount. Only used when writes are buffered. Kept
    /// short enough that unmounting a drive still feels like an answer rather than a hang; what is left
    /// over is not lost, only later.
    /// </summary>
    public int UploadDrainTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// How long rclone waits after the last write before uploading a file, in seconds. A short delay lets a
    /// program that saves in several steps finish before the upload starts.
    /// </summary>
    public int WriteBackSeconds { get; set; } = 5;

    /// <summary>
    /// Upper bound on what rclone keeps in <see cref="CacheFolder"/>, in megabytes: files on their way up and, with
    /// <see cref="UseReadCache"/>, what was read. Files not uploaded yet stay even beyond it.
    /// </summary>
    public int WriteCacheSizeMegabytes { get; set; } = 4096;

    /// <summary>
    /// How long rclone keeps a copy after it was last used, in hours. A file not uploaded yet stays.
    /// </summary>
    public int WriteCacheMaxAgeHours { get; set; } = 1;

    /// <summary>
    /// How long rclone remembers a folder's listing, in seconds (<c>--dir-cache-time</c>). Zero keeps rclone's
    /// default of five minutes. Every folder rclone does not remember costs a request to the remote before a
    /// file in it can be looked up or created, and on Google Drive one request per folder level. Raise it only
    /// for a remote that reports its changes (rclone's <c>ChangeNotify</c>, such as Google Drive or OneDrive):
    /// rclone then still sees changes made elsewhere within its poll interval. Elsewhere such a change would
    /// stay hidden for as long as the listing is remembered.
    /// </summary>
    public int DirectoryCacheSeconds { get; set; }

    /// <summary>
    /// Whether rclone also keeps what is read (<c>--vfs-cache-mode full</c>), in <see cref="CacheFolder"/> and
    /// within the same size and age as buffered writes. It keeps the parts of a file that were really read, notices
    /// when the file has changed on the remote, and downloads a large file in several parts at once. Works for
    /// read-only connections too. Implies <see cref="UseWriteCache"/> where writing is allowed.
    /// </summary>
    public bool UseReadCache { get; set; }

    /// <summary>
    /// How much of the disk holding <see cref="CacheFolder"/> the cache leaves free, in megabytes. rclone drops
    /// copies that are not in use, the oldest first, to keep to it. Zero sets no such limit.
    /// </summary>
    public int CacheMinimumFreeMegabytes { get; set; }

    /// <summary>
    /// Whether files show when they were uploaded instead of their original date (<c>--use-server-modtime</c>).
    /// Object storage such as S3 keeps the original date where a listing does not show it, so rclone has to ask
    /// for every single file, which makes large folders very slow. Has no effect on other remotes. Leave it off
    /// where dates are compared between storages.
    /// </summary>
    public bool UseUploadDates { get; set; }

    /// <summary>
    /// Whether all folders are read ahead once the connection has been quiet for a while, instead of only the top
    /// one. Only for a remote that lists everything in a few requests (rclone's <c>ListR</c>) and reports its
    /// changes; elsewhere it costs a request per folder. Raise <see cref="DirectoryCacheSeconds"/> along with it.
    /// </summary>
    public bool ReadFoldersAhead { get; set; }
}
