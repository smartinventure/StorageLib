using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace StorageLib.Connectors;

/// <summary>
/// Reads a file of an rclone SFTP server so that rclone downloads it once, from start to end. SSH.NET's own stream asks
/// for up to 100 blocks ahead and side by side. They reach rclone out of order, and when they are too far apart it
/// starts a new download at the wrong place, again and again on a slow line; blocks nobody wants any more still have to
/// come through the line. This stream asks for a few blocks at a time, only for what is being read, and leaves none
/// open when a read ends. rclone reads ahead itself.
/// </summary>
internal sealed class SftpBlockStream : Stream
{
    /// <summary>
    /// Up to this many blocks past the last one, rclone takes a read for one that arrived too early and waits for those
    /// in between. They are read as well then, which is quicker than a new download too.
    /// </summary>
    private const int GapReadThrough = 8;

    private readonly Stream _file;
    private readonly ISftpBlockRequests _requests;
    private readonly int _blockSize;
    private readonly long _length;
    private readonly Queue<(long Offset, Task<ReadOnlyMemory<byte>> Block)> _inFlight = new();
    private readonly CancellationTokenSource _closing = new();
    private ReadOnlyMemory<byte> _block;
    private long _blockOffset;
    private long _nextOffset;
    private long _serverOffset;
    private long _readEnd;
    private long _position;

    /// <param name="file">The open file; this stream owns it from now on.</param>
    /// <param name="requests">Asks for blocks of <paramref name="file"/>.</param>
    /// <param name="blockSize">The most a server returns for one request.</param>
    public SftpBlockStream(Stream file, ISftpBlockRequests requests, int blockSize)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockSize);
        _file = file;
        _requests = requests;
        _blockSize = blockSize;
        _length = file.Length;
    }

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => _file.Length;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    /// <summary>What to read from <paramref name="file"/>, which <paramref name="client"/> opened.</summary>
    public static Stream Over(SftpFileStream file, SftpClient client, SftpReadAhead readAhead)
    {
        if (readAhead != SftpReadAhead.None)
        {
            return file;
        }

        try
        {
            ISftpBlockRequests requests = SftpSessionBlockRequests.IsSupported
                ? new SftpSessionBlockRequests(client, file.Handle)
                : new SftpStreamBlockRequests(file);
            return new SftpBlockStream(file, requests, checked((int)client.BufferSize));
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>Fills <paramref name="buffer"/> unless the file ends first.</summary>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_position < _readEnd)
        {
            // Who reads a place again wants to know what is there now.
            _block = default;
        }

        int count = CopyFromBlock(_position, buffer.Span);
        if (count < buffer.Length)
        {
            count += await RequestAsync(_position + count, buffer[count..], cancellationToken).ConfigureAwait(false);
        }

        _position += count;
        _readEnd = _position;
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override long Seek(long offset, SeekOrigin origin)
    {
        long position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(_position + offset),
            SeekOrigin.End => checked(Length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        ArgumentOutOfRangeException.ThrowIfNegative(position, nameof(offset));
        return _position = position;
    }

    public override void Flush()
    {
        // Nothing is ever written.
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _closing.Cancel();
            foreach ((_, Task<ReadOnlyMemory<byte>> request) in _inFlight)
            {
                // Nobody waits for them any more, so nobody would see that one failed.
                _ = request.ContinueWith(
                    static failed => failed.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            _inFlight.Clear();
            _closing.Dispose();
            _file.Dispose();
        }

        base.Dispose(disposing);
    }

    private async Task<int> RequestAsync(long start, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        await WaitForInFlightAsync(cancellationToken).ConfigureAwait(false);
        if (start < _nextOffset || start - _nextOffset >= (long)GapReadThrough * _blockSize)
        {
            _nextOffset = start;
        }

        int count = 0;
        while (count < buffer.Length)
        {
            SendRequests(start + buffer.Length);
            (long offset, Task<ReadOnlyMemory<byte>> request) = _inFlight.Peek();
            // When this is canceled, the request stays for the next read to wait for.
            ReadOnlyMemory<byte> block = await request.WaitAsync(cancellationToken).ConfigureAwait(false);
            _inFlight.Dequeue();
            NoteServerOffset(offset, block);
            if (block.Length < _blockSize)
            {
                await WaitForInFlightAsync(cancellationToken).ConfigureAwait(false);
            }

            if (block.IsEmpty)
            {
                break;
            }

            _block = block;
            _blockOffset = offset;
            count += CopyFromBlock(start + count, buffer.Span[count..]);
        }

        return count;
    }

    /// <summary>
    /// Asks for the next blocks up to <paramref name="end"/>. After a jump the first one goes alone: another one could
    /// overtake it, and rclone would jump there. Past the end of the file every one goes alone: rclone would wait for
    /// those before it, which never come.
    /// </summary>
    private void SendRequests(long end)
    {
        while (_inFlight.Count == 0 ||
               (_inFlight.Count < _requests.SideBySide && _inFlight.Peek().Offset == _serverOffset &&
                _nextOffset < end && _nextOffset < _length))
        {
            _inFlight.Enqueue((_nextOffset, _requests.RequestAsync(_nextOffset, _blockSize, _closing.Token)));
            _nextOffset += _blockSize;
        }
    }

    /// <summary>
    /// Waits for what an interrupted read, or one that reached the end, still has open. The next block to ask for is
    /// the one after those rclone has answered.
    /// </summary>
    private async Task WaitForInFlightAsync(CancellationToken cancellationToken)
    {
        while (_inFlight.TryPeek(out (long Offset, Task<ReadOnlyMemory<byte>> Block) next))
        {
            await ((Task)next.Block).WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            cancellationToken.ThrowIfCancellationRequested();
            _inFlight.Dequeue();
            if (next.Block.IsCompletedSuccessfully)
            {
                NoteServerOffset(next.Offset, next.Block.Result);
            }
        }

        _nextOffset = _serverOffset;
    }

    /// <summary>Keeps track of where rclone is in the file. An empty block leaves it where it was.</summary>
    private void NoteServerOffset(long offset, ReadOnlyMemory<byte> block)
    {
        if (!block.IsEmpty)
        {
            _serverOffset = offset + block.Length;
        }
    }

    private int CopyFromBlock(long position, Span<byte> buffer)
    {
        long start = position - _blockOffset;
        if (start < 0 || start >= _block.Length)
        {
            return 0;
        }

        int count = Math.Min(buffer.Length, _block.Length - (int)start);
        _block.Span.Slice((int)start, count).CopyTo(buffer);
        return count;
    }
}
