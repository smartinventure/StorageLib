namespace StorageLib.Connectors;

/// <summary>
/// Blocks read through SSH.NET's public stream. It asks for one more block with every read, up to 100 side by side, and
/// offers no way to limit that, but it starts over with a single one after a jump. So it is made to jump each time.
/// </summary>
internal sealed class SftpStreamBlockRequests(Stream stream) : ISftpBlockRequests
{
    public int SideBySide => 1;

    public async Task<ReadOnlyMemory<byte>> RequestAsync(long offset, int length, CancellationToken cancellationToken)
    {
        var block = new byte[length];
        // Seeking to where the stream already is changes nothing, so it goes one byte further first.
        stream.Seek(checked(offset + 1), SeekOrigin.Begin);
        stream.Seek(offset, SeekOrigin.Begin);
        int count = await stream.ReadAsync(block, cancellationToken).ConfigureAwait(false);
        return block.AsMemory(0, count);
    }
}
