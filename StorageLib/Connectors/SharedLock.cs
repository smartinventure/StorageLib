namespace StorageLib.Connectors;

/// <summary>A lock many can hold together (<see cref="EnterSharedAsync"/>) or one alone (<see cref="EnterAloneAsync"/>).</summary>
internal sealed class SharedLock
{
    private const int Places = 64;

    private readonly SemaphoreSlim _places = new(Places, Places);
    private readonly SemaphoreSlim _alone = new(1, 1);

    public async Task<IDisposable> EnterSharedAsync(CancellationToken cancellationToken)
    {
        await _places.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Release(() => _places.Release());
    }

    public async Task<IDisposable> EnterAloneAsync(CancellationToken cancellationToken)
    {
        await _alone.WaitAsync(cancellationToken).ConfigureAwait(false);
        int taken = 0;
        try
        {
            for (; taken < Places; taken++)
            {
                await _places.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            if (taken > 0)
            {
                _places.Release(taken);
            }

            _alone.Release();
            throw;
        }

        return new Release(() =>
        {
            _places.Release(Places);
            _alone.Release();
        });
    }

    private sealed class Release(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
