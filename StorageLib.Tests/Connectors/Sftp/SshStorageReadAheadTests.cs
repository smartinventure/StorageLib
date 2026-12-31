using Microsoft.VisualStudio.TestTools.UnitTesting;
using StorageLib.Abstractions;
using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors.Sftp;

/// <summary>
/// What is asked for ahead of a program and then not wanted keeps a slow line busy, and what is asked for side by side
/// arrives out of order. A server on this computer needs neither; one far away is slow without them.
/// </summary>
[TestClass]
public class SshStorageReadAheadTests
{
    private const string Path = "/file.bin";
    private const int Block = 32 * 1024;
    private const int Megabyte = 1024 * 1024;

    private readonly FakeSftpServer _server = new();
    private readonly byte[] _content = new byte[4 * Megabyte + 1234];

    [TestInitialize]
    public void AddFile()
    {
        new Random(1).NextBytes(_content);
        _server.AddFile(Path, _content);
    }

    [TestMethod]
    [DataRow(Megabyte)]
    [DataRow(Block)]
    [DataRow(4096)]
    public async Task ReadAsync_InOrderWithoutReadAhead_AsksForEachBlockOnceAndInOrder(int size)
    {
        using SshStorage storage = CreateStorage(SftpReadAhead.None);
        IntPtr handle = await storage.OpenAsync(Path, OpenFlags.ReadOnly);

        for (int offset = 0; offset < 2 * Megabyte; offset += size)
        {
            await AssertReadAsync(storage, handle, offset, size);
            Assert.IsTrue(AskedFor() <= offset + size + Block, $"{AskedFor()} bytes were asked for after {offset + size}.");
        }

        long expected = 0;
        foreach ((long offset, int length) in _server.Reads)
        {
            Assert.AreEqual(expected, offset, "A block was asked for out of order or twice.");
            expected += length;
        }
    }

    [TestMethod]
    public async Task ReadAsync_JumpsWithoutReadAhead_AsksOnlyForWhatIsRead()
    {
        using SshStorage storage = CreateStorage(SftpReadAhead.None);
        IntPtr handle = await storage.OpenAsync(Path, OpenFlags.ReadOnly);

        await AssertReadAsync(storage, handle, 3 * Megabyte + 17, 1000);
        await AssertReadAsync(storage, handle, 3 * Megabyte + 1017, 1000);
        await AssertReadAsync(storage, handle, 5, 10);
        await AssertReadAsync(storage, handle, 2 * Megabyte, Block);

        Assert.AreEqual(3, _server.Reads.Count, "The second read lay in the block that was there already.");
    }

    [TestMethod]
    public async Task ReadAsync_PastTheEndWithoutReadAhead_ReturnsWhatIsThere()
    {
        using SshStorage storage = CreateStorage(SftpReadAhead.None);
        IntPtr handle = await storage.OpenAsync(Path, OpenFlags.ReadOnly);

        byte[] last = await SftpTestFiles.ReadAsync(storage, Path, handle, _content.Length - 100_000, Megabyte);
        byte[] beyond = await SftpTestFiles.ReadAsync(storage, Path, handle, _content.Length + 5, 100);

        CollectionAssert.AreEqual(_content[^100_000..], last);
        Assert.AreEqual(0, beyond.Length);
    }

    [TestMethod]
    public async Task ReadAsync_FileGrewSinceItsEndWasReadWithoutReadAhead_ReturnsTheNewPart()
    {
        _server.AddFile("/growing.bin", [1, 2, 3]);
        using SshStorage storage = CreateStorage(SftpReadAhead.None);
        IntPtr reader = await storage.OpenAsync("/growing.bin", OpenFlags.ReadOnly);
        IntPtr writer = await storage.OpenAsync("/growing.bin", OpenFlags.ReadWrite);
        await SftpTestFiles.ReadAsync(storage, "/growing.bin", reader, 0, 100);

        await SftpTestFiles.WriteAsync(storage, "/growing.bin", writer, 3, [4, 5]);
        await storage.FlushAsync("/growing.bin", writer);

        CollectionAssert.AreEqual(
            new byte[] { 1, 2, 3, 4, 5 },
            await SftpTestFiles.ReadAsync(storage, "/growing.bin", reader, 0, 100));
    }

    [TestMethod]
    public async Task ReadAsync_WritableHandleWithoutReadAhead_ReadsWhatWasWrittenAndNothingAhead()
    {
        using SshStorage storage = CreateStorage(SftpReadAhead.None);
        IntPtr handle = await storage.OpenAsync(Path, OpenFlags.ReadWrite);
        await AssertReadAsync(storage, handle, 0, Megabyte);

        await SftpTestFiles.WriteAsync(storage, Path, handle, 10, [1, 2, 3]);

        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await SftpTestFiles.ReadAsync(storage, Path, handle, 10, 3));
        Assert.IsTrue(AskedFor() <= Megabyte + 2 * Block, $"{AskedFor()} bytes were asked for.");
    }

    [TestMethod]
    public async Task ReadAsync_ServerFarAway_AsksAhead()
    {
        using SshStorage storage = CreateStorage(SftpReadAhead.Growing);
        IntPtr handle = await storage.OpenAsync(Path, OpenFlags.ReadOnly);

        await AssertReadAsync(storage, handle, 0, Megabyte);

        Assert.IsTrue(AskedFor() > Megabyte + 8 * Block, "Over a long line every block would cost a round trip.");
    }

    private long AskedFor() => _server.Reads.Sum(read => (long)read.Length);

    private async Task AssertReadAsync(SshStorage storage, IntPtr handle, int offset, int size) =>
        CollectionAssert.AreEqual(
            _content[offset..(offset + size)],
            await SftpTestFiles.ReadAsync(storage, Path, handle, offset, size));

    private SshStorage CreateStorage(SftpReadAhead readAhead)
    {
        var storage = new SshStorage { ReadAhead = readAhead };
        storage.UseClient(SshNetInternals.CreateClient(_server));
        return storage;
    }
}
