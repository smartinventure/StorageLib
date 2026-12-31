using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors.Sftp;

/// <summary>
/// One open file of rclone's SFTP server without a read cache, as vfs/read.go serves it: a block less than 8 blocks
/// past the last one waits for those in between, any other one out of order starts a new download. Several workers take
/// the requests, so those that wait for nothing are answered in any order.
/// </summary>
internal sealed class FakeRcloneReads(byte[] content, int sideBySide) : ISftpBlockRequests
{
    private const int WaitingBlocks = 8;

    private readonly List<(long Offset, int Length, TaskCompletionSource<ReadOnlyMemory<byte>> Answer)> _open = [];
    private readonly object _gate = new();
    private readonly Random _random = new(3);
    private long _offset;
    private bool _hasFailed;

    public int SideBySide => sideBySide;

    public List<long> Offsets { get; } = [];

    public int NewDownloads { get; private set; }

    public int MostOpen { get; private set; }

    public int OpenCount => _open.Count;

    /// <summary>Answers every request at once.</summary>
    public bool IsImmediate { get; set; } = true;

    public CancellationToken LastCancellation { get; private set; }

    public Exception? Failure { get; set; }

    public Task<ReadOnlyMemory<byte>> RequestAsync(long offset, int length, CancellationToken cancellationToken)
    {
        var answer = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            LastCancellation = cancellationToken;
            Offsets.Add(offset);
            _open.Add((offset, length, answer));
            MostOpen = Math.Max(MostOpen, _open.Count);
            if (IsImmediate)
            {
                AnswerAll();
            }
        }

        return answer.Task;
    }

    /// <summary>Answers what is open. Fails when one of them would wait for a block nobody asked for.</summary>
    public void AnswerAll()
    {
        lock (_gate)
        {
            while (_open.Count > 0)
            {
                int[] ready = [.. Enumerable.Range(0, _open.Count).Where(candidate => !IsWaiting(_open[candidate].Offset, _open[candidate].Length))];
                if (ready.Length == 0 && _hasFailed)
                {
                    // The block they wait for failed, so the time runs out.
                    ready = [0];
                }

                if (ready.Length == 0)
                {
                    throw new InvalidOperationException($"rclone at {_offset} waits for nothing: {_open[0].Offset}.");
                }

                int index = ready[_random.Next(ready.Length)];
                (long offset, int length, TaskCompletionSource<ReadOnlyMemory<byte>> answer) = _open[index];
                _open.RemoveAt(index);
                Answer(offset, length, answer);
            }
        }
    }

    private bool IsWaiting(long offset, int length) =>
        offset > _offset && offset - _offset < (long)WaitingBlocks * length;

    private void Answer(long offset, int length, TaskCompletionSource<ReadOnlyMemory<byte>> answer)
    {
        if (Failure is { } failure)
        {
            Failure = null;
            _hasFailed = true;
            answer.SetException(failure);
            return;
        }

        if (offset >= content.Length)
        {
            answer.SetResult(ReadOnlyMemory<byte>.Empty);
            return;
        }

        if (offset != _offset)
        {
            NewDownloads++;
        }

        int count = (int)Math.Min(length, content.Length - offset);
        _offset = offset + count;
        answer.SetResult(content.AsMemory((int)offset, count));
    }
}
