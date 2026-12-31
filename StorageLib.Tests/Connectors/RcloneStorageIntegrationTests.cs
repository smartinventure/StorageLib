using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using StorageLib.Abstractions;
using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors;

/// <summary>
/// Runs a real rclone against a local folder. Set STORAGELIB_RCLONE_PATH to an rclone executable to run these.
/// </summary>
[TestClass]
public class RcloneStorageIntegrationTests
{
    private const string RclonePathVariable = "STORAGELIB_RCLONE_PATH";
    private const string RemoteName = "integration";
    private const string FilePath = "/data.bin";
    private const int FileLength = 100_000;
    private const int EditOffset = 50_000;

    private string _rootFolder = string.Empty;
    private Process? _server;

    [TestInitialize]
    public void CreateRootFolder()
    {
        _rootFolder = Path.Combine(Path.GetTempPath(), $"storagelib-rclone-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_rootFolder, "backend"));
    }

    [TestCleanup]
    public void DeleteRootFolder()
    {
        if (_server is not null)
        {
            _server.Kill();
            _server.WaitForExit();
            _server.Dispose();
        }

        if (Directory.Exists(_rootFolder))
        {
            Directory.Delete(_rootFolder, recursive: true);
        }
    }

    [TestMethod]
    public async Task ReadAsync_ReadWriteHandleAfterWrites_ReturnsWrittenBytesInFull()
    {
        using RcloneStorage storage = await OpenStorageAsync();
        byte[] expected = new byte[FileLength];
        new Random(3).NextBytes(expected);

        IntPtr handle = await storage.OpenAsync(FilePath, OpenFlags.Create | OpenFlags.ReadWrite | OpenFlags.Truncate);
        try
        {
            await WriteAsync(storage, handle, 0, expected);
            CollectionAssert.AreEqual(expected, await ReadAsync(storage, handle, 0, FileLength));

            byte[] edit = [1, 2, 3, 4, 5, 6, 7, 8];
            await WriteAsync(storage, handle, EditOffset, edit);
            edit.CopyTo(expected, EditOffset);
            CollectionAssert.AreEqual(expected[(EditOffset - 10)..(EditOffset + 30)], await ReadAsync(storage, handle, EditOffset - 10, 40));
        }
        finally
        {
            await storage.CloseAsync(FilePath, handle);
        }

        await storage.ShutdownAsync();
        CollectionAssert.AreEqual(expected, await File.ReadAllBytesAsync(Path.Combine(_rootFolder, "backend", "data.bin")));
    }

    [TestMethod]
    public async Task TryGetFileInfoAsync_MissingFile_ReturnsNull()
    {
        using RcloneStorage storage = await OpenStorageAsync();

        Assert.IsNull(await storage.TryGetFileInfoAsync("/missing.bin"));
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(() => storage.GetFileInfoAsync("/missing.bin"));
    }

    [TestMethod]
    public async Task ReadAsync_WithReadCache_KeepsTheFileAndSeesAChangeMadeElsewhere()
    {
        string file = Path.Combine(_rootFolder, "backend", "data.bin");
        await File.WriteAllBytesAsync(file, new byte[FileLength]);
        using (RcloneStorage storage = await OpenStorageAsync(options => options.UseReadCache = true))
        {
            Assert.AreEqual(FileLength, (await ReadFileAsync(storage)).Length);
            await Task.Delay(TimeSpan.FromSeconds(6)); // rclone notes what it has 5 s after the last close.
        }

        string description = Directory.GetFiles(Path.Combine(CacheFolder, "vfsMeta"), "data.bin", SearchOption.AllDirectories).Single();
        using (var described = JsonDocument.Parse(await File.ReadAllTextAsync(description)))
        {
            JsonElement part = described.RootElement.GetProperty("Rs").EnumerateArray().Single();
            Assert.AreEqual(FileLength, part.GetProperty("Size").GetInt32(), "What was read has to be known after a restart.");
        }

        byte[] changed = [.. Enumerable.Repeat((byte)7, FileLength)];
        await File.WriteAllBytesAsync(file, changed);
        using (RcloneStorage storage = await OpenStorageAsync(options => options.UseReadCache = true))
        {
            CollectionAssert.AreEqual(changed, await ReadFileAsync(storage));
        }

        Assert.AreEqual(0, RcloneCacheFolder.CountPendingUploads(CacheFolder));
        Assert.AreEqual((1, 0), RcloneCacheFolder.Clear(CacheFolder));
    }

    [TestMethod]
    public async Task CountPendingUploads_StoppedBeforeTheUpload_CountsTheFileUntilItArrived()
    {
        byte[] saved = [1, 2, 3];
        void StopAtOnce(RcloneConnectionOptions options)
        {
            options.UseReadCache = true;
            options.WriteBackSeconds = 60;
            options.UploadDrainTimeoutSeconds = 0;
        }

        using (RcloneStorage storage = await OpenStorageAsync(StopAtOnce))
        {
            IntPtr handle = await storage.OpenAsync(FilePath, OpenFlags.Create | OpenFlags.ReadWrite | OpenFlags.Truncate);
            await WriteAsync(storage, handle, 0, saved);
            await storage.CloseAsync(FilePath, handle);
        }

        Assert.AreEqual(1, RcloneCacheFolder.CountPendingUploads(CacheFolder));
        Assert.AreEqual((0, 1), RcloneCacheFolder.Clear(CacheFolder));

        using (RcloneStorage storage = await OpenStorageAsync(options => options.UseReadCache = true))
        {
            await storage.ShutdownAsync();
        }

        CollectionAssert.AreEqual(saved, await File.ReadAllBytesAsync(Path.Combine(_rootFolder, "backend", "data.bin")));
        Assert.AreEqual(0, RcloneCacheFolder.CountPendingUploads(CacheFolder));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RefreshFileInfoAsync_FileChangedElsewhere_TellsTheNewSize(bool isBuffered)
    {
        await PutElsewhereAsync("folder/data.bin", 10);
        await PutElsewhereAsync("folder/gone.bin", 10);
        using RcloneStorage storage = await OpenStorageAsync(options => options.UseWriteCache = isBuffered);
        Assert.AreEqual(10, (await storage.GetFileInfoAsync("/folder/data.bin")).Size);
        await PutElsewhereAsync("folder/data.bin", 25);
        File.Delete(Path.Combine(_rootFolder, "backend", "folder", "gone.bin"));
        Assert.AreEqual(10, (await storage.GetFileInfoAsync("/folder/data.bin")).Size, "rclone answers from memory.");

        await storage.RefreshFileInfoAsync("/folder/data.bin");
        await storage.RefreshFileInfoAsync("/folder/gone.bin");

        Assert.AreEqual(25, (await storage.GetFileInfoAsync("/folder/data.bin")).Size);
        Assert.IsNull(await storage.TryGetFileInfoAsync("/folder/gone.bin"));
    }

    [TestMethod]
    [DataRow("Projects/data.bin", "/Projects/data.bin")]
    [DataRow("Projects/data.bin", "/projects/data.bin")]
    [DataRow("Mu\u0308ll/data.bin", "/M\u00fcll/data.bin")]
    [DataRow("data.bin", "/data.bin")]
    public async Task RefreshFileInfoAsync_FolderSpelledDifferently_TellsTheNewSize(string stored, string asked)
    {
        await PutElsewhereAsync(stored, 10);
        using RcloneStorage storage = await OpenStorageAsync();
        if (await storage.TryGetFileInfoAsync(asked) is null)
        {
            Assert.Inconclusive("rclone tells these spellings apart on this system.");
        }

        await PutElsewhereAsync(stored, 25);

        await storage.RefreshFileInfoAsync(asked);

        Assert.AreEqual(25, (await storage.GetFileInfoAsync(asked)).Size);
    }

    [TestMethod]
    public async Task RefreshFileInfoAsync_ServerGoesAway_KeepsWhatIsRemembered()
    {
        await PutElsewhereAsync("folder/data.bin", 10);
        RcloneEndpoint address = RcloneEndpoint.CreateOnFreePort();
        string remote = $"type = webdav\nurl = http://127.0.0.1:{address.Port}\nvendor = other\n";
        using RcloneStorage storage = await OpenStorageAsync(remote: remote, beforeStart: () => StartServerAsync(address.Port));
        Assert.AreEqual(10, (await storage.GetFileInfoAsync("/folder/data.bin")).Size);
        await Task.Delay(TimeSpan.FromSeconds(2)); // The top folder is read ahead right after the start.
        _server!.Kill();

        await Assert.ThrowsExactlyAsync<IOException>(() => storage.RefreshFileInfoAsync("/folder/data.bin"));

        Assert.AreEqual(10, (await storage.GetFileInfoAsync("/folder/data.bin")).Size);
    }

    private async Task StartServerAsync(int port)
    {
        string backend = Path.Combine(_rootFolder, "backend");
        _server = Process.Start(new ProcessStartInfo(
            Environment.GetEnvironmentVariable(RclonePathVariable)!,
            ["serve", "webdav", backend, "--addr", $"127.0.0.1:{port}"]) { CreateNoWindow = true })!;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port);
                return;
            }
            catch (SocketException) when (attempt < 50)
            {
                await Task.Delay(200);
            }
        }
    }

    [TestMethod]
    public async Task RefreshFileInfoAsync_NothingChanged_FolderIsNotReadAgain()
    {
        await PutElsewhereAsync("folder/data.bin", 10);
        using RcloneStorage storage = await OpenStorageAsync();
        await storage.GetFileInfoAsync("/folder/data.bin");
        await PutElsewhereAsync("folder/new.bin", 10);

        await storage.RefreshFileInfoAsync("/folder/data.bin");

        Assert.IsNull(await storage.TryGetFileInfoAsync("/folder/new.bin"), "Large folders would make every save slow.");
    }

    [TestMethod]
    public async Task RefreshFileInfoAsync_NewFileInNewFolder_IsFound()
    {
        using RcloneStorage storage = await OpenStorageAsync();
        Assert.IsNull(await storage.TryGetFileInfoAsync("/a/b/\u00e4 & #1.bin"));
        await PutElsewhereAsync("a/b/\u00e4 & #1.bin", 10);

        await storage.RefreshFileInfoAsync("/a/b/\u00e4 & #1.bin");

        Assert.AreEqual(10, (await storage.GetFileInfoAsync("/a/b/\u00e4 & #1.bin")).Size);
    }

    [TestMethod]
    public async Task RefreshFileInfoAsync_OurOwnUploadIsWaiting_StaysKnown()
    {
        await PutElsewhereAsync("data.bin", 10);
        using RcloneStorage storage = await OpenStorageAsync(options => options.WriteBackSeconds = 60);
        IntPtr handle = await storage.OpenAsync(FilePath, OpenFlags.Create | OpenFlags.ReadWrite | OpenFlags.Truncate);
        await WriteAsync(storage, handle, 0, new byte[77]);
        await storage.CloseAsync(FilePath, handle);

        await storage.RefreshFileInfoAsync(FilePath);

        Assert.AreEqual(77, (await storage.GetFileInfoAsync(FilePath)).Size);
    }

    [TestMethod]
    public async Task RefreshFileInfoAsync_ReadOnlyConnection_DoesNothing()
    {
        await PutElsewhereAsync("data.bin", 10);
        using RcloneStorage storage = await OpenStorageAsync(options => options.IsReadOnly = true);

        await storage.RefreshFileInfoAsync(FilePath);

        Assert.AreEqual(10, (await storage.GetFileInfoAsync(FilePath)).Size);
    }

    private async Task PutElsewhereAsync(string path, int length)
    {
        string file = Path.Combine(_rootFolder, "backend", path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllBytesAsync(file, new byte[length]);
    }

    private string CacheFolder => Path.Combine(_rootFolder, "cache");

    private static async Task<byte[]> ReadFileAsync(IStorage storage)
    {
        IntPtr handle = await storage.OpenAsync(FilePath, OpenFlags.ReadOnly);
        try
        {
            return await ReadAsync(storage, handle, 0, FileLength);
        }
        finally
        {
            await storage.CloseAsync(FilePath, handle);
        }
    }

    private async Task<RcloneStorage> OpenStorageAsync(
        Action<RcloneConnectionOptions>? change = null, string? remote = null, Func<Task>? beforeStart = null)
    {
        string? rclonePath = Environment.GetEnvironmentVariable(RclonePathVariable);
        if (string.IsNullOrWhiteSpace(rclonePath) || !File.Exists(rclonePath))
        {
            Assert.Inconclusive($"Set {RclonePathVariable} to an rclone executable to run this test.");
        }

        string configPath = Path.Combine(_rootFolder, "rclone.conf");
        string backend = Path.Combine(_rootFolder, "backend").Replace('\\', '/');
        await File.WriteAllTextAsync(configPath, $"[{RemoteName}]\n{remote ?? $"type = alias\nremote = {backend}\n"}");
        await (beforeStart?.Invoke() ?? Task.CompletedTask);
        var options = new RcloneConnectionOptions
        {
            RemoteName = RemoteName,
            ExecutablePath = rclonePath!,
            ConfigPath = configPath,
            CacheFolder = CacheFolder,
            WriteBackSeconds = 1,
        };

        change?.Invoke(options);

        var storage = new RcloneStorage();
        await storage.InitializeAsync(JsonSerializer.Serialize(options), string.Empty);
        return storage;
    }

    private static async Task WriteAsync(IStorage storage, IntPtr handle, long offset, byte[] data)
    {
        IntPtr buffer = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, buffer, data.Length);
            Assert.AreEqual(data.Length, await storage.WriteAsync(FilePath, handle, offset, data.Length, buffer));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static async Task<byte[]> ReadAsync(IStorage storage, IntPtr handle, long offset, int size)
    {
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            int read = await storage.ReadAsync(FilePath, handle, offset, size, buffer);
            byte[] result = new byte[read];
            Marshal.Copy(buffer, result, 0, read);
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
