using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using StorageLib.Abstractions;
using StorageLib.Connectors;
using StorageLib.Streaming;
using StorageLib.Tests.TestSupport;

namespace StorageLib.Tests.Connectors;

/// <summary>
/// A caller on a thread with a single-threaded synchronization context (a UI thread) that blocks on a storage call
/// must get its answer: no await in the library may need that thread to continue.
/// </summary>
[TestClass]
public class SynchronizationContextTests
{
    private const string FolderPath = "/folder";
    private const string FilePath = "/folder/file.bin";
    private const string MovedPath = "/folder/moved.bin";
    private const int FileLength = 64;

    private string _rootFolder = string.Empty;

    [TestInitialize]
    public void CreateRootFolder()
    {
        _rootFolder = Path.Combine(Path.GetTempPath(), $"storagelib-context-{Guid.NewGuid():N}");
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
    public void MemoryStorage_CallsBlockedOnFromASingleThreadContext_DoNotHang()
    {
        using var storage = new MemoryStorage();

        AssertDoesNotHang(() => RunEveryOperation(storage, "/"));
    }

    [TestMethod]
    public void WindowsMetaMemoryStorage_CallsBlockedOnFromASingleThreadContext_DoNotHang()
    {
        using var storage = new WindowsMetaMemoryStorage();

        AssertDoesNotHang(() =>
        {
            Wait(storage.InitializeAsync("memory://", "/"));
            Wait(storage.FileExistsAsync("/autorun.inf"));
            Wait(storage.GetFileInfoAsync("/autorun.inf"));
        });
    }

    [TestMethod]
    public void LocalStorage_CallsBlockedOnFromASingleThreadContext_DoNotHang()
    {
        using var storage = new LocalStorage();

        AssertDoesNotHang(() => RunEveryOperation(storage, _rootFolder));
    }

    [TestMethod]
    public void StreamStorageAdapter_CallsBlockedOnFromASingleThreadContext_DoNotHang()
    {
        using var storage = new MemoryStorage();
        var streams = new StreamStorageAdapter(storage);

        AssertDoesNotHang(() =>
        {
            Wait(storage.InitializeAsync(string.Empty, "/"));
            Wait(streams.WriteAllTextAsync("/text.txt", "content"));
            Assert.AreEqual("content", Wait(streams.ReadAllTextAsync("/text.txt")));
            Wait(streams.AppendAllTextAsync("/text.txt", "+"));
            using var copy = new MemoryStream();
            Wait(streams.CopyToStreamAsync("/text.txt", copy));
        });
    }

    private static void RunEveryOperation(IStorage storage, string baseFolder)
    {
        Wait(storage.InitializeAsync(string.Empty, baseFolder));
        Wait(storage.CreateDirectoryAsync(FolderPath));
        IntPtr handle = Wait(storage.OpenAsync(FilePath, OpenFlags.Create | OpenFlags.ReadWrite));
        IntPtr buffer = Marshal.AllocHGlobal(FileLength);
        try
        {
            Wait(storage.WriteAsync(FilePath, handle, 0, FileLength, buffer));
            Wait(storage.ReadAsync(FilePath, handle, 0, FileLength, buffer));
            Wait(storage.FlushAsync(FilePath, handle));
            Wait(storage.FAllocateAsync(FilePath, handle, 0, 0, FileLength * 2));
            Wait(storage.TruncateAsync(FilePath, handle, FileLength));
            Wait(storage.CloseAsync(FilePath, handle));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        Wait(storage.TestReadAsync());
        Wait(storage.TestWriteAsync());
        Wait(storage.FileExistsAsync(FilePath));
        Wait(storage.DirectoryExistsAsync(FolderPath));
        Wait(storage.GetFileInfoAsync(FilePath));
        Wait(storage.TryGetFileInfoAsync(FilePath));
        Wait(storage.ReadDirAsync(FolderPath));
        Wait(storage.SetTimesAsync(FilePath, DateTime.Now, DateTime.Now));
        Wait(storage.ChownAsync(FilePath, 0, 0));
        Wait(storage.MoveAsync(FilePath, MovedPath, overwrite: true));
        Wait(storage.GetTotalCapacityAsync());
        Wait(storage.GetAvailableFreeSpaceAsync());
        Wait(storage.OpenAsync(MovedPath, OpenFlags.ReadOnly));
        Wait(storage.CloseAllHandlesAsync());
        Wait(storage.DeleteAsync(MovedPath));
        Wait(storage.DeleteDirectoryAsync(FolderPath));
        Wait(storage.ShutdownAsync());
    }

    private static void AssertDoesNotHang(Action scenario)
    {
        Exception? failure = BlockedSynchronizationContext.Run(scenario);

        Assert.IsNull(failure, failure?.ToString());
    }

    private static void Wait(Task task) => task.GetAwaiter().GetResult();

    private static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();
}
