using Microsoft.VisualStudio.TestTools.UnitTesting;
using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors.Sftp;

/// <summary>rclone must download a file once from start to end, and never wait for a block nobody asks for.</summary>
[TestClass]
public class SftpBlockStreamTests
{
    private const int Block = 100;
    private const int SideBySide = 4;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly byte[] _content = new byte[50 * Block + 37];

    [TestInitialize]
    public void FillContent() => new Random(1).NextBytes(_content);

    [TestMethod]
    public async Task ReadAsync_ManyBlocks_AsksForAFewAtATimeInOrder()
    {
        var rclone = new FakeRcloneReads(_content, SideBySide) { IsImmediate = false };
        using SftpBlockStream stream = Open(rclone);
        byte[] buffer = new byte[20 * Block];

        Task<int> read = stream.ReadAsync(buffer, 0, buffer.Length);
        await AnswerUntilDoneAsync(rclone, read);

        Assert.AreEqual(buffer.Length, await read);
        CollectionAssert.AreEqual(_content[..buffer.Length], buffer);
        Assert.AreEqual(SideBySide, rclone.MostOpen);
        CollectionAssert.AreEqual(Enumerable.Range(0, 20).Select(index => (long)index * Block).ToArray(), rclone.Offsets);
    }

    [TestMethod]
    public async Task ReadAsync_WholeFileInUnevenPieces_IsDownloadedOnce()
    {
        var rclone = new FakeRcloneReads(_content, SideBySide);
        using SftpBlockStream stream = Open(rclone);

        for (int offset = 0; offset < _content.Length; offset += 333)
        {
            await AssertReadAsync(stream, offset, 333);
        }

        Assert.AreEqual(0, rclone.NewDownloads);
        Assert.AreEqual(rclone.Offsets.Count, rclone.Offsets.Distinct().Count());
    }

    [TestMethod]
    public async Task ReadAsync_AShortWayAhead_ReadsWhatIsInBetween()
    {
        var rclone = new FakeRcloneReads(_content, SideBySide);
        using SftpBlockStream stream = Open(rclone);

        await AssertReadAsync(stream, 0, 10);
        await AssertReadAsync(stream, 5 * Block + 7, 10);

        Assert.AreEqual(0, rclone.NewDownloads);
    }

    [TestMethod]
    public async Task ReadAsync_AFarWayAheadAndBack_AsksOnlyForWhatIsRead()
    {
        var rclone = new FakeRcloneReads(_content, SideBySide);
        using SftpBlockStream stream = Open(rclone);

        await AssertReadAsync(stream, 40 * Block + 7, 10);
        await AssertReadAsync(stream, 3, 10);

        CollectionAssert.AreEqual(new long[] { 40 * Block + 7, 3 }, rclone.Offsets);
    }

    [TestMethod]
    public async Task ReadAsync_ServerNamesNoLength_ReadsToTheEnd()
    {
        var rclone = new FakeRcloneReads(_content, SideBySide);
        using var stream = new SftpBlockStream(new MemoryStream(), rclone, Block);

        await AssertReadAsync(stream, 0, _content.Length + 500);
        await AssertReadAsync(stream, _content.Length + 20, 10);
    }

    [TestMethod]
    public async Task ReadAsync_CanceledWhileBlocksAreOpen_TheNextReadIsRight()
    {
        var rclone = new FakeRcloneReads(_content, SideBySide) { IsImmediate = false };
        using SftpBlockStream stream = Open(rclone);
        using var cancellation = new CancellationTokenSource();
        Task<int> canceled = stream.ReadAsync(new byte[10 * Block], 0, 10 * Block, cancellation.Token);

        await cancellation.CancelAsync();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => canceled);
        byte[] buffer = new byte[10 * Block];
        stream.Position = 20 * Block;
        Task<int> read = stream.ReadAsync(buffer, 0, buffer.Length);
        Assert.AreEqual(SideBySide, rclone.OpenCount, "The next read must wait until the server is done with the last one.");
        await AnswerUntilDoneAsync(rclone, read);

