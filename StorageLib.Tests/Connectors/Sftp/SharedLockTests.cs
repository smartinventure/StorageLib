using Microsoft.VisualStudio.TestTools.UnitTesting;
using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors.Sftp;

[TestClass]
public class SharedLockTests
{
    private static readonly TimeSpan Moment = TimeSpan.FromMilliseconds(100);

    [TestMethod]
    public async Task EnterAloneAsync_WhileShared_WaitsUntilAllHaveLeft()
    {
        var names = new SharedLock();
        IDisposable first = await names.EnterSharedAsync(default);
        IDisposable second = await names.EnterSharedAsync(default);

        Task<IDisposable> alone = names.EnterAloneAsync(default);
        first.Dispose();
        await Task.Delay(Moment);
        Assert.IsFalse(alone.IsCompleted);

        second.Dispose();
        (await alone).Dispose();
    }

    [TestMethod]
    public async Task EnterSharedAsync_WhileOneIsAlone_Waits()
    {
        var names = new SharedLock();
        IDisposable alone = await names.EnterAloneAsync(default);

        Task<IDisposable> shared = names.EnterSharedAsync(default);
        await Task.Delay(Moment);
        Assert.IsFalse(shared.IsCompleted);

        alone.Dispose();
        (await shared).Dispose();
    }

    [TestMethod]
    public async Task EnterAloneAsync_GivenUp_LetsOthersInAgain()
    {
        var names = new SharedLock();
        IDisposable shared = await names.EnterSharedAsync(default);
        using var givenUp = new CancellationTokenSource(Moment);
        await Assert.ThrowsAsync<OperationCanceledException>(() => names.EnterAloneAsync(givenUp.Token));

        shared.Dispose();

        (await names.EnterAloneAsync(default)).Dispose();
    }
}
