namespace StorageLib.Connectors;

/// <summary>How much of a file is asked for before a program reads it.</summary>
internal enum SftpReadAhead
{
    /// <summary>More with every read, up to about 3 MB, as SSH.NET does it: over a long line each block would otherwise cost a round trip.</summary>
    Growing,

    /// <summary>Nothing (see <see cref="SftpBlockStream"/>): for rclone on this computer, which reads ahead itself.</summary>
    None
}