        CollectionAssert.AreEqual(_content[(20 * Block)..(30 * Block)], buffer);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(4 * Block)]
    [DataRow(40)]
    public async Task ReadAsync_RepeatedAfterItWasCanceled_NeverWaitsForNothing(int secondOffset)
    {
        for (int round = 0; round < 50; round++)
        {
            var rclone = new FakeRcloneReads(_content, SideBySide) { IsImmediate = false };
            using SftpBlockStream stream = Open(rclone);
            await CancelReadAsync(stream);

            byte[] buffer = new byte[10 * Block];
            stream.Position = secondOffset;
            Task<int> read = stream.ReadAsync(buffer, 0, buffer.Length);
            await AnswerUntilDoneAsync(rclone, read);

            CollectionAssert.AreEqual(_content[secondOffset..(secondOffset + buffer.Length)], buffer);
        }
    }

    [TestMethod]
    public async Task ReadAsync_SamePlaceAgain_AsksForItAgain()
    {
        var rclone = new FakeRcloneReads(_content, SideBySide);
        using SftpBlockStream stream = Open(rclone);
        await AssertReadAsync(stream, 0, 10);

        await AssertReadAsync(stream, 0, 10);

        CollectionAssert.AreEqual(new long[] { 0, 0 }, rclone.Offsets, "The file may have changed since.");
    }

    [TestMethod]
    public async Task Dispose_WhileBlocksAreOpen_CancelsThem()
    {
        var rclone = new FakeRcloneReads(_content, SideBySide) { IsImmediate = false };
        SftpBlockStream stream = Open(rclone);
        await CancelReadAsync(stream);

        stream.Dispose();

        Assert.IsTrue(rclone.LastCancellation.IsCancellationRequested);
    }

    [TestMethod]
    public async Task ReadAsync_AfterAFailedBlock_ReadsAgain()
    {
        var rclone = new FakeRcloneReads(_content, SideBySide) { Failure = new IOException("The line broke.") };
        using SftpBlockStream stream = Open(rclone);

        await Assert.ThrowsExactlyAsync<IOException>(() => stream.ReadAsync(new byte[10], 0, 10));

        await AssertReadAsync(stream, 0, 10 * Block);
    }

    [TestMethod]
    public async Task ReadAsync_AnywhereAndAnySize_IsRightAndNeverWaitsForNothing()
    {
        var random = new Random(7);
        for (int round = 0; round < 100; round++)
        {
            var rclone = new FakeRcloneReads(_content, SideBySide) { IsImmediate = false };
            using SftpBlockStream stream = Open(rclone);
            int offset = 0;
            for (int read = 0; read < 30; read++)
            {
                offset = random.Next(3) == 0 ? random.Next(_content.Length + 3 * Block) : offset + random.Next(3 * Block);
                byte[] buffer = new byte[1 + random.Next(9 * Block)];
                int downloads = rclone.NewDownloads;
                stream.Position = offset;
                Task<int> reading = stream.ReadAsync(buffer, 0, buffer.Length);
                await AnswerUntilDoneAsync(rclone, reading);

                CollectionAssert.AreEqual(_content.Skip(offset).Take(buffer.Length).ToArray(), buffer[..await reading]);
                Assert.IsTrue(rclone.NewDownloads - downloads <= 1, "One read started several downloads.");
            }
        }
    }

    [TestMethod]
    public async Task ReadAsync_ThroughSshNetsPublicStream_AsksForOneBlockAtATime()
    {
        var server = new FakeSftpServer();
        server.AddFile("/file.bin", _content);
        using var client = SshNetInternals.CreateClient(server);
        client.BufferSize = Block;
        var file = client.OpenRead("/file.bin");
        using var stream = new SftpBlockStream(file, new SftpStreamBlockRequests(file), Block);

        await AssertReadAsync(stream, 0, 30 * Block);
        await AssertReadAsync(stream, 45 * Block, 3 * Block);

        long[] offsets = server.Reads.Select(read => read.Offset).ToArray();
        long[] expected = [.. Enumerable.Range(0, 30).Concat(Enumerable.Range(45, 3)).Select(index => (long)index * Block)];
        CollectionAssert.AreEqual(expected, offsets);
    }

    [TestMethod]
    public void IsSupported_SshNetVersionOfThePackage_FindsEveryMember() =>
        Assert.IsTrue(SftpSessionBlockRequests.IsSupported);

    private static async Task CancelReadAsync(SftpBlockStream stream)
    {
        using var cancellation = new CancellationTokenSource();
        Task<int> canceled = stream.ReadAsync(new byte[10 * Block], 0, 10 * Block, cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => canceled);
    }

    private SftpBlockStream Open(FakeRcloneReads rclone) => new(new MemoryStream(_content), rclone, Block);

    private static async Task AnswerUntilDoneAsync(FakeRcloneReads rclone, Task read)
    {
        DateTime end = DateTime.UtcNow + Patience;
        while (!read.IsCompleted)
        {
            Assert.IsTrue(DateTime.UtcNow < end, "The read never finished.");
            rclone.AnswerAll();
            await Task.Yield();
        }
    }

    private async Task AssertReadAsync(SftpBlockStream stream, int offset, int size)
    {
        byte[] buffer = new byte[size];
        stream.Position = offset;
        int count = await stream.ReadAsync(buffer, 0, size);
        byte[] expected = _content.Skip(offset).Take(size).ToArray();
        CollectionAssert.AreEqual(expected, buffer[..count], $"{size} bytes at {offset}");
    }
}
