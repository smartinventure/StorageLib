using Microsoft.VisualStudio.TestTools.UnitTesting;
using StorageLib.Abstractions;
using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors;

/// <summary>
/// Several files are created, renamed, listed and deleted at the same time. Only opening took a lock, so the plain
/// dictionaries behind the storage lost files, or broke for good ("Operations that change non-concurrent collections
/// must have exclusive access").
/// </summary>
[TestClass]
public class MemoryStorageConcurrencyTests
{
    private const string Folder = "/folder";
    private const int WorkerCount = 8;
    private const int RoundCount = 3000;

    [TestMethod]
    public async Task ChangeFiles_ManyAtTheSameTime_NoneIsLostAndNoneIsLeftOver()
    {
        using var storage = new MemoryStorage { LimitStorage = long.MaxValue };
        await storage.InitializeAsync(string.Empty, "/");
        await storage.CreateDirectoryAsync(Folder);

        await Task.WhenAll(Enumerable.Range(0, WorkerCount).Select(worker => ChangeFilesAsync(storage, worker)));

        var left = (await storage.ReadDirAsync(Folder)).Select(file => file.VirtualPath).Order().ToList();
        var expected = Enumerable.Range(0, WorkerCount).Select(KeptPath).Order().ToList();
        CollectionAssert.AreEqual(expected, left);
    }

    private static string KeptPath(int worker) => $"{Folder}/kept-{worker}";

    private static async Task ChangeFilesAsync(MemoryStorage storage, int worker)
    {
        await CreateAsync(storage, KeptPath(worker));
        for (int round = 0; round < RoundCount; round++)
        {
            string created = $"{Folder}/new-{worker}-{round}";
            string renamed = $"{Folder}/renamed-{worker}-{round}";
            await CreateAsync(storage, created);
            await storage.MoveAsync(created, renamed, overwrite: false);
            Assert.IsTrue(await storage.FileExistsAsync(renamed), renamed);
            await storage.GetFileInfoAsync(renamed);
            if (round % 50 == 0)
            {
                await storage.ReadDirAsync(Folder);
                await storage.GetAvailableFreeSpaceAsync();
            }
            await storage.DeleteAsync(renamed);
        }
    }

    private static async Task CreateAsync(MemoryStorage storage, string path)
    {
        IntPtr handle = await storage.OpenAsync(path, OpenFlags.Create | OpenFlags.ReadWrite);
        await storage.CloseAsync(path, handle);
    }
}
