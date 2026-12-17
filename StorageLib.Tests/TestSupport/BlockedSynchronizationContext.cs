namespace StorageLib.Tests.TestSupport;

/// <summary>
/// The synchronization context of a UI thread that blocks on an asynchronous call: whatever is posted back to it
/// never runs, because its only thread is waiting. A library await without ConfigureAwait(false) posts its
/// continuation here and the call never ends.
/// </summary>
public sealed class BlockedSynchronizationContext : SynchronizationContext
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private int _postCount;

    /// <summary>How many continuations were posted back to the blocked thread.</summary>
    public int PostCount => Volatile.Read(ref _postCount);

    public override void Post(SendOrPostCallback d, object? state) => Interlocked.Increment(ref _postCount);

    public override void Send(SendOrPostCallback d, object? state) => d(state);

    /// <summary>
    /// Runs <paramref name="scenario"/> on a thread of its own with this context installed, as a UI thread would,
    /// and returns the exception the scenario threw, or a <see cref="TimeoutException"/> when it hung.
    /// </summary>
    public static Exception? Run(Action scenario)
    {
        Exception? failure = null;
        var context = new BlockedSynchronizationContext();
        var thread = new Thread(() =>
        {
            SetSynchronizationContext(context);
            try
            {
                scenario();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        })
        {
            // A hung scenario must not keep the test process alive.
            IsBackground = true
        };

        thread.Start();
        if (!thread.Join(Timeout))
        {
            return new TimeoutException(
                $"The call hung: {context.PostCount} continuation(s) waited for the blocked thread.");
        }

        return failure;
    }
}
