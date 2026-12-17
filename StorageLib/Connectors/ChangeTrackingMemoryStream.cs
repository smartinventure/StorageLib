namespace StorageLib.Connectors;

/// <summary>
/// The private content of a <see cref="MemoryFileHandle"/>: a <see cref="MemoryStream"/> that notes every change made
/// through it, so a caller that writes to <c>FileHandle.Stream</c> directly (not through the storage) is committed too.
/// </summary>
internal sealed class ChangeTrackingMemoryStream : MemoryStream
{
    /// <summary>True when content or length changed since the last <see cref="ClearChanged"/>.</summary>
    public bool HasChanged { get; private set; }

    public void MarkChanged() => HasChanged = true;

    public void ClearChanged() => HasChanged = false;

    public override void Write(byte[] buffer, int offset, int count)
    {
        HasChanged = true;
        base.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        HasChanged = true;
        base.Write(buffer);
    }

    public override void WriteByte(byte value)
    {
        HasChanged = true;
        base.WriteByte(value);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        HasChanged = true;
        return base.WriteAsync(buffer, offset, count, cancellationToken);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        HasChanged = true;
        return base.WriteAsync(buffer, cancellationToken);
    }

    public override void SetLength(long value)
    {
        HasChanged = true;
        base.SetLength(value);
    }
}
