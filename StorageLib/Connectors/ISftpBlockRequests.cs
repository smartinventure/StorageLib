namespace StorageLib.Connectors;

/// <summary>Asks an SFTP server for exactly the blocks named, of one open file.</summary>
internal interface ISftpBlockRequests
{
    /// <summary>How many blocks may be asked for before the first one has arrived.</summary>
    int SideBySide { get; }

    /// <summary>
    /// Sends the request before it returns. The block is shorter than <paramref name="length"/> at the end of the file
    /// and empty after it.
    /// </summary>
    Task<ReadOnlyMemory<byte>> RequestAsync(long offset, int length, CancellationToken cancellationToken);
}
