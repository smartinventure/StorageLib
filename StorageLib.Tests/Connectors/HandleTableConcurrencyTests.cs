using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using StorageLib.Abstractions;
using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors;

/// <summary>
/// Reads, writes and closes look a handle up while other threads open and close files. The handle table of
/// LocalStorage and MemoryStorage was a plain dictionary read without a lock, so a lookup could miss a handle
/// that was open all along ("Invalid file handle") and a close could miss its handle and leak it.
/// </summary>
[TestClass]
public class HandleTableConcurrencyTests
{
    private const string ReadPath = "/read.bin";
    private const string ChurnPath = "/churn.bin";
    private const int FileLength = 4096;
    private const int ReaderCount = 3;
    private const int ChurnerCount = 3;
    private static readonly TimeSpan RaceDuration = TimeSpan.FromSeconds(5);

    private string _rootFolder = string.Empty;

    [TestInitialize]
    public void CreateRootFolder()
    {
        _rootFolder = Path.Combine(Path.GetTempPath(), $"storagelib-handles-{Guid.NewGuid():N}");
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
    public async Task ReadAsync_LocalStorageWhileOtherFilesOpenAndClose_AlwaysFindsItsHandle()
    {
        using var storage = new LocalStorage();
        await storage.InitializeAsync(string.Empty, _rootFolder);

        await AssertReadsNeverMissTheirHandleAsync(storage);
    }

    [TestMethod]
    public async Task ReadAsync_MemoryStorageWhileOtherFilesOpenAndClose_AlwaysFindsItsHandle()
    {
        using var storage = new MemoryStorage();
        await storage.InitializeAsync(string.Empty, "/");

        await AssertReadsNeverMissTheirHandleAsync(storage);
    }

    [TestMethod]
    public async Task CloseAsync_LocalStorage_ReleasesTheHandle()
    {
        using var storage = new LocalStorage();
        await storage.InitializeAsync(string.Empty, _rootFolder);
        await CreateFileAsync(storage, ReadPath);

        await AssertCloseReleasesTheHandleAsync(storage);
    }

    [TestMethod]
    public async Task CloseAsync_MemoryStorage_ReleasesTheHandle()
    {
        using var storage = new MemoryStorage();
        await storage.InitializeAsync(string.Empty, "/");
        await CreateFileAsync(storage, ReadPath);

        await AssertCloseReleasesTheHandleAsync(storage);
    }

    private static async Task AssertReadsNeverMissTheirHandleAsync(IStorage storage)
    {
        await CreateFileAsync(storage, ReadPath);
        await CreateFileAsync(storage, ChurnPath);
        using var stop = new CancellationTokenSource(RaceDuration);
        long reads = 0;
        var failures = new List<Exception>();

        var readers = Enumerable.Range(0, ReaderCount).Select(_ => Task.Run(async () =>
        {
            IntPtr handle = await storage.OpenAsync(ReadPath, OpenFlags.ReadOnly);
            IntPtr buffer = Marshal.AllocHGlobal(FileLength);
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    await storage.ReadAsync(ReadPath, handle, 0, FileLength, buffer);
                    Interlocked.Increment(ref reads);
                }
            }
            catch (Exception exception)
            {
                lock (failures)
                {
                    failures.Add(exception);
                }

                await stop.CancelAsync();
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
                await storage.CloseAsync(ReadPath, handle);
            }
        }));

        var churners = Enumerable.Range(0, ChurnerCount).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                IntPtr handle = await storage.OpenAsync(ChurnPath, OpenFlags.ReadOnly);
                await storage.CloseAsync(ChurnPath, handle);
            }
        }));

        await Task.WhenAll(readers.Concat(churners));

        Assert.AreEqual(0, failures.Count,
            $"{failures.Count} of {reads} reads failed, first: {failures.FirstOrDefault()?.Message}");
    }

    private static async Task AssertCloseReleasesTheHandleAsync(IStorage storage)
    {
        IntPtr handle = await storage.OpenAsync(ReadPath, OpenFlags.ReadOnly);
        WeakReference fileHandle = TrackFileHandle(handle);

        await storage.CloseAsync(ReadPath, handle);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.IsFalse(fileHandle.IsAlive, "A closed handle stays pinned for as long as the storage lives.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference TrackFileHandle(IntPtr handle) => new(FileHandle.FromContext(handle));

    private static async Task CreateFileAsync(IStorage storage, string path)
    {
        IntPtr handle = await storage.OpenAsync(path, OpenFlags.Create | OpenFlags.ReadWrite);
        IntPtr buffer = Marshal.AllocHGlobal(FileLength);
        try
        {
            Marshal.Copy(new byte[FileLength], 0, buffer, FileLength);
            await storage.WriteAsync(path, handle, 0, FileLength, buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            await storage.CloseAsync(path, handle);
        }
    }
}
