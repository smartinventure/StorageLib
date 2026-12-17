using Microsoft.VisualStudio.TestTools.UnitTesting;
using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors;

/// <summary>
/// MoveAsync with overwrite replaces the destination file in one step: there is no moment in which the destination
/// is missing, and a move that fails leaves the old destination in place.
/// </summary>
[TestClass]
public class LocalStorageMoveOverwriteTests
{
    private const string SourceName = "next.bin";
    private const string DestinationName = "current.bin";
    private const int MoveCount = 2000;
    private static readonly TimeSpan RaceDuration = TimeSpan.FromSeconds(5);

    private string _rootFolder = string.Empty;

    [TestInitialize]
    public void CreateRootFolder()
    {
        _rootFolder = Path.Combine(Path.GetTempPath(), $"storagelib-move-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_rootFolder);
    }

    [TestCleanup]
    public void DeleteRootFolder()
    {
        if (Directory.Exists(_rootFolder))
        {
            Directory.Delete(_rootFolder, recursive: true);
        }
    }

    [TestMethod]
    public async Task MoveAsync_OverwriteWhileAnotherThreadLooks_DestinationIsNeverMissing()
    {
        using var storage = new LocalStorage();
        await storage.InitializeAsync(string.Empty, _rootFolder);
        string source = Path.Combine(_rootFolder, SourceName);
        string destination = Path.Combine(_rootFolder, DestinationName);
        await File.WriteAllBytesAsync(destination, [0]);
        using var stop = new CancellationTokenSource(RaceDuration);
        long misses = 0;

        Task watcher = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                if (!File.Exists(destination))
                {
                    Interlocked.Increment(ref misses);
                }
            }
        });

        int moves = 0;
        for (; moves < MoveCount && !stop.IsCancellationRequested && Interlocked.Read(ref misses) == 0; moves++)
        {
            await File.WriteAllBytesAsync(source, [(byte)moves]);
            await storage.MoveAsync("/" + SourceName, "/" + DestinationName, overwrite: true);
        }

        await stop.CancelAsync();
        await watcher;

        Assert.AreEqual(0, Interlocked.Read(ref misses), $"The destination was missing during {moves} overwriting moves.");
        Assert.IsFalse(File.Exists(source));
    }

    [TestMethod]
    public async Task MoveAsync_OverwriteExistingFile_DestinationHasSourceContent()
    {
        using var storage = new LocalStorage();
        await storage.InitializeAsync(string.Empty, _rootFolder);
        await File.WriteAllBytesAsync(Path.Combine(_rootFolder, SourceName), [1, 2, 3]);
        await File.WriteAllBytesAsync(Path.Combine(_rootFolder, DestinationName), [9]);

        await storage.MoveAsync("/" + SourceName, "/" + DestinationName, overwrite: true);

        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(Path.Combine(_rootFolder, DestinationName)));
        Assert.IsFalse(File.Exists(Path.Combine(_rootFolder, SourceName)));
    }

    [TestMethod]
    public async Task MoveAsync_ExistingFileWithoutOverwrite_ThrowsAndKeepsBoth()
    {
        using var storage = new LocalStorage();
        await storage.InitializeAsync(string.Empty, _rootFolder);
        await File.WriteAllBytesAsync(Path.Combine(_rootFolder, SourceName), [1]);
        await File.WriteAllBytesAsync(Path.Combine(_rootFolder, DestinationName), [9]);

        await Assert.ThrowsExactlyAsync<IOException>(
            () => storage.MoveAsync("/" + SourceName, "/" + DestinationName, overwrite: false));

        CollectionAssert.AreEqual(new byte[] { 1 }, await File.ReadAllBytesAsync(Path.Combine(_rootFolder, SourceName)));
        CollectionAssert.AreEqual(new byte[] { 9 }, await File.ReadAllBytesAsync(Path.Combine(_rootFolder, DestinationName)));
    }
}
